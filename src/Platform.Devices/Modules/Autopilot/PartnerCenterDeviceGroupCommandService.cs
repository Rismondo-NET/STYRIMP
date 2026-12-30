using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public interface IPartnerCenterDeviceGroupCommandService
{
    Task<PartnerCenterTrackedWriteResult> UploadDevicesAsync(Guid customerId, string deviceGroupId, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<PartnerCenterTrackedWriteResult> CreateDeviceGroupFromCsvAsync(Guid customerId, string? deviceGroupId, string? deviceGroupName, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<PartnerCenterTrackedWriteResult> CreateDeviceGroupFromJsonAsync(Guid customerId, string? deviceGroupId, string? deviceGroupName, IReadOnlyList<PartnerCenterDeviceRegistrationInput> devices, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<PartnerCenterDeleteDevicesResult> RemoveDevicesAsync(Guid customerId, string deviceGroupId, IReadOnlyList<string> deviceIds, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<PartnerCenterDeviceGroupTransitionResult> MoveDevicesAsync(Guid customerId, string sourceDeviceGroupId, string targetDeviceGroupId, IReadOnlyList<string> deviceIds, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<PartnerCenterDeviceGroupRenamePreflightResult> GetRenamePreflightAsync(Guid customerId, string sourceDeviceGroupId, CancellationToken cancellationToken = default);
    Task<PartnerCenterDeviceGroupTransitionResult> RenameDeviceGroupAsync(Guid customerId, string sourceDeviceGroupId, string targetDeviceGroupId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
}

public sealed partial class PartnerCenterDeviceGroupCommandService(
    PlatformDbContext dbContext,
    IPartnerCenterAdapter partnerCenterAdapter,
    IObjectStorageService objectStorageService,
    IAuditService auditService,
    IAutopilotRowValidationService rowValidationService,
    DeviceOperationQueue jobs,
    DeviceOperationClock clock,
    IConfiguration configuration) : IPartnerCenterDeviceGroupCommandService
{
    private void EnsureDeviceChangesEnabled()
    {
        if (!DeviceProviderWrites.AreEnabled(configuration))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status403Forbidden, DeviceProviderWrites.DisabledCode, DeviceProviderWrites.DisabledMessage);
        }
    }

    public async Task<PartnerCenterTrackedWriteResult> UploadDevicesAsync(Guid customerId, string deviceGroupId, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureDeviceChangesEnabled();
        var normalizedDeviceGroupId = RequireDeviceGroupId(deviceGroupId, deviceGroupName: null);
        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        await EnsureDeviceGroupExistsAsync(customer, normalizedDeviceGroupId, cancellationToken);

        var payload = ParseCsvPayload(file);
        return await SubmitWriteAsync(
            customer,
            normalizedDeviceGroupId,
            normalizedDeviceGroupId,
            payload,
            actor,
            "autopilot.partner_center.devices.uploaded",
            (partnerCenterCustomerId, rows, ct) => partnerCenterAdapter.UploadDevicesToExistingBatchAsync(partnerCenterCustomerId, normalizedDeviceGroupId, rows, ct),
            cancellationToken);
    }

    public async Task<PartnerCenterTrackedWriteResult> CreateDeviceGroupFromCsvAsync(Guid customerId, string? deviceGroupId, string? deviceGroupName, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureDeviceChangesEnabled();
        var normalizedDeviceGroupId = RequireDeviceGroupId(deviceGroupId, deviceGroupName);
        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        var payload = ParseCsvPayload(file);

        return await SubmitWriteAsync(
            customer,
            normalizedDeviceGroupId,
            normalizedDeviceGroupId,
            payload,
            actor,
            "autopilot.partner_center.device_group.created",
            (partnerCenterCustomerId, rows, ct) => partnerCenterAdapter.CreateDeviceBatchAsync(partnerCenterCustomerId, normalizedDeviceGroupId, rows, ct),
            cancellationToken);
    }

    public async Task<PartnerCenterTrackedWriteResult> CreateDeviceGroupFromJsonAsync(Guid customerId, string? deviceGroupId, string? deviceGroupName, IReadOnlyList<PartnerCenterDeviceRegistrationInput> devices, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureDeviceChangesEnabled();
        var normalizedDeviceGroupId = RequireDeviceGroupId(deviceGroupId, deviceGroupName);
        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        var payload = CreateJsonPayload(normalizedDeviceGroupId, devices);

        return await SubmitWriteAsync(
            customer,
            normalizedDeviceGroupId,
            normalizedDeviceGroupId,
            payload,
            actor,
            "autopilot.partner_center.device_group.created",
            (partnerCenterCustomerId, rows, ct) => partnerCenterAdapter.CreateDeviceBatchAsync(partnerCenterCustomerId, normalizedDeviceGroupId, rows, ct),
            cancellationToken);
    }

    public async Task<PartnerCenterDeleteDevicesResult> RemoveDevicesAsync(Guid customerId, string deviceGroupId, IReadOnlyList<string> deviceIds, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureDeviceChangesEnabled();
        var normalizedDeviceGroupId = RequireDeviceGroupId(deviceGroupId, deviceGroupName: null);
        if (deviceIds.Count == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Select at least one device to remove.");
        }

        if (deviceIds.Count > 100)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "You can remove at most 100 devices per request.");
        }

        var normalizedDeviceIds = deviceIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedDeviceIds.Length == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Select at least one device to remove.");
        }

        if (normalizedDeviceIds.Length > 100)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "You can remove at most 100 devices per request.");
        }

        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        await CheckForMoveAsync();
        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var batches = await InventoryAsync(() => partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken), cancellationToken);
        var targetBatch = batches.FirstOrDefault(batch => string.Equals(batch.Id, normalizedDeviceGroupId, StringComparison.OrdinalIgnoreCase));
        if (targetBatch is null)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status404NotFound, "DEVICE_GROUP_NOT_FOUND", "The requested Device Group was not found.");
        }

        var allDevices = new Dictionary<string, PartnerCenterCustomerDeviceMembership>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in batches)
        {
            var batchDevices = await InventoryAsync(() => partnerCenterAdapter.GetBatchDevicesAsync(partnerCenterCustomerId, batch.Id, cancellationToken), cancellationToken);
            foreach (var device in batchDevices)
            {
                allDevices[device.Id] = new PartnerCenterCustomerDeviceMembership
                {
                    DeviceId = device.Id,
                    DeviceGroupId = batch.Id,
                    DeviceGroupName = batch.Name ?? batch.Id
                };
            }
        }

        var wrongGroupDevice = normalizedDeviceIds
            .Select(id => allDevices.GetValueOrDefault(id))
            .FirstOrDefault(device => device is not null && !string.Equals(device.DeviceGroupId, normalizedDeviceGroupId, StringComparison.OrdinalIgnoreCase));

        if (wrongGroupDevice is not null)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status403Forbidden, "FORBIDDEN", "One or more selected devices do not belong to this Device Group.");
        }

        var operationId = Guid.NewGuid();
        var results = new List<PartnerCenterDeleteDeviceItemResult>(normalizedDeviceIds.Length);

        string? stopReason = null;
        var started = false;
        DateTimeOffset? lastStart = null;
        int? retryAfterSeconds = null;
        PartnerCenterDeviceGroupOperationException? unsent = null;
        foreach (var deviceId in normalizedDeviceIds)
        {
            void Record(string status, string message) =>
                results.Add(new() { DeviceId = deviceId, Status = status, Message = message });

            if (stopReason == null && clock.Now > lastStart)
                stopReason = "Not attempted. Partner Center took too long. Refresh the device list, then remove the remaining devices.";
            if (stopReason != null)
            {
                Record("not_attempted", stopReason);
                continue;
            }
            if (!allDevices.ContainsKey(deviceId))
            {
                Record("failed", "This device was not found in Partner Center for this customer.");
                continue;
            }

            WriteOutcome outcome;
            var earlierAttempt = started;
            try
            {
                if (!await CanStillWriteAsync(customer, cancellationToken))
                {
                    if (!started) throw Unavailable();
                    stopReason = "Not attempted. Autopilot is unavailable for this customer.";
                    Record("not_attempted", stopReason);
                    continue;
                }
                if (!started)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Serialize the move check and publication of this removal with move
                    // submission. The transaction ends before contacting Partner Center.
                    await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                    await dbContext.LockSubmissionAsync(customerId, cancellationToken);
                    await CheckForMoveAsync();
                    await auditService.WriteAsync(customer.Id, actor.UserId, "autopilot.partner_center.devices.removed",
                        "PartnerCenterDeviceGroupDelete", operationId, "requested",
                        new { operationId, deviceGroupId = normalizedDeviceGroupId, deviceIds = normalizedDeviceIds }, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    cancellationToken = CancellationToken.None;
                    started = true;
                    // An app switch treats a removal without an outcome as running for one hour.
                    // Stop well before that, so no removal can still be sending when a switch is allowed.
                    lastStart = clock.Now.AddMinutes(30);
                }
                outcome = await DispatchAsync(limit => partnerCenterAdapter.DeleteDeviceAsync(
                    partnerCenterCustomerId, normalizedDeviceGroupId, deviceId, limit));
            }
            catch (Exception) when (started)
            {
                // A failed access recheck or unexpected provider exception must not
                // discard earlier results. Do not retain the exception content.
                outcome = new(null);
            }
            if (outcome.Unsent != null)
            {
                if (!earlierAttempt) unsent = outcome.Unsent;
                if (outcome.Unsent.StatusCode == 429)
                    retryAfterSeconds = RetrySeconds(outcome.Unsent.RetryAfter);
                stopReason = outcome.Unsent.Message;
                Record("not_attempted", stopReason);
            }
            else if (outcome.Unknown)
            {
                Record("unconfirmed", DeviceOperations.Unknown);
                stopReason = "Not attempted because an earlier removal could not be confirmed.";
            }
            else if (IsSuccessStatus(outcome.Response!.StatusCode))
                Record("success", "Device removed.");
            else
            {
                Record("failed", DescribeDeleteFailure(outcome.Response.StatusCode, outcome.Response.Body));
                if (outcome.Response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    retryAfterSeconds = RetrySeconds(outcome.Response.RetryAfter);
                    stopReason = "Not attempted. Wait for the Partner Center retry window before trying again.";
                }
            }
        }

        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            "autopilot.partner_center.devices.removed",
            "PartnerCenterDeviceGroupDelete",
            operationId,
            results.All(static item => item.Status == "success") ? "success" : "failure",
            new
            {
                operationId,
                deviceGroupId = normalizedDeviceGroupId,
                deviceGroupName = targetBatch.Name ?? targetBatch.Id,
                requestedCount = normalizedDeviceIds.Length,
                retryAfterSeconds,
                succeededCount = results.Count(static item => item.Status == "success"),
                failedCount = results.Count(static item => item.Status != "success"),
                results
            },
            cancellationToken);

        if (unsent != null) throw unsent;
        return new PartnerCenterDeleteDevicesResult
        {
            OperationId = operationId,
            DeviceGroupId = normalizedDeviceGroupId,
            DeviceGroupName = targetBatch.Name ?? targetBatch.Id,
            RequestedCount = normalizedDeviceIds.Length,
            RetryAfterSeconds = retryAfterSeconds,
            SucceededCount = results.Count(static item => item.Status == "success"),
            FailedCount = results.Count(static item => item.Status != "success"),
            Results = results,
            Notes =
            [
                "Removing the last device can also remove the now-empty Device Group in Partner Center."
            ]
        };

        async Task CheckForMoveAsync()
        {
            var moves = await dbContext.AutopilotBatches
                .Where(b => b.CustomerId == customerId && b.Status == "importing" &&
                    b.StoragePath.StartsWith(DeviceOperations.MovePrefix))
                .Select(b => new
                {
                    b.Total,
                    Journals = dbContext.AutopilotDevices.Where(d => d.BatchId == b.Id)
                        .Select(d => d.GraphImportId).ToArray()
                }).ToListAsync(cancellationToken);
            try
            {
                foreach (var move in moves)
                {
                    if (move.Total == 0 || move.Journals.Length != move.Total) throw new InvalidDataException();
                    foreach (var journal in move.Journals)
                    {
                        var state = MoveState.Read(journal ?? throw new InvalidDataException());
                        if (string.IsNullOrWhiteSpace(state.Source) || string.IsNullOrWhiteSpace(state.Target))
                            throw new InvalidDataException();
                        if (string.Equals(state.Source, normalizedDeviceGroupId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(state.Target, normalizedDeviceGroupId, StringComparison.OrdinalIgnoreCase))
                            throw new PartnerCenterDeviceGroupOperationException(409, "MOVE_RUNNING",
                                "A move is using this device group. Wait for it to finish in Operations before removing devices.");
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                throw new PartnerCenterDeviceGroupOperationException(409, "MOVE_RUNNING",
                    "The groups used by an unfinished move could not be checked. Review the move in Operations before removing devices.");
            }
        }
    }

    private const string NotSent = "The request was not sent. Partner Center sign-in failed. Contact support.";

    private static int RetrySeconds(string? value)
    {
        var now = DateTimeOffset.UtcNow;
        return (int)Math.Min(int.MaxValue, Math.Ceiling((DeviceOperations.NextRead(now, value) - now).TotalSeconds));
    }

    private static PartnerCenterDeviceGroupOperationException BeforeDispatch(Exception ex)
    {
        var auth = ex is PartnerCenterAuthorizationException or ClientSecretException;
        var (status, retry) = ex switch
        {
            PartnerCenterAuthorizationException a => (a.StatusCode, a.RetryAfter),
            PartnerCenterApiException api => (api.StatusCode, api.RetryAfter),
            HttpRequestException http => (http.StatusCode, null),
            _ => ((HttpStatusCode?)null, null)
        };
        return new(status == HttpStatusCode.TooManyRequests ? 429 : 502,
            auth ? "PARTNER_CENTER_AUTHORIZATION_FAILED" : "PARTNER_CENTER_NOT_SENT",
            auth ? NotSent : status == HttpStatusCode.TooManyRequests
                ? $"The request was not sent. {RetryAdvice.BusyMessage(retry)}"
                : "The request was not sent. Partner Center inventory could not be checked. Try again later.", retry);
    }

    private static async Task<T> InventoryAsync<T>(Func<Task<T>> read, CancellationToken token)
    {
        try { return await read(); }
        catch (Exception ex) when (!token.IsCancellationRequested && (PartnerCenterFailure.Is(ex, token) ||
            ex is ClientSecretException or TimeoutException or OperationCanceledException or IOException))
        {
            throw BeforeDispatch(ex);
        }
    }

    private sealed record WriteOutcome(PartnerCenterWriteResult? Response, PartnerCenterDeviceGroupOperationException? Unsent = null)
    {
        public bool Unknown => Unsent == null && (Response == null || Response.StatusCode == HttpStatusCode.RequestTimeout ||
            (int)Response.StatusCode >= 500);
    }

    // Credential and token acquisition failures occur before the write leaves the adapter.
    // Never replay a request whose response may have been lost.
    // The deadline includes waiting for a token. With the 30 minutes for starting removals it
    // stays below the hour after which an app switch no longer waits for this request.
    private async Task<WriteOutcome> DispatchAsync(Func<CancellationToken, Task<PartnerCenterWriteResult>> send)
    {
        using var limit = clock.Deadline(TimeSpan.FromMinutes(20));
        try { return new(await send(limit.Token)); }
        catch (Exception ex) when (ex is PartnerCenterAuthorizationException or ClientSecretException)
        {
            return new(null, BeforeDispatch(ex));
        }
        catch (PartnerCenterApiException ex) when (ex.StatusCode.HasValue)
        {
            return new(new PartnerCenterWriteResult
            {
                StatusCode = ex.StatusCode.Value, Body = ex.ProviderErrorRaw, RetryAfter = ex.RetryAfter
            });
        }
        catch (HttpRequestException ex) when ((int?)ex.StatusCode is >= 400 and < 500)
        {
            return new(new PartnerCenterWriteResult { StatusCode = ex.StatusCode.Value });
        }
        catch (Exception ex) when (PartnerCenterFailure.Is(ex, CancellationToken.None) ||
            ex is TimeoutException or OperationCanceledException or IOException)
        {
            return new(null);
        }
    }

    private async Task<PartnerCenterTrackedWriteResult> SubmitWriteAsync(
        Customer customer,
        string deviceGroupId,
        string deviceGroupName,
        PreparedAutopilotPayload payload,
        AuthenticatedUserContext actor,
        string auditAction,
        Func<string, IReadOnlyList<PartnerCenterDeviceRegistrationRequest>, CancellationToken, Task<PartnerCenterWriteResult>> submitAsync,
        CancellationToken cancellationToken)
    {
        if (payload.Rows.Count == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Add at least one device.");
        }

        var batchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var filename = Path.GetFileName(payload.FileName);
        var storagePath = $"uploads/{customer.Id}/autopilot/{batchId}/{filename}";

        var batch = new AutopilotBatch
        {
            Id = batchId,
            CustomerId = customer.Id,
            UploadedBy = actor.UserId,
            Filename = filename,
            StoragePath = storagePath,
            Status = AutopilotBatchStatuses.Pending,
            Total = payload.Rows.Count,
            Succeeded = 0,
            Failed = 0,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.AutopilotBatches.Add(batch);
        await dbContext.SaveChangesAsync(cancellationToken);

        payload.Content.Position = 0;
        await objectStorageService.UploadAsync(storagePath, payload.Content, payload.ContentType, cancellationToken);

        var validation = await rowValidationService.ValidateRowsAsync(
            customer.Id,
            payload.Rows,
            includeHistoricalDuplicates: false,
            excludingBatchId: null,
            cancellationToken);

        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        PartnerCenterWritePreflightResult preflight;
        try
        {
            preflight = await ApplyPartnerCenterMembershipConflictsAsync(
                partnerCenterCustomerId, deviceGroupId, validation, cancellationToken);
        }
        catch (PartnerCenterDeviceGroupOperationException ex)
        {
            var rejected = CreateTrackedDevices(batch.Id, validation.Items, now);
            foreach (var row in rejected)
            {
                row.ImportStatus = "failed";
                row.UserErrorReason = ex.Message;
            }
            dbContext.AutopilotDevices.AddRange(rejected);
            batch.Status = AutopilotBatchStatuses.Failed;
            batch.Failed = rejected.Count;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await auditService.WriteAsync(customer.Id, actor.UserId, auditAction, "AutopilotBatch", batch.Id, "failure",
                new { localBatchId = batch.Id, deviceGroupId, outcome = "not_sent", reason = ex.ErrorCode }, CancellationToken.None);
            throw;
        }

        var devices = CreateTrackedDevices(batch.Id, preflight.Validation.Items, now);
        dbContext.AutopilotDevices.AddRange(devices);

        batch.Total = preflight.Validation.Total;
        batch.Succeeded = preflight.Validation.Succeeded;
        batch.Failed = preflight.Validation.Failed;

        if (!preflight.Validation.IsValid)
        {
            batch.Status = AutopilotBatchStatuses.ValidationFailed;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);

            await auditService.WriteAsync(
                customer.Id,
                actor.UserId,
                auditAction,
                "AutopilotBatch",
                batch.Id,
                "failure",
                new
                {
                    localBatchId = batch.Id,
                    deviceGroupId,
                    deviceGroupName,
                    total = batch.Total,
                    succeeded = batch.Succeeded,
                    failed = batch.Failed,
                    reason = preflight.ErrorCode,
                    details = preflight.Details.Select(d => new { d.RowNumber, d.Code })
                },
                cancellationToken);

            throw new PartnerCenterDeviceGroupOperationException(
                preflight.StatusCode,
                preflight.ErrorCode,
                preflight.Message,
                details: preflight.Details);
        }

        var requestDevices = payload.Rows
            .Select(row => new PartnerCenterDeviceRegistrationRequest
            {
                SerialNumber = NormalizeOptional(row.Serial),
                ProductKey = NormalizeOptional(row.WindowsProductId),
                HardwareHash = NormalizeOptional(row.HardwareHash),
                ModelName = NormalizeOptional(row.Model),
                OemManufacturerName = NormalizeOptional(row.Manufacturer)
            })
            .ToArray();

        // Persist an unconfirmed checkpoint before dispatch. A process loss must
        // leave a visible operation, never a successful validation or a retry job.
        batch.Succeeded = 0;
        batch.Failed = devices.Count;
        batch.Status = AutopilotBatchStatuses.Failed;
        for (var index = 0; index < devices.Count; index++)
        {
            var device = devices[index];
            device.GraphImportId = new UploadTracking(partnerCenterCustomerId, deviceGroupId, index + 1, null, null).Encode();
            device.ImportStatus = "failed";
            device.UserErrorReason = DeviceOperations.Unknown;
        }
        await using (var checkpoint = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            await auditService.WriteAsync(customer.Id, actor.UserId, auditAction, "AutopilotBatch", batch.Id, "requested",
                new { localBatchId = batch.Id, deviceGroupId, total = batch.Total }, cancellationToken);
            // Recheck after the potentially large insert, immediately before dispatch.
            var unavailable = await CanStillWriteAsync(customer, cancellationToken) ? null : Unavailable();
            if (unavailable != null)
            {
                foreach (var device in devices) device.UserErrorReason = unavailable.Message;
                await auditService.WriteAsync(customer.Id, actor.UserId, auditAction, "AutopilotBatch", batch.Id, "failure",
                    new { localBatchId = batch.Id, deviceGroupId, outcome = "not_sent", reason = unavailable.ErrorCode }, cancellationToken);
            }
            await checkpoint.CommitAsync(cancellationToken);
            if (unavailable != null) throw unavailable;
        }
        // Once the write leaves the API a disconnected browser must not discard the result.
        cancellationToken = CancellationToken.None;
        var outcome = await DispatchAsync(limit => submitAsync(partnerCenterCustomerId, requestDevices, limit));
        if (outcome.Unknown || outcome.Unsent != null)
        {
            var reason = outcome.Unsent?.Message ?? DeviceOperations.Unknown;
            var response = outcome.Response;
            foreach (var device in devices)
            {
                device.UserErrorReason = reason;
                device.ProviderErrorRaw = response == null ? null : BuildProviderErrorRaw(response.StatusCode, response.Body);
                device.UpdatedAt = DateTimeOffset.UtcNow;
            }
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await auditService.WriteAsync(customer.Id, actor.UserId, auditAction, "AutopilotBatch", batch.Id, "failure",
                new
                {
                    localBatchId = batch.Id, deviceGroupId, deviceGroupName, total = batch.Total,
                    providerStatusCode = (int?)response?.StatusCode, outcome = outcome.Unsent != null ? "not_sent" : "unconfirmed"
                }, cancellationToken);
            throw outcome.Unsent ?? new PartnerCenterDeviceGroupOperationException(502,
                "PARTNER_CENTER_RESULT_UNKNOWN", reason, response?.RetryAfter);
        }
        var providerResult = outcome.Response!;
        var accepted = IsAcceptedStatus(providerResult.StatusCode);
        var path = PartnerCenterAdapter.JobPath(partnerCenterCustomerId, providerResult.Location);
        var statusUrl = path == null ? null : providerResult.Location;
        // Publish the job under the same submission lock as moves. A failed queue must
        // never turn a Microsoft acceptance into an invitation to submit the devices again.
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var manual = accepted && !jobs.Enabled;
        if (accepted && jobs.Enabled)
        {
            await dbContext.LockSubmissionAsync(batch.Id, cancellationToken);
            try { jobs.Enqueue(batch.Id); }
            catch { manual = true; }
        }
        var next = accepted && !manual ? DeviceOperations.NextRead(DateTimeOffset.UtcNow, providerResult.RetryAfter) : (DateTimeOffset?)null;
        for (var index = 0; index < devices.Count; index++)
            devices[index].GraphImportId = new UploadTracking(partnerCenterCustomerId, deviceGroupId, index + 1, path, next).Encode(manual);

        if (accepted)
        {
            foreach (var device in devices)
            {
                device.ImportStatus = "submitted";
                device.UserErrorReason = null;
                device.ProviderErrorRaw = null;
                device.UpdatedAt = DateTimeOffset.UtcNow;
            }

            batch.Status = AutopilotBatchStatuses.Importing;
            batch.Succeeded = 0;
            batch.Failed = 0;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await auditService.WriteAsync(
                customer.Id,
                actor.UserId,
                auditAction,
                "AutopilotBatch",
                batch.Id,
                "success",
                new
                {
                    localBatchId = batch.Id,
                    deviceGroupId,
                    deviceGroupName,
                    total = batch.Total,
                    providerStatusCode = (int)providerResult.StatusCode,
                    statusUrl,
                    requestId = providerResult.RequestId,
                    correlationId = providerResult.CorrelationId,
                    retryAfter = providerResult.RetryAfter
                },
                cancellationToken);

            await tx.CommitAsync(cancellationToken);

            return new PartnerCenterTrackedWriteResult
            {
                OperationId = batch.Id,
                LocalBatchId = batch.Id,
                DeviceGroupId = deviceGroupId,
                DeviceGroupName = deviceGroupName,
                RequestedCount = payload.Rows.Count,
                Status = "accepted",
                ProviderStatusCode = (int)providerResult.StatusCode,
                StatusUrl = statusUrl,
                RequestId = providerResult.RequestId,
                CorrelationId = providerResult.CorrelationId,
                RetryAfter = providerResult.RetryAfter,
                Message = path == null
                    ? "Partner Center accepted the request without a usable status link. Check Partner Center before trying again."
                    : manual
                        ? "Submitted to Microsoft. Automatic checks are unavailable. Check the result in Partner Center."
                        : "Partner Center accepted the request. Check recent operations for results."
            };
        }

        if (IsImmediateSuccessStatus(providerResult.StatusCode))
        {
            foreach (var device in devices)
            {
                device.ImportStatus = "success";
                device.UserErrorReason = null;
                device.ProviderErrorRaw = null;
                device.UpdatedAt = DateTimeOffset.UtcNow;
            }

            batch.Status = AutopilotBatchStatuses.Completed;
            batch.Succeeded = devices.Count;
            batch.Failed = 0;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await auditService.WriteAsync(
                customer.Id,
                actor.UserId,
                auditAction,
                "AutopilotBatch",
                batch.Id,
                "success",
                new
                {
                    localBatchId = batch.Id,
                    deviceGroupId,
                    deviceGroupName,
                    total = batch.Total,
                    providerStatusCode = (int)providerResult.StatusCode
                },
                cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return new PartnerCenterTrackedWriteResult
            {
                OperationId = batch.Id,
                LocalBatchId = batch.Id,
                DeviceGroupId = deviceGroupId,
                DeviceGroupName = deviceGroupName,
                RequestedCount = payload.Rows.Count,
                Status = "completed",
                ProviderStatusCode = (int)providerResult.StatusCode,
                StatusUrl = statusUrl,
                RequestId = providerResult.RequestId,
                CorrelationId = providerResult.CorrelationId,
                RetryAfter = providerResult.RetryAfter,
                Message = "Partner Center completed the request."
            };
        }

        var providerErrorRaw = BuildProviderErrorRaw(providerResult.StatusCode, providerResult.Body);
        var userMessage = DescribeWriteFailure(providerResult.StatusCode, providerResult.Body);
        foreach (var device in devices)
        {
            device.ImportStatus = "failed";
            device.UserErrorReason = userMessage;
            device.ProviderErrorRaw = providerErrorRaw;
            device.UpdatedAt = DateTimeOffset.UtcNow;
        }

        batch.Status = AutopilotBatchStatuses.Failed;
        batch.Succeeded = 0;
        batch.Failed = devices.Count;
        batch.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            auditAction,
            "AutopilotBatch",
            batch.Id,
            "failure",
            new
            {
                localBatchId = batch.Id,
                deviceGroupId,
                deviceGroupName,
                total = batch.Total,
                providerStatusCode = (int)providerResult.StatusCode,
                requestId = providerResult.RequestId,
                correlationId = providerResult.CorrelationId,
                retryAfter = providerResult.RetryAfter
            },
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        throw CreateWriteException(providerResult);
    }

    private async Task<PartnerCenterWritePreflightResult> ApplyPartnerCenterMembershipConflictsAsync(
        string partnerCenterCustomerId,
        string targetDeviceGroupId,
        AutopilotRowValidationResult validation,
        CancellationToken cancellationToken)
    {
        var membershipIndex = await GetCurrentPartnerCenterMembershipIndexAsync(partnerCenterCustomerId, cancellationToken);

        foreach (var item in validation.Items.Where(static item => item.UserErrorReason is null))
        {
            var descriptor = AutopilotRowValidationService.DescribeIdentity(item.Row);
            if (descriptor.Mode == IdentityMode.None)
            {
                continue;
            }

            var conflict = membershipIndex.Find(descriptor.Mode, descriptor.Key, targetDeviceGroupId);
            if (conflict is null)
            {
                continue;
            }

            item.ImportStatus = "failed";
            item.UserErrorReason = conflict.IsTargetGroupMatch
                ? "This device is already present in this Partner Center Device Group. Remove its row and upload the others."
                : "This device already exists in another Partner Center Device Group. Review the device before moving it.";
            item.FailureCode = conflict.IsTargetGroupMatch
                ? "ALREADY_PRESENT"
                : "EXISTS_IN_OTHER_DEVICE_GROUP";
        }

        var normalizedItems = validation.Items.ToArray();
        var normalizedValidation = new AutopilotRowValidationResult
        {
            Items = normalizedItems,
            Total = normalizedItems.Length,
            Succeeded = normalizedItems.Count(static item => item.UserErrorReason is null),
            Failed = normalizedItems.Count(static item => item.UserErrorReason is not null)
        };

        var details = normalizedItems
            .Where(static item => item.UserErrorReason is not null)
            .Select(item =>
            {
                var descriptor = AutopilotRowValidationService.DescribeIdentity(item.Row);
                var conflict = descriptor.Mode == IdentityMode.None
                    ? null
                    : membershipIndex.Find(descriptor.Mode, descriptor.Key, targetDeviceGroupId);

                return new PartnerCenterOperationDetail
                {
                    RowNumber = item.Row.RowNumber,
                    Code = item.FailureCode ?? "VALIDATION_FAILED",
                    Message = item.UserErrorReason ?? "Validation failed.",
                    DeviceId = conflict?.DeviceId,
                    DeviceGroupId = conflict?.DeviceGroupId,
                    DeviceGroupName = conflict?.DeviceGroupName,
                    SerialNumber = NormalizeOptional(item.Row.Serial),
                    WindowsProductId = null,
                    Manufacturer = NormalizeOptional(item.Row.Manufacturer),
                    Model = NormalizeOptional(item.Row.Model)
                };
            })
            .ToArray();

        var hasValidationFailures = normalizedItems.Any(static item => string.Equals(item.FailureCode, "VALIDATION_FAILED", StringComparison.OrdinalIgnoreCase));
        var hasConflictFailures = normalizedItems.Any(static item => string.Equals(item.FailureCode, "ALREADY_PRESENT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.FailureCode, "EXISTS_IN_OTHER_DEVICE_GROUP", StringComparison.OrdinalIgnoreCase));

        if (!hasValidationFailures && hasConflictFailures)
        {
            return new PartnerCenterWritePreflightResult
            {
                Validation = normalizedValidation,
                StatusCode = StatusCodes.Status409Conflict,
                ErrorCode = "CONFLICT",
                Message = "One or more devices already exist in Partner Center. Check the marked rows, remove them and try again.",
                Details = details
            };
        }

        return new PartnerCenterWritePreflightResult
        {
            Validation = normalizedValidation,
            StatusCode = StatusCodes.Status400BadRequest,
            ErrorCode = "VALIDATION_FAILED",
            Message = "One or more devices are invalid. Fix the file and try again.",
            Details = details
        };
    }

    private async Task<PartnerCenterMembershipIndex> GetCurrentPartnerCenterMembershipIndexAsync(string partnerCenterCustomerId, CancellationToken cancellationToken)
    {
        var index = new PartnerCenterMembershipIndex();
        var batches = await InventoryAsync(() => partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken), cancellationToken);

        foreach (var batch in batches)
        {
            var batchDevices = await InventoryAsync(() => partnerCenterAdapter.GetBatchDevicesAsync(partnerCenterCustomerId, batch.Id, cancellationToken), cancellationToken);
            foreach (var device in batchDevices)
            {
                var membership = new PartnerCenterDeviceMembershipMatch
                {
                    DeviceId = device.Id,
                    DeviceGroupId = batch.Id,
                    DeviceGroupName = batch.Name ?? batch.Id
                };

                if (!string.IsNullOrWhiteSpace(device.HardwareHash))
                {
                    index.Add(IdentityMode.HardwareHash, device.HardwareHash, membership);
                }

                if (!string.IsNullOrWhiteSpace(device.ProductKey))
                {
                    index.Add(IdentityMode.WindowsProductId, device.ProductKey, membership);
                }

                if (!string.IsNullOrWhiteSpace(device.SerialNumber)
                    && !string.IsNullOrWhiteSpace(device.OemManufacturerName)
                    && !string.IsNullOrWhiteSpace(device.ModelName))
                {
                    index.Add(
                        IdentityMode.SerialManufacturerModel,
                        AutopilotRowValidationService.CreateTupleKey(device.SerialNumber, device.OemManufacturerName, device.ModelName),
                        membership);
                }
            }
        }

        return index;
    }

    private static List<AutopilotDevice> CreateTrackedDevices(Guid batchId, IReadOnlyList<ValidatedAutopilotRow> items, DateTimeOffset now)
    {
        return items.Select(item => new AutopilotDevice
        {
            Id = Guid.NewGuid(),
            BatchId = batchId,
            Serial = item.Row.Serial,
            Manufacturer = item.Row.Manufacturer,
            Model = item.Row.Model,
            WindowsProductId = NormalizeOptional(item.Row.WindowsProductId),
            HardwareHash = item.Row.HardwareHash,
            GroupTag = item.Row.GroupTag,
            ImportStatus = item.ImportStatus,
            UserErrorReason = item.UserErrorReason,
            ProviderErrorRaw = null,
            PollCount = 0,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();
    }

    private static PreparedAutopilotPayload ParseCsvPayload(AutopilotUploadFile file)
    {
        if (file is null || file.Length == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Please choose a CSV file to upload.");
        }

        if (!file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "The selected file must be a .csv file.");
        }

        if (file.Length > AutopilotValidationConstants.MaxUploadBytes)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "The CSV file must be 10 MB or smaller.");
        }

        var content = file.Content;
        content.Position = 0;
        var rows = AutopilotCsvParser.Parse(content);
        if (rows.Count > AutopilotValidationConstants.MaxDeviceRows)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "The CSV file can contain at most 5000 device rows.");
        }

        content.Position = 0;
        return new PreparedAutopilotPayload
        {
            FileName = file.FileName,
            ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "text/csv" : file.ContentType,
            Content = content,
            Rows = rows
        };
    }

    private static PreparedAutopilotPayload CreateJsonPayload(string deviceGroupId, IReadOnlyList<PartnerCenterDeviceRegistrationInput> devices)
    {
        if (devices.Count == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Add at least one device.");
        }

        if (devices.Count > AutopilotValidationConstants.MaxDeviceRows)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "You can send at most 5000 devices per request.");
        }

        var rows = devices.Select((device, index) => new AutopilotCsvRow
        {
            RowNumber = index + 1,
            Serial = (device.SerialNumber ?? string.Empty).Trim(),
            WindowsProductId = (device.WindowsProductId ?? string.Empty).Trim(),
            HardwareHash = (device.HardwareHash ?? string.Empty).Trim(),
            Manufacturer = NormalizeExact(device.Manufacturer),
            Model = NormalizeExact(device.Model),
            GroupTag = null
        }).ToArray();

        var payloadJson = JsonSerializer.Serialize(new
        {
            deviceGroupId,
            devices = devices.Select(device => new
            {
                serialNumber = NormalizeOptional(device.SerialNumber),
                windowsProductId = NormalizeOptional(device.WindowsProductId),
                hardwareHash = NormalizeOptional(device.HardwareHash),
                manufacturer = NormalizeOptional(device.Manufacturer),
                model = NormalizeOptional(device.Model)
            })
        });

        var bytes = Encoding.UTF8.GetBytes(payloadJson);
        if (bytes.Length > AutopilotValidationConstants.MaxUploadBytes)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "The JSON payload must be 10 MB or smaller.");
        }

        return new PreparedAutopilotPayload
        {
            FileName = $"{deviceGroupId}.json",
            ContentType = "application/json",
            Content = new MemoryStream(bytes),
            Rows = rows
        };
    }

    private async Task<Customer> GetRequiredCustomerAsync(Guid customerId, CancellationToken cancellationToken)
    {
        var customer = await dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer == null)
            throw new PartnerCenterDeviceGroupOperationException(404, "CUSTOMER_NOT_FOUND", "Customer not found.");
        if (customer.Status != "active" || !customer.AllowedModules.Contains("autopilot")) throw Unavailable();
        return customer;
    }

    private async Task<bool> CanStillWriteAsync(Customer customer, CancellationToken token)
    {
        var current = await dbContext.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customer.Id, token);
        return current is { Status: "active" } && current.AllowedModules.Contains("autopilot") &&
            current.ProviderId() == customer.ProviderId();
    }

    private static PartnerCenterDeviceGroupOperationException Unavailable() =>
        new(403, "FORBIDDEN", "Autopilot is unavailable for this customer.");

    private async Task EnsureDeviceGroupExistsAsync(Customer customer, string deviceGroupId, CancellationToken cancellationToken)
    {
        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var batches = await InventoryAsync(() => partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken), cancellationToken);
        if (!batches.Any(batch => string.Equals(batch.Id, deviceGroupId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status404NotFound, "DEVICE_GROUP_NOT_FOUND", "The requested Device Group was not found.");
        }
    }

    private static string ResolvePartnerCenterCustomerId(Customer customer)
    {
        return !string.IsNullOrWhiteSpace(customer.PartnerCenterId)
            ? customer.PartnerCenterId
            : customer.TenantId;
    }

    private static string RequireDeviceGroupId(string? deviceGroupId, string? deviceGroupName)
    {
        var normalizedId = NormalizeOptional(deviceGroupId);
        var normalizedName = NormalizeOptional(deviceGroupName);

        if (normalizedId is null && normalizedName is null)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Device Group ID is required.");
        }

        if (normalizedId is not null && normalizedName is not null && !string.Equals(normalizedId, normalizedName, StringComparison.Ordinal))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Send either deviceGroupId or deviceGroupName, or send both with the same value.");
        }

        return normalizedId ?? normalizedName!;
    }

    private static bool IsAcceptedStatus(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.Accepted;

    private static bool IsImmediateSuccessStatus(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent;

    private static bool IsSuccessStatus(HttpStatusCode statusCode)
        => IsAcceptedStatus(statusCode) || IsImmediateSuccessStatus(statusCode);

    private static string BuildProviderErrorRaw(HttpStatusCode statusCode, string? body)
        => $"{(int)statusCode} {statusCode}: {body}";

    private static string DescribeWriteFailure(HttpStatusCode statusCode, string? body)
    {
        if (LooksLikeZtdDeviceNotFound(body))
        {
            return "Partner Center could not find this device using the provided manufacturer, model, and serial number. Check the OEM-provided values and try again.";
        }

        return statusCode switch
        {
            HttpStatusCode.BadRequest => "Partner Center rejected one or more devices in this request. Check the values and try again.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The platform does not have permission to manage Partner Center devices for this customer. Please contact support.",
            HttpStatusCode.NotFound => "The requested Device Group or device was not found in Partner Center.",
            HttpStatusCode.Conflict => "Partner Center reported a conflict for one or more devices in this request.",
            HttpStatusCode.TooManyRequests => "Partner Center is taking longer than usual. Please try again after the retry window.",
            _ when (int)statusCode >= 500 => "Partner Center could not process the request right now. Please try again later.",
            _ => "Partner Center could not process the request right now."
        };
    }

    private static string DescribeDeleteFailure(HttpStatusCode statusCode, string? body)
    {
        return statusCode switch
        {
            HttpStatusCode.NotFound => "This device was no longer present in Partner Center.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The platform does not have permission to remove Partner Center devices for this customer. Please contact support.",
            HttpStatusCode.TooManyRequests => "Partner Center is taking longer than usual. Try again after the retry window.",
            _ when (int)statusCode >= 500 => "Partner Center could not remove this device right now. Try again later.",
            _ => DescribeWriteFailure(statusCode, body)
        };
    }

    private static PartnerCenterDeviceGroupOperationException CreateWriteException(PartnerCenterWriteResult providerResult)
    {
        var statusCode = providerResult.StatusCode switch
        {
            HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
            HttpStatusCode.TooManyRequests => StatusCodes.Status429TooManyRequests,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => StatusCodes.Status502BadGateway,
            _ when (int)providerResult.StatusCode >= 500 => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status502BadGateway
        };

        var errorCode = providerResult.StatusCode switch
        {
            HttpStatusCode.BadRequest => "VALIDATION_FAILED",
            HttpStatusCode.NotFound => "DEVICE_GROUP_NOT_FOUND",
            HttpStatusCode.Conflict => "CONFLICT",
            HttpStatusCode.TooManyRequests => "PROVIDER_THROTTLED",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "PARTNER_CENTER_AUTHORIZATION_FAILED",
            _ => "PARTNER_CENTER_REQUEST_FAILED"
        };

        return new PartnerCenterDeviceGroupOperationException(
            statusCode,
            errorCode,
            DescribeWriteFailure(providerResult.StatusCode, providerResult.Body),
            providerResult.RetryAfter);
    }

    private static bool LooksLikeZtdDeviceNotFound(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        return body.Contains("ZtdDeviceNotFound", StringComparison.OrdinalIgnoreCase)
            || body.Contains("812", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeExact(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value;
}

public sealed class PartnerCenterDeviceRegistrationInput
{
    public string? SerialNumber { get; init; }
    public string? WindowsProductId { get; init; }
    public string? HardwareHash { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
}

public sealed class PartnerCenterTrackedWriteResult
{
    public Guid OperationId { get; init; }
    public Guid LocalBatchId { get; init; }
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public string Status { get; init; } = string.Empty;
    public int ProviderStatusCode { get; init; }
    public string? StatusUrl { get; init; }
    public string? RequestId { get; init; }
    public string? CorrelationId { get; init; }
    public string? RetryAfter { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class PartnerCenterDeleteDevicesResult
{
    public Guid OperationId { get; init; }
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public int SucceededCount { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<PartnerCenterDeleteDeviceItemResult> Results { get; init; } = Array.Empty<PartnerCenterDeleteDeviceItemResult>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed class PartnerCenterDeleteDeviceItemResult
{
    public string DeviceId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

public sealed class PartnerCenterDeviceGroupOperationException : Exception
{
    public PartnerCenterDeviceGroupOperationException(int statusCode, string errorCode, string message, string? retryAfter = null, IReadOnlyList<PartnerCenterOperationDetail>? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        // Every throttled answer names a time, also when Partner Center did not. The message already does.
        RetryAfter = statusCode == StatusCodes.Status429TooManyRequests ? RetryAdvice.Seconds(retryAfter) : retryAfter;
        Details = details ?? Array.Empty<PartnerCenterOperationDetail>();
    }

    public int StatusCode { get; }
    public string ErrorCode { get; }
    public string? RetryAfter { get; }
    public IReadOnlyList<PartnerCenterOperationDetail> Details { get; }
}

public sealed class PartnerCenterOperationDetail
{
    public int RowNumber { get; init; }
    public string Code { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string? DeviceId { get; init; }
    public string? DeviceGroupId { get; init; }
    public string? DeviceGroupName { get; init; }
    public string? SerialNumber { get; init; }
    public string? WindowsProductId { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
}

internal sealed class PreparedAutopilotPayload
{
    public string FileName { get; init; } = string.Empty;
    public string ContentType { get; init; } = "application/octet-stream";
    public Stream Content { get; init; } = Stream.Null;
    public IReadOnlyList<AutopilotCsvRow> Rows { get; init; } = Array.Empty<AutopilotCsvRow>();
}

internal sealed class PartnerCenterCustomerDeviceMembership
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
}

internal sealed class PartnerCenterWritePreflightResult
{
    public AutopilotRowValidationResult Validation { get; init; } = new();
    public int StatusCode { get; init; }
    public string ErrorCode { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public IReadOnlyList<PartnerCenterOperationDetail> Details { get; init; } = Array.Empty<PartnerCenterOperationDetail>();
}

internal sealed class PartnerCenterMembershipIndex
{
    private readonly Dictionary<string, List<PartnerCenterDeviceMembershipMatch>> _hardwareHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PartnerCenterDeviceMembershipMatch>> _windowsProductIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<PartnerCenterDeviceMembershipMatch>> _tupleKeys = new(StringComparer.Ordinal);

    public void Add(IdentityMode mode, string key, PartnerCenterDeviceMembershipMatch membership)
    {
        Dictionary<string, List<PartnerCenterDeviceMembershipMatch>> dictionary = mode switch
        {
            IdentityMode.HardwareHash => _hardwareHashes,
            IdentityMode.WindowsProductId => _windowsProductIds,
            IdentityMode.SerialManufacturerModel => _tupleKeys,
            _ => throw new InvalidOperationException("Unsupported identity mode.")
        };

        if (!dictionary.TryGetValue(key, out var memberships))
        {
            memberships = [];
            dictionary[key] = memberships;
        }

        memberships.Add(membership);
    }

    public PartnerCenterDeviceMembershipConflict? Find(IdentityMode mode, string key, string targetDeviceGroupId)
    {
        Dictionary<string, List<PartnerCenterDeviceMembershipMatch>> dictionary = mode switch
        {
            IdentityMode.HardwareHash => _hardwareHashes,
            IdentityMode.WindowsProductId => _windowsProductIds,
            IdentityMode.SerialManufacturerModel => _tupleKeys,
            _ => throw new InvalidOperationException("Unsupported identity mode.")
        };

        if (!dictionary.TryGetValue(key, out var memberships) || memberships.Count == 0)
        {
            return null;
        }

        var targetMatch = memberships.FirstOrDefault(membership => string.Equals(membership.DeviceGroupId, targetDeviceGroupId, StringComparison.OrdinalIgnoreCase));
        if (targetMatch is not null)
        {
            return new PartnerCenterDeviceMembershipConflict
            {
                DeviceId = targetMatch.DeviceId,
                DeviceGroupId = targetMatch.DeviceGroupId,
                DeviceGroupName = targetMatch.DeviceGroupName,
                IsTargetGroupMatch = true
            };
        }

        var firstMatch = memberships[0];
        return new PartnerCenterDeviceMembershipConflict
        {
            DeviceId = firstMatch.DeviceId,
            DeviceGroupId = firstMatch.DeviceGroupId,
            DeviceGroupName = firstMatch.DeviceGroupName,
            IsTargetGroupMatch = false
        };
    }
}

internal sealed class PartnerCenterDeviceMembershipMatch
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
}

internal sealed class PartnerCenterDeviceMembershipConflict
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public bool IsTargetGroupMatch { get; init; }
}

internal static class StatusCodes
{
    public const int Status400BadRequest = 400;
    public const int Status403Forbidden = 403;
    public const int Status404NotFound = 404;
    public const int Status409Conflict = 409;
    public const int Status429TooManyRequests = 429;
    public const int Status502BadGateway = 502;
}
