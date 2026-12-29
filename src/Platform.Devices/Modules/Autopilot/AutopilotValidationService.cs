using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public sealed class AutopilotValidationService(
    PlatformDbContext dbContext,
    IObjectStorageService objectStorageService,
    IAuditService auditService,
    IAutopilotRowValidationService rowValidationService) : IAutopilotValidationService
{
    public async Task ValidateBatchAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        var batch = await dbContext.AutopilotBatches.Uploads().FirstOrDefaultAsync(x => x.Id == batchId, cancellationToken);
        if (batch is null)
        {
            return;
        }

        batch.Status = AutopilotBatchStatuses.Validating;
        batch.UpdatedAt = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);

        await using var fileStream = await objectStorageService.OpenReadAsync(batch.StoragePath, cancellationToken);
        var rows = AutopilotCsvParser.Parse(fileStream);
        var validation = await rowValidationService.ValidateRowsAsync(
            batch.CustomerId,
            rows,
            includeHistoricalDuplicates: true,
            excludingBatchId: batch.Id,
            cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var devices = validation.Items.Select(item => new AutopilotDevice
        {
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            Serial = item.Row.Serial,
            Manufacturer = item.Row.Manufacturer,
            Model = item.Row.Model,
            WindowsProductId = string.IsNullOrWhiteSpace(item.Row.WindowsProductId) ? null : item.Row.WindowsProductId,
            HardwareHash = item.Row.HardwareHash,
            GroupTag = item.Row.GroupTag,
            ImportStatus = item.ImportStatus,
            UserErrorReason = item.UserErrorReason,
            ProviderErrorRaw = null,
            PollCount = 0,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();

        var existingDevices = await dbContext.AutopilotDevices.Where(x => x.BatchId == batch.Id).ToListAsync(cancellationToken);
        if (existingDevices.Count > 0)
        {
            dbContext.AutopilotDevices.RemoveRange(existingDevices);
        }

        dbContext.AutopilotDevices.AddRange(devices);

        batch.Total = validation.Total;
        batch.Succeeded = validation.Succeeded;
        batch.Failed = validation.Failed;
        batch.Status = validation.IsValid ? AutopilotBatchStatuses.Validated : AutopilotBatchStatuses.ValidationFailed;
        batch.UpdatedAt = DateTimeOffset.UtcNow;

        await dbContext.SaveChangesAsync(cancellationToken);

        await auditService.WriteAsync(
            batch.CustomerId,
            batch.UploadedBy,
            batch.Status == AutopilotBatchStatuses.Validated ? "autopilot.batch.validated" : "autopilot.batch.validation_failed",
            "AutopilotBatch",
            batch.Id,
            batch.Status == AutopilotBatchStatuses.Validated ? "success" : "failure",
            new { batchId = batch.Id, total = batch.Total, succeeded = batch.Succeeded, failed = batch.Failed },
            cancellationToken);
    }
}
