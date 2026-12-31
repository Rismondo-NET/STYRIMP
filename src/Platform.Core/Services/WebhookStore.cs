using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Services;

public sealed class WebhookStore(string? encodedKey)
{
    private byte[] Key() => SecretEnvelope.DecodeKey(encodedKey ?? "");
    public bool Ready
    {
        get { try { Key(); return true; } catch { return false; } }
    }

    private static byte[] Purpose(Guid id, string field) =>
        JsonSerializer.SerializeToUtf8Bytes(new { purpose = "styrimp:webhook:v1", id, field });

    private string Encrypt(Guid id, string field, string value) =>
        JsonSerializer.Serialize(SecretEnvelope.Encrypt(Key(), Purpose(id, field), value));

    private string Read(Guid id, string field, string encrypted) =>
        (JsonSerializer.Deserialize<SecretEnvelope>(encrypted) ?? throw new FormatException())
            .Decrypt<string>(Key(), Purpose(id, field));

    public void SetAddress(Webhook hook, Uri url)
    {
        hook.Host = url.IdnHost;
        hook.UrlEncrypted = Encrypt(hook.Id, "url", url.AbsoluteUri);
    }

    public string Rotate(Webhook hook)
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        hook.SecretEncrypted = Encrypt(hook.Id, "secret", secret);
        return "whsec_" + secret;
    }

    public string Address(Webhook hook) => Read(hook.Id, "url", hook.UrlEncrypted);
    public byte[] Secret(Webhook hook) => Convert.FromBase64String(Read(hook.Id, "secret", hook.SecretEncrypted));
}

public static class WebhookEvents
{
    public static readonly string[] Areas = ["customers", "devices", "licenses", "requests", "azure"];

    public static async Task<ActivityAction?> Describe(PlatformDbContext db, AuditEvent item, CancellationToken token)
    {
        if (!ActivityActions.All.TryGetValue(item.Action, out var action) ||
            action.Audience == ActivityAudience.Administrator || !Areas.Contains(action.Area)) return null;
        if (!item.Action.StartsWith("licenses.commerce_action.", StringComparison.Ordinal)) return action;

        // The audit snapshot survives physical deletion of the request.
        var azure = item.TargetId != null && (
            await LicenseRequestPolicy.AzureRequestEvents(db.AuditEvents)
                .AnyAsync(x => x.CustomerId == item.CustomerId && x.TargetId == item.TargetId, token) ||
            await LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions)
                .AnyAsync(x => x.CustomerId == item.CustomerId && x.Id == item.TargetId, token));
        return action with { Area = azure ? "azure" : "requests",
            Message = CouldNotComplete(item) ? ActivityActions.CouldNotCompleteForStaff : action.Message };
    }

    // Both outcomes share one stored action. Activity tells them apart in the same way.
    private static bool CouldNotComplete(AuditEvent item)
    {
        if (item.Action != "licenses.commerce_action.rejected" || item.Detail == null) return false;
        using var detail = JsonDocument.Parse(item.Detail);
        return detail.RootElement.ValueKind == JsonValueKind.Object &&
            detail.RootElement.TryGetProperty("couldNotComplete", out var value) && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>How often the customer was suspended so far, or null while it is not active. One statement, so both belong together.</summary>
    public static Task<int?> Suspensions(PlatformDbContext db, Guid customerId, CancellationToken token) =>
        db.Customers.Where(c => c.Id == customerId && c.Status == "active").Select(c =>
            (int?)db.AuditEvents.Count(e => e.CustomerId == c.Id && e.Action == "customer.suspended")).SingleOrDefaultAsync(token);

    public static Task<int> Drop(IQueryable<WebhookDelivery> rows, CancellationToken token) =>
        rows.Where(x => x.NextAttemptAt != null).ExecuteDeleteAsync(token);
}
