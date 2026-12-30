using Hangfire.Server;
using Platform.Core.Services;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Services;

// All instances share the same read-only bind mount. FileShare.Read takes a
// shared flock on Linux. The host needs an exclusive lock to drain the stack.
internal sealed class UpdateGuard(UpdateExchange exchange, GeneralSettingsExchange settings) : IServerFilter
{
    private const string JobLease = "STYRIMP.UpdateLease";

    public void OnPerforming(PerformingContext context)
    {
        // Throwing here leaves the job eligible for Hangfire's normal retry.
        // A reboot releases flock, but the settings journal still needs recovery.
        if (settings.Draining) throw new IOException("Host maintenance is in progress.");
        context.Items[JobLease] = exchange.Lease("work");
    }

    public void OnPerformed(PerformedContext context)
    {
        if (context.Items.TryGetValue(JobLease, out var lease)) (lease as IDisposable)?.Dispose();
    }

    public static async Task ProtectWrites(HttpContext context, RequestDelegate next)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            await next(context);
            return;
        }

        FileStream? lease;
        try
        {
            if (context.RequestServices.GetRequiredService<GeneralSettingsExchange>().Draining) throw new IOException();
            lease = context.RequestServices.GetRequiredService<UpdateExchange>().Lease("work");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<Certificates.CertificateAccess>() != null)
            {
                await Certificates.CertificateRefusal.Busy().Result().ExecuteAsync(context);
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = 503;
            await context.Response.WriteAsJsonAsync(new { code = "PLATFORM_UPDATING", message = "Host maintenance is in progress. Try again in a few minutes." });
            return;
        }
        using (lease) await next(context);
    }

    internal static bool MspBusy(IServiceProvider services)
    {
        try
        {
            var store = services.GetRequiredService<EncryptedClientSecretStore>();
            return store.Msp().ConfirmBy.HasValue || store.MspJournalPending();
        }
        catch (ClientSecretException) { return true; }
    }

    // Called at confirmation and again from the host, with new work blocked,
    // just before shutdown. Uploads from before the operation journal never finish and must not count.
    internal static async Task<bool> IsBusyAsync(PlatformDbContext db, DeviceOperationReader operations, CancellationToken token)
    {
        if (await operations.CountUnfinishedAsync(token) > 0) return true;

        // A server which has never run Hangfire need not have its schema yet.
        return await db.Database.SqlQuery<bool>($"""SELECT to_regclass('hangfire.job') IS NOT NULL AS "Value" """).SingleAsync(token)
            && await db.Database.SqlQuery<bool>($"""SELECT EXISTS (SELECT FROM hangfire.job WHERE statename = 'Processing') AS "Value" """).SingleAsync(token);
    }
}
