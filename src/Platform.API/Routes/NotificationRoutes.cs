using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static partial class NotificationRoutes
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class Change
    {
        public required bool Enabled { get; init; }
        public bool? RenewalReminders { get; init; }
        public bool? ReturnWindowReminders { get; init; }
        public int? RenewalLeadDays { get; init; }
        public required string[] Recipients { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string Security { get; init; }
        public required string From { get; init; }
        public required string Username { get; init; }
        public string? Password { get; init; }
        public bool RemovePassword { get; init; }
        public string? Revision { get; init; }
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class Branding
    {
        public required bool CustomerEnabled { get; init; }
        public required string BrandName { get; init; }
        public required string BrandColor { get; init; }
        public required string BrandFooter { get; init; }
        public byte[]? BrandLogo { get; init; }
        public bool RemoveLogo { get; init; }
    }

    private sealed record Delivery(string Status, string? Reason, DateTimeOffset At, bool Test, int Sent, int Total);

    public static void MapNotificationRoutes(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/v1/admin/notifications").RequireAuthorization();
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage notifications.");
            if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.HasJsonContentType())
                return Error(415, "JSON_REQUIRED", "Send the notification settings as JSON.");
            try { return await next(context); }
            catch (JsonException) { return Invalid(); }
            catch { return Error(503, "NOTIFICATIONS_UNAVAILABLE", "Could not confirm notification settings. Reload the page before trying again."); }
        });
        routes.MapGet("", ReadAsync);
        routes.MapPost("", SaveAsync);
        routes.MapPost("/test", TestAsync);
        routes.MapPost("/branding", SaveBrandAsync);
        routes.MapPost("/preview", PreviewAsync);
        const string reminders = "/license-reminders/{customerId:guid}/{subscriptionId:guid}";
        routes.MapGet(reminders, ReadDeadlinesAsync);
        routes.MapPost(reminders, ChangeDeadlineAsync);
    }

    private static async Task<IResult> ReadAsync(PlatformDbContext db, NotificationMail mail, CancellationToken token)
    {
        var settings = await db.NotificationSettings.AsNoTracking().SingleAsync(token);
        // Select whole batches before counting recipients. Tests never displace a request.
        IQueryable<Guid> Recent(bool test, int limit) => db.NotificationOutbox
            .Where(x => x.Decision == null && (x.Kind == null && x.RequestId == null && !db.CustomerIdentities.Any(i => i.Id == x.BatchId)) == test).GroupBy(x => x.BatchId)
            .OrderByDescending(g => g.Max(x => x.CreatedAt)).ThenByDescending(g => g.Key)
            .Select(g => g.Key).Take(limit);
        var requests = Recent(false, 5);
        var tests = Recent(true, 1);
        var enabledBatches = db.LicenseNotices.Where(n => n.DismissedAt == null &&
            (n.Kind == "return_window" ? settings.ReturnWindowReminders : settings.RenewalReminders)).Select(n => n.BatchId);
        var rows = await db.NotificationOutbox.Where(x => x.Decision == null &&
            (requests.Contains(x.BatchId) || tests.Contains(x.BatchId)))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.BatchId).ThenByDescending(x => x.UpdatedAt)
            .Select(x => new { x.BatchId, Status = x.Kind == null ? x.Status : x.Status.Substring(6), x.UpdatedAt,
                UserErrorReason = x.Kind == LicenseNoticeJob.Kind && x.Status == "typed_waiting" && x.DueAt == null
                    ? !settings.Enabled ? "Waiting because staff notifications are off."
                        : (!settings.RenewalReminders || !settings.ReturnWindowReminders) && !enabledBatches.Contains(x.BatchId)
                            ? "Waiting because license reminders are off for these deadlines."
                            : "Waiting for current license data or reminder settings. STYRIMP checks again hourly."
                    : x.UserErrorReason,
                Test = tests.Contains(x.BatchId) }).ToListAsync(token);
        var deliveries = rows.GroupBy(x => x.BatchId).Select(batch =>
        {
            var sent = batch.Count(x => x.Status == "sent");
            var waiting = batch.Any(x => x.Status is "waiting" or "sending");
            var status = waiting ? "waiting" : sent == batch.Count() ? "sent" : "failed";
            var reason = batch.FirstOrDefault(x => x.Status == "failed")?.UserErrorReason
                ?? batch.FirstOrDefault(x => x.Status == "waiting")?.UserErrorReason;
            return new Delivery(status, reason, batch.First().UpdatedAt, batch.First().Test, sent, batch.Count());
        }).ToArray();
        var customerDeliveries = await db.NotificationOutbox.Where(x => x.Decision != null)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(5)
            .Select(x => new { status = x.Status == "sending" || x.Status == "typed_sending" ? "waiting" : x.Kind == null ? x.Status : x.Status.Substring(6), at = x.UpdatedAt })
            .ToListAsync(token);
        var setupMessage = mail.SetupMessage(settings);
        return Results.Ok(new
        {
            settings.CustomerEnabled, settings.BrandName, settings.BrandColor, settings.BrandFooter,
            logoPresent = settings.BrandLogo != null, customerDeliveries,
            settings.RenewalReminders, settings.ReturnWindowReminders, settings.RenewalLeadDays,
            settings.Enabled, settings.Recipients, settings.Host, settings.Port, settings.Security,
            settings.From, settings.Username, passwordPresent = settings.PasswordEncrypted != null,
            settings.PasswordChangedAt, configured = setupMessage == null, setupMessage,
            mail.JobsEnabled, nextTestAt = settings.LastTestAt?.AddSeconds(30),
            lastDelivery = deliveries.FirstOrDefault(), lastTest = deliveries.FirstOrDefault(d => d.Test),
            requestDeliveries = deliveries.Where(d => !d.Test), revision = Revision(settings)
        });
    }

    private static async Task<IResult> SaveAsync(HttpContext http, PlatformDbContext db, IAuditService audit,
        NotificationMail mail, CancellationToken token)
    {
        var bytes = new byte[32769];
        Change? change;
        try
        {
            var size = await http.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (size == bytes.Length) return Error(413, "NOTIFICATIONS_SIZE", "The notification settings are too large.");
            change = JsonSerializer.Deserialize<Change>(bytes.AsSpan(0, size), JsonSerializerOptions.Web);
        }
        finally { Array.Clear(bytes); }
        if (change?.Recipients is not { Length: <= 20 } || change.Recipients.Any(x => x == null || x.Any(char.IsControl)))
            return Invalid();
        if (new[] { change.Host, change.Security, change.From, change.Username }.Any(x => x == null || x.Any(char.IsControl)))
            return Error(400, "INVALID_MAIL_SERVER", "Check the mail server fields and remove any line breaks.");
        var addresses = change.Recipients.Select(x => x.Trim()).ToArray();
        if (addresses.Any(x => !NotificationMail.ValidAddress(x))) return Invalid();
        if (addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length)
            return Error(400, "DUPLICATE_RECIPIENT", "Remove duplicate email addresses and save again.");

        await using var tx = await db.Database.BeginTransactionAsync(token);
        var settings = await LockSettingsAsync(db, token);
        // Optional. A client that sends it does not overwrite a save it has not read.
        if (change.Revision != null && change.Revision != Revision(settings))
            return Error(409, "SETTINGS_CHANGED", "Someone else changed the mail settings. Nothing was saved. Save again to apply your changes to the current settings.");
        var serverChanged = settings.Host != change.Host.Trim() || settings.Port != change.Port
            || settings.Security != change.Security || settings.Username != change.Username.Trim();
        if (settings.PasswordEncrypted != null && serverChanged && change.Password == null && !change.RemovePassword)
            return Error(409, "PASSWORD_REQUIRED", "Enter the password again when changing the mail server, port, security or username.");
        if (change.RenewalLeadDays is < LicenseNoticePlanner.MinLead or > LicenseNoticePlanner.MaxLead)
            return Error(400, "INVALID_LEAD_DAYS", "Enter a whole number from 8 to 60 for the first license reminder.");
        settings.RenewalLeadDays = change.RenewalLeadDays ?? settings.RenewalLeadDays;
        settings.RenewalReminders = change.RenewalReminders ?? settings.RenewalReminders;
        settings.ReturnWindowReminders = change.ReturnWindowReminders ?? settings.ReturnWindowReminders;
        settings.Enabled = change.Enabled;
        settings.Recipients = addresses;
        settings.Host = change.Host.Trim();
        settings.Port = change.Port;
        settings.Security = change.Security;
        settings.From = change.From.Trim();
        settings.Username = change.Username.Trim();
        if (NotificationMail.Validate(settings) is string problem)
            return Error(400, "INVALID_MAIL_SERVER", problem);
        if (change.Password != null)
        {
            if (change.RemovePassword || settings.Username == "" || string.IsNullOrWhiteSpace(change.Password)
                || change.Password.Length > 1024 || change.Password.Any(char.IsControl))
                return Error(400, "INVALID_PASSWORD", "Use a username and one password of up to 1,024 characters without line breaks.");
            if (!mail.Passwords.Available) return Error(409, "MAIL_KEY_MISSING", NotificationMail.MissingKey);
            settings.PasswordEncrypted = mail.Passwords.Encrypt(settings, change.Password);
            settings.PasswordChangedAt = DateTimeOffset.UtcNow;
        }
        else if (change.RemovePassword && settings.PasswordEncrypted != null)
        {
            settings.PasswordEncrypted = null;
            settings.PasswordChangedAt = DateTimeOffset.UtcNow;
        }
        await AuditSettingsAsync(http, db, audit, settings, token);
        await tx.CommitAsync(token);
        return await ReadAsync(db, mail, token);
    }

    // Covers what a mail settings save can overwrite. Branding has its own save and a test changes no setting.
    private static string Revision(NotificationSettings settings)
    {
        var fields = JsonSerializer.SerializeToNode(settings)!.AsObject();
        foreach (var name in fields.Select(f => f.Key).Where(n => n.StartsWith("Brand", StringComparison.Ordinal)
            || n is nameof(settings.CustomerEnabled) or nameof(settings.LastTestAt)).ToArray()) fields.Remove(name);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fields.ToJsonString())));
    }

    private static async Task AuditSettingsAsync(HttpContext http, PlatformDbContext db, IAuditService audit,
        NotificationSettings settings, CancellationToken token)
    {
        var fields = db.Entry(settings).Properties.Where(p => p.IsModified && p.Metadata.Name != nameof(settings.PasswordChangedAt))
            .Select(p => p.Metadata.Name == nameof(settings.PasswordEncrypted) ? "password" :
                JsonNamingPolicy.CamelCase.ConvertName(p.Metadata.Name)).ToArray();
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
            "notifications.changed", "notification_settings", null, "success", new { fields, recipientCount = settings.Recipients.Length }, token);
    }

    private static async Task<(Branding? Value, IResult? Error)> ReadBrandAsync(HttpRequest request, CancellationToken token)
    {
        var buffer = new byte[384 * 1024 + 1]; // base64 PNG plus JSON fields
        var size = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (size == buffer.Length) return (null, Error(413, "BRANDING_SIZE", "Choose a logo of up to 256 KiB."));
        Branding? change;
        try { change = JsonSerializer.Deserialize<Branding>(buffer.AsSpan(0, size), JsonSerializerOptions.Web); }
        catch (JsonException) { change = null; }
        static bool InvalidText(string? value, int max) =>
            value == null || value.Length > max || value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        if (change == null || InvalidText(change.BrandName, 60) || InvalidText(change.BrandFooter, 300))
            return (null, Error(400, "INVALID_BRANDING", "Use a name of up to 60 characters and a footer of up to 300 without line breaks."));
        if (change.BrandColor != "" && (change.BrandColor is not { Length: 7 } || change.BrandColor[0] != '#' ||
            !change.BrandColor.Skip(1).All(char.IsAsciiHexDigit)))
            return (null, Error(400, "INVALID_COLOR", "Enter a header colour like #123456 or leave it empty."));
        if (change.BrandLogo is { } png && (change.RemoveLogo || !NotificationLogo.IsValid(png)))
            return (null, Error(400, "INVALID_LOGO", "Choose a PNG up to 1200 × 400 pixels and 256 KiB, or remove the logo."));
        return (change, null);
    }

    private static void ApplyBrand(NotificationSettings settings, Branding change)
    {
        settings.CustomerEnabled = change.CustomerEnabled;
        settings.BrandName = change.BrandName.Trim();
        settings.BrandColor = change.BrandColor;
        settings.BrandFooter = change.BrandFooter.Trim();
        if (change.BrandLogo != null || change.RemoveLogo) settings.BrandLogo = change.BrandLogo;
    }

    private static async Task<IResult> PreviewAsync(HttpContext http, PlatformDbContext db, CancellationToken token)
    {
        var (change, error) = await ReadBrandAsync(http.Request, token);
        if (error != null) return error;
        var settings = await db.NotificationSettings.AsNoTracking().SingleAsync(token);
        ApplyBrand(settings, change!);
        var console = new Uri("https://console.example.test");
        var message = (http.Request.Query["sample"] == "license"
            ? LicenseNoticeDigest.Sample(console) : NotificationJob.TestMessage(console)).Branded(settings);
        return Results.Ok(new { message.Subject, html = NotificationHtml.Render(message.Content, message.Brand, preview: true) });
    }

    private static async Task<IResult> SaveBrandAsync(HttpContext http, PlatformDbContext db, IAuditService audit,
        NotificationMail mail, CancellationToken token)
    {
        var (change, error) = await ReadBrandAsync(http.Request, token);
        if (error != null) return error;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var settings = await LockSettingsAsync(db, token);
        ApplyBrand(settings, change!);
        await AuditSettingsAsync(http, db, audit, settings, token);
        await tx.CommitAsync(token);
        return await ReadAsync(db, mail, token);
    }

    private static async Task<IResult> TestAsync(HttpContext http, PlatformDbContext db, IAuditService audit,
        NotificationMail mail, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var settings = await LockSettingsAsync(db, token);
        if (mail.SetupMessage(settings) is string problem)
            return Error(409, "MAIL_NOT_CONFIGURED", problem);
        if (!mail.JobsEnabled) return Error(409, "JOBS_DISABLED", "Enable background jobs before sending a test message.");
        if (settings.Recipients.Length == 0)
            return Error(400, "NO_RECIPIENTS", "Save at least one recipient before sending a test message.");
        var now = DateTimeOffset.UtcNow;
        if (settings.LastTestAt?.AddSeconds(30) > now)
        {
            http.Response.Headers.RetryAfter = "30";
            return Error(429, "TEST_LIMITED", "Wait 30 seconds before sending another test message.");
        }

        settings.LastTestAt = now;
        var id = Guid.NewGuid();
        db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(settings.Recipients, id, now));
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "notifications.test",
            "notification_batch", id, "success", new { recipientCount = settings.Recipients.Length }, token);
        await tx.CommitAsync(token);
        return Results.Accepted(value: new
        {
            nextTestAt = now.AddSeconds(30),
            lastDelivery = new Delivery("waiting", null, now, true, 0, settings.Recipients.Length)
        });
    }

    private static Task<NotificationSettings> LockSettingsAsync(PlatformDbContext db, CancellationToken token) =>
        db.NotificationSettings.FromSqlRaw("SELECT * FROM notification_settings WHERE id = 1 FOR UPDATE").SingleAsync(token);

    private static IResult Invalid() => Error(400, "INVALID_NOTIFICATIONS", "Choose on or off and enter up to 20 valid email addresses.");
    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
}
