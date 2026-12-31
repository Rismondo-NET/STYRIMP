using System.Security.Cryptography.X509Certificates;
using Platform.API.Routes;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

// Keep each projection independent. In particular, do not call the settings handlers:
// some reconcile pending writes or make provider calls.
internal sealed class ConnectionStatus(PlatformDbContext db, IConfiguration config, GeneralSettingsExchange exchange,
    InventoryRefresh refresh, CertificateExchange certificates, EncryptedClientSecretStore secrets,
    NotificationMail mail, ILogger<ConnectionStatus> logger, DateTimeOffset now, CancellationToken token)
{
    internal sealed record Affected(string Name, string Reason);
    internal sealed record Reading(string State, string Reason, string NextStep, DateTimeOffset? LastSuccessAt = null,
        int? Total = null, int? AffectedCount = null, Affected[]? Affected = null, DateTimeOffset? ExpiresAt = null)
    {
        internal bool HasOverdueInventory { get; init; }
    }
    internal sealed record Row(string Name, string Destination, Reading Status);

    private const string Attention = "Needs attention", Unknown = "Not verified", Waiting = "Waiting",
        Working = "Working", Off = "Off";
    private static int Priority(string state) => state switch
    {
        Attention => 0, Unknown => 1, Waiting => 2, Working => 3, _ => 4
    };

    internal async Task<Row[]> ReadAsync()
    {
        // The local TLS handshake has its own five-second deadline and needs no DbContext.
        var certificate = Certificate();
        var rows = new List<Row>();
        async Task Add(string name, string destination, Func<Task<Reading>> read, bool requiresJobs = false)
        {
            token.ThrowIfCancellationRequested();
            Reading status;
            try
            {
                status = await read();
                if (status.HasOverdueInventory && !FirstCustomerSync.JobsEnabled(config))
                {
                    status = status with { NextStep = "Turn on background jobs in General to resume scheduled syncs." };
                    destination = "general";
                }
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
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Could not read connection status for {Row} ({Type})", name, error.GetType().Name);
                status = destination == "certificate"
                    ? new(Unknown, "The console certificate could not be verified.", "Check the HTTPS listener in Certificate.")
                    : new(Unknown, "The saved status could not be read.", "Refresh the list or open the settings to check the source.");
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
        var staff = new Lazy<ClientSecretsMetadata?>(() => secrets.ReadSettled(now, false));
        await Add("Staff sign-in secret expiry", "clientSecrets", () => Task.FromResult(SecretExpiry(staff.Value, ClientSecretKeys.AzureAd)));
        await Add("Partner Center secret expiry", "clientSecrets", () => Task.FromResult(SecretExpiry(staff.Value, ClientSecretKeys.PartnerCenter)));
        await Add("Customer sign-in secret expiry", "clientSecrets", () => Task.FromResult(SecretExpiry(secrets.ReadSettled(now, true), ClientSecretKeys.Customer)));
        await Add("Console certificate", "certificate", () => certificate);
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

    private sealed record Item(string? Name, string State, string Reason, DateTimeOffset? Success, bool Overdue = false);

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
            affected.Take(8).Select(x => new Affected(DisplayName(x.Name), x.Reason)).ToArray())
            { HasOverdueInventory = items.Any(x => x.Overdue) };
    }

    // Only the local customer label may cross the boundary. Never substitute an address or identifier.
    private static string DisplayName(string? name) => name == null ? "All customers" :
        string.IsNullOrWhiteSpace(name) || name.Contains('@') || name.Contains("://") || Guid.TryParse(name, out _)
            ? "Customer name unavailable" : name;

    private Item Inventory(string name, bool enabled, DateTimeOffset? at, bool failed, DateTimeOffset? attempt, int hours)
    {
        var success = Confirmed(at);
        if (!enabled) return new(name, Off, "Automatic sync is off.", success);
        var retry = failed && Confirmed(attempt) > now.AddMinutes(-5);
        var paused = refresh.WaitingUntil != null;
        if (success < now.AddHours(-hours))
            return new(name, Attention, $"The last sync was over {hours} hours ago." +
                (failed && !retry ? " The latest sync failed." : "") +
                (retry || paused ? " A retry is pending." : ""), success, Overdue: true);
        if (failed && !retry) return new(name, Attention, "The latest sync failed.", success);
        if (retry || paused) return new(name, Waiting, "Partner Center sync is waiting to retry.", success);
        return success == null ? new(name, Unknown, "No successful sync recorded.", null)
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
            select new { c.Name, link.SummaryAt, link.CredentialExpiresAt, link.UserErrorReason,
                HasReport = link.Summary != null }).ToListAsync(token);
        return Summary(data.Select(x =>
        {
            var at = x.HasReport ? Confirmed(x.SummaryAt) : null;
            var health = FlytimpHealth.Check(true, at, x.CredentialExpiresAt, x.UserErrorReason);
            if (health.State == "needs_attention")
                return new Item(x.Name, Attention, "Check the FLYTIMP credential and customer match.", at);
            if (at == null || at <= now.AddDays(-1))
                return new Item(x.Name, Unknown, "No report read in the last day. Open the customer to refresh.", at);
            return health.State == "ready" ? new Item(x.Name, Working, "A recent report is available.", at)
                : new Item(x.Name, Unknown, "The latest report was unavailable. Open the customer to refresh.", at);
        }), "linked customers", "No active customer is linked.", "Open the customer’s FLYTIMP connection and check the report.");
    }

    private Reading Sync(bool enabled, bool failed, bool waiting, DateTimeOffset? at)
    {
        var success = Confirmed(at);
        if (!enabled) return new(Off, "Automatic sync is off.", "Enable sync if you need automatic updates.", success);
        if (success < now.AddHours(-48))
            return new(Attention, "The last successful sync was over 48 hours ago." +
                (waiting ? " A sync is still pending." : failed ? " The latest sync failed." : ""),
                "Check background jobs and review the sync details.", success);
        if (failed) return new(Attention, "The latest sync failed.", "Open the sync details and follow the recovery step.", success);
        if (waiting) return new(Waiting, "A sync is queued or in progress.", "Wait for the sync to finish and refresh the list.", success);
        if (success == null) return new(Unknown, "No successful sync recorded.", "Check background jobs and run a sync.");
        return new(Working, "The last sync succeeded.", "Open the sync details to review the next run.", success);
    }

    private async Task<Reading> Azure()
    {
        var s = await db.Set<AzureCostSync>().Select(x => new { x.Enabled, x.LastSuccessAt, x.LastAttemptAt,
            Failed = x.Problem != null, Requested = x.RequestedAt != null, x.NextAttemptAt }).SingleAsync(token);
        var operations = await db.Set<AzureCostOperation>().Where(x => !x.Completed)
            .Select(x => new { Failed = x.Problem != null && x.RetryAt != null,
                Accepted = x.OperationId != null && x.RetryAt == null, Pending = x.OperationId != null || x.PollAt > now }).ToListAsync(token);
        var queued = s.Requested || s.Enabled && s.NextAttemptAt <= now && await AzureCostJob.BlockingInvoice(db, now).AnyAsync(token);
        // An accepted export clears RetryAt before the previous problem text is cleared.
        var failed = operations.Any(x => x.Failed) || s.Failed && !operations.Any(x => x.Accepted);
        return Sync(s.Enabled, !queued && failed, queued || operations.Any(x => x.Pending)
            || s.LastAttemptAt != null && (s.LastSuccessAt == null || s.LastAttemptAt > s.LastSuccessAt), s.LastSuccessAt);
    }

    private async Task<Reading> Invoices()
    {
        var s = await db.Set<PartnerInvoiceSync>().Select(x => new { x.Enabled, x.LastSuccessAt, Failed = x.Problem != null,
            Incomplete = x.Problem == "incomplete" || x.Problem != null && x.Problem.StartsWith("incomplete:"),
            Waiting = x.OperationId != null || x.RequestedAt != null || x.PollAt > now }).SingleAsync(token);
        Reading reading;
        if (s.Enabled && s.Incomplete)
        {
            var issue = PartnerInvoiceFailure.Read("incomplete");
            reading = new(Attention, issue.Message + (s.Waiting ? " A sync is still pending." : ""), issue.NextStep, Confirmed(s.LastSuccessAt));
        }
        else reading = Sync(s.Enabled, s.Failed, s.Waiting, s.LastSuccessAt);
        if (!s.Enabled) return reading;

        // Stored invoices that no longer or never matched the listed amount are neither a failure nor a success.
        var mismatches = await db.Set<PartnerInvoice>().AsNoTracking()
            .Where(i => !i.Complete && (i.ListedAmount != null || i.MatchedAmount != null))
            .OrderByDescending(i => i.InvoiceDate).ThenBy(i => i.InvoiceNumber).ToListAsync(token);
        if (mismatches.Count > 0)
        {
            var copies = await PartnerInvoiceImport.Copies(db, token);
            mismatches.RemoveAll(i => copies.ContainsKey(i.InvoiceNumber));
        }
        if (mismatches.Count == 0) return reading;
        // Only the differences leave this report, no invoice numbers. Each keeps its currency and none are added up.
        var known = mismatches.Where(i => i.Difference != null).ToList();
        var differences = string.Join("; ", known.Take(3).Select(i => $"{German(i.Difference!)} {i.Currency}"));
        var text = mismatches.Count == 1 ? "1 invoice is not verified." : $"{mismatches.Count} invoices are not verified.";
        if (known.Count > 0)
            text += $" {(known.Count == 1 ? "Difference" : "Differences")}: {differences}{(known.Count > 3 ? " and more" : "")}.";
        var next = "Open Microsoft invoices and compare with Partner Center. " + (FirstCustomerSync.JobsEnabled(config)
            ? "STYRIMP checks it again automatically." : "Turn on background jobs in General so STYRIMP can check it again.");
        // A real failure or an overdue sync keeps its own state and next step.
        return reading.State == Attention
            ? reading with { Reason = reading.Reason + " " + text }
            : new(Unknown, text + (s.Waiting ? " A sync is still pending." : ""), next, reading.LastSuccessAt);
    }

    // Every digit of an exact amount, in the German notation of the console.
    private static string German(string exact)
    {
        var culture = System.Globalization.CultureInfo.GetCultureInfo("de-AT");
        var parts = exact.TrimStart('-').Split('.');
        return (exact.StartsWith('-') ? "-" : "") + decimal.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture).ToString("#,##0", culture) +
            culture.NumberFormat.NumberDecimalSeparator + (parts.Length > 1 ? parts[1] : "").PadRight(2, '0');
    }

    private async Task<Reading> Accounting()
    {
        var s = await db.Set<AccountingConnection>().Select(x => new { x.Enabled, x.UpdatedAt }).SingleAsync(token);
        if (!s.Enabled) return new(Off, "Accounting is turned off.", "Enable accounting to read customer invoices.");
        var evidence = await db.AuditEvents.Where(e => (s.UpdatedAt == null || e.CreatedAt >= s.UpdatedAt) &&
                e.CreatedAt <= now && (e.Action == "accounting.check" || e.Action == "accounting.download" && e.Result == "success"))
            .GroupBy(e => e.Result).Select(g => new { Result = g.Key, At = g.Max(e => e.CreatedAt) }).ToListAsync(token);
        var last = Confirmed(evidence.FirstOrDefault(e => e.Result == "success")?.At);
        var failed = evidence.FirstOrDefault(e => e.Result == "failure")?.At;
        if (failed != null && (last == null || failed >= last))
            return new(Attention, "The latest accounting check failed.", "Check the address and token in Accounting.", last);
        return last >= now.AddDays(-30)
            ? new(Working, "A connection check or invoice download succeeded.", "Review the connection in Accounting.", last)
            : new(Unknown, "No confirmed connection in the last 30 days.", "Run the connection check in Accounting.", last);
    }

    private async Task<Reading> Mail()
    {
        var settings = await db.NotificationSettings.TagWith("Connection status mail")
            .Select(s => new
            {
                s.Enabled, s.CustomerEnabled, HasRecipients = s.Recipients.Length > 0, HasPassword = s.PasswordEncrypted != null,
                Server = new NotificationSettings { Host = s.Host, From = s.From, Port = s.Port, Security = s.Security, Username = s.Username }
            }).SingleAsync(token);
        if (!settings.Enabled && !settings.CustomerEnabled)
            return new(Off, "Request notifications are turned off.", "Enable staff or customer mail in Notifications.");
        if (settings.Enabled && !settings.HasRecipients)
            return new(Attention, "Staff mail has no recipients.", "Add a recipient in Notifications.");
        if (NotificationMail.Validate(settings.Server) is { } problem)
            return new(Attention, "Mail setup is incomplete.", problem);
        if (settings.Server.Host == "")
            return new(Attention, "No mail server is configured.", "Set the server and sender in Notifications.");
        if ((settings.HasPassword || settings.Server.Username != "") && !mail.Passwords.Available)
            return new(Attention, "Mail password storage is unavailable.", "Check the encryption key on the API host.");
        if ((settings.Server.Username != "") != settings.HasPassword)
            return new(Attention, "The mail login is incomplete.", "Review the username and password in Notifications.");
        if (mail.PublicUrl == null)
            return new(Attention, "Mail needs a valid public console address.", "Set STYRIMP_PUBLIC_URL on the API host.");

        // Branding edits leave the SMTP transport unchanged. Do not select any audit detail or password.
        var changed = await db.Database.SqlQueryRaw<DateTimeOffset?>("""
            SELECT max(created_at) AS "Value" FROM audit_events WHERE action = 'notifications.changed'
            AND result = 'success' AND (detail->'fields') ?| ARRAY['host','port','security','from','username','password','recipients','enabled','customerEnabled']
            """).SingleAsync(token);
        // A policy stop before the first attempt says nothing about SMTP.
        var deliveries = db.NotificationOutbox.Where(x => (x.Decision == null ? settings.Enabled : settings.CustomerEnabled)
            && (x.Kind != LicenseNoticeJob.Kind || x.Status != "typed_waiting" || x.DueAt != null)
            && (changed == null || x.CreatedAt >= changed)
            && (x.Attempts > 0 || x.Status != "failed" && x.Status != "typed_failed"));
        var batches = deliveries.GroupBy(x => x.BatchId)
            .Select(g => new
            {
                Created = g.Max(x => x.CreatedAt), At = g.Max(x => x.UpdatedAt),
                Pending = g.Any(x => x.Status == "waiting" || x.Status == "sending" || x.Status == "typed_waiting" || x.Status == "typed_sending"),
                Sent = g.All(x => x.Status == "sent" || x.Status == "typed_sent"),
                OnlyAddressRefused = g.All(x => x.Status == "sent" || x.Status == "typed_sent" ||
                    x.UserErrorReason == NotificationMail.RecipientRefused)
            });
        var latest = await batches.OrderByDescending(x => x.Created).ThenByDescending(x => x.At).FirstOrDefaultAsync(token);
        if (latest == null) return new(Unknown, "No delivery recorded for the current settings.", "Check recent deliveries in Notifications.");
        var sent = Confirmed(await batches.Where(x => x.Sent).MaxAsync(x => (DateTimeOffset?)x.At, token));
        if (latest.Pending) return new(Waiting, "Mail is waiting for delivery.", "Check background jobs if mail stays queued.", sent);
        if (!latest.Sent && latest.OnlyAddressRefused)
        {
            // A batch with one refused address is not sent as a whole. Single accepted mails still show a working connection.
            var accepted = Confirmed(await deliveries.Where(x => x.Status == "sent" || x.Status == "typed_sent")
                .MaxAsync(x => (DateTimeOffset?)x.UpdatedAt, token));
            return accepted >= now.AddDays(-30)
                ? new(Working, "Mail is being accepted, but the server refused a recipient address in the latest delivery.",
                    "Check the recipient addresses in Notifications.", accepted)
                : new(Attention, "The server refused a recipient address and no delivery is confirmed.",
                    "Check the recipient addresses in Notifications and send a test message.", accepted);
        }
        if (!latest.Sent) return new(Attention, "The latest delivery failed.", "Check the mail settings and send a test message.", sent);
        return sent == null || sent < now.AddDays(-30)
            ? new(Unknown, "No confirmed delivery in the last 30 days.", "Check recent deliveries in Notifications.", sent)
            : new(Working, "The server accepted the latest batch for all recipients.", "Review recent deliveries in Notifications.", sent);
    }

    private sealed record HookTest(Guid Receiver, DateTimeOffset? Success, DateTimeOffset? Failure, bool TurnedOff);

    private async Task<Reading> Hooks()
    {
        // Match WebhookRoutes.List for unresolved errors. Neither a prior revision nor a prior signing secret can
        // prove that today's receiver works. A receiver that turned STYRIMP away stays listed after a rotation.
        var tests = db.Database.SqlQueryRaw<HookTest>("""
            SELECT h.id AS "Receiver",
                max(e.created_at) FILTER (WHERE e.result = 'success' AND (r.at IS NULL OR e.created_at > r.at)
                    AND e.detail->>'secretReplaced' IS DISTINCT FROM 'true') AS "Success",
                max(e.created_at) FILTER (WHERE e.result = 'failure' AND (r.at IS NULL OR e.created_at > r.at)
                    AND e.detail->>'secretReplaced' IS DISTINCT FROM 'true') AS "Failure",
                bool_or(coalesce(e.detail->>'turnedOff' = 'true', false)) AS "TurnedOff"
            FROM webhooks h JOIN audit_events e ON e.target_id = h.id
            LEFT JOIN (
                SELECT target_id, max(created_at) AS at FROM audit_events
                WHERE action = 'webhook.changed' AND detail->>'operation' = 'rotate' GROUP BY target_id
            ) r ON r.target_id = h.id
            WHERE e.action = 'webhook.test' AND e.target_type = 'webhook'
              AND (e.detail->>'revision' = h.revision::text OR
                  (e.detail->>'revision' IS NULL AND e.created_at >= h.updated_at))
            GROUP BY h.id
            """);
        var rotations = db.AuditEvents.Where(e => e.Action == "webhook.changed" &&
            EF.Functions.JsonContains(e.Detail!, """{"operation":"rotate"}"""));
        // Compare changes and deliveries in the same statement so a concurrent edit cannot inherit an old test.
        var data = await db.Webhooks.Where(h => h.CustomerId == null ||
            db.Customers.Any(c => c.Id == h.CustomerId && c.Status == "active"))
            .LeftJoin(tests, h => h.Id, t => t.Receiver, (h, test) => new
        {
            h.Enabled, TestSuccess = test!.Success, TestFailure = test.Failure, TurnedOff = (bool?)test.TurnedOff,
            Name = db.Customers.Where(c => c.Id == h.CustomerId).Select(c => c.Name).FirstOrDefault(),
            // A manual disable advances Revision. A 410 stops delivery without advancing it.
            Gone = !h.Enabled && db.WebhookDeliveries.Any(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.FailedAt != null),
            Expired = h.ExpiresAt <= now,
            Success = db.WebhookDeliveries.Where(d => d.WebhookId == h.Id && d.Revision == h.Revision &&
                !rotations.Any(r => r.TargetId == h.Id && r.CreatedAt >= d.DeliveredAt)).Max(d => d.DeliveredAt),
            Pending = db.WebhookDeliveries.Any(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.NextAttemptAt != null),
            Failed = db.WebhookDeliveries.Any(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.LastError != null &&
                (d.NextAttemptAt != null || !db.WebhookDeliveries.Any(s => s.WebhookId == h.Id && s.DeliveredAt > d.FailedAt)))
        }).ToListAsync(token);
        return Summary(data.Where(x => x.Enabled || x.Gone || x.TurnedOff == true).Select(x =>
        {
            var sent = new[] { Confirmed(x.Success), Confirmed(x.TestSuccess) }.Max();
            if (!x.Enabled) return new Item(x.Name, Attention, "The receiver stopped accepting events and was disabled.", sent);
            if (x.Expired) return new Item(x.Name, Attention, "The receiver expired.", sent);
            if (x.Failed) return new Item(x.Name, Attention, "A delivery failed and has not recovered.", sent);
            if (Confirmed(x.TestFailure) is { } failed && (sent == null || failed > sent))
                return new Item(x.Name, Attention, "The latest test failed.", sent);
            if (x.Pending) return new Item(x.Name, Waiting, "An event is queued.", sent);
            // The webhook worker normally removes completed deliveries after 30 days.
            if (sent < now.AddDays(-30)) return new Item(x.Name, Unknown, "No delivery in the last 30 days.", sent);
            return sent == null ? new Item(x.Name, Unknown, "No confirmed delivery.", null)
                : new Item(x.Name, Working, "Delivery was confirmed.", sent);
        }), "receivers", "No webhook receivers are enabled.", "Check the receivers and their delivery history.");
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
        if (!certificates.Enabled)
            return new(Unknown, "No console certificate settings are available.", "Check the certificate service on the host.");
        var host = certificates.Host();
        var served = await certificates.ServedAsync(host, token);
        var expiry = served.NotAfter.ToUniversalTime();
        using var leaf = X509Certificate2.CreateFromPem(served.Chain);
        if (!leaf.MatchesHostname(host.Hostname, allowCommonName: false) ||
            host.SavedFingerprint != null && (host.SavedFingerprint != served.Fingerprint ||
                host.ExternalHostname.Length > 0 && !leaf.MatchesHostname(host.ExternalHostname, allowCommonName: false)))
            return new(Attention, "The certificate does not match the console settings.", "Check the console names and installed certificate.", ExpiresAt: expiry);
        if (served.NotBefore > now || expiry <= now)
            return new(Attention, expiry <= now ? "The console certificate expired." : "The console certificate is not valid yet.",
                "Check the server clock and replace the certificate if needed.", ExpiresAt: expiry);
        // As on the Certificate page, Caddy renews its own short-lived leaves automatically.
        if (host.SavedFingerprint != null && expiry <= now.AddDays(30))
            return new(Attention, "The console certificate expires within 30 days.", "Arrange a replacement certificate.", now, ExpiresAt: expiry);
        return new(Working, "The local HTTPS listener served a matching certificate.", "Review renewal in Certificate.", now, ExpiresAt: expiry);
    }

    private Reading SecretExpiry(ClientSecretsMetadata? snapshot, string key)
    {
        if (snapshot == null || secrets.AppChangePending(key))
            return new(Waiting, "A credential change is pending.", "Open App registrations to finish it, then refresh.");
        var app = snapshot.Credentials.Single(c => c.Key == key);
        if (app.Unreadable)
            return new(Attention, "The active credential could not be read.", "Check the credential store in App registrations.");
        if (!app.Configured && key == ClientSecretKeys.Customer)
            return new(Off, "Customer sign-in is not set up.", "Set up the customer app when you need it.");
        if (!app.Configured || app.ExpiresAt == null)
            return new(Unknown, "No confirmed expiry date.", "Check the active app and record its expiry date.");
        return app.ExpiresSoon || app.Expired
            ? new(Attention, app.Expired ? "The active secret expired." : "The active secret expires within 30 days.",
                "Replace the secret in App registrations.", app.CheckedAt, ExpiresAt: app.ExpiresAt)
            : new(Working, "The recorded expiry is more than 30 days away.", "Review the date when replacing the secret.",
                app.CheckedAt, ExpiresAt: app.ExpiresAt);
    }
}
