using Platform.Core.Models;

namespace Platform.Devices.Modules.Autopilot;

public interface IAutopilotBatchService
{
    Task<AutopilotUploadResult> CreateBatchAsync(Guid customerId, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<AutopilotBatchDetail?> GetBatchAsync(Guid customerId, Guid batchId, CancellationToken cancellationToken = default);
}
