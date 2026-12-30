using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;
using static Platform.Core.Services.SecurityChecks;

namespace Platform.API.Routes;

internal static class SecurityCheckRoutes
{
    internal static void MapSecurityCheckRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/security-checks", ReadAsync)
            .RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }

    private static async Task<IResult> ReadAsync(HttpContext http, PlatformDbContext db,
        EncryptedClientSecretStore store, GeneralSettingsExchange exchange, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
            return Results.Json(new { message = "Only partner administrators can review security checks." }, statusCode: 403);

        var now = DateTimeOffset.UtcNow;
        async Task<T?> Read<T>(Func<Task<T?>> read) where T : class
        {
            try { return await read(); }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }

        // The rotation service reconciles pending changes. This report must never publish one.
        ClientSecretsMetadata? Secrets(bool customer)
        {
            try
            {
                if (store.ReadPending(customer) != null) return null;
                return store.Metadata(store.Read(customer), now, customer);
            }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }
        var staff = Secrets(false);
        var customer = Secrets(true);
        static DateTimeOffset? Expiry(ClientSecretsMetadata? apps, string key) =>
            apps?.Credentials.FirstOrDefault(c => c.Key == key && c.Configured && !c.Unreadable)?.ExpiresAt?.ToUniversalTime();

        Run? backup = null;
        bool? scheduled = null;
        try
        {
            // A refused request says nothing about the backups. Use the newest run that started.
            if (exchange.ReadBackups() is { } saved)
            {
                scheduled = saved.Values.Enabled;
                var run = saved.Scheduled.Append(saved.LastRun).OfType<BackupResult>()
                    .OrderBy(r => r.State != "busy").ThenBy(r => r.At).LastOrDefault();
                if (run != null) backup = new(run.At.ToUniversalTime(), run.State);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested) { /* Leave this reading unknown. */ }

        var idle = now.AddDays(-90);
        async Task<Counts?> People(IdentityState state)
        {
            var pending = state == IdentityState.Pending;
            var cutoff = pending ? now.AddDays(-14) : idle;
            var identities = await SignInAccounts.IdentitiesAsync(db, token);
            var dates = from i in identities
                        join c in db.Customers on i.CustomerId equals c.Id
                        where i.Status == state && (i.GuestKey == null || i.GuestBlocked) && c.Status == "active" && c.PortalSignInEnabled
                        select new { i.CustomerId, At = pending ? i.RequestedAt : i.LastSignInAt };
            return await dates.GroupBy(_ => 1).Select(g => new Counts(g.Select(x => x.CustomerId).Distinct().Count(),
                g.Count(), g.Count(x => x.At > DateTimeOffset.MinValue && x.At < cutoff),
                g.Count(x => x.At == null || x.At == DateTimeOffset.MinValue || x.At > now))).SingleOrDefaultAsync(token)
                ?? new Counts(0, 0, 0);
        }

        var mail = await Read(() => db.NotificationSettings.TagWith("Security checks mail")
            .Select(s => new Mail(s.Enabled || s.CustomerEnabled, s.Security)).SingleOrDefaultAsync(token));
        var keys = await Read<Keys>(async () => await db.CertificateCredentials
            .Where(k => k.RevokedAt == null && k.ExpiresAt > now).GroupBy(_ => 1)
            .Select(g => new Keys(g.Count(), g.Count(k => (k.LastUsedAt ?? k.CreatedAt) < idle),
                g.Count(k => k.ExpiresAt == DateTimeOffset.MaxValue),
                g.Count(k => k.CreatedAt == DateTimeOffset.MinValue || k.CreatedAt > now ||
                    k.LastUsedAt < k.CreatedAt || k.LastUsedAt > now))).SingleOrDefaultAsync(token) ?? new Keys(0, 0, 0, 0));
        var hooks = await Read<Counts>(async () => await db.Customers.Where(c => c.Status == "suspended")
            .Select(c => db.Webhooks.Count(w => w.CustomerId == c.Id && w.Enabled && (w.ExpiresAt == null || w.ExpiresAt > now)))
            .GroupBy(_ => 1).Select(g => new Counts(g.Count(), 0, g.Sum(), 0)).SingleOrDefaultAsync(token)
            ?? new Counts(0, 0, 0));

        var snapshot = new Snapshot(now, Expiry(staff, ClientSecretKeys.AzureAd), Expiry(staff, ClientSecretKeys.PartnerCenter),
            Expiry(customer, ClientSecretKeys.Customer), mail, backup, await AccessRecoveryRoutes.PauseStatus(db, token),
            await Read(() => People(IdentityState.Pending)), await Read(() => People(IdentityState.Approved)), hooks, keys,
            customer?.Credentials.FirstOrDefault(c => c.Key == ClientSecretKeys.Customer) is { Configured: false, Unreadable: false }, scheduled);
        token.ThrowIfCancellationRequested();
        return Results.Ok(Evaluate(snapshot, DateTimeOffset.UtcNow));
    }
}
