using System.Net;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public sealed partial class DeviceOperationJob
{
    private const string CheckRegistration = "The move is unconfirmed. Check both Device Groups and the deployment profile in Partner Center before making another change.";
    private const string CheckProfile = "Registration was found, but the deployment profile is unconfirmed. Check the profile in Partner Center.";
    private const string CheckMissing = "At the last complete check this device was not registered in any Device Group.";
    private const string Stopped = "The move stopped at an earlier device. This device was left unchanged.";

    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    private async Task<DateTimeOffset?> MoveAsync(AutopilotBatch batch, Customer customer, AutopilotDevice[] rows, CancellationToken token)
    {
        var remaining = rows.Where(d => d.ImportStatus is "pending" or "submitted")
            .Select(d => (Device: d, State: MoveState.Read(d.GraphImportId!))).OrderBy(x => x.State.Row).ToArray();
        var (row, state) = remaining.First();
        // Old checkpoints did not distinguish a throttled DELETE from failed sign-in.
        // An attempt warrants a read and cautious guidance, never automatic registration.
        state.DeleteThrottled ??= state.Step == "pending" && state.WriteAttempts.GetValueOrDefault("pending") > 0;
        var destination = state.Restoring ? state.Source : state.Target;
        var creating = false;
        if (!CanAccess(customer, state.Provider) || !DeviceProviderWrites.AreEnabled(configuration))
        {
            return await FinishAsync(state.Step == "pending" && state.DeleteThrottled != true ? "failed" : "unconfirmed",
                "Device changes stopped because access or writes were disabled. Ask an administrator to check the registration and profile in Partner Center.");
        }
        if (state.Next > clock.Now) return state.Next;
        state.Next = null;

        if (state.Step is "registering" or "assigning")
            return await PollAsync();

        MoveInventory inventory;
        var started = clock.Now;
        try
        {
            var removals = rows.Where(d => d.ImportStatus == "success").Select(d => MoveState.Read(d.GraphImportId!))
                .Append(state).Where(s => s.Step != "pending" || s.DeleteThrottled == true)
                .ToLookup(s => s.Source, s => s.DeviceId, StringComparer.OrdinalIgnoreCase);
            inventory = await MoveInventory.LoadAsync(adapter, state.Provider, token, removals);
        }
        catch (ClientSecretException ex) when (state.Step != "pending" && !token.IsCancellationRequested)
        {
            // Nothing was read. Do not give up on a removed device while the credentials are being repaired.
            state.Next = DeviceOperations.NextRead(clock.Now, ex.RetryAfter);
            return await CheckpointAsync(state.Step);
        }
        catch (Exception ex) when (ReadFailure(ex, token))
        {
            row.ProviderErrorRaw = (ex as PartnerCenterApiException)?.ProviderErrorRaw;
            return await WaitAsync((ex as PartnerCenterApiException)?.RetryAfter);
        }
        var possible = inventory.Possible(row, state);
        state.LastInventoryEmpty = possible.Length == 0;
        switch (state.Step)
        {
            case "pending":
                // A pending intent or a 429 cannot establish who removed a missing device.
                // Report the absence before group checks and never register on that evidence.
                if (state.LastInventoryEmpty) return await FinishAsync("failed", CheckMissing);
                if (state.WriteAttempts.GetValueOrDefault("pending") >= DeviceOperations.Limit)
                    return await FinishAsync("failed", "Microsoft could not process the removal. The device is unchanged. Check access and try again later.");

                // This also gates pending rows from older releases and retries after a throttle.
                if (inventory.GroupConflict(state.Target, state.CreateTarget,
                    remaining.Select(r => new MoveSelection(r.State.DeviceId, r.State.Source))) is { } reason)
                    return await FinishAsync("failed", reason);

                // Recheck the whole plan before its first delete, then the current device
                // immediately before each further delete. Never downgrade a proven identity.
                var checking = batch.Failed + batch.Succeeded == 0 ? remaining : remaining[..1];
                var history = await DeviceMoveService.HistoryAsync(db, batch.CustomerId, inventory.Members
                    .Where(m => checking.Any(r => r.State.DeviceId == m.Device.Id)).Select(m => m.Device), token);
                if (checking.Any(item => inventory.Possible(item.Device, item.State) is not [var original] ||
                        original.Group != item.State.Source || original.Device.Id != item.State.DeviceId ||
                        !DeviceMoveService.StillValid(original.Device, item.Device, history)))
                    return await FinishAsync("failed", "The device, profile or Device Group changed. Refresh devices and review the move.");
                await IntentAsync("removing");
                return await SendAsync(() => adapter.DeleteDeviceAsync(state.Provider, state.Source, state.DeviceId, token));

            case "removing":
                // A 404 after throttling cannot prove which request removed the device.
                // Finish from this read without sending another DELETE or registration.
                if (state.RemovalNotFound)
                    return await FinishAsync("failed", "Microsoft could not find the device for removal. Check the source group in Partner Center.");
                // Includes restart after a delete intent, a lost response, and an acknowledged 204.
                if (possible.Length != 0) return await WaitAsync(null);
                return await CheckpointAsync("removed");

            case "removed":
            case "restoring":
                if (possible.Length != 0) return await FinishAsync("unconfirmed", CheckRegistration);
                // Without a time, an older version saved this retry.
                if (state.WriteAttempts.GetValueOrDefault(state.Step) > 0) state.SettleUntil ??= started + SettleTime;
                // Only a list read that began after the wait counts. A slow read can miss a late device.
                if (state.SettleUntil > started)
                {
                    var read = DeviceOperations.NextRead(clock.Now, null);
                    state.Next = read < state.SettleUntil || state.SettleUntil <= clock.Now ? read : state.SettleUntil;
                    return await CheckpointAsync(state.Step);
                }
                // Prefer a surviving source to creating a new target. Only a legacy move
                // already past removal can create once, with its intent saved before dispatch.
                creating = !inventory.Groups.Contains(destination);
                if (!state.Restoring && (creating
                    ? !state.CreateTarget || inventory.Groups.Contains(state.Source)
                    : state.CreateTarget && batch.Succeeded == 0))
                    return await RestoreAsync("The target Device Group changed.");
                if (creating)
                {
                    if (state.ExistingGroupsOnly || state.RecoveryCreate == true)
                        return await FinishAsync("restore_failed", "The original device group is no longer available.");
                    if (state.RecoveryCreate == null && state.WriteAttempts.GetValueOrDefault(state.Step) > 0)
                        return await FinishAsync("unconfirmed", CheckRegistration);
                    state.RecoveryCreate = true;
                }
                var registration = Registration(row);
                await IntentAsync("registration_sent");
                return await SendAsync(() => creating
                    ? adapter.CreateDeviceBatchAsync(state.Provider, destination, [registration], token)
                    : adapter.UploadDevicesToExistingBatchAsync(state.Provider, destination, [registration], token));

            case "registration_sent":
            case "checking_registration":
            case "profile_sent":
            case "checking_profile":
                // A crash between POST/PATCH and persisting Location leaves only the intent.
                // Reconcile visible state. Never issue another registration or competing restore.
                if (possible is not [var current] || current.Group != destination ||
                    state.RegisteredId != null && current.Device.Id != state.RegisteredId ||
                    !MoveInventory.Agrees(current.Device, row) ||
                    !(MoveInventory.Identifies(current.Device, row) || current.Device.Id == state.RegisteredId) ||
                    !current.Device.ProfileReadable) return await WaitAsync(null);

                if (current.Device.ProfileId == row.ProfileId)
                    return state.Restoring
                        ? await FinishAsync("restored", $"{state.Refusal} The original Device Group and profile were restored.")
                        : await FinishAsync("moved", null);
                if (state.Step is "profile_sent" or "checking_profile" || row.ProfileId == null)
                    return await WaitAsync(null);
                state.RegisteredId = current.Device.Id;
                await IntentAsync("profile_sent");
                return await SendAsync(() => adapter.AssignDeviceProfileAsync(state.Provider, current.Device.Id, row.ProfileId, token));

            default:
                return await FinishAsync("unconfirmed", CheckRegistration);
        }

        async Task IntentAsync(string step)
        {
            // Count a write before sending it. The original check and its retry share
            // the same counter, even when a worker restarts between them.
            var check = CheckBeforeWrite(step);
            state.WriteAttempts[check] = state.WriteAttempts.GetValueOrDefault(check) + 1;
            row.ImportStatus = "submitted";
            row.PollCount = 0;
            state.Path = null;
            await CheckpointAsync(step);
        }

        string CheckBeforeWrite(string intent) => intent switch
        {
            "removing" => "pending",
            "registration_sent" => state.Restoring ? "restoring" : "removed",
            "profile_sent" => "checking_registration",
            _ => throw new InvalidDataException("Unknown device write intent.")
        };

        async Task<DateTimeOffset?> UnsentAsync(string? retryAfter, bool throttled = false)
        {
            var check = CheckBeforeWrite(state.Step);
            if (throttled && state.Step == "removing") state.DeleteThrottled = true;
            if (throttled && state.Step == "registration_sent" && creating)
                return await WaitAsync(retryAfter); // A dispatched recovery create is read-only from here.
            if (creating) state.RecoveryCreate = false;
            // A throttled registration can still have been processed, and the list can lag behind.
            // Watch it for a while before sending another. Repeating a removal or a profile changes nothing.
            if (state.Step == "registration_sent") state.SettleUntil = clock.Now + SettleTime;
            if (state.WriteAttempts[check] >= DeviceOperations.Limit)
            {
                state.Step = check;
                if (check != "pending")
                    return await FinishAsync("unconfirmed", check == "checking_registration" ? CheckProfile : CheckRegistration);
                // Even the last throttled DELETE may have applied. Check once more before closing.
            }

            state.Next = DeviceOperations.NextRead(clock.Now, retryAfter);
            return await CheckpointAsync(check);
        }

        async Task<DateTimeOffset?> SendAsync(Func<Task<PartnerCenterWriteResult>> send)
        {
            PartnerCenterWriteResult response;
            try
            {
                response = await send();
            }
            catch (ClientSecretException ex) when (!token.IsCancellationRequested)
            {
                // A credential read or revision change cannot have sent a device request.
                // Release the reserved attempt even if it was the last one.
                var check = CheckBeforeWrite(state.Step);
                state.WriteAttempts[check]--;
                if (creating) state.RecoveryCreate = false;
                state.Next = DeviceOperations.NextRead(clock.Now, ex.RetryAfter);
                return await CheckpointAsync(check);
            }
            catch (PartnerCenterAuthorizationException ex) when (!token.IsCancellationRequested)
            {
                // On writes this exception is only raised during token acquisition.
                // A refusal from the device endpoint is returned as an HTTP result.
                return await UnsentAsync(ex.RetryAfter);
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return await UnsentAsync(ex.RetryAfter, throttled: true);
            }
            catch (Exception ex) when (ReadFailure(ex, token))
            {
                row.ProviderErrorRaw = (ex as PartnerCenterApiException)?.ProviderErrorRaw;
                return await WaitAsync((ex as PartnerCenterApiException)?.RetryAfter);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return await UnsentAsync(response.RetryAfter, throttled: true);
            if (response.RetryAfter != null) state.Next = DeviceOperations.NextRead(clock.Now, response.RetryAfter);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                row.ProviderErrorRaw = response.Body;
                if (state.Step == "removing" && state.DeleteThrottled == true && response.StatusCode == HttpStatusCode.NotFound)
                {
                    state.RemovalNotFound = true;
                    return await CheckpointAsync("removing");
                }
                return state.Step switch
                {
                    "removing" => await FinishAsync("failed", "Microsoft refused to remove the device. Check the source Device Group."),
                    "profile_sent" => await FinishAsync("unconfirmed", CheckProfile),
                    _ => await RestoreAsync(DeviceOperations.Rejection(null))
                };
            }

            if (state.Step == "removing") return await CheckpointAsync("removing");
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                state.Path = PartnerCenterAdapter.JobPath(state.Provider, response.Location);
                if (state.Path == null) return await FinishAsync("unconfirmed", CheckRegistration);
                state.Next ??= DeviceOperations.NextRead(clock.Now, null);
                return await CheckpointAsync(state.Step == "profile_sent" ? "assigning" : "registering");
            }

            // Includes an immediate answer, 5xx or timeout. Verify by reading only.
            return await CheckpointAsync(state.Step);
        }

        async Task<DateTimeOffset?> PollAsync()
        {
            var profile = state.Step == "assigning";
            if (row.PollCount >= DeviceOperations.Limit || state.Path == null)
                return await FinishAsync("unconfirmed", profile ? CheckProfile : CheckRegistration);
            row.PollCount++;
            await db.SaveChangesAsync(token);
            PartnerCenterJobResult? job = null;
            string? retryAfter;
            try
            {
                job = await adapter.GetBatchJobStatusAsync(state.Provider, state.Path, token);
                retryAfter = job.RetryAfter;
            }
            catch (ClientSecretException ex) when (!token.IsCancellationRequested)
            {
                // Nothing was sent. Give the reserved attempt back and continue after the repair.
                row.PollCount--;
                state.Next = DeviceOperations.NextRead(clock.Now, ex.RetryAfter);
                return await CheckpointAsync(state.Step);
            }
            catch (Exception ex) when (ReadFailure(ex, token))
            {
                retryAfter = (ex as PartnerCenterApiException)?.RetryAfter;
                row.ProviderErrorRaw = (ex as PartnerCenterApiException)?.ProviderErrorRaw;
            }
            if (job?.Finished != true)
            {
                if (row.PollCount == DeviceOperations.Limit)
                    return await FinishAsync("unconfirmed", profile ? CheckProfile : CheckRegistration);
                state.Next = DeviceOperations.NextRead(clock.Now, retryAfter);
                return await CheckpointAsync(state.Step);
            }
            if (job.Devices is not [var device] || Contradicts(row, device)
                || profile && device.DeviceId != null && device.DeviceId != state.RegisteredId)
                return await FinishAsync("unconfirmed", CheckRegistration);
            if (retryAfter != null) state.Next = DeviceOperations.NextRead(clock.Now, retryAfter);
            if (device.Status == "finished_with_errors")
            {
                row.ProviderErrorRaw = device.Raw;
                return profile ? await FinishAsync("unconfirmed", CheckProfile) : await RestoreAsync(DeviceOperations.Rejection(device.ErrorCode));
            }
            if (device.Status != "finished") return await FinishAsync("unconfirmed", CheckRegistration);
            if (!profile) state.RegisteredId = device.DeviceId;
            return await CheckpointAsync(profile ? "checking_profile" : "checking_registration");
        }

        async Task<DateTimeOffset?> RestoreAsync(string reason)
        {
            if (state.Restoring)
                return await FinishAsync("restore_failed", "Microsoft refused to restore the device.");
            state.Restoring = true;
            state.Refusal = reason;
            state.RegisteredId = null;
            state.Path = null;
            state.Step = "restoring";
            state.Checks = 0;
            SaveState(row, state);
            await audit.WriteAsync(batch.CustomerId, batch.UploadedBy, "autopilot.move.restore_requested", "AutopilotMove",
                batch.Id, "success", new { state.Row, state.DeviceId, state.Source }, token);
            return state.Next ?? clock.Now;
        }

        async Task<DateTimeOffset?> WaitAsync(string? retryAfter)
        {
            if (++state.Checks >= DeviceOperations.Limit)
            {
                if (state.Step == "pending" && state.DeleteThrottled != true)
                    return await FinishAsync("failed", "The inventory could not be checked. No removal was sent. Refresh devices and try again.");
                return await FinishAsync("unconfirmed", state.Step is "profile_sent" or "checking_profile" ? CheckProfile : CheckRegistration);
            }
            state.Next = DeviceOperations.NextRead(clock.Now, retryAfter);
            return await CheckpointAsync(state.Step);
        }

        async Task<DateTimeOffset> CheckpointAsync(string step)
        {
            if (step != state.Step) state.Checks = 0;
            state.Step = step;
            SaveState(row, state);
            await db.SaveChangesAsync(token);
            return state.Next ?? clock.Now;
        }

        void SaveState(AutopilotDevice device, MoveState progress)
        {
            device.GraphImportId = progress.Encode();
            device.UpdatedAt = batch.UpdatedAt = clock.Now;
        }

        async Task<DateTimeOffset?> FinishAsync(string outcome, string? message)
        {
            if (outcome is "restore_failed" or "unconfirmed" || outcome == "failed" && state.LastInventoryEmpty)
            {
                if (state.LastInventoryEmpty && outcome != "restore_failed") message = CheckMissing;
                message += $" The original device group was “{state.Source}”. Check all groups and pending requests in Partner Center. " +
                    "Wait for any pending request to finish. Only register the device again if it is still missing, then verify its deployment profile.";
            }
            var skipped = outcome == "restored"
                ? $"The move for the device in row {state.Row} was refused. The device was restored. No later devices were changed. Start a new move without that device."
                : Stopped;
            // Commit the outcome, all skipped rows and their audits atomically. A restart
            // cannot advance to the next device between an unsafe result and a stop.
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var stop = outcome != "moved";
            foreach (var (device, progress) in remaining.Take(stop ? remaining.Length : 1))
            {
                progress.Step = device == row ? outcome : "skipped";
                device.UserErrorReason = device == row ? message : skipped;
                device.ImportStatus = progress.Step == "moved" ? "success" : "failed";
                if (device.ImportStatus == "success") batch.Succeeded++;
                else batch.Failed++;
                SaveState(device, progress);
                await audit.WriteAsync(batch.CustomerId, batch.UploadedBy, "autopilot.move.device_result", "AutopilotMove",
                    batch.Id, device.ImportStatus == "success" ? "success" : "failure",
                    new { progress.Row, progress.DeviceId, progress.Source, progress.Target, progress.Step, progress.Restoring }, token);
            }
            if (state.Restoring)
                await audit.WriteAsync(batch.CustomerId, batch.UploadedBy, "autopilot.move.restore_result", "AutopilotMove",
                    batch.Id, outcome == "restored" ? "success" : "failure", new { state.Row, state.DeviceId, outcome }, token);
            if (batch.Succeeded + batch.Failed == batch.Total)
                batch.Status = batch.Failed == 0 ? "completed" : "failed";
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            return batch.Status == "importing" ? clock.Now : null;
        }
    }

    private static PartnerCenterDeviceRegistrationRequest Registration(AutopilotDevice row) =>
        row.HardwareHash.Length > 0 ? new() { HardwareHash = row.HardwareHash } :
        row.WindowsProductId != null ? new() { ProductKey = row.WindowsProductId } :
        new() { SerialNumber = row.Serial, ModelName = row.Model, OemManufacturerName = row.Manufacturer };
}
