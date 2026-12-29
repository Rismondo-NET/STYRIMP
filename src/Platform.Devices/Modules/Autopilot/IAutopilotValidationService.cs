namespace Platform.Devices.Modules.Autopilot;

public interface IAutopilotValidationService
{
    Task ValidateBatchAsync(Guid batchId, CancellationToken cancellationToken = default);
}
