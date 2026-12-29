namespace Platform.Devices.Modules.Autopilot;

public sealed class ValidateAutopilotBatchJob(IAutopilotValidationService validationService)
{
    public Task RunAsync(Guid batchId, CancellationToken cancellationToken = default)
        => validationService.ValidateBatchAsync(batchId, cancellationToken);
}
