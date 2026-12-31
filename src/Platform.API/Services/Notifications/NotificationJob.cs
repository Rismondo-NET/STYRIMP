using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Certificates;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

// The outbox is the queue. No Hangfire call (or address in a job argument) on the request path.
internal sealed class NotificationJob(PlatformDbContext db, IAuditService audit, NotificationMail mail,
    INotificationSender sender, GeneralSettingsExchange general, CertificateExchange certificates, IConfiguration configuration)
{
    /// <summary>Where the partner console pages live. Mails sent earlier link to /admin, which still forwards here.</summary>
    private const string ConsolePrefix = "/msp";
    private const string Unconfirmed = "The mail server did not confirm delivery. Check the recipient’s inbox before sending again.";

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        // A mail whose request is in use waits for the next run. It must not hold up the others.
        var skipped = new List<Guid>();
        for (var handled = 0; handled < 50 && skipped.Count < 1000;)
        {
            token.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            NotificationDelivery row;
            NotificationMessage message;
            NotificationSettings settings;
            await using (var tx = await db.Database.BeginTransactionAsync(token))
            {
                var now = DateTimeOffset.UtcNow;
                var held = await db.Access.IsHeldAsync(token);
                var due = await db.NotificationOutbox.FromSql($"""
                    SELECT * FROM notification_outbox
                    WHERE due_at <= {now} AND NOT (id = ANY({skipped.ToArray()})) AND status IN ('waiting', 'sending', 'typed_waiting', 'typed_sending')
                    AND (kind IS NULL OR kind IN ('renewal_request','renewal_decision','renewal_reminder','license_notice'))
                    AND (decision IS NULL OR (NOT {held} AND EXISTS (
                        SELECT FROM license_commerce_actions a JOIN customers c ON c.id = a.customer_id
                        WHERE a.id = notification_outbox.request_id AND NOT c.access_hold)))
                    ORDER BY due_at, id LIMIT 1 FOR UPDATE SKIP LOCKED
                    """).ToListAsync(token);
                if (due.Count == 0) return;
                row = due[0];

                // A worker might have died between SMTP acceptance and saving the result.
                // Never send an expired claim a second time.
                settings = await db.NotificationSettings.FromSqlRaw("SELECT * FROM notification_settings FOR SHARE")
                    .AsNoTracking().SingleAsync(token);
                var problem = mail.SetupMessage(settings);
                NotificationMessage? digest = null;
                if (row.Kind == LicenseNoticeJob.Kind)
                {
                    if (row.Status == "typed_waiting")
                    {
                        var recipient = NotificationMail.ValidAddress(row.Recipient) &&
                            settings.Recipients.Contains(row.Recipient, StringComparer.OrdinalIgnoreCase);
                        var check = await LicenseNoticeDelivery.CheckAsync(db, row.BatchId, settings, now, token);
                        if (check == null) { skipped.Add(row.Id); continue; }
                        if (recipient && check.Deferred.Count > 0)
                            await LicenseNoticeDelivery.DeferAsync(db, audit, row, check, now, token);
                        var retire = !recipient || check.Ready.Count == 0 && check.Deferred.Count == 0;
                        if (retire) db.NotificationOutbox.Remove(row);
                        if (retire || check.Skipped > 0)
                            await audit.WriteAsync(null, null, "notifications.skipped", "notification_delivery", row.Id,
                                "success", new { row.BatchId, recipientRemoved = !recipient, skippedCount = check.Skipped }, token);
                        if (!recipient || check.Ready.Count == 0)
                        {
                            await tx.CommitAsync(token);
                            handled++;
                            continue;
                        }
                        if (problem == null)
                            digest = LicenseNoticeDigest.Compose(check.Ready, [row.Recipient], ConsoleAddress())[row.Recipient];
                    }
                }
                else if (row.Kind != null)
                {
                    // Delete holds the parent lock first and cascades to the outbox. Skip that
                    // claim instead of waiting for the parent while holding the delivery lock.
                    var customer = await db.Customers.FromSql($"""
                        SELECT * FROM customers WHERE id = (SELECT customer_id FROM license_commerce_actions WHERE id = {row.RequestId})
                        FOR SHARE SKIP LOCKED
                        """).AsNoTracking().SingleOrDefaultAsync(token);
                    if (customer == null || (row.Decision != null && customer.AccessHold)) { skipped.Add(row.Id); continue; }
                    var request = await db.LicenseCommerceActions.FromSql($"""
                        SELECT * FROM license_commerce_actions WHERE id = {row.RequestId} FOR SHARE SKIP LOCKED
                        """).AsNoTracking().SingleOrDefaultAsync(token);
                    if (request == null) { skipped.Add(row.Id); continue; }
                    now = DateTimeOffset.UtcNow;
                    if (customer.Status != "active") problem = "Delivery stopped because the customer is suspended.";
                    else if (row.Decision != null && !settings.CustomerEnabled)
                        problem = "Delivery stopped because customer emails are off.";
                    else if (row.Decision == null && (!settings.Enabled ||
                        !settings.Recipients.Contains(row.Recipient, StringComparer.OrdinalIgnoreCase)))
                        problem = "Delivery stopped because this address no longer receives staff notifications.";
                    else if (row.Reminder != null && (!customer.AllowedModules.Contains("licenses") || !customer.LicensesSyncEnabled))
                        problem = "Delivery stopped because licenses or license sync is off.";
                    else if (row.Reminder != null && RenewalWorkflow.Stage(request, now) != row.Reminder)
                        problem = "This reminder is no longer current. Check Orders for the latest status.";
                }
                if (row.Decision != null)
                {
                    if (row.Decision == "completed")
                    {
                        // A reopen can overtake a queued completion. Skip a busy parent
                        // and never send a previous completion after a second one.
                        var parent = await db.LicenseCommerceActions.FromSql($"""
                            SELECT * FROM license_commerce_actions WHERE id = {row.RequestId} FOR SHARE SKIP LOCKED
                            """).AsNoTracking().SingleOrDefaultAsync(token);
                        if (parent == null) { skipped.Add(row.Id); continue; }
                        if (parent.Status != "executed" || parent.ExecutedAt != row.CreatedAt)
                            problem = "This completion is no longer current. Check Orders for the latest decision.";
                    }
                    // Serialize the claim with identity changes. Read the committed state after both locks.
                    var request = await db.LicenseCommerceActions.Where(a => a.Id == row.RequestId)
                        .Select(a => new { a.CustomerId, a.CreatedByUserId }).SingleAsync(token);
                    await db.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {request.CustomerId} FOR SHARE", token);
                    await db.Database.ExecuteSqlAsync($"SELECT id FROM users WHERE id = {request.CreatedByUserId} FOR SHARE", token);
                    // A queued decision can predate the change from a guest to an organisation account.
                    if (!await db.PortalRecipients().AnyAsync(u => u.Id == request.CreatedByUserId &&
                        u.CustomerId == request.CustomerId && (u.ContactEmail == row.Recipient ||
                            !db.CustomerIdentities.Any(i => i.UserId == u.Id && i.GuestKey != null)), token))
                        problem = "The recipient no longer has this approved account and address. Delivery stopped.";
                }
                var expired = row.Status is "sending" or "typed_sending";
                handled++;
                if (expired || problem != null)
                {
                    row.UserErrorReason = expired ? Unconfirmed : problem;
                    row.Status = row.Kind == null ? "failed" : "typed_failed";
                    row.UpdatedAt = now;
                    row.DueAt = null;
                    await AuditAsync(row.Id, "failed", token);
                    await tx.CommitAsync(token);
                    continue;
                }

                message = digest ?? (row.RequestId is Guid id ? await RequestMessageAsync(id, row, token)
                    : await AccessOrTestMessageAsync(row.BatchId, token));
                message = message.Branded(settings);
                row.Status = row.Kind == null ? "sending" : "typed_sending";
                row.Attempts++;
                row.UpdatedAt = now;
                row.DueAt = now.AddMinutes(5);
                row.UserErrorReason = null;
                await AuditAsync(row.Id, "claimed", token);
                await tx.CommitAsync(token);
            }

            MailResult result;
            try { result = await sender.SendAsync(settings, row.Recipient, message, token); }
            catch { result = MailResult.Unconfirmed; } // Never hand SMTP exception details to Hangfire.
            await FinishAsync(row, result);
        }
    }

    private async Task FinishAsync(NotificationDelivery row, MailResult result)
    {
        var now = DateTimeOffset.UtcNow;
        var retry = result == MailResult.TemporaryFailure && row.Attempts < 3;
        var status = result == MailResult.Accepted ? "sent" : retry ? "waiting" : "failed";
        DateTimeOffset? due = retry ? now.AddMinutes(row.Attempts == 1 ? 1 : 5) : null;
        var reason = result switch
        {
            MailResult.Accepted => null,
            MailResult.Unconfirmed => Unconfirmed,
            MailResult.TemporaryFailure when retry => "The mail server is temporarily unavailable. Delivery will be retried.",
            MailResult.TemporaryFailure => "The mail server was unavailable after three attempts. Check the server settings.",
            MailResult.RecipientRefused => NotificationMail.RecipientRefused,
            _ => "The mail server refused the message. Check the address and server settings."
        };

        // Finish even on shutdown. A late worker must not overwrite an expired claim.
        await using var tx = await db.Database.BeginTransactionAsync();
        if (await db.NotificationOutbox.Where(x => x.Id == row.Id && x.Status == row.Status)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, row.Kind == null ? status : "typed_" + status).SetProperty(x => x.DueAt, due)
                .SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.UserErrorReason, reason)) == 1)
            await AuditAsync(row.Id, status, CancellationToken.None);
        await tx.CommitAsync();
    }

    private Task AuditAsync(Guid id, string outcome, CancellationToken token) =>
        outcome switch
        {
            "claimed" => audit.WriteAsync(null, null, "notifications.claimed", "notification_delivery", id, "success", new { recipientCount = 1 }, token),
            "waiting" => audit.WriteAsync(null, null, "notifications.waiting", "notification_delivery", id, "success", new { recipientCount = 1 }, token),
            "sent" => audit.WriteAsync(null, null, "notifications.sent", "notification_delivery", id, "success", new { recipientCount = 1 }, token),
            _ => audit.WriteAsync(null, null, "notifications.failed", "notification_delivery", id, "failure", new { recipientCount = 1 }, token)
        };

    private async Task<NotificationMessage> RequestMessageAsync(Guid id, NotificationDelivery delivery, CancellationToken token)
    {
        // Only project fields intended for mail. Scope user and subscription lookups to this customer.
        var customerMail = delivery.Decision != null;
        var azure = LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions);
        var request = await db.LicenseCommerceActions.Where(a => a.Id == id).Select(a => new
        {
            a.CustomerId, a.RenewalDate, a.ActionType, a.RequestedQuantity, a.RequestedSeatDelta, a.TargetAzureSubscriptionName,
            a.TargetOfferId, a.TargetSkuId, a.ConfirmationNote, a.CreatedAt, a.PartnerCenterSubscriptionId,
            Metadata = customerMail ? a.Metadata : null,
            IsAzure = azure.Any(x => x.Id == a.Id),
            Customer = db.Customers.Where(c => c.Id == a.CustomerId).Select(c => c.Name).Single(),
            Actor = customerMail ? null : db.Users.Where(u => u.Id == a.CreatedByUserId && u.CustomerId == a.CustomerId)
                .Select(u => u.DisplayName).FirstOrDefault(),
            Subscription = db.LicenseSubscriptions.Where(s => s.CustomerId == a.CustomerId &&
                s.PartnerCenterSubscriptionId == a.PartnerCenterSubscriptionId)
                .Select(s => new { s.FriendlyName, s.OfferId, s.SkuPartNumber, s.Quantity }).FirstOrDefault()
        }).SingleAsync(token);

        var action = request.ActionType switch
        {
            "buy" => "New licenses", "change_quantity" => "Change seat count", "suspend" => "Suspend subscription",
            "reactivate" => "Reactivate subscription", "cancel" => "Cancel subscription",
            "azure_plan_create" => "Create Azure plan", "azure_subscription_create" => "Create Azure subscription",
            _ => "License request"
        };
        var kind = request.IsAzure ? "Azure request" : "License request";
        var details = delivery.Decision == null ? default :
            LicenseCommerceService.DecisionMailDetails(request.Metadata, delivery.Decision, delivery.CreatedAt);
        var renewal = "";
        if (request.RenewalDate is { } date)
        {
            kind = delivery.Reminder switch
            {
                "needs_review" => "Renewal needs review",
                "last_day" => "Last day of the term",
                "due" => "Renewal due today",
                "due_soon" => "Renewal due soon",
                _ => "License renewal request"
            };
            renewal = $" Renewal date {date:dd.MM.yyyy}.";
            if (!details.CouldNotComplete) renewal += " Nothing changes at Microsoft until a person schedules the change in Partner Center.";
            action += " at renewal";
        }
        var product = request.IsAzure ? request.TargetAzureSubscriptionName ?? request.PartnerCenterSubscriptionId
            : new[] { request.Subscription?.FriendlyName, request.Subscription?.OfferId, request.TargetOfferId,
                request.Subscription?.SkuPartNumber, request.TargetSkuId }.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        (string, string)? quantity = request.IsAzure ? null
            : request.RequestedQuantity is int seats ? ("Quantity", $"{seats}")
            : request.RequestedSeatDelta is int delta ? ("Seat change", $"{delta:+0;-0;0}")
            : request.Subscription?.Quantity is int current ? ("Current quantity", $"{current}") : null;
        var time = TimeZoneInfo.ConvertTime(request.CreatedAt, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
        if (delivery.Decision is string decision)
        {
            var title = details.CouldNotComplete ? "Your partner could not complete your approved license request"
                : $"Your {(request.IsAzure ? "Azure" : "license")} request was {decision}";
            var intro = decision switch
            {
                "approved" => "Your partner approved your request. Approval alone does not place an order.",
                "rejected" when details.CouldNotComplete => "Your partner could not complete your approved request. Check the reason below.",
                "rejected" => "Your partner rejected your request. Contact your partner if you have questions.",
                _ => "Your partner marked your request as completed."
            };
            var decided = TimeZoneInfo.ConvertTime(delivery.CreatedAt, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
            var customerFacts = new List<(string, string)> { ("Action", action) };
            var item = request.IsAzure ? product ?? "Azure plan" : details.Product ?? product;
            if (!string.IsNullOrWhiteSpace(item)) customerFacts.Add(("Product", OneLine(item)));
            if (quantity is { } count) customerFacts.Add(count);
            customerFacts.Add(("Requested at", $"{time:dd.MM.yyyy, HH:mm} (Europe/Vienna)"));
            customerFacts.Add(("Decided at", $"{decided:dd.MM.yyyy, HH:mm} (Europe/Vienna)"));
            if (!string.IsNullOrWhiteSpace(details.Note)) customerFacts.Add((details.CouldNotComplete ? "Reason" : "Partner note", OneLine(details.Note)));
            return new NotificationMessage(title, new NotificationContent(kind, title, intro + renewal, customerFacts, "Open request",
                new Uri(ConsoleAddress(customer: true), $"/orders?requestId={id}"),
                "Sent by STYRIMP because you submitted this request."));
        }

        var customer = OneLine(request.Customer);
        var facts = new List<(string, string)>
        {
            ("Customer", customer),
            ("Requested by", OneLine(string.IsNullOrWhiteSpace(request.Actor) ? "Customer user" : request.Actor)),
            ("Action", action)
        };
        if (!string.IsNullOrWhiteSpace(product)) facts.Add((request.IsAzure ? "Azure subscription" : "Product", OneLine(product)));
        if (quantity is { } amount) facts.Add(amount);
        facts.Add(("Requested at", $"{time:dd.MM.yyyy, HH:mm} (Europe/Vienna)"));
        if (!string.IsNullOrWhiteSpace(request.ConfirmationNote)) facts.Add(("Note", OneLine(request.ConfirmationNote)));

        var subject = request.IsAzure && !string.IsNullOrWhiteSpace(product)
            ? $"{kind} from {customer} — {OneLine(product)}" : $"{kind} from {customer}";
        return new NotificationMessage(subject, new NotificationContent(kind, action,
            (delivery.Reminder == null ? $"{customer} sent a request. Open it to see its status and the next step."
                : $"{kind}. Check the request in Orders.") + renewal, facts, "Open request",
            new Uri(ConsoleAddress(), $"{ConsolePrefix}/orders?customerId={request.CustomerId}&requestId={id}"),
            "Sent by STYRIMP because this address is on the list in Settings > Notifications."));
    }

    private async Task<NotificationMessage> AccessOrTestMessageAsync(Guid batchId, CancellationToken token)
    {
        var request = await (from i in db.CustomerIdentities
                             join c in db.Customers on i.CustomerId equals c.Id
                             where i.Id == batchId
                             select new { Customer = c.Name, i.DisplayName }).SingleOrDefaultAsync(token);
        if (request == null) return TestMessage(ConsoleAddress());
        var name = string.IsNullOrWhiteSpace(request.DisplayName) ? "Customer user" : OneLine(request.DisplayName);
        if (name.Length > 80) name = name[..(char.IsHighSurrogate(name[79]) ? 79 : 80)];
        return new NotificationMessage("New customer access request", new NotificationContent(
            "Access request", "Review customer access", "Check the organisation and the person before assigning a role.",
            [("Customer", OneLine(request.Customer)),
             ("Name from the customer's directory", name)],
            "Open Access requests", new Uri(ConsoleAddress(), $"{ConsolePrefix}/customers/access-requests?customerId=all"),
            "Sent by STYRIMP because this address is on the list in Settings > Notifications."));
    }

    internal static NotificationMessage TestMessage(Uri console) => new("STYRIMP notification test", new NotificationContent(
        "Notification test", "Email notifications work",
        "This is a test of email notifications for customer license and Azure requests. No request was created.",
        [], "Open notification settings", new Uri(console, $"{ConsolePrefix}/settings/notifications"),
        "Sent by STYRIMP because a partner administrator sent a test email."));

    private Uri ConsoleAddress(bool customer = false)
    {
        try
        {
            var settings = general.Read();
            var host = settings == null && certificates.Enabled ? certificates.Host() : null;
            var portal = settings?.CustomerHostname ?? host?.CustomerHostname ?? configuration["STYRIMP_CUSTOMER_HOSTNAME"];
            var external = customer && !string.IsNullOrEmpty(portal) ? portal :
                settings?.ExternalHostname ?? host?.ExternalHostname ?? configuration["STYRIMP_EXTERNAL_HOSTNAME"];
            if (external is { Length: > 0 and <= 253 } && external.Contains('.') &&
                Uri.CheckHostName(external) == UriHostNameType.Dns && external.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
                return new UriBuilder(Uri.UriSchemeHttps, external).Uri;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidDataException or CertificateRefusal or UriFormatException) { }
        return mail.PublicUrl!;
    }

    private static string OneLine(string text) =>
        new string(text.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray()).Trim();
}
