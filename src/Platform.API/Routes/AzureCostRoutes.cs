using Platform.API.Services;
using System.Globalization;
using Hangfire;
using Platform.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class AzureCostRoutes
{
    public static void MapAzureCostRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").RequireAuthorization();
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Results.Json(new { message = "Only partner administrators can manage Azure usage." }, statusCode: 403);
            return await BillingRoutes.HandleAsync(context, next);
        });
        const string sync = "/billing/azure-costs/sync";
        admin.MapGet(sync, async (PlatformDbContext db, IConfiguration config, CancellationToken token) =>
        {
            var status = await db.Set<AzureCostSync>().AsNoTracking().SingleAsync(token);
            var months = await db.AzureCostSnapshots.AsNoTracking().OrderByDescending(x => x.Month).ToListAsync(token);
            var working = await Working(db, token);
            var pending = await Pending(db, token);
            var delayed = await db.Set<AzureCostOperation>().AnyAsync(x => !x.Completed && x.PollAt > DateTimeOffset.UtcNow, token);
            var failed = status.Enabled ? await db.Set<AzureCostOperation>().AsNoTracking().Where(x => !x.Completed && x.Problem != null)
                .OrderBy(x => x.Period).ToListAsync(token) : [];
            var stale = status.LastSuccessAt == null || status.LastSuccessAt < DateTimeOffset.UtcNow.AddHours(-48);
            return Results.Ok(new
            {
                status.Enabled, status.LastAttemptAt, status.LastSuccessAt, status.NextAttemptAt,
                status.Problem, message = status.UserErrorReason, stale, backgroundJobs = config.GetValue("Hangfire:ServerEnabled", true),
                state = !status.Enabled ? "off" : working ? "running" : status.RequestedAt != null ? "waiting" :
                    status.Problem != null ? "failed" : pending ? "running" : delayed ? "waiting" : status.LastAttemptAt == null ? "never" : "ok",
                failedPeriods = failed.Select(x =>
                {
                    var (stage, reason, message) = AzureSyncReason.Describe(x.Problem!);
                    var guide = AzureSyncReason.Guide(x.Problem!);
                    var failedAt = AzureCostJob.FailedAt(x, status.LastAttemptAt);
                    var earlier = failedAt == null || failedAt < Started;
                    // A queued request clears RetryAt as soon as the worker starts.
                    return new { x.Period, problem = AzureSyncReason.Code(x.Problem!), stage, reason, message,
                        nextAttemptAt = AzureCostJob.NextFor(x.PollAt, status.RequestedAt ?? x.RetryAt, DateTimeOffset.UtcNow),
                        category = guide.Category, guide.NeedsAction, nextStep = guide.Step, link = guide.Link,
                        failureCount = x.FailureCount, failedAt, earlier,
                        diagnostic = AzureSyncReason.Diagnostic(config["STYRIMP_VERSION"], x.Period, x.Problem!, failedAt, x.FailureCount, earlier) };
                }),
                months = months.Select(x => new { month = x.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    x.DataThrough, x.SyncedAt, lineCount = x.RowCount, x.UnmatchedCustomers, x.KeptEarlierData })
            });
        });
        admin.MapPut(sync, async (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            var input = await http.Request.ReadFromJsonAsync<Switch>(token);
            if (input?.Enabled is not bool enabled) throw new BillingError("Choose whether to enable Azure costs sync.");
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await AzureCostJob.Lock(db, token);
            var state = await db.Set<AzureCostSync>().SingleAsync(token);
            if (state.Enabled != enabled)
            {
                state.Enabled = enabled;
                state.Generation++;
                state.RequestedAt = null;
                state.NextAttemptAt = enabled ? DateTimeOffset.UtcNow : null;
                // PollAt stays, so switching off and on cannot skip Microsoft's waiting time.
                await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, false)
                    .SetProperty(x => x.OperationId, (string?)null).SetProperty(x => x.StartedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.RetryAt, (DateTimeOffset?)null), token);
                await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                    enabled ? "billing.azure_sync.enabled" : "billing.azure_sync.disabled", "azure_sync", null, "success", new { }, token);
                await tx.CommitAsync(token);
            }
            return Results.Ok(new { enabled });
        });
        admin.MapPost(sync + "/run", async (HttpContext http, PlatformDbContext db, IAuditService audit,
            IConfiguration config, CancellationToken token) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await AzureCostJob.Lock(db, token);
            var state = await db.Set<AzureCostSync>().SingleAsync(token);
            if (!state.Enabled || await Working(db, token) || state.Problem == null && await Pending(db, token) || state.RequestedAt > DateTimeOffset.UtcNow.AddMinutes(-1) ||
                state.LastAttemptAt > DateTimeOffset.UtcNow.AddMinutes(-1))
                throw new BillingError("Enable sync and wait for any current request to finish. Try again in a minute.", 409);
            if (!config.GetValue("Hangfire:ServerEnabled", true)) throw new BillingError("Enable background jobs in Settings first.", 409);
            state.NextAttemptAt = state.RequestedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                "billing.azure_sync.requested", "azure_sync", null, "success", new { }, token);
            await tx.CommitAsync(token);
            http.RequestServices.GetRequiredService<IBackgroundJobClient>().Enqueue<AzureCostJob>(job => job.RunAsync(CancellationToken.None));
            return Results.Accepted();
        });
        admin.MapGet("/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, string? subscriptionId, PlatformDbContext db, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, subscriptionId, true, token));
        app.MapGet("/api/v1/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, string? subscriptionId, PlatformDbContext db, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, subscriptionId, false, token))
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("azure-costs")
            .AddEndpointFilter(BillingRoutes.HandleAsync);
    }

    // An update always restarts the process, so a failure from before may belong to another version.
    private static readonly DateTimeOffset Started = System.Diagnostics.Process.GetCurrentProcess().StartTime;

    private sealed record Switch(bool? Enabled);

    private static async Task<bool> Working(PlatformDbContext db, CancellationToken token) =>
        !await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(751403892) AS \"Value\"").SingleAsync(token);

    private static Task<bool> Pending(PlatformDbContext db, CancellationToken token) =>
        db.Set<AzureCostOperation>().AnyAsync(x => x.OperationId != null, token);
}
