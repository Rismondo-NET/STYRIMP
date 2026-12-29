using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Devices.Modules.Autopilot;

public sealed partial class PartnerCenterDeviceGroupCommandService
{
    private const int MaxMoveDeviceCount = 100;
    private const string MissingIdentityMessage = "This device cannot be moved because the platform does not have enough Partner Center identity data to re-add it safely.";
    private const string AlreadyInTargetMessage = "This device already exists in the target Device Group.";
    private const string MoveDeleteFailedMessage = "The device could not be removed from the source Device Group, so it was not added to the target Device Group.";
    private const string MoveDeleteVerificationFailedMessage = "The device could not be verified as removed from the source Device Group, so it was not added to the target Device Group.";
    private const string MoveReAddFailedMessage = "The device was removed from the source group, but could not be added to the target group. The platform attempted to restore it to the source group.";
    private const string MoveRollbackSucceededMessage = "The move failed, but the device was restored to its original Device Group.";
    private const string MoveRollbackFailedMessage = "The move failed and the device could not be restored automatically. Please contact support.";
    private const string MoveStoppedMessage = "This device was not changed because the move stopped after an earlier device could not be transferred safely.";
    private const string RenameMissingIdentityMessage = "This Device Group cannot be renamed because one or more devices are missing the identity data required to recreate the group safely.";
    private const string RenameDeleteFailedMessage = "This device could not be removed from the original Device Group, so the rename stopped before it was added to the new Device Group.";
    private const string RenameDeleteVerificationFailedMessage = "This device could not be verified as removed from the original Device Group, so the rename stopped before it was added to the new Device Group.";
    private const string RenameRollbackSucceededMessage = "This device could not be transferred to the new Device Group. The platform restored it to the original Device Group.";
    private const string RenameRollbackFailedMessage = "This device could not be transferred to the new Device Group, and the rollback to the original Device Group did not complete. Please contact support.";
    private const string RenameStoppedMessage = "This device was not changed because the rename stopped after an earlier device could not be transferred safely.";
    private static readonly TimeSpan VerificationDelay = TimeSpan.FromSeconds(3);
    private const int VerificationAttempts = 10;

    /// <summary>
    /// Moving and renaming delete a device before they add it again, so a failure in between can lose the registration.
    /// They stay off until that flow is proven against a test tenant.
    /// </summary>
    public static bool TransfersEnabled => false;

    private const string TransferDisabledMessage = "Moving devices and renaming Device Groups are turned off in this release. No device was changed.";

    private static void EnsureTransfersEnabled()
    {
        if (!TransfersEnabled)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status403Forbidden, "DEVICE_TRANSFER_DISABLED", TransferDisabledMessage);
        }
    }

    public async Task<PartnerCenterDeviceGroupTransitionResult> MoveDevicesAsync(Guid customerId, string sourceDeviceGroupId, string targetDeviceGroupId, IReadOnlyList<string> deviceIds, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureTransfersEnabled();
        var normalizedSourceDeviceGroupId = RequireDeviceGroupId(sourceDeviceGroupId, deviceGroupName: null);
        var normalizedTargetDeviceGroupId = RequireDeviceGroupId(targetDeviceGroupId, deviceGroupName: null);
        var normalizedDeviceIds = NormalizeDistinctDeviceIds(deviceIds, MaxMoveDeviceCount);
        if (string.Equals(normalizedSourceDeviceGroupId, normalizedTargetDeviceGroupId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Choose a different target Device Group.");
        }

        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        var snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        if (!snapshot.DeviceGroupsById.ContainsKey(normalizedSourceDeviceGroupId))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status404NotFound, "DEVICE_GROUP_NOT_FOUND", "The requested source Device Group was not found.");
        }

        var targetDeviceGroupExists = snapshot.DeviceGroupsById.ContainsKey(normalizedTargetDeviceGroupId);
        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var sourceDeviceGroupName = snapshot.DeviceGroupsById[normalizedSourceDeviceGroupId];
        var targetDeviceGroupName = targetDeviceGroupExists ? snapshot.DeviceGroupsById[normalizedTargetDeviceGroupId] : normalizedTargetDeviceGroupId;
        var operationId = Guid.NewGuid();
        var results = new List<PartnerCenterDeviceGroupTransitionItemResult>(normalizedDeviceIds.Count);
        var notes = new List<string>
        {
            "Move and rename are transfer workflows. Partner Center does not allow the same device to exist in two Device Groups at the same time.",
            "Move removes the device from the source Device Group, re-adds it to the target Device Group, verifies the target membership, and attempts a rollback to the source Device Group if the add cannot be verified.",
            "Move is only available when the platform can reconstruct a stored Partner Center registration identity for every selected device."
        };

        if (!targetDeviceGroupExists)
        {
            notes.Add("The target Device Group does not exist yet. The platform will create it with the first device that transfers successfully.");
        }

        foreach (var deviceId in normalizedDeviceIds)
        {
            snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);

            if (!snapshot.DeviceGroupsById.ContainsKey(normalizedSourceDeviceGroupId))
            {
                results.Add(CreateTransitionItem(
                    deviceId,
                    serialNumber: null,
                    sourceDeviceGroupId: normalizedSourceDeviceGroupId,
                    targetDeviceGroupId: normalizedTargetDeviceGroupId,
                    status: "failed",
                    userErrorReason: "The source Device Group no longer exists in Partner Center. Refresh and try again."));
                continue;
            }

            if (!snapshot.DevicesById.TryGetValue(deviceId, out var sourceDevice)
                || !string.Equals(sourceDevice.DeviceGroupId, normalizedSourceDeviceGroupId, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(CreateTransitionItem(
                    deviceId,
                    serialNumber: null,
                    sourceDeviceGroupId: normalizedSourceDeviceGroupId,
                    targetDeviceGroupId: normalizedTargetDeviceGroupId,
                    status: "failed",
                    userErrorReason: "This device is no longer present in the source Device Group. Refresh and try again."));
                continue;
            }

            var resolvedDevice = await TryResolveTransitionDeviceAsync(customerId, sourceDevice, cancellationToken);
            if (resolvedDevice is null)
            {
                results.Add(CreateTransitionItem(
                    deviceId,
                    sourceDevice.Device.SerialNumber,
                    normalizedSourceDeviceGroupId,
                    normalizedTargetDeviceGroupId,
                    "failed",
                    MissingIdentityMessage));
                continue;
            }

            if (snapshot.MembershipIndex.Find(resolvedDevice.Identity.Mode, resolvedDevice.Identity.Key, normalizedTargetDeviceGroupId)?.IsTargetGroupMatch == true)
            {
                results.Add(CreateTransitionItem(
                    deviceId,
                    sourceDevice.Device.SerialNumber,
                    normalizedSourceDeviceGroupId,
                    normalizedTargetDeviceGroupId,
                    "failed",
                    AlreadyInTargetMessage,
                    resolvedDevice.Identity));
                continue;
            }

            var transfer = await TransferDeviceAsync(
                customer,
                partnerCenterCustomerId,
                snapshot,
                normalizedSourceDeviceGroupId,
                normalizedTargetDeviceGroupId,
                resolvedDevice,
                allowCreateTargetGroup: true,
                successStatus: "succeeded",
                successReason: "This device was moved to the target Device Group.",
                deleteFailedReason: MoveDeleteFailedMessage,
                deleteVerificationFailedReason: MoveDeleteVerificationFailedMessage,
                addFailedRollbackSucceededStatus: "rolled_back",
                addFailedRollbackSucceededReason: MoveRollbackSucceededMessage,
                addFailedRollbackFailedStatus: "rollback_failed",
                addFailedRollbackFailedReason: MoveRollbackFailedMessage,
                cancellationToken);

            results.Add(transfer.Result);
            snapshot = transfer.Snapshot;
        }

        if (deviceIds.Count != normalizedDeviceIds.Count)
        {
            notes.Add("Duplicate device selections were ignored.");
        }

        if (results.Any(item => IsIssueStatus(item.Status)))
        {
            notes.Add(MoveReAddFailedMessage);
            notes.Add("Review the per-device results before making more Device Group changes.");
        }

        var finalSnapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        var result = BuildTransitionResult(
            operationId,
            normalizedSourceDeviceGroupId,
            sourceDeviceGroupName,
            normalizedTargetDeviceGroupId,
            targetDeviceGroupName,
            normalizedDeviceIds.Count,
            results,
            notes,
            finalSnapshot);

        await WriteMoveAuditAsync(customerId, actor.UserId, result, cancellationToken);
        return result;
    }

    public async Task<PartnerCenterDeviceGroupRenamePreflightResult> GetRenamePreflightAsync(Guid customerId, string sourceDeviceGroupId, CancellationToken cancellationToken = default)
    {
        var normalizedSourceDeviceGroupId = RequireDeviceGroupId(sourceDeviceGroupId, deviceGroupName: null);
        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        var snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        if (!snapshot.DeviceGroupsById.ContainsKey(normalizedSourceDeviceGroupId))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status404NotFound, "DEVICE_GROUP_NOT_FOUND", "The requested source Device Group was not found.");
        }

        var sourceDevices = snapshot.GetDevicesForGroup(normalizedSourceDeviceGroupId);
        var canRename = TransfersEnabled && sourceDevices.Count > 0;
        string? blockingMessage = !TransfersEnabled ? TransferDisabledMessage : canRename ? null : "Partner Center does not support renaming an empty Device Group because empty Device Groups cannot be recreated.";

        if (canRename)
        {
            foreach (var sourceDevice in sourceDevices)
            {
                var resolved = await TryResolveTransitionDeviceAsync(customerId, sourceDevice, cancellationToken);
                if (resolved is not null)
                {
                    continue;
                }

                canRename = false;
                blockingMessage = RenameMissingIdentityMessage;
                break;
            }
        }

        return new PartnerCenterDeviceGroupRenamePreflightResult
        {
            SourceDeviceGroupId = normalizedSourceDeviceGroupId,
            SourceDeviceGroupName = snapshot.DeviceGroupsById[normalizedSourceDeviceGroupId],
            DeviceCount = sourceDevices.Count,
            CanRename = canRename,
            BlockingMessage = blockingMessage
        };
    }

    public async Task<PartnerCenterDeviceGroupTransitionResult> RenameDeviceGroupAsync(Guid customerId, string sourceDeviceGroupId, string targetDeviceGroupId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        EnsureTransfersEnabled();
        var normalizedSourceDeviceGroupId = RequireDeviceGroupId(sourceDeviceGroupId, deviceGroupName: null);
        var normalizedTargetDeviceGroupId = RequireDeviceGroupId(targetDeviceGroupId, deviceGroupName: null);
        if (string.Equals(normalizedSourceDeviceGroupId, normalizedTargetDeviceGroupId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Choose a different Device Group name.");
        }

        var customer = await GetRequiredCustomerAsync(customerId, cancellationToken);
        var snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        if (!snapshot.DeviceGroupsById.ContainsKey(normalizedSourceDeviceGroupId))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status404NotFound, "DEVICE_GROUP_NOT_FOUND", "The requested source Device Group was not found.");
        }

        if (snapshot.DeviceGroupsById.ContainsKey(normalizedTargetDeviceGroupId))
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status409Conflict, "CONFLICT", "A Device Group with that name already exists.");
        }

        var sourceDeviceGroupName = snapshot.DeviceGroupsById[normalizedSourceDeviceGroupId];
        var sourceDevices = snapshot.GetDevicesForGroup(normalizedSourceDeviceGroupId);
        if (sourceDevices.Count == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Partner Center does not support renaming an empty Device Group because empty Device Groups cannot be recreated.");
        }

        var resolvedDevices = new List<ResolvedPartnerCenterTransitionDevice>(sourceDevices.Count);
        foreach (var sourceDevice in sourceDevices)
        {
            var resolved = await TryResolveTransitionDeviceAsync(customerId, sourceDevice, cancellationToken);
            if (resolved is null)
            {
                var failedResult = BuildTransitionResult(
                    Guid.NewGuid(),
                    normalizedSourceDeviceGroupId,
                    sourceDeviceGroupName,
                    normalizedTargetDeviceGroupId,
                    normalizedTargetDeviceGroupId,
                    sourceDevices.Count,
                    sourceDevices.Select(device => CreateTransitionItem(
                        device.DeviceId,
                        device.Device.SerialNumber,
                        normalizedSourceDeviceGroupId,
                        normalizedTargetDeviceGroupId,
                        string.Equals(device.DeviceId, sourceDevice.DeviceId, StringComparison.OrdinalIgnoreCase) ? "failed" : "skipped",
                        string.Equals(device.DeviceId, sourceDevice.DeviceId, StringComparison.OrdinalIgnoreCase) ? RenameMissingIdentityMessage : RenameStoppedMessage)).ToArray(),
                    [
                        "Partner Center does not directly rename Device Groups. The platform recreates the Device Group using the new name by transferring its devices.",
                        "Rename is only available when the platform can reconstruct a stored Partner Center registration identity for every device in the Device Group."
                    ],
                    snapshot);

                await WriteRenameAuditAsync(customerId, actor.UserId, failedResult, cancellationToken);
                throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", RenameMissingIdentityMessage);
            }

            resolvedDevices.Add(resolved);
        }

        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var operationId = Guid.NewGuid();
        var resultByDeviceId = new Dictionary<string, PartnerCenterDeviceGroupTransitionItemResult>(StringComparer.OrdinalIgnoreCase);
        var transferredDevices = new List<ResolvedPartnerCenterTransitionDevice>();
        var notes = new List<string>
        {
            "Move and rename are transfer workflows. Partner Center does not allow the same device to exist in two Device Groups at the same time.",
            "Partner Center does not directly rename Device Groups. The platform recreates the Device Group using the new name by transferring its devices.",
            "Rename is only available when the platform can reconstruct a stored Partner Center registration identity for every device in the Device Group."
        };

        var renameFailed = false;
        foreach (var resolvedDevice in resolvedDevices)
        {
            snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
            if (!snapshot.DevicesById.TryGetValue(resolvedDevice.DeviceId, out var sourceDevice)
                || !string.Equals(sourceDevice.DeviceGroupId, normalizedSourceDeviceGroupId, StringComparison.OrdinalIgnoreCase))
            {
                resultByDeviceId[resolvedDevice.DeviceId] = CreateTransitionItem(
                    resolvedDevice.DeviceId,
                    resolvedDevice.SerialNumber,
                    normalizedSourceDeviceGroupId,
                    normalizedTargetDeviceGroupId,
                    "failed",
                    "This device is no longer present in the source Device Group. Refresh and try again.",
                    resolvedDevice.Identity);
                renameFailed = true;
                break;
            }

            var transfer = await TransferDeviceAsync(
                customer,
                partnerCenterCustomerId,
                snapshot,
                normalizedSourceDeviceGroupId,
                normalizedTargetDeviceGroupId,
                resolvedDevice,
                allowCreateTargetGroup: true,
                successStatus: "succeeded",
                successReason: "This device was transferred to the renamed Device Group.",
                deleteFailedReason: RenameDeleteFailedMessage,
                deleteVerificationFailedReason: RenameDeleteVerificationFailedMessage,
                addFailedRollbackSucceededStatus: "rolled_back",
                addFailedRollbackSucceededReason: RenameRollbackSucceededMessage,
                addFailedRollbackFailedStatus: "rollback_failed",
                addFailedRollbackFailedReason: RenameRollbackFailedMessage,
                cancellationToken);

            resultByDeviceId[resolvedDevice.DeviceId] = transfer.Result;
            snapshot = transfer.Snapshot;
            if (string.Equals(transfer.Result.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            {
                transferredDevices.Add(resolvedDevice);
                continue;
            }

            renameFailed = true;
            break;
        }

        if (renameFailed && transferredDevices.Count > 0)
        {
            notes.Add("The rename could not be completed for every device. The platform attempted to restore devices that had already been transferred.");
            snapshot = await RollBackRenamedDevicesAsync(
                customer,
                partnerCenterCustomerId,
                snapshot,
                normalizedSourceDeviceGroupId,
                normalizedTargetDeviceGroupId,
                transferredDevices,
                resultByDeviceId,
                cancellationToken);
        }

        foreach (var resolvedDevice in resolvedDevices)
        {
            if (resultByDeviceId.ContainsKey(resolvedDevice.DeviceId))
            {
                continue;
            }

            resultByDeviceId[resolvedDevice.DeviceId] = CreateTransitionItem(
                resolvedDevice.DeviceId,
                resolvedDevice.SerialNumber,
                normalizedSourceDeviceGroupId,
                normalizedTargetDeviceGroupId,
                "skipped",
                RenameStoppedMessage,
                resolvedDevice.Identity);
        }

        var orderedResults = resolvedDevices
            .Select(device => resultByDeviceId[device.DeviceId])
            .ToArray();

        if (orderedResults.Any(item => IsIssueStatus(item.Status)))
        {
            notes.Add("Review the per-device rename results before making more Device Group changes.");
        }

        var finalSnapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        var result = BuildTransitionResult(
            operationId,
            normalizedSourceDeviceGroupId,
            sourceDeviceGroupName,
            normalizedTargetDeviceGroupId,
            normalizedTargetDeviceGroupId,
            resolvedDevices.Count,
            orderedResults,
            notes,
            finalSnapshot);

        await WriteRenameAuditAsync(customerId, actor.UserId, result, cancellationToken);
        return result;
    }

    private async Task<PartnerCenterDiscoverySnapshot> RollBackRenamedDevicesAsync(
        Customer customer,
        string partnerCenterCustomerId,
        PartnerCenterDiscoverySnapshot snapshot,
        string sourceDeviceGroupId,
        string targetDeviceGroupId,
        IReadOnlyList<ResolvedPartnerCenterTransitionDevice> transferredDevices,
        IDictionary<string, PartnerCenterDeviceGroupTransitionItemResult> resultByDeviceId,
        CancellationToken cancellationToken)
    {
        for (var index = transferredDevices.Count - 1; index >= 0; index--)
        {
            var transferredDevice = transferredDevices[index];
            snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);

            var rollback = await TransferDeviceAsync(
                customer,
                partnerCenterCustomerId,
                snapshot,
                targetDeviceGroupId,
                sourceDeviceGroupId,
                transferredDevice,
                allowCreateTargetGroup: true,
                successStatus: "rolled_back",
                successReason: "The rename could not be completed for every device. This device was restored to the original Device Group.",
                deleteFailedReason: "The rename could not be completed, and this device could not be removed from the new Device Group during rollback. Please contact support.",
                deleteVerificationFailedReason: "The rename could not be completed, and this device could not be verified as removed from the new Device Group during rollback. Please contact support.",
                addFailedRollbackSucceededStatus: "rollback_failed",
                addFailedRollbackSucceededReason: "The rename could not be completed, and this device remained in the new Device Group because the rollback to the original Device Group could not be verified. Please contact support.",
                addFailedRollbackFailedStatus: "rollback_failed",
                addFailedRollbackFailedReason: "The rename could not be completed, and this device could not be restored to the original Device Group. Please contact support.",
                cancellationToken);

            snapshot = rollback.Snapshot;
            resultByDeviceId[transferredDevice.DeviceId] = CreateTransitionItem(
                transferredDevice.DeviceId,
                transferredDevice.SerialNumber,
                sourceDeviceGroupId,
                targetDeviceGroupId,
                rollback.Result.Status,
                rollback.Result.UserErrorReason,
                transferredDevice.Identity,
                rollback.Result.ProviderErrorRaw);
        }

        return snapshot;
    }

    private async Task<PartnerCenterTransferAttemptResult> TransferDeviceAsync(
        Customer customer,
        string partnerCenterCustomerId,
        PartnerCenterDiscoverySnapshot snapshot,
        string sourceDeviceGroupId,
        string targetDeviceGroupId,
        ResolvedPartnerCenterTransitionDevice resolvedDevice,
        bool allowCreateTargetGroup,
        string successStatus,
        string successReason,
        string deleteFailedReason,
        string deleteVerificationFailedReason,
        string addFailedRollbackSucceededStatus,
        string addFailedRollbackSucceededReason,
        string addFailedRollbackFailedStatus,
        string addFailedRollbackFailedReason,
        CancellationToken cancellationToken)
    {
        var deleteResult = await partnerCenterAdapter.DeleteDeviceAsync(
            partnerCenterCustomerId,
            sourceDeviceGroupId,
            resolvedDevice.DeviceId,
            cancellationToken);

        if (!IsSuccessStatus(deleteResult.StatusCode))
        {
            return new PartnerCenterTransferAttemptResult
            {
                Snapshot = snapshot,
                Result = CreateTransitionItem(
                    resolvedDevice.DeviceId,
                    resolvedDevice.SerialNumber,
                    sourceDeviceGroupId,
                    targetDeviceGroupId,
                    "failed",
                    deleteFailedReason,
                    resolvedDevice.Identity,
                    deleteResult.Body)
            };
        }

        snapshot = await WaitForSnapshotAsync(
            customer,
            refreshed => !refreshed.DevicesById.TryGetValue(resolvedDevice.DeviceId, out var refreshedSource)
                || !string.Equals(refreshedSource.DeviceGroupId, sourceDeviceGroupId, StringComparison.OrdinalIgnoreCase),
            deleteResult.RetryAfter,
            cancellationToken);

        if (snapshot.DevicesById.TryGetValue(resolvedDevice.DeviceId, out var remainingSource)
            && string.Equals(remainingSource.DeviceGroupId, sourceDeviceGroupId, StringComparison.OrdinalIgnoreCase))
        {
            return new PartnerCenterTransferAttemptResult
            {
                Snapshot = snapshot,
                Result = CreateTransitionItem(
                    resolvedDevice.DeviceId,
                    resolvedDevice.SerialNumber,
                    sourceDeviceGroupId,
                    targetDeviceGroupId,
                    "failed",
                    deleteVerificationFailedReason,
                    resolvedDevice.Identity,
                    deleteResult.Body)
            };
        }

        var addResult = await AddDeviceToGroupAsync(
            partnerCenterCustomerId,
            snapshot,
            targetDeviceGroupId,
            resolvedDevice.Request,
            allowCreateTargetGroup,
            cancellationToken);

        if (IsSuccessStatus(addResult.StatusCode))
        {
            snapshot = await WaitForSnapshotAsync(
                customer,
                refreshed => refreshed.MembershipIndex.Find(resolvedDevice.Identity.Mode, resolvedDevice.Identity.Key, targetDeviceGroupId)?.IsTargetGroupMatch == true,
                addResult.RetryAfter,
                cancellationToken);

            if (snapshot.MembershipIndex.Find(resolvedDevice.Identity.Mode, resolvedDevice.Identity.Key, targetDeviceGroupId)?.IsTargetGroupMatch == true)
            {
                return new PartnerCenterTransferAttemptResult
                {
                    Snapshot = snapshot,
                    Result = CreateTransitionItem(
                        resolvedDevice.DeviceId,
                        resolvedDevice.SerialNumber,
                        sourceDeviceGroupId,
                        targetDeviceGroupId,
                        successStatus,
                        successReason,
                        resolvedDevice.Identity)
                };
            }
        }

        var restore = await RestoreDeviceToGroupAsync(
            customer,
            partnerCenterCustomerId,
            snapshot,
            sourceDeviceGroupId,
            resolvedDevice,
            cancellationToken);

        return new PartnerCenterTransferAttemptResult
        {
            Snapshot = restore.Snapshot,
            Result = CreateTransitionItem(
                resolvedDevice.DeviceId,
                resolvedDevice.SerialNumber,
                sourceDeviceGroupId,
                targetDeviceGroupId,
                restore.Verified ? addFailedRollbackSucceededStatus : addFailedRollbackFailedStatus,
                restore.Verified ? addFailedRollbackSucceededReason : addFailedRollbackFailedReason,
                resolvedDevice.Identity,
                CombineProviderDetails(addResult.Body, restore.ProviderErrorRaw))
        };
    }

    private async Task<PartnerCenterWriteResult> AddDeviceToGroupAsync(
        string partnerCenterCustomerId,
        PartnerCenterDiscoverySnapshot snapshot,
        string targetDeviceGroupId,
        PartnerCenterDeviceRegistrationRequest request,
        bool allowCreateTargetGroup,
        CancellationToken cancellationToken)
    {
        if (allowCreateTargetGroup && !snapshot.DeviceGroupsById.ContainsKey(targetDeviceGroupId))
        {
            return await partnerCenterAdapter.CreateDeviceBatchAsync(
                partnerCenterCustomerId,
                targetDeviceGroupId,
                [request],
                cancellationToken);
        }

        return await partnerCenterAdapter.UploadDevicesToExistingBatchAsync(
            partnerCenterCustomerId,
            targetDeviceGroupId,
            [request],
            cancellationToken);
    }

    private async Task<PartnerCenterRestoreAttemptResult> RestoreDeviceToGroupAsync(
        Customer customer,
        string partnerCenterCustomerId,
        PartnerCenterDiscoverySnapshot snapshot,
        string targetDeviceGroupId,
        ResolvedPartnerCenterTransitionDevice resolvedDevice,
        CancellationToken cancellationToken)
    {
        var restoreResult = snapshot.DeviceGroupsById.ContainsKey(targetDeviceGroupId)
            ? await partnerCenterAdapter.UploadDevicesToExistingBatchAsync(
                partnerCenterCustomerId,
                targetDeviceGroupId,
                [resolvedDevice.Request],
                cancellationToken)
            : await partnerCenterAdapter.CreateDeviceBatchAsync(
                partnerCenterCustomerId,
                targetDeviceGroupId,
                [resolvedDevice.Request],
                cancellationToken);

        if (!IsSuccessStatus(restoreResult.StatusCode))
        {
            return new PartnerCenterRestoreAttemptResult
            {
                Snapshot = snapshot,
                Verified = false,
                ProviderErrorRaw = restoreResult.Body
            };
        }

        var restoredSnapshot = await WaitForSnapshotAsync(
            customer,
            refreshed => refreshed.MembershipIndex.Find(resolvedDevice.Identity.Mode, resolvedDevice.Identity.Key, targetDeviceGroupId)?.IsTargetGroupMatch == true,
            restoreResult.RetryAfter,
            cancellationToken);

        return new PartnerCenterRestoreAttemptResult
        {
            Snapshot = restoredSnapshot,
            Verified = restoredSnapshot.MembershipIndex.Find(resolvedDevice.Identity.Mode, resolvedDevice.Identity.Key, targetDeviceGroupId)?.IsTargetGroupMatch == true,
            ProviderErrorRaw = restoreResult.Body
        };
    }

    private async Task<PartnerCenterDiscoverySnapshot> GetDiscoverySnapshotAsync(Customer customer, CancellationToken cancellationToken)
    {
        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var batches = await partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken);
        var deviceGroupsById = batches.ToDictionary(batch => batch.Id, batch => string.IsNullOrWhiteSpace(batch.Name) ? batch.Id : batch.Name!, StringComparer.OrdinalIgnoreCase);
        var devicesById = new Dictionary<string, PartnerCenterSnapshotDevice>(StringComparer.OrdinalIgnoreCase);
        var devicesByGroup = new Dictionary<string, List<PartnerCenterSnapshotDevice>>(StringComparer.OrdinalIgnoreCase);
        var membershipIndex = new PartnerCenterMembershipIndex();

        foreach (var batch in batches)
        {
            var deviceGroupName = string.IsNullOrWhiteSpace(batch.Name) ? batch.Id : batch.Name!;
            var devices = await partnerCenterAdapter.GetBatchDevicesAsync(partnerCenterCustomerId, batch.Id, cancellationToken);
            foreach (var device in devices)
            {
                var snapshotDevice = new PartnerCenterSnapshotDevice
                {
                    DeviceId = device.Id,
                    DeviceGroupId = batch.Id,
                    DeviceGroupName = deviceGroupName,
                    Device = device
                };

                devicesById[device.Id] = snapshotDevice;
                if (!devicesByGroup.TryGetValue(batch.Id, out var groupedDevices))
                {
                    groupedDevices = [];
                    devicesByGroup[batch.Id] = groupedDevices;
                }

                groupedDevices.Add(snapshotDevice);

                var membership = new PartnerCenterDeviceMembershipMatch
                {
                    DeviceId = device.Id,
                    DeviceGroupId = batch.Id,
                    DeviceGroupName = deviceGroupName
                };

                if (!string.IsNullOrWhiteSpace(device.HardwareHash))
                {
                    membershipIndex.Add(IdentityMode.HardwareHash, device.HardwareHash, membership);
                }

                if (!string.IsNullOrWhiteSpace(device.ProductKey))
                {
                    membershipIndex.Add(IdentityMode.WindowsProductId, device.ProductKey, membership);
                }

                if (!string.IsNullOrWhiteSpace(device.SerialNumber)
                    && !string.IsNullOrWhiteSpace(device.OemManufacturerName)
                    && !string.IsNullOrWhiteSpace(device.ModelName))
                {
                    membershipIndex.Add(
                        IdentityMode.SerialManufacturerModel,
                        AutopilotRowValidationService.CreateTupleKey(device.SerialNumber, device.OemManufacturerName, device.ModelName),
                        membership);
                }
            }
        }

        return new PartnerCenterDiscoverySnapshot
        {
            DeviceGroupsById = deviceGroupsById,
            DevicesById = devicesById,
            DevicesByGroup = devicesByGroup.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<PartnerCenterSnapshotDevice>)entry.Value, StringComparer.OrdinalIgnoreCase),
            MembershipIndex = membershipIndex
        };
    }

    private async Task<PartnerCenterDiscoverySnapshot> WaitForSnapshotAsync(Customer customer, Func<PartnerCenterDiscoverySnapshot, bool> predicate, string? retryAfter, CancellationToken cancellationToken)
    {
        var snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
        if (predicate(snapshot))
        {
            return snapshot;
        }

        var delay = ParseRetryAfterDelay(retryAfter) ?? VerificationDelay;
        for (var attempt = 1; attempt < VerificationAttempts; attempt++)
        {
            await Task.Delay(delay, cancellationToken);
            snapshot = await GetDiscoverySnapshotAsync(customer, cancellationToken);
            if (predicate(snapshot))
            {
                return snapshot;
            }
        }

        return snapshot;
    }

    private async Task<ResolvedPartnerCenterTransitionDevice?> TryResolveTransitionDeviceAsync(Guid customerId, PartnerCenterSnapshotDevice sourceDevice, CancellationToken cancellationToken)
    {
        var directRequest = new PartnerCenterDeviceRegistrationInput
        {
            SerialNumber = NormalizeOptional(sourceDevice.Device.SerialNumber),
            WindowsProductId = NormalizeOptional(sourceDevice.Device.ProductKey),
            HardwareHash = NormalizeOptional(sourceDevice.Device.HardwareHash),
            Manufacturer = NormalizeOptional(sourceDevice.Device.OemManufacturerName),
            Model = NormalizeOptional(sourceDevice.Device.ModelName)
        };

        if (TryBuildResolvedTransitionDevice(sourceDevice, directRequest, out var directResolved))
        {
            return directResolved;
        }

        var historicalRequest = await TryResolveHistoricalRequestAsync(customerId, sourceDevice, cancellationToken);
        return TryBuildResolvedTransitionDevice(sourceDevice, historicalRequest, out var historicalResolved)
            ? historicalResolved
            : null;
    }

    private async Task<PartnerCenterDeviceRegistrationInput?> TryResolveHistoricalRequestAsync(Guid customerId, PartnerCenterSnapshotDevice sourceDevice, CancellationToken cancellationToken)
    {
        var serialNumber = NormalizeOptional(sourceDevice.Device.SerialNumber);
        var windowsProductId = NormalizeOptional(sourceDevice.Device.ProductKey);
        var hardwareHash = NormalizeOptional(sourceDevice.Device.HardwareHash);
        var manufacturer = NormalizeOptional(sourceDevice.Device.OemManufacturerName);
        var model = NormalizeOptional(sourceDevice.Device.ModelName);

        if (serialNumber is null && windowsProductId is null && hardwareHash is null)
        {
            return null;
        }

        var historicalRows = await (
            from device in dbContext.AutopilotDevices.AsNoTracking()
            join batch in dbContext.AutopilotBatches.Uploads().AsNoTracking() on device.BatchId equals batch.Id
            where batch.CustomerId == customerId && (device.ImportStatus == "submitted" || device.ImportStatus == "success")
            select new HistoricalAutopilotDeviceIdentity
            {
                SerialNumber = NormalizeOptional(device.Serial),
                WindowsProductId = NormalizeOptional(device.WindowsProductId),
                HardwareHash = NormalizeOptional(device.HardwareHash),
                Manufacturer = NormalizeOptional(device.Manufacturer),
                Model = NormalizeOptional(device.Model)
            }).ToListAsync(cancellationToken);

        var candidates = historicalRows
            .Where(row => MatchesKnownValue(row.SerialNumber, serialNumber))
            .Where(row => MatchesKnownValue(row.WindowsProductId, windowsProductId))
            .Where(row => MatchesKnownValue(row.HardwareHash, hardwareHash))
            .Where(row => MatchesKnownValue(row.Manufacturer, manufacturer))
            .Where(row => MatchesKnownValue(row.Model, model))
            .Select(row => new PartnerCenterDeviceRegistrationInput
            {
                SerialNumber = row.SerialNumber ?? serialNumber,
                WindowsProductId = row.WindowsProductId ?? windowsProductId,
                HardwareHash = row.HardwareHash ?? hardwareHash,
                Manufacturer = row.Manufacturer ?? manufacturer,
                Model = row.Model ?? model
            })
            .Where(CanBuildSafeRequest)
            .GroupBy(CreateRegistrationIdentityKey, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();

        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static bool TryBuildResolvedTransitionDevice(PartnerCenterSnapshotDevice sourceDevice, PartnerCenterDeviceRegistrationInput? request, out ResolvedPartnerCenterTransitionDevice resolvedDevice)
    {
        if (request is null || !CanBuildSafeRequest(request))
        {
            resolvedDevice = default!;
            return false;
        }

        var csvRow = new AutopilotCsvRow
        {
            RowNumber = 1,
            Serial = NormalizeExact(request.SerialNumber),
            WindowsProductId = NormalizeExact(request.WindowsProductId),
            HardwareHash = NormalizeExact(request.HardwareHash),
            Manufacturer = NormalizeExact(request.Manufacturer),
            Model = NormalizeExact(request.Model),
            GroupTag = null
        };

        var identity = AutopilotRowValidationService.DescribeIdentity(csvRow);
        if (identity.Mode == IdentityMode.None)
        {
            resolvedDevice = default!;
            return false;
        }

        resolvedDevice = new ResolvedPartnerCenterTransitionDevice
        {
            DeviceId = sourceDevice.DeviceId,
            SerialNumber = sourceDevice.Device.SerialNumber,
            Request = new PartnerCenterDeviceRegistrationRequest
            {
                SerialNumber = NormalizeOptional(request.SerialNumber),
                ProductKey = NormalizeOptional(request.WindowsProductId),
                HardwareHash = NormalizeOptional(request.HardwareHash),
                OemManufacturerName = NormalizeOptional(request.Manufacturer),
                ModelName = NormalizeOptional(request.Model)
            },
            Identity = identity
        };

        return true;
    }

    private static bool CanBuildSafeRequest(PartnerCenterDeviceRegistrationInput request)
    {
        if (!string.IsNullOrWhiteSpace(request.HardwareHash) || !string.IsNullOrWhiteSpace(request.WindowsProductId))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(request.SerialNumber)
            && !string.IsNullOrWhiteSpace(request.Manufacturer)
            && !string.IsNullOrWhiteSpace(request.Model);
    }

    private static string CreateRegistrationIdentityKey(PartnerCenterDeviceRegistrationInput request)
        => string.Join(
            "\u001F",
            NormalizeOptional(request.SerialNumber) ?? string.Empty,
            NormalizeOptional(request.WindowsProductId) ?? string.Empty,
            NormalizeOptional(request.HardwareHash) ?? string.Empty,
            NormalizeOptional(request.Manufacturer) ?? string.Empty,
            NormalizeOptional(request.Model) ?? string.Empty);

    private static bool MatchesKnownValue(string? candidate, string? expected)
        => expected is null || string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase);

    private static List<string> NormalizeDistinctDeviceIds(IReadOnlyList<string> deviceIds, int maxCount)
    {
        var normalized = deviceIds
            .Select(NormalizeOptional)
            .Where(static deviceId => deviceId is not null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", "Select at least one device.");
        }

        if (normalized.Count > maxCount)
        {
            throw new PartnerCenterDeviceGroupOperationException(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", $"You can move at most {maxCount} devices per request.");
        }

        return normalized;
    }

    private static TimeSpan? ParseRetryAfterDelay(string? retryAfter)
    {
        if (string.IsNullOrWhiteSpace(retryAfter))
        {
            return null;
        }

        if (int.TryParse(retryAfter, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var retryAt))
        {
            var delay = retryAt - DateTimeOffset.UtcNow;
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }

        return null;
    }

    private static PartnerCenterDeviceGroupTransitionResult BuildTransitionResult(
        Guid operationId,
        string sourceDeviceGroupId,
        string sourceDeviceGroupName,
        string targetDeviceGroupId,
        string targetDeviceGroupName,
        int requestedCount,
        IReadOnlyList<PartnerCenterDeviceGroupTransitionItemResult> results,
        IReadOnlyList<string> notes,
        PartnerCenterDiscoverySnapshot finalSnapshot)
    {
        var sourceDeviceGroupExists = finalSnapshot.DeviceGroupsById.ContainsKey(sourceDeviceGroupId);
        var sourceDeviceCount = finalSnapshot.GetDevicesForGroup(sourceDeviceGroupId).Count;
        var targetContainsAllExpectedDevices = results
            .Where(item => string.Equals(item.Status, "succeeded", StringComparison.OrdinalIgnoreCase)
                && item.Identity.Mode != IdentityMode.None)
            .All(item => finalSnapshot.MembershipIndex.Find(item.Identity.Mode, item.Identity.Key, targetDeviceGroupId)?.IsTargetGroupMatch == true);

        return new PartnerCenterDeviceGroupTransitionResult
        {
            OperationId = operationId,
            SourceDeviceGroupId = sourceDeviceGroupId,
            SourceDeviceGroupName = sourceDeviceGroupName,
            TargetDeviceGroupId = targetDeviceGroupId,
            TargetDeviceGroupName = targetDeviceGroupName,
            RequestedCount = requestedCount,
            SucceededCount = results.Count(item => string.Equals(item.Status, "succeeded", StringComparison.OrdinalIgnoreCase)),
            FailedCount = results.Count(item => IsFailureStatus(item.Status)),
            SkippedCount = results.Count(item => string.Equals(item.Status, "skipped", StringComparison.OrdinalIgnoreCase)),
            SourceDeviceGroupRemoved = !sourceDeviceGroupExists,
            SourceDeviceGroupEmpty = !sourceDeviceGroupExists || sourceDeviceCount == 0,
            TargetContainsAllExpectedDevices = targetContainsAllExpectedDevices,
            Results = results,
            Notes = notes
        };
    }

    private async Task WriteMoveAuditAsync(Guid customerId, Guid userId, PartnerCenterDeviceGroupTransitionResult result, CancellationToken cancellationToken)
    {
        await auditService.WriteAsync(
            customerId,
            userId,
            "autopilot.partner_center.devices.moved",
            "partner_center_device_group_move",
            result.OperationId,
            GetAuditResult(result),
            CreateTransitionAuditDetail(result),
            cancellationToken);

        if (HasRollbackActivity(result))
        {
            await auditService.WriteAsync(
                customerId,
                userId,
                "autopilot.partner_center.devices.move_rollback",
                "partner_center_device_group_move",
                result.OperationId,
                GetRollbackAuditResult(result),
                CreateTransitionAuditDetail(result),
                cancellationToken);
        }
    }

    private async Task WriteRenameAuditAsync(Guid customerId, Guid userId, PartnerCenterDeviceGroupTransitionResult result, CancellationToken cancellationToken)
    {
        await auditService.WriteAsync(
            customerId,
            userId,
            "autopilot.partner_center.device_group.renamed",
            "partner_center_device_group_rename",
            result.OperationId,
            GetAuditResult(result),
            CreateTransitionAuditDetail(result),
            cancellationToken);

        if (HasRollbackActivity(result))
        {
            await auditService.WriteAsync(
                customerId,
                userId,
                "autopilot.partner_center.device_group.rename_rollback",
                "partner_center_device_group_rename",
                result.OperationId,
                GetRollbackAuditResult(result),
                CreateTransitionAuditDetail(result),
                cancellationToken);
        }
    }

    private static object CreateTransitionAuditDetail(PartnerCenterDeviceGroupTransitionResult result)
        => new
        {
            sourceDeviceGroupId = result.SourceDeviceGroupId,
            targetDeviceGroupId = result.TargetDeviceGroupId,
            deviceCount = result.RequestedCount,
            succeeded = result.SucceededCount,
            failed = result.Results.Count(item => string.Equals(item.Status, "failed", StringComparison.OrdinalIgnoreCase)),
            rolledBack = result.Results.Count(item => string.Equals(item.Status, "rolled_back", StringComparison.OrdinalIgnoreCase)),
            rollbackFailed = result.Results.Count(item => string.Equals(item.Status, "rollback_failed", StringComparison.OrdinalIgnoreCase)),
            skipped = result.SkippedCount,
            sourceDeviceGroupRemoved = result.SourceDeviceGroupRemoved,
            sourceDeviceGroupEmpty = result.SourceDeviceGroupEmpty,
            targetContainsAllExpectedDevices = result.TargetContainsAllExpectedDevices,
            results = result.Results.Select(item => new
            {
                item.DeviceId,
                item.SerialNumber,
                item.SourceDeviceGroupId,
                item.TargetDeviceGroupId,
                item.Status,
                item.UserErrorReason,
                item.ProviderErrorRaw
            }).ToArray()
        };

    private static bool HasRollbackActivity(PartnerCenterDeviceGroupTransitionResult result)
        => result.Results.Any(item => string.Equals(item.Status, "rolled_back", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Status, "rollback_failed", StringComparison.OrdinalIgnoreCase));

    private static string GetAuditResult(PartnerCenterDeviceGroupTransitionResult result)
        => result.FailedCount == 0 ? "success" : result.SucceededCount > 0 || result.SkippedCount > 0 ? "partial" : "failure";

    private static string GetRollbackAuditResult(PartnerCenterDeviceGroupTransitionResult result)
        => result.Results.Any(item => string.Equals(item.Status, "rollback_failed", StringComparison.OrdinalIgnoreCase)) ? "failure" : "success";

    private static PartnerCenterDeviceGroupTransitionItemResult CreateTransitionItem(
        string deviceId,
        string? serialNumber,
        string sourceDeviceGroupId,
        string targetDeviceGroupId,
        string status,
        string userErrorReason,
        IdentityDescriptor? identity = null,
        string? providerErrorRaw = null)
        => new()
        {
            DeviceId = deviceId,
            SerialNumber = serialNumber,
            SourceDeviceGroupId = sourceDeviceGroupId,
            TargetDeviceGroupId = targetDeviceGroupId,
            Status = status,
            UserErrorReason = userErrorReason,
            Identity = identity ?? new IdentityDescriptor(IdentityMode.None, string.Empty, Array.Empty<string>()),
            ProviderErrorRaw = providerErrorRaw
        };

    private static bool IsFailureStatus(string status)
        => string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "rolled_back", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "rollback_failed", StringComparison.OrdinalIgnoreCase);

    private static bool IsIssueStatus(string status)
        => IsFailureStatus(status)
            || string.Equals(status, "skipped", StringComparison.OrdinalIgnoreCase);

    private static string? CombineProviderDetails(params string?[] values)
    {
        var parts = values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        return parts.Length == 0 ? null : string.Join("\n\n", parts);
    }
}

internal sealed class PartnerCenterDiscoverySnapshot
{
    public IReadOnlyDictionary<string, string> DeviceGroupsById { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, PartnerCenterSnapshotDevice> DevicesById { get; init; } = new Dictionary<string, PartnerCenterSnapshotDevice>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, IReadOnlyList<PartnerCenterSnapshotDevice>> DevicesByGroup { get; init; } = new Dictionary<string, IReadOnlyList<PartnerCenterSnapshotDevice>>(StringComparer.OrdinalIgnoreCase);
    public PartnerCenterMembershipIndex MembershipIndex { get; init; } = new();

    public IReadOnlyList<PartnerCenterSnapshotDevice> GetDevicesForGroup(string deviceGroupId)
        => DevicesByGroup.TryGetValue(deviceGroupId, out var devices) ? devices : Array.Empty<PartnerCenterSnapshotDevice>();
}

internal sealed class PartnerCenterSnapshotDevice
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public PartnerCenterBatchDeviceResult Device { get; init; } = new();
}

internal sealed class HistoricalAutopilotDeviceIdentity
{
    public string? SerialNumber { get; init; }
    public string? WindowsProductId { get; init; }
    public string? HardwareHash { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
}

internal sealed class ResolvedPartnerCenterTransitionDevice
{
    public string DeviceId { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public PartnerCenterDeviceRegistrationRequest Request { get; init; } = new();
    public IdentityDescriptor Identity { get; init; } = new(IdentityMode.None, string.Empty, Array.Empty<string>());
}

internal sealed class PartnerCenterTransferAttemptResult
{
    public PartnerCenterDiscoverySnapshot Snapshot { get; init; } = new();
    public PartnerCenterDeviceGroupTransitionItemResult Result { get; init; } = new();
}

internal sealed class PartnerCenterRestoreAttemptResult
{
    public PartnerCenterDiscoverySnapshot Snapshot { get; init; } = new();
    public bool Verified { get; init; }
    public string? ProviderErrorRaw { get; init; }
}

public sealed class PartnerCenterDeviceGroupRenamePreflightResult
{
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string SourceDeviceGroupName { get; init; } = string.Empty;
    public int DeviceCount { get; init; }
    public bool CanRename { get; init; }
    public string? BlockingMessage { get; init; }
}

public sealed class PartnerCenterDeviceGroupTransitionResult
{
    public Guid OperationId { get; init; }
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string SourceDeviceGroupName { get; init; } = string.Empty;
    public string TargetDeviceGroupId { get; init; } = string.Empty;
    public string TargetDeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public int SucceededCount { get; init; }
    public int FailedCount { get; init; }
    public int SkippedCount { get; init; }
    public bool SourceDeviceGroupRemoved { get; init; }
    public bool SourceDeviceGroupEmpty { get; init; }
    public bool TargetContainsAllExpectedDevices { get; init; }
    public IReadOnlyList<PartnerCenterDeviceGroupTransitionItemResult> Results { get; init; } = Array.Empty<PartnerCenterDeviceGroupTransitionItemResult>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed class PartnerCenterDeviceGroupTransitionItemResult
{
    public string DeviceId { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string TargetDeviceGroupId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string UserErrorReason { get; init; } = string.Empty;
    internal IdentityDescriptor Identity { get; init; } = new(IdentityMode.None, string.Empty, Array.Empty<string>());
    internal string? ProviderErrorRaw { get; init; }
}
