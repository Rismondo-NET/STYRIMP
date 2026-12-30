using System.Globalization;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

// Keep each projection independent. In particular, do not call the settings handlers:
// some reconcile pending writes, open credential stores or check live connections.
internal sealed class ConnectionStatus(PlatformDbContext db, IConfiguration config, GeneralSettingsExchange exchange,
    InventoryRefresh refresh, DateTimeOffset now, CancellationToken token)
{
    internal sealed record Affected(string Name, string Reason);
    internal sealed record Reading(string State, string Reason, string NextStep, DateTimeOffset? LastSuccessAt = null,
        int? Total = null, int? AffectedCount = null, Affected[]? Affected = null, DateTimeOffset? ExpiresAt = null);
    internal sealed record Row(string Name, string Destination, Reading Status);

    private const string Attention = "Needs attention", Unknown = "Not verified", Waiting = "Waiting",
        Working = "Working", Off = "Off";
    private static int Priority(string state) => state switch
    {
        Attention => 0, Unknown => 1, Waiting => 2, Working => 3, _ => 4
    };

    internal async Task<Row[]> ReadAsync()
    {
        var rows = new List<Row>();
        async Task Add(string name, string destination, Func<Task<Reading>> read, bool requiresJobs = false)
        {
            token.ThrowIfCancellationRequested();
            Reading status;
            try
            {
                status = await read();
                if (requiresJobs && (status.State is Working or Waiting) && !FirstCustomerSync.JobsEnabled(config))
                {
                    status = status with
                    {
                        State = Waiting, Reason = "Background jobs are off. Scheduled work cannot continue.",
                        NextStep = "Turn on background jobs in General."
                    };
                    destination = "general";
                }
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                status = new(Unknown, "The saved status could not be read.", "Refresh the list or open the settings to check the source.");
            }
            rows.Add(new(name, destination, status));
        }

        await Add("Background jobs", "general", Jobs);
        await Add("Partner Center devices", "customers", Devices);
        await Add("Partner Center licenses", "customers", Licenses);
        await Add("Azure usage", "usage", Azure, requiresJobs: true);
        await Add("Microsoft invoices", "invoices", Invoices, requiresJobs: true);
        await Add("Accounting", "accounting", Accounting);
        await Add("FLYTIMP", "flytimp", Software);
        await Add("Request mail (SMTP)", "notifications", Mail, requiresJobs: true);
        await Add("Webhooks", "webhooks", Hooks, requiresJobs: true);
        await Add("Backups", "backups", () => Task.FromResult(Backups()));
        await Add("Console certificate", "certificate", Certificate);
        await Add("Staff sign-in secret expiry", "clientSecrets", () => Expiry(ClientSecretKeys.AzureAd));
        await Add("Partner Center secret expiry", "clientSecrets", () => Expiry(ClientSecretKeys.PartnerCenter));
        await Add("Customer sign-in secret expiry", "clientSecrets", () => Expiry(ClientSecretKeys.Customer));
        return rows.OrderBy(r => Priority(r.Status.State)).ToArray();
    }

    private DateTimeOffset? Confirmed(DateTimeOffset? at) => at > DateTimeOffset.MinValue && at <= now ? at : null;

    private async Task<Reading> Jobs()
    {
        if (!FirstCustomerSync.JobsEnabled(config))
            return new(Off, "Background jobs are turned off.", "Enable background jobs to run scheduled tasks.");
        // Read only the timestamp, without initializing Hangfire storage or reading server/job data.
        var beat = await db.Database.SqlQueryRaw<DateTimeOffset?>(
            """SELECT max(lastheartbeat) AS "Value" FROM hangfire.server""").SingleAsync(token);
        return Heartbeat(beat, now);
    }

    internal static Reading Heartbeat(DateTimeOffset? beat, DateTimeOffset now)
    {
        if (beat == null || beat == DateTimeOffset.MinValue || beat > now)
            return new(Unknown, "No worker heartbeat was recorded.", "Check that the job server has started.");
        return now - beat > new BackgroundJobServerOptions().ServerTimeout
            ? new(Attention, "The job server stopped reporting.", "Check the job server on the API host.", beat)
            : new(Working, "The job server reported a recent heartbeat.", "Review the background job setting if scheduled work stops.", beat);
    }

    private sealed record Item(string? Name, string State, string Reason, DateTimeOffset? Success);

    private Reading Summary(IEnumerable<Item> source, string noun, string off, string next)
    {
        var items = source.OrderBy(x => Priority(x.State)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var affected = items.Where(x => x.State is Attention or Waiting or Unknown).ToArray();
        var state = items.FirstOrDefault()?.State ?? Off;
        var scope = items.Length == 1 ? noun.TrimEnd('s') : noun;
        var reason = state == Off ? off : $"{items.Length} {scope} · " +
            (items.All(x => x.Reason == items[0].Reason) ? items[0].Reason :
                string.Join(" · ", items.GroupBy(x => x.State).Select(g => $"{g.Key} ({g.Count()})")));
        return new(state, reason, state == Waiting ? "Wait for the next attempt, then refresh the list." : next,
            items.Max(x => x.Success), items.Length, affected.Length,
            affected.Take(8).Select(x => new Affected(DisplayName(x.Name), x.Reason)).ToArray());
    }

    // Only the local customer label may cross the boundary. Never substitute an address or identifier.
    private static string DisplayName(string? name) => name == null ? "All customers" :
        string.IsNullOrWhiteSpace(name) || name.Contains('@') || name.Contains("://") || Guid.TryParse(name, out _)
            ? "Customer name unavailable" : name;

    private Item Inventory(string name, bool enabled, DateTimeOffset? at, bool failed, DateTimeOffset? attempt, int hours)
    {
        var success = Confirmed(at);
        if (!enabled) return new(name, Off, "Automatic sync is off.", success);
        if (refresh.WaitingUntil != null || failed && Confirmed(attempt) > now.AddMinutes(-5))
            return new(name, Waiting, "Partner Center sync is waiting to retry.", success);
        if (failed) return new(name, Attention, "The latest sync failed.", success);
        if (success == null) return new(name, Unknown, "No successful sync recorded.", null);
        return success < now.AddHours(-hours)
            ? new(name, Attention, $"The last sync was over {hours} hours ago.", success)
            : new(name, Working, "The inventory is current.", success);
    }

    private sealed record DeviceRead(string Name, bool Enabled, DateTimeOffset? Success, DateTimeOffset? Failed);

    private async Task<Reading> Devices()
    {
        // As in Customers, include the completion audit for empty inventories. Group the unindexed history once.
        var data = await db.Database.SqlQueryRaw<DeviceRead>("""
            SELECT c.name AS "Name", c.autopilot_partner_center_sync_enabled AS "Enabled",
                   greatest(d.synced, a.completed) AS "Success", a.failed AS "Failed"
            FROM customers c LEFT JOIN (
                SELECT customer_id, max(synced_at) AS synced FROM autopilot_partner_center_devices GROUP BY customer_id
            ) d ON d.customer_id = c.id LEFT JOIN (
                SELECT customer_id, max(created_at) FILTER (WHERE action = 'autopilot.partner_center_sync.completed') AS completed,
                       max(created_at) FILTER (WHERE action = 'autopilot.partner_center_sync.failed') AS failed
                FROM audit_events WHERE action = 'autopilot.partner_center_sync.failed'
                    OR (action = 'autopilot.partner_center_sync.completed' AND result = 'success')
                GROUP BY customer_id
            ) a ON a.customer_id = c.id
            WHERE c.status = 'active' AND 'autopilot' = ANY(c.allowed_modules)
            """).ToListAsync(token);
        return Summary(data.Select(x => Inventory(x.Name, x.Enabled, x.Success, x.Failed != null &&
            (x.Success == null || x.Failed.Value.ToUnixTimeMilliseconds() > x.Success.Value.ToUnixTimeMilliseconds()), x.Failed, 48)),
            "customers", "No active customer has automatic device sync on.", "Open a customer and review device sync.");
    }

    private async Task<Reading> Licenses()
    {
        var data = await db.Customers.Where(c => c.Status == "active" && c.AllowedModules.Contains("licenses"))
            .Select(c => new { c.Name, c.LicensesSyncEnabled, c.LicensesLastSyncSuccessAt, c.LicensesLastSyncStatus,
                c.LicensesLastSyncAttemptAt }).ToListAsync(token);
        return Summary(data.Select(x => Inventory(x.Name, x.LicensesSyncEnabled, x.LicensesLastSyncSuccessAt,
            x.LicensesLastSyncStatus?.Trim().ToLowerInvariant() is "failed" or "error", x.LicensesLastSyncAttemptAt, 6)),
            "customers", "No active customer has automatic license sync on.", "Open a customer and review license sync.");
    }

    private async Task<Reading> Software()
    {
        var data = await (from link in db.FlytimpLinks join c in db.Customers on link.CustomerId equals c.Id
            where c.Status == "active"
            select new { c.Name, link.SummaryAt, link.CredentialExpiresAt, Failed = link.UserErrorReason != null,
                HasReport = link.Summary != null }).ToListAsync(token);
        var today = SubscriptionDates.LocalDate(now);
        return Summary(data.Select(x =>
        {
            var at = Confirmed(x.SummaryAt);
            if (x.CredentialExpiresAt < today) return new Item(x.Name, Attention, "The credential expired.", at);
            if (x.Failed) return new Item(x.Name, Attention, "The last report could not be read.", at);
            if (at == null || !x.HasReport) return new Item(x.Name, Unknown, "No confirmed report.", null);
            return at <= now.AddDays(-1) ? new Item(x.Name, Attention, "The report is at least a day old.", at)
                : new Item(x.Name, Working, "A recent report is available.", at);
        }), "linked customers", "No active customer is linked.", "Open the customer’s FLYTIMP connection and check the report.");
    }

    private Reading Sync(bool enabled, bool failed, bool waiting, DateTimeOffset? at)
    {
        var success = Confirmed(at);
        if (!enabled) return new(Off, "Automatic sync is off.", "Enable sync if you need automatic updates.", success);
        if (failed) return new(Attention, "The latest sync failed.", "Open the sync details and follow the recovery step.", success);
        if (waiting) return new(Waiting, "A sync is queued or in progress.", "Wait for the sync to finish and refresh the list.", success);
        if (success == null) return new(Unknown, "No successful sync recorded.", "Check background jobs and run a sync.");
        return success < now.AddHours(-48)
            ? new(Attention, "The last successful sync was over 48 hours ago.", "Check background jobs and run a sync.", success)
            : new(Working, "The last sync succeeded.", "Open the sync details to review the next run.", success);
    }

    private async Task<Reading> Azure()
    {
        var s = await db.Set<AzureCostSync>().Select(x => new { x.Enabled, x.LastSuccessAt, x.LastAttemptAt,
            Failed = x.Problem != null, Requested = x.RequestedAt != null, x.NextAttemptAt }).SingleAsync(token);
        var operations = await db.Set<AzureCostOperation>().Where(x => !x.Completed)
            .Select(x => new { Failed = x.Problem != null, Pending = x.OperationId != null || x.PollAt > now }).ToListAsync(token);
        var queued = s.Requested || s.Enabled && s.NextAttemptAt <= now && await AzureCostJob.BlockingInvoice(db, now).AnyAsync(token);
        return Sync(s.Enabled, !queued && (s.Failed || operations.Any(x => x.Failed)), queued || operations.Any(x => x.Pending)
            || s.LastAttemptAt != null && (s.LastSuccessAt == null || s.LastAttemptAt > s.LastSuccessAt), s.LastSuccessAt);
    }

    private async Task<Reading> Invoices()
    {
        var s = await db.Set<PartnerInvoiceSync>().Select(x => new { x.Enabled, x.LastSuccessAt, Failed = x.Problem != null,
            Waiting = x.OperationId != null || x.RequestedAt != null || x.PollAt > now }).SingleAsync(token);
        return Sync(s.Enabled, s.Failed, s.Waiting, s.LastSuccessAt);
    }

    private async Task<Reading> Accounting()
    {
        var s = await db.Set<AccountingConnection>().Select(x => new { x.Enabled, x.UpdatedAt }).SingleAsync(token);
        if (!s.Enabled) return new(Off, "Accounting is turned off.", "Enable accounting to read customer invoices.");
        // Connection checks are not persisted. A download is evidence only for the settings in use then.
        var last = await db.AuditEvents.Where(e => e.Action == "accounting.download" && e.Result == "success" &&
            e.CreatedAt >= s.UpdatedAt).MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
        return new(Unknown, "Connection test results are not saved.", "Run the connection check in Accounting.", Confirmed(last));
    }

    private async Task<Reading> Mail()
    {
        var settings = await db.NotificationSettings.TagWith("Connection status mail")
            .Select(s => new { s.Enabled, Missing = s.Host == "" || s.From == "" || s.Recipients.Length == 0 })
            .SingleAsync(token);
        if (!settings.Enabled) return new(Off, "Request notifications are turned off.", "Enable staff mail in Notifications.");
        if (settings.Missing) return new(Attention, "Mail setup is incomplete.", "Check the server, sender and recipients.");
        // As in Notifications, count a request or test only when every recipient's mail was accepted.
        var batches = db.NotificationOutbox.Where(x => x.Decision == null).GroupBy(x => x.BatchId)
            .Select(g => new
            {
                Created = g.Max(x => x.CreatedAt), At = g.Max(x => x.UpdatedAt),
                Pending = g.Any(x => x.Status == "waiting" || x.Status == "sending" || x.Status == "typed_waiting" || x.Status == "typed_sending"),
                Sent = g.All(x => x.Status == "sent" || x.Status == "typed_sent")
            });
        var latest = await batches.OrderByDescending(x => x.Created).ThenByDescending(x => x.At).FirstOrDefaultAsync(token);
        if (latest == null) return new(Unknown, "No request or test delivery was recorded.", "Send a test message in Notifications.");
        var sent = Confirmed(await batches.Where(x => x.Sent).MaxAsync(x => (DateTimeOffset?)x.At, token));
        if (latest.Pending) return new(Waiting, "Mail is waiting for delivery.", "Check background jobs if mail stays queued.", sent);
        if (!latest.Sent) return new(Attention, "The latest delivery failed.", "Check the mail settings and send a test message.", sent);
        var changed = await db.AuditEvents.AnyAsync(e => e.Action == "notifications.changed" && e.CreatedAt > latest.Created, token);
        return changed || sent == null ? new(Unknown, "No confirmed delivery for the current settings.", "Send a test message.", sent)
            : new(Working, "The server accepted the latest batch for all recipients.", "Review recent deliveries in Notifications.", sent);
    }

    private async Task<Reading> Hooks()
    {
        // Match WebhookRoutes.List for unresolved errors. A prior revision cannot prove today's receiver works.
        var data = await db.Webhooks.Where(h => h.Enabled).Select(h => new
        {
            Name = db.Customers.Where(c => c.Id == h.CustomerId).Select(c => c.Name).FirstOrDefault(),
            Suspended = db.Customers.Any(c => c.Id == h.CustomerId && c.Status == "suspended"),
            Expired = h.ExpiresAt <= now,
            Success = db.WebhookDeliveries.Where(d => d.WebhookId == h.Id && d.Revision == h.Revision).Max(d => d.DeliveredAt),
            Pending = db.WebhookDeliveries.Any(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.NextAttemptAt != null),
            Failed = db.WebhookDeliveries.Any(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.LastError != null &&
                (d.NextAttemptAt != null || !db.WebhookDeliveries.Any(s => s.WebhookId == h.Id && s.DeliveredAt > d.FailedAt)))
        }).ToListAsync(token);
        return Summary(data.Select(x =>
        {
            var sent = Confirmed(x.Success);
            if (x.Expired) return new Item(x.Name, Attention, "The receiver expired.", sent);
            if (x.Suspended) return new Item(x.Name, Attention, "The customer is suspended.", sent);
            if (x.Failed) return new Item(x.Name, Attention, "A delivery failed and has not recovered.", sent);
            if (x.Pending) return new Item(x.Name, Waiting, "An event is queued.", sent);
            // The webhook worker normally removes completed deliveries after 30 days.
            if (sent < now.AddDays(-30)) return new Item(x.Name, Unknown, "No delivery in the last 30 days.", sent);
            return sent == null ? new Item(x.Name, Unknown, "No confirmed delivery.", null)
                : new Item(x.Name, Working, "Delivery was confirmed.", sent);
        }), "enabled receivers", "No webhook receivers are enabled.", "Check the receivers and their delivery history.");
    }

    private Reading Backups()
    {
        var saved = exchange.ReadBackups();
        if (saved == null) return new(Unknown, "No backup status is available.", "Check the backup service on the host.");
        var runs = saved.Scheduled.Append(saved.LastRun).OfType<BackupResult>().ToArray();
        var last = runs.OrderBy(r => r.State != "busy").ThenBy(r => r.At).LastOrDefault();
        var success = runs.Where(r => r.State == "verified").Select(r => Confirmed(r.At))
            .Concat(saved.Backups.Where(b => b.Verified).Select(b => Confirmed(b.At))).Max()?.ToUniversalTime();
        if (exchange.BackingUp) return new(Waiting, "A backup request is pending.", "Refresh after the request finishes.", success);
        if (!saved.Values.Enabled) return new(Off, "Scheduled backups are off.", "Enable daily backups.", success);
        if (saved.LowSpace || last?.State == "space") return new(Attention, "Backup space is low.", "Check free space on the host.", success);
        if (last?.State is "failed" or "interrupted" or "busy")
            return new(Attention, "The latest backup did not finish.", "Run a backup and confirm verification.", success);
        if (last?.State != "verified" || Confirmed(last.At) == null)
            return new(Unknown, "No verified run was recorded.", "Run a backup and confirm verification.", success);
        return last.At < now.AddHours(-48)
            ? new(Attention, "The last verified run was over 48 hours ago.", "Check the schedule and run a backup.", success)
            : new(Working, "The latest backup passed verification.", "Review the backup schedule.", success);
    }

    private async Task<Reading> Certificate()
    {
        var runs = await db.CertificateDeployments.OrderByDescending(d => d.CreatedAt)
            .Select(d => new { d.State, d.UpdatedAt }).ToListAsync(token);
        var installed = runs.Where(d => d.State == "installed").Max(d => Confirmed(d.UpdatedAt));
        return runs.FirstOrDefault()?.State switch
        {
            "failed" or "restored" => new(Attention, "The last installation failed or was rolled back.", "Review the deployment in Certificate.", installed),
            "installing" => new(Waiting, "Certificate installation is pending.", "Check the installation result in Certificate.", installed),
            _ => new(Unknown, "Deployment history cannot confirm the certificate in use.", "Open Certificate to check the listener and expiry.", installed)
        };
    }

    private sealed record DateRecord(string Credential, string? Expiry, DateTimeOffset At);
    private Task<List<DateRecord>>? recordedDates;

    private async Task<Reading> Expiry(string key)
    {
        // ReadSettled opens the encrypted store. Use only a recorded date, never the active secret.
        // An app preparation is not an activation. Do not fall back to an installation date after a switch.
        recordedDates ??= db.Database.SqlQuery<DateRecord>($"""
            SELECT DISTINCT ON (detail->>'credential') detail->>'credential' AS "Credential",
                CASE WHEN action = 'client_secret.success' AND result = 'success'
                          AND detail->>'reason' IS DISTINCT FROM 'App prepare'
                     THEN detail->>'expiresAt' END AS "Expiry", created_at AS "At"
            FROM audit_events WHERE target_type = 'client_secret'
                AND detail->>'credential' IN ({ClientSecretKeys.AzureAd}, {ClientSecretKeys.PartnerCenter}, {ClientSecretKeys.Customer}, 'all', 'apps')
                AND action IN ('client_secret.success', 'client_secret.prepare', 'client_secret.reverted_unconfirmed')
            ORDER BY detail->>'credential', created_at DESC
            """).ToListAsync(token);
        var record = (await recordedDates).Where(x => x.Credential == key || x.Credential == "all" ||
            x.Credential == "apps" && key != ClientSecretKeys.AzureAd).MaxBy(x => x.At);
        DateTimeOffset? expiry = null;
        if (record == null && DateOnly.TryParseExact(config[key + "_EXPIRY"], "dd.MM.yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) && day.Year >= 2)
            expiry = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(23, 59, 59, 999)), TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
        else if (DateTimeOffset.TryParse(record?.Expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            expiry = date.ToUniversalTime();
        if (expiry == null) return new(Unknown, "No confirmed expiry date.", "Check the active app and record its expiry date.");
        return expiry <= now.AddDays(30)
            ? new(Attention, expiry <= now ? "The recorded expiry date has passed." : "The recorded expiry is within 30 days.",
                "Check the active app and replace the secret if needed.", ExpiresAt: expiry)
            : new(Working, "The recorded expiry is more than 30 days away.", "Review the date when replacing the secret.", ExpiresAt: expiry);
    }
}
