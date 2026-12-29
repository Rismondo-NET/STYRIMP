using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public sealed class AutopilotBatchService(
    PlatformDbContext dbContext,
    IObjectStorageService objectStorageService,
    IBackgroundJobClient backgroundJobClient,
    IAuditService auditService) : IAutopilotBatchService
{
    public async Task<AutopilotUploadResult> CreateBatchAsync(Guid customerId, AutopilotUploadFile file, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        if (file is null || file.Length == 0)
        {
            throw new AutopilotCsvValidationException("Please choose a CSV file to upload.");
        }

        if (!file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            throw new AutopilotCsvValidationException("The selected file must be a .csv file.");
        }

        if (file.Length > AutopilotValidationConstants.MaxUploadBytes)
        {
            throw new AutopilotCsvValidationException("The CSV file must be 10 MB or smaller.");
        }

        var memoryStream = file.Content;
        memoryStream.Position = 0;

        var parsedRows = AutopilotCsvParser.Parse(memoryStream);
        if (parsedRows.Count > AutopilotValidationConstants.MaxDeviceRows)
        {
            throw new AutopilotCsvValidationException("The CSV file can contain at most 5000 device rows.");
        }

        var now = DateTimeOffset.UtcNow;
        var batchId = Guid.NewGuid();
        var filename = Path.GetFileName(file.FileName);
        var storagePath = $"uploads/{customerId}/autopilot/{batchId}/{filename}";

        var batch = new AutopilotBatch
        {
            Id = batchId,
            CustomerId = customerId,
            UploadedBy = actor.UserId,
            Filename = filename,
            StoragePath = storagePath,
            Status = AutopilotBatchStatuses.Pending,
            Total = parsedRows.Count,
            Succeeded = 0,
            Failed = 0,
            CreatedAt = now,
            UpdatedAt = now
        };

        dbContext.AutopilotBatches.Add(batch);
        await dbContext.SaveChangesAsync(cancellationToken);

        await objectStorageService.UploadAsync(storagePath, memoryStream, file.ContentType, cancellationToken);

        await auditService.WriteAsync(
            customerId,
            actor.UserId,
            "autopilot.batch.created",
            "AutopilotBatch",
            batch.Id,
            "success",
            new { batchId = batch.Id, filename = batch.Filename, total = parsedRows.Count },
            cancellationToken);

        backgroundJobClient.Enqueue<ValidateAutopilotBatchJob>(job => job.RunAsync(batch.Id, CancellationToken.None));

        return new AutopilotUploadResult
        {
            BatchId = batch.Id,
            Status = batch.Status
        };
    }

    public async Task<AutopilotBatchDetail?> GetBatchAsync(Guid customerId, Guid batchId, CancellationToken cancellationToken = default)
    {
        return await dbContext.AutopilotBatches.Uploads()
            .AsNoTracking()
            .Where(batch => batch.Id == batchId && batch.CustomerId == customerId)
            .Select(batch => new AutopilotBatchDetail
            {
                BatchId = batch.Id,
                CustomerId = batch.CustomerId,
                Filename = batch.Filename,
                Status = batch.Status,
                Total = batch.Total,
                Succeeded = batch.Succeeded,
                Failed = batch.Failed,
                CreatedAt = batch.CreatedAt,
                UpdatedAt = batch.UpdatedAt
            })
            .FirstOrDefaultAsync(cancellationToken);
    }
}
