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
            // Probe outside the snapshot transaction so a status read never holds the export slot.
            var working = await Working(db, token);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            var status = await db.Set<AzureCostSync>().AsNoTracking().SingleAsync(token);
            var months = await db.AzureCostSnapshots.AsNoTracking().OrderByDescending(x => x.Month).ToListAsync(token);
            var operations = await db.Set<AzureCostOperation>().AsNoTracking().OrderBy(x => x.Period).ToListAsync(token);
            var now = DateTimeOffset.UtcNow;
            var backgroundJobs = config.GetValue("Hangfire:ServerEnabled", true);
            var invoice = status.Enabled && status.NextAttemptAt <= now
                ? await AzureCostJob.BlockingInvoice(db, now).Select(x => new { x.StartedAt, x.NextAttemptAt, x.PollAt }).SingleOrDefaultAsync(token)
                : null;
            var pending = operations.Any(x => x.OperationId != null);
            var delayed = operations.Any(x => !x.Completed && x.PollAt > now);
            var failed = operations.Where(x => status.Enabled && !x.Completed && x.Problem != null);
            var stale = status.LastSuccessAt == null || status.LastSuccessAt < now.AddHours(-48);
            // While the worker owns the slot the saved five-minute deadline is only for crash recovery.
            var running = working && invoice == null && (status.NextAttemptAt <= now || pending ||
                status.LastAttemptAt != null && status.NextAttemptAt == status.LastAttemptAt.Value.AddMinutes(5));
            var interrupted = status.LastAttemptAt != null &&
                (status.LastSuccessAt == null || status.LastAttemptAt > status.LastSuccessAt);
            var state = !status.Enabled ? "off" : invoice != null ? "waiting" : running ? "running" :
                status.RequestedAt != null ? "waiting" : status.Problem != null ? "failed" : pending ? "running" :
                delayed || interrupted ? "waiting" : status.LastAttemptAt == null ? "never" : "ok";
            var earliest = running
                ? operations.Where(x => !x.Completed).Select(x => AzureCostJob.NextFor(x.PollAt, x.RetryAt, now)).Min()
                : status.NextAttemptAt;
            if (invoice != null)
            {
                var check = invoice.PollAt > invoice.NextAttemptAt ? invoice.PollAt : invoice.NextAttemptAt ?? invoice.PollAt;
                var expiry = invoice.StartedAt?.AddHours(6);
                earliest = check > expiry ? expiry : check;
            }
            return Results.Ok(new
            {
                status.Enabled, status.LastAttemptAt, status.LastSuccessAt, status.NextAttemptAt,
                status.Problem, message = status.UserErrorReason, stale, backgroundJobs, state,
                readAt = now, waitingForInvoices = invoice != null,
                earliestCheckAt = status.Enabled && backgroundJobs && earliest > now ? earliest : null,
                periods = operations.Where(_ => status.Enabled).Select(x =>
                {
                    var month = AzureCostImport.PeriodMonth(x.Period, now);
                    var snapshot = months.FirstOrDefault(m => m.Month == month);
                    var phase = PeriodState(status, x, snapshot, now);
                    return new { x.Period, month = month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        state = phase, startedAt = phase == "preparing" ? x.StartedAt : null, hasSnapshot = snapshot != null };
                }),
                failedPeriods = failed.Select(x =>
                {
                    var (problem, failedAt, failedVersion) = AzureSyncReason.Read(x.Problem!);
                    var (stage, reason, message) = AzureSyncReason.Describe(problem);
                    var guide = AzureSyncReason.Guide(problem);
                    // A queued request clears RetryAt as soon as the worker starts.
                    return new { x.Period, problem = AzureSyncReason.Code(problem), stage, reason, message,
                        nextAttemptAt = AzureCostJob.NextFor(x.PollAt, status.RequestedAt ?? x.RetryAt, now),
                        category = guide.Category, guide.NeedsAction, nextStep = guide.Step, link = guide.Link,
                        failureCount = x.FailureCount, failedAt, failedVersion,
                        diagnostic = AzureSyncReason.Diagnostic(failedVersion, x.Period, problem, failedAt, x.FailureCount) };
                }),
                months = months.Select(x => new { month = x.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    x.DataThrough, x.SyncedAt, lineCount = x.RowCount, x.UnmatchedCustomers, x.KeptEarlierData })
            });
        });
        admin.MapPut(sync, async (HttpContext http, PlatformDbContext db, IAuditService audit, IConfiguration config, CancellationToken token) =>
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
                var now = DateTimeOffset.UtcNow;
                var cooldown = state.LastAttemptAt?.AddMinutes(1);
                state.NextAttemptAt = !enabled ? null : cooldown > now ? cooldown : now;
                state.RequestedAt = config.GetValue("Hangfire:ServerEnabled", true) ? state.NextAttemptAt : null;
                // PollAt stays, so switching off and on cannot skip Microsoft's waiting time.
                await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, false)
                    .SetProperty(x => x.OperationId, (string?)null).SetProperty(x => x.StartedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.RetryAt, (DateTimeOffset?)null), token);
                await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                    enabled ? "billing.azure_sync.enabled" : "billing.azure_sync.disabled", "azure_sync", null, "success", new { }, token);
                await tx.CommitAsync(token);
                if (state.RequestedAt <= now) Enqueue(http);
            }
            return Results.Ok(new { enabled });
        });
        admin.MapPost(sync + "/run", async (HttpContext http, PlatformDbContext db, IAuditService audit,
            IConfiguration config, CancellationToken token) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await AzureCostJob.Lock(db, token);
            var state = await db.Set<AzureCostSync>().SingleAsync(token);
            if (!state.Enabled) throw new BillingError("Turn on Azure costs sync first.", 409);
            if (!config.GetValue("Hangfire:ServerEnabled", true)) throw new BillingError("Enable background jobs in Settings first.", 409);
            // A second click can race the status refresh after enabling. Reuse the queued request.
            if (state.RequestedAt != null) return Results.Accepted();
            if (await Working(db, token) || state.Problem == null && await Pending(db, token))
                throw new BillingError("A billing sync is already running. The status updates automatically.", 409);
            if (state.LastAttemptAt > DateTimeOffset.UtcNow.AddMinutes(-1))
                throw new BillingError("STYRIMP just checked Azure usage. Wait a minute before starting another sync.", 409);
            state.NextAttemptAt = state.RequestedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                "billing.azure_sync.requested", "azure_sync", null, "success", new { }, token);
            await tx.CommitAsync(token);
            Enqueue(http);
            return Results.Accepted();
        });
        admin.MapGet("/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, string? subscriptionId, PlatformDbContext db, HttpContext http, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, subscriptionId, true,
                (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), token));
        app.MapGet("/api/v1/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, string? subscriptionId, PlatformDbContext db, HttpContext http, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, subscriptionId, false,
                (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), token))
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("azure-costs")
            .AddEndpointFilter(BillingRoutes.HandleAsync);
    }

    internal static string PeriodState(AzureCostSync status, AzureCostOperation op, AzureCostSnapshot? snapshot, DateTimeOffset now)
    {
        var start = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        // A retry can carry last month's Completed flag or finish that run after midnight.
        // Before the first daily reset only a newly published snapshot proves a refresh.
        var refreshed = status.LastAttemptAt >= start.AddHours(3) || snapshot?.SyncedAt >= start;
        var finished = status.LastAttemptAt >= start && status.LastSuccessAt >= status.LastAttemptAt;
        if (status.RequestedAt == null && refreshed && (op.Completed || finished))
            return snapshot == null ? "empty" : snapshot.KeptEarlierData ? "kept" : "available";
        if (op.Problem != null && op.RetryAt != null) return "failed";
        // Until the first reset, an export requested before midnight still holds last month's data.
        return op.OperationId == null || op.StartedAt < start ? "waiting" : "preparing";
    }

    private static void Enqueue(HttpContext http) =>
        http.RequestServices.GetRequiredService<IBackgroundJobClient>().Enqueue<AzureCostJob>(job => job.RunAsync(CancellationToken.None));

    private sealed record Switch(bool? Enabled);

    private static async Task<bool> Working(PlatformDbContext db, CancellationToken token) =>
        !await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(751403892) AS \"Value\"").SingleAsync(token);

    private static Task<bool> Pending(PlatformDbContext db, CancellationToken token) =>
        db.Set<AzureCostOperation>().AnyAsync(x => x.OperationId != null, token);
}
