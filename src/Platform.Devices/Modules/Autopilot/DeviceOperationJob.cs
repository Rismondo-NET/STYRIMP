using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public class DeviceOperationClock
{
    public virtual DateTimeOffset Now => DateTimeOffset.UtcNow;
    public virtual Task DelayAsync(TimeSpan delay, CancellationToken token) =>
        Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay, token);
    public virtual CancellationTokenSource Deadline(TimeSpan time) => new(time);
}

public sealed partial class DeviceOperationJob(PlatformDbContext db, IPartnerCenterAdapter adapter,
    IAuditService audit, IConfiguration configuration, DeviceOperationClock clock)
{
    public async Task RunAsync(Guid operationId, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var next = await AdvanceAsync(operationId, token);
            if (next == null) return;
            var delay = next.Value - clock.Now;
            if (delay > TimeSpan.Zero) await clock.DelayAsync(delay, token);
        }
    }

    // One session lock covers the committed intent, the HTTP call and its checkpoint. No
    // transaction spans a provider call. Drop the connection before sleeping. If the process
    // dies, another worker sees the intent and may only reconcile it, never resend it.
    internal async Task<DateTimeOffset?> AdvanceAsync(Guid id, CancellationToken token)
    {
        var key = DeviceOperations.LockKey(id);
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock({key})", token);
            db.ChangeTracker.Clear();
            var batch = await db.AutopilotBatches.SingleOrDefaultAsync(b => b.Id == id && b.Status == "importing", token);
            if (batch == null) return null;
            var customer = await db.Customers.AsNoTracking().SingleAsync(c => c.Id == batch.CustomerId, token);
            var devices = await db.AutopilotDevices.Where(d => d.BatchId == id).OrderBy(d => d.Id).ToArrayAsync(token);
            if (batch.StoragePath.StartsWith(DeviceOperations.MovePrefix, StringComparison.Ordinal))
            {
                var rows = await MoveJournal.ReadOrCloseAsync(batch, devices, audit, clock.Now, token);
                return rows == null ? null : await MoveAsync(batch, customer, rows, token);
            }
            if (devices.Length == 0 || devices.Length != batch.Total)
                throw new InvalidDataException("The device operation is incomplete.");
            if (devices[0].GraphImportId is { } tracking && tracking.StartsWith(DeviceOperations.UploadPrefix, StringComparison.Ordinal)
                && !tracking.StartsWith(DeviceOperations.ManualPrefix, StringComparison.Ordinal))
                return await UploadAsync(batch, customer, devices, token);
            return null;
        }
        finally
        {
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({key})", CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private static bool CanAccess(Customer customer, string provider) => customer.Status == "active" &&
        customer.AllowedModules.Contains("autopilot") && customer.ProviderId() == provider;

    private static bool ReadFailure(Exception ex, CancellationToken token) => !token.IsCancellationRequested &&
        (PartnerCenterFailure.Is(ex, token) || ex is ClientSecretException or TimeoutException or OperationCanceledException or IOException);

    private async Task<DateTimeOffset?> UploadAsync(AutopilotBatch batch, Customer customer, AutopilotDevice[] rows, CancellationToken token)
    {
        var leader = rows[0];
        var tracking = UploadTracking.Read(leader.GraphImportId!);
        if (tracking.Next > clock.Now) return tracking.Next;
        PartnerCenterJobResult? answer = null;
        // Accepted uploads only read job status. Suspension blocks new writes, but
        // never lose the result or follow a job across a changed provider identity.
        if (tracking.Path != null && customer.ProviderId() == tracking.Provider && leader.PollCount < DeviceOperations.Limit)
        {
            // Reserve the attempt before sending, including the last one. A crash may consume
            // an attempt without a response but will never generate a 41st status request.
            await db.AutopilotDevices.Where(d => d.BatchId == batch.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.PollCount, d => d.PollCount + 1), token);
            string? retryAfter;
            try
            {
                answer = await adapter.GetBatchJobStatusAsync(tracking.Provider, tracking.Path, token);
                retryAfter = answer.RetryAfter;
            }
            catch (ClientSecretException ex) when (!token.IsCancellationRequested)
            {
                // Nothing was sent. Give the reserved attempt back and continue after the repair.
                await db.AutopilotDevices.Where(d => d.BatchId == batch.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.PollCount, d => d.PollCount - 1), token);
                var next = DeviceOperations.NextRead(clock.Now, ex.RetryAfter);
                leader.GraphImportId = (tracking with { Next = next }).Encode();
                batch.UpdatedAt = clock.Now;
                await db.SaveChangesAsync(token);
                return next;
            }
            catch (Exception ex) when (ReadFailure(ex, token))
            {
                retryAfter = (ex as PartnerCenterApiException)?.RetryAfter;
                leader.ProviderErrorRaw = (ex as PartnerCenterApiException)?.ProviderErrorRaw;
            }

            if (answer?.Finished != true && leader.PollCount + 1 < DeviceOperations.Limit)
            {
                var next = DeviceOperations.NextRead(clock.Now, retryAfter);
                leader.GraphImportId = (tracking with { Next = next }).Encode();
                batch.UpdatedAt = clock.Now;
                await db.SaveChangesAsync(token);
                return next;
            }
        }

        ApplyResults(rows, answer, clock.Now);
        batch.Succeeded = rows.Count(d => d.ImportStatus == "success");
        batch.Failed = batch.Total - batch.Succeeded;
        batch.Status = batch.Failed == 0 ? "completed" : "failed";
        batch.UpdatedAt = clock.Now;
        await audit.WriteAsync(batch.CustomerId, batch.UploadedBy, "autopilot.upload.result", "AutopilotBatch",
            batch.Id, batch.Failed == 0 ? "success" : "failure",
            new { batch.Succeeded, batch.Failed, unknown = rows.Count(r => r.UserErrorReason == DeviceOperations.Unknown) }, token);
        return null;
    }

    internal static void ApplyResults(AutopilotDevice[] rows, PartnerCenterJobResult? answer, DateTimeOffset now)
    {
        // Require uniqueness in BOTH directions. Neither the order nor a batch-level "finished"
        // proves which device succeeded. A hardware hash is not echoed by Microsoft.
        var results = answer?.Finished == true ? answer.Devices : [];
        var ids = results.Where(r => r.DeviceId != null).ToLookup(r => r.DeviceId);
        var serials = results.Where(r => r.SerialNumber != null).ToLookup(r => r.SerialNumber);
        var keys = results.Where(r => r.ProductKey != null).ToLookup(r => r.ProductKey, StringComparer.OrdinalIgnoreCase);
        var localSerials = rows.Where(r => r.Serial.Length > 0).ToLookup(r => r.Serial);
        var localKeys = rows.Where(r => r.WindowsProductId != null).ToLookup(r => r.WindowsProductId, StringComparer.OrdinalIgnoreCase);
        var matches = rows.Select(row =>
        {
            var possible = serials[row.Serial].Concat(keys[row.WindowsProductId]).Distinct().Take(2).ToArray();
            if (possible is not [var item] || item.DeviceId != null && ids[item.DeviceId].Count() != 1
                || item.SerialNumber != null && serials[item.SerialNumber].Count() != 1
                || item.ProductKey != null && keys[item.ProductKey].Count() != 1
                || item.SerialNumber != null && localSerials[item.SerialNumber].Any(candidate => candidate != row)
                || item.ProductKey != null && localKeys[item.ProductKey].Any(candidate => candidate != row)
                || Contradicts(row, item)) return null;
            return item;
        }).ToArray();
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var match = matches[i];
            row.ImportStatus = match?.Status == "finished" ? "success" : "failed";
            row.UserErrorReason = match?.Status switch
            {
                "finished" => null,
                "finished_with_errors" => DeviceOperations.Rejection(match.ErrorCode),
                _ => DeviceOperations.Unknown
            };
            row.ProviderErrorRaw = match?.Status == "finished" ? null : match?.Raw ?? row.ProviderErrorRaw;
            row.UpdatedAt = now;
        }
    }

    private static bool Contradicts(AutopilotDevice row, PartnerCenterJobDevice result) =>
        row.Serial.Length > 0 && result.SerialNumber != null && row.Serial != result.SerialNumber ||
        row.WindowsProductId != null && result.ProductKey != null &&
            !string.Equals(row.WindowsProductId, result.ProductKey, StringComparison.OrdinalIgnoreCase);
}
