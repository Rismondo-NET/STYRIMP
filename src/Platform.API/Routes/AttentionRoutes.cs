using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

public static class AttentionRoutes
{
    public static IEndpointRouteBuilder MapAttentionRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/attention", (HttpContext context, UpdateExchange updates, PlatformDbContext db, CancellationToken token) =>
        {
            if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                return Task.FromResult(JsonMessage(403, "You do not have access to the partner console."));

            return ReadAsync(db, null, context.GetRequiredResolvedRequestContext(), UpdateVersion(context, updates), IsAdmin(context), IsAdmin(context) && !context.CustomerConfigured(), token,
                IsAdmin(context) ? context.RequestServices.GetRequiredService<StaffMembershipProof>() : null);
        }).RequireAuthorization().OpenToDeviceOperators();

        app.MapGet("/api/v1/customers/{customerId:guid}/attention", (Guid customerId, HttpContext context, UpdateExchange updates, PlatformDbContext db, CancellationToken token) =>
            ReadAsync(db, customerId, context.GetRequiredResolvedRequestContext(), UpdateVersion(context, updates), IsAdmin(context), IsAdmin(context) && !context.CustomerConfigured(), token)).RequireAuthorization().RequireCustomerScope().OpenToCustomers().OpenToDeviceOperators();

        SilencedAlertRoutes.Map(app);
        return app;
    }

    private static bool HasPartnerRole(IEnumerable<string> roles) =>
        roles.Contains("Partner.Admin", StringComparer.Ordinal) ||
        roles.Contains("Partner.DeviceOperator", StringComparer.Ordinal);

    private static bool IsAdmin(HttpContext context) =>
        context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);

    private static string? UpdateVersion(HttpContext context, UpdateExchange updates) =>
        IsAdmin(context) ? updates.AnnouncedVersion() : null;

    private static IResult JsonMessage(int status, string message) => Results.Json(new { message }, statusCode: status);

    // What may be shown as a subscription's end of term, by the same rule as the lists.
    private static EndOfTermReading? Term(Platform.Core.Entities.LicenseSubscription row, DateTimeOffset now) => EndOfTermStored.Read(row).Usable(row, now);

    internal static string InventoryState(string? status, DateTimeOffset? success, DateTimeOffset readAt)
    {
        if (status?.Trim().ToLowerInvariant() is "failed" or "error" or "throttled") return "failed";
        if (success == null || success > readAt) return "unchecked";
        return success < readAt.AddHours(-6) ? "stale" : "current";
    }

    // Verification can lag behind a successful sync. Never date a historical difference with the new sync.
    private static DateTimeOffset? DifferenceAt(string metadata, DateTimeOffset readAt)
    {
        using var document = JsonDocument.Parse(metadata);
        var check = document.RootElement.GetProperty("verification");
        return check.ValueKind == JsonValueKind.Object && check.TryGetProperty("readAt", out var value) &&
            value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var at) && at <= readAt
            ? at.ToUniversalTime() : null;
    }

    // Cross-module summary. Gate each projection separately, including on the partner route.
    // All customers share the same reads. Keep windows, requests and subscriptions on one database snapshot.
    private static async Task<IResult> ReadAsync(PlatformDbContext db, Guid? customerId, ResolvedRequestContext viewer, string? updateVersion, bool admin, bool missingApp, CancellationToken token, StaffMembershipProof? proof = null)
    {
        var accessPaused = admin && customerId == null ? await AccessRecoveryRoutes.PauseStatus(db, token) : false;
        try
        {
            var partner = viewer.IsPartnerUser && HasPartnerRole(viewer.Roles);
            var seesLicenses = (!viewer.IsPartnerUser || admin) && viewer.CanOpen("licenses");
            var seesAzure = (!viewer.IsPartnerUser || admin) && viewer.CanOpen("azure");
            var seesDevices = viewer.CanOpen("autopilot");
            var waiting = LicenseRequestPolicy.WaitingStates.ToArray();
            var requests = db.LicenseCommerceActions.Where(a => db.Customers.Any(c => c.Id == a.CustomerId && c.Status == "active"));
            var azure = LicenseRequestPolicy.AzureRequests(requests);
            requests = LicenseRequestPolicy.VisibleRequests(requests, seesAzure);
            var subscriptions = LicenseRequestPolicy.VisibleSubscriptions(db.LicenseSubscriptions, seesAzure);
            await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            var readAt = DateTimeOffset.UtcNow;
            var today = SubscriptionDates.LocalDate(readAt);
            // The stored end is within a day of the exact one, so this only spares payloads that cannot be due.
            var (dueFrom, dueUntil) = (readAt.AddDays(-2), readAt.AddDays(32));
            // Only administrators see sign-in facts. Matching them reads saved tenant IDs, so nobody else loads those,
            // and one customer's alerts load only that customer's.
            var identities = admin ? await SignInAccounts.IdentitiesAsync(db, token, customerId) : db.CustomerIdentities.Where(i => false);
            var dependent = admin ? await SignInAccounts.DependentCustomersAsync(db, identities, missingApp, token, customerId) : [];
            // Exact Partner.Admin only. Customers, device operators and other spellings of the role get no return windows.
            // One statement reads the windows together with the sync they belong to.
            var windows = !admin || !partner || !seesLicenses ? null
                : await ReturnWindows.ReadStoredAsync(db, subscriptions.Select(s => s.Id), customerId, readAt, token);
            var renewals = !admin || !partner || !seesLicenses ? null : (await requests.Where(a => a.RenewalDate != null &&
                    (customerId == null || a.CustomerId == customerId) &&
                    (a.Status == "renewal_pending" || a.Status == "renewal_approved") &&
                    (a.RenewalReviewAt != null || a.RenewalDate <= today.AddDays(7)))
                .Select(a => new { a.CustomerId, Date = a.RenewalDate!.Value, Review = a.RenewalReviewAt != null || a.RenewalDate < today, a.UpdatedAt })
                .ToListAsync(token)).ToLookup(r => r.CustomerId);
            var differences = !admin || !partner || !seesLicenses ? null : (await requests.Where(a => a.Status == "executed" &&
                    (customerId == null || a.CustomerId == customerId) && a.Metadata != null &&
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"differs"}}"""))
                .Select(a => new { a.CustomerId, a.Id, a.Metadata }).ToListAsync(token))
                .ToLookup(a => a.CustomerId, a => (a.Id, CheckedAt: DifferenceAt(a.Metadata!, readAt)));
            var rows = await db.Customers.AsNoTracking()
                .Where(c => customerId == null || c.Id == customerId)
                .OrderBy(c => c.Name).ThenBy(c => c.Id)
                .Select(c => new
                {
                    c.Id, c.Name, c.Status,
                    SignInUnavailable = missingApp && c.Status == "active" && c.PortalSignInEnabled,
                    OldestPendingAt = admin && c.Status == "active" ? identities.Where(i => i.CustomerId == c.Id && i.Status == IdentityState.Pending)
                        .Min(i => (DateTimeOffset?)i.RequestedAt) : null,
                    Licenses = !seesLicenses ? null : new
                    {
                        // LicenseSyncJob leaves these customers out, whatever the switch says.
                        SyncPaused = c.Status != "active" || !c.AllowedModules.Contains("licenses"),
                        c.LicensesSyncEnabled, c.LicensesLastSyncStatus, c.LicensesLastSyncSuccessAt,
                        HasSubscriptions = subscriptions.Any(s => s.CustomerId == c.Id),
                        // A single collection avoids multiplying rows across the three conditions.
                        Subscriptions = subscriptions.Where(s => s.CustomerId == c.Id && seesLicenses &&
                            // An absent or future sync time cannot disprove a recorded suspension or term end.
                            (c.LicensesLastSyncSuccessAt == null || c.LicensesLastSyncSuccessAt > readAt ||
                                s.LastSeenAt == c.LicensesLastSyncSuccessAt) &&
                            s.Status != null &&
                            (s.Status.Trim().ToLower() == "suspended" ||
                             (c.Status == "active" && !s.IsAzurePlan && s.AutoRenewEnabled != null && s.Status.Trim().ToLower() == "active" &&
                              (s.CommitmentEndAt == null || (s.CommitmentEndAt >= dueFrom && s.CommitmentEndAt <= dueUntil)))))
                            .Select(s => new
                            {
                                Id = s.PartnerCenterSubscriptionId, RowId = s.Id, Suspended = s.Status!.Trim().ToLower() == "suspended",
                                s.AutoRenewEnabled, s.TermDuration, s.CommitmentEndAt, s.EndOfTerm, s.EndOfTermReadAt,
                                RawPayload = s.Status!.Trim().ToLower() == "suspended" ? null : s.RawPayload
                            }).ToList(),
                        NewestWaitingAt = requests.Where(a => a.CustomerId == c.Id && waiting.Contains(a.Status)).Max(a => (DateTimeOffset?)a.CreatedAt),
                        NewestApprovedAt = partner ? requests.Where(a => a.CustomerId == c.Id && (a.Status == "approved" || a.Status == "renewal_approved")).Max(a => (DateTimeOffset?)a.UpdatedAt) : null,
                        Waiting = requests.Count(a => a.CustomerId == c.Id && waiting.Contains(a.Status)),
                        // Only administrators can complete one.
                        Approved = partner ? requests.Count(a => a.CustomerId == c.Id && (a.Status == "approved" || a.Status == "renewal_approved")) : 0,
                        ToOrder = admin ? requests.Count(a => a.CustomerId == c.Id && a.Status == "approved") : 0
                    },
                    // Orders already includes Azure when licenses are available.
                    AzureRequests = partner || !seesAzure || seesLicenses ? null : new
                    {
                        Waiting = azure.Count(a => a.CustomerId == c.Id && waiting.Contains(a.Status)),
                        ToOrder = admin ? azure.Count(a => a.CustomerId == c.Id && a.Status == "approved") : 0,
                        NewestWaitingAt = azure.Where(a => a.CustomerId == c.Id && waiting.Contains(a.Status)).Max(a => (DateTimeOffset?)a.CreatedAt)
                    },
                    Devices = !seesDevices || (partner && !c.AllowedModules.Contains("autopilot")) ? null : new
                    {
                        Automatic = c.AutopilotPartnerCenterSyncEnabled,
                        SyncedAt = db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == c.Id)
                            .Max(d => (DateTimeOffset?)d.SyncedAt) ?? db.AuditEvents.Where(e => e.CustomerId == c.Id &&
                                e.Action == "autopilot.partner_center_sync.completed").Max(e => (DateTimeOffset?)e.CreatedAt),
                        Unidentified = db.AutopilotPartnerCenterDevices.Count(d => d.CustomerId == c.Id &&
                            string.IsNullOrWhiteSpace(d.HardwareHash) && string.IsNullOrWhiteSpace(d.WindowsProductId) &&
                            (string.IsNullOrWhiteSpace(d.Serial) || string.IsNullOrWhiteSpace(d.Manufacturer) || string.IsNullOrWhiteSpace(d.Model)))
                    }
                }).ToListAsync(token);

            await snapshot.CommitAsync(token);
            if (customerId.HasValue && rows.Count == 0)
                return JsonMessage(404, "This customer is not available. Choose another customer.");

            var customers = rows.Select(row =>
            {
                var licenses = row.Licenses;
                var checks = differences?[row.Id].ToArray();
                var suspendedIds = licenses?.Subscriptions.Where(s => s.Suspended).Select(s => s.Id).ToArray();
                // The end day is part of the key, so an alert silenced this year returns for the next term.
                var due = licenses?.Subscriptions.Where(s => !s.Suspended)
                    .Select(s => (Row: s, AutoRenew: s.AutoRenewEnabled == true, Dates: SubscriptionDates.Read(s.RawPayload, s.CommitmentEndAt)))
                    .Where(s => s.Dates.Matches(s.AutoRenew ? "renewing" : "ending", s.AutoRenew, s.Row.TermDuration, today))
                    .Select(s => (s.Row, s.AutoRenew, Key: $"{s.Row.Id}:{SubscriptionDates.LocalDate(s.Dates.TermEnd!.Value):yyyy-MM-dd}")).ToArray();
                return new
                {
                    row.Id, row.Name, row.Status, row.SignInUnavailable, formerGuestsOnly = dependent.Contains(row.Id), row.OldestPendingAt, row.AzureRequests, row.Devices,
                    Licenses = licenses == null ? null : new
                    {
                        licenses.LicensesSyncEnabled, licenses.LicensesLastSyncStatus, licenses.LicensesLastSyncSuccessAt, licenses.SyncPaused,
                        licenses.HasSubscriptions, licenses.NewestWaitingAt, licenses.NewestApprovedAt,
                        InventoryState = InventoryState(licenses.LicensesLastSyncStatus, licenses.LicensesLastSyncSuccessAt, readAt),
                        DifferingRequestIds = checks?.Select(check => check.Id),
                        OldestDifferenceAt = checks is { Length: > 0 } && checks.All(check => check.CheckedAt != null)
                            ? checks.Min(check => check.CheckedAt) : null,
                        Renewals = renewals == null ? null : new
                        {
                            DueSoon = renewals[row.Id].Count(r => !r.Review && r.Date > today),
                            Due = renewals[row.Id].Count(r => !r.Review && r.Date == today),
                            NeedsReview = renewals[row.Id].Count(r => r.Review),
                            NewestAt = renewals[row.Id].Max(r => (DateTimeOffset?)r.UpdatedAt),
                            NextDate = renewals[row.Id].Where(r => !r.Review && r.Date > today).Min(r => (DateOnly?)r.Date)
                        },
                        // What was read for the due subscriptions. A key without an entry is unknown. Partner administrators only.
                        TermEnds = !admin || !partner ? null : due!.Select(s => (s.Key, s.Row.RowId, Read: Term(new()
                            {
                                Id = s.Row.RowId, CustomerId = row.Id, PartnerCenterSubscriptionId = s.Row.Id, Status = "active",
                                RawPayload = s.Row.RawPayload,
                                CommitmentEndAt = s.Row.CommitmentEndAt, EndOfTerm = s.Row.EndOfTerm, EndOfTermReadAt = s.Row.EndOfTermReadAt
                            }, readAt)))
                            .Where(s => s.Read != null && s.Read.Action != "unknown")
                            .Select(s => new
                            {
                                s.Key, SubscriptionId = s.RowId, State = s.Read!.Action, s.Read.Quantity, s.Read.ReadAt,
                                AttemptedAt = s.Read.ReadAt, s.Read.ExpiresAt, TermDay = s.Read.EffectiveDate
                            }),
                        ReturnWindows = windows == null ? null : ReturnWindows.Summarize(row.Status == "active",
                            windows.GetValueOrDefault(row.Id), readAt),
                        licenses.Waiting, licenses.Approved, licenses.ToOrder,
                        Suspended = suspendedIds!.Length, suspendedIds,
                        EndingKeys = due!.Where(s => !s.AutoRenew).Select(s => s.Key),
                        RenewingKeys = due!.Where(s => s.AutoRenew).Select(s => s.Key)
                    }
                };
            }).ToArray();
            // Every sign-in renews the confirmation. An old one matters only once an update is ready.
            if (proof != null && (await proof.ConfirmedAtAsync(token) is not { } confirmed ||
                updateVersion != null && !StaffMembershipProof.Current(confirmed)))
                return accessPaused != false
                    ? Results.Ok(new { readAt, updateVersion, customers, accessPaused, staffCheckRequired = true })
                    : Results.Ok(new { readAt, updateVersion, customers, staffCheckRequired = true });
            if (accessPaused != false)
                return Results.Ok(new { readAt, updateVersion, customers, accessPaused });
            return Results.Ok(new { readAt, updateVersion, customers });
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            const string message = "Alerts could not be loaded. Try again in a moment.";
            return accessPaused != false ? Results.Json(new { message, accessPaused }, statusCode: 500) : JsonMessage(500, message);
        }
    }
}
