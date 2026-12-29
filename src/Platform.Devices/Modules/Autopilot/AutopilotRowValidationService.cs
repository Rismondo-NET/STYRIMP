using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;

namespace Platform.Devices.Modules.Autopilot;

public interface IAutopilotRowValidationService
{
    Task<AutopilotRowValidationResult> ValidateRowsAsync(
        Guid customerId,
        IReadOnlyList<AutopilotCsvRow> rows,
        bool includeHistoricalDuplicates = true,
        Guid? excludingBatchId = null,
        CancellationToken cancellationToken = default);
}

public sealed class AutopilotRowValidationService(PlatformDbContext dbContext) : IAutopilotRowValidationService
{
    public async Task<AutopilotRowValidationResult> ValidateRowsAsync(
        Guid customerId,
        IReadOnlyList<AutopilotCsvRow> rows,
        bool includeHistoricalDuplicates = true,
        Guid? excludingBatchId = null,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> priorHardwareHashes;
        HashSet<string> priorWindowsProductIds;
        HashSet<string> priorTupleKeys;

        if (includeHistoricalDuplicates)
        {
            var priorDevices = await dbContext.AutopilotDevices
                .AsNoTracking()
                .Join(
                    dbContext.AutopilotBatches.Uploads().AsNoTracking(),
                    device => device.BatchId,
                    priorBatch => priorBatch.Id,
                    (device, priorBatch) => new { device, priorBatch })
                .Where(x => x.priorBatch.CustomerId == customerId && (!excludingBatchId.HasValue || x.device.BatchId != excludingBatchId.Value))
                .Select(x => new
                {
                    x.device.HardwareHash,
                    x.device.WindowsProductId,
                    x.device.Serial,
                    x.device.Manufacturer,
                    x.device.Model
                })
                .ToListAsync(cancellationToken);

            priorHardwareHashes = new HashSet<string>(
                priorDevices.Where(static x => !string.IsNullOrWhiteSpace(x.HardwareHash)).Select(x => x.HardwareHash),
                StringComparer.Ordinal);

            priorWindowsProductIds = new HashSet<string>(
                priorDevices.Where(static x => !string.IsNullOrWhiteSpace(x.WindowsProductId)).Select(x => x.WindowsProductId!),
                StringComparer.OrdinalIgnoreCase);

            priorTupleKeys = new HashSet<string>(
                priorDevices
                    .Where(static x => !string.IsNullOrWhiteSpace(x.Serial) && !string.IsNullOrWhiteSpace(x.Manufacturer) && !string.IsNullOrWhiteSpace(x.Model))
                    .Select(x => CreateTupleKey(x.Serial, x.Manufacturer, x.Model)),
                StringComparer.Ordinal);
        }
        else
        {
            priorHardwareHashes = new HashSet<string>(StringComparer.Ordinal);
            priorWindowsProductIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            priorTupleKeys = new HashSet<string>(StringComparer.Ordinal);
        }

        var descriptors = rows.Select(DescribeIdentity).ToList();

        // A hardware hash is Base64, so upper and lower case are different values.
        var hardwareHashCounts = descriptors
            .Where(static x => x.Mode == IdentityMode.HardwareHash)
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var windowsProductIdCounts = descriptors
            .Where(static x => x.Mode == IdentityMode.WindowsProductId)
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var tupleCounts = descriptors
            .Where(static x => x.Mode == IdentityMode.SerialManufacturerModel)
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var items = new List<ValidatedAutopilotRow>(rows.Count);

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var descriptor = descriptors[index];
            var errors = new List<string>(descriptor.Errors);

            switch (descriptor.Mode)
            {
                case IdentityMode.HardwareHash:
                    if (hardwareHashCounts.TryGetValue(descriptor.Key, out var hardwareHashDuplicateCount) && hardwareHashDuplicateCount > 1)
                    {
                        errors.Add("This Hardware Hash is duplicated within this upload.");
                    }

                    if (priorHardwareHashes.Contains(descriptor.Key))
                    {
                        errors.Add("A device with this Hardware Hash is already registered in a previous batch for this customer.");
                    }

                    break;

                case IdentityMode.WindowsProductId:
                    if (windowsProductIdCounts.TryGetValue(descriptor.Key, out var windowsProductIdDuplicateCount) && windowsProductIdDuplicateCount > 1)
                    {
                        errors.Add("This Windows Product ID is duplicated within this upload.");
                    }

                    if (priorWindowsProductIds.Contains(descriptor.Key))
                    {
                        errors.Add("A device with this Windows Product ID is already registered in a previous batch for this customer.");
                    }

                    break;

                case IdentityMode.SerialManufacturerModel:
                    if (tupleCounts.TryGetValue(descriptor.Key, out var tupleDuplicateCount) && tupleDuplicateCount > 1)
                    {
                        errors.Add($"Device Serial Number {row.Serial} with Manufacturer name {row.Manufacturer} and Device model {row.Model} is duplicated within this upload.");
                    }

                    if (priorTupleKeys.Contains(descriptor.Key))
                    {
                        errors.Add($"Device Serial Number {row.Serial} with Manufacturer name {row.Manufacturer} and Device model {row.Model} is already registered in a previous batch for this customer.");
                    }

                    break;
            }

            items.Add(new ValidatedAutopilotRow
            {
                Row = row,
                ImportStatus = errors.Count == 0 ? "pending" : "failed",
                UserErrorReason = errors.Count == 0 ? null : string.Join(" ", errors),
                FailureCode = errors.Count == 0 ? null : "VALIDATION_FAILED"
            });
        }

        return new AutopilotRowValidationResult
        {
            Items = items,
            Total = items.Count,
            Succeeded = items.Count(static item => item.UserErrorReason is null),
            Failed = items.Count(static item => item.UserErrorReason is not null)
        };
    }

    internal static IdentityDescriptor DescribeIdentity(AutopilotCsvRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.HardwareHash))
        {
            return new IdentityDescriptor(IdentityMode.HardwareHash, row.HardwareHash, []);
        }

        if (!string.IsNullOrWhiteSpace(row.WindowsProductId))
        {
            return new IdentityDescriptor(IdentityMode.WindowsProductId, row.WindowsProductId, []);
        }

        var hasSerial = !string.IsNullOrWhiteSpace(row.Serial);
        var hasManufacturer = !string.IsNullOrWhiteSpace(row.Manufacturer);
        var hasModel = !string.IsNullOrWhiteSpace(row.Model);

        if (hasSerial || hasManufacturer || hasModel)
        {
            if (hasSerial && hasManufacturer && hasModel)
            {
                return new IdentityDescriptor(
                    IdentityMode.SerialManufacturerModel,
                    CreateTupleKey(row.Serial, row.Manufacturer, row.Model),
                    []);
            }

            return new IdentityDescriptor(
                IdentityMode.None,
                string.Empty,
                ["To identify a device by serial number, include Device Serial Number, Manufacturer name, and Device model."]);
        }

        return new IdentityDescriptor(
            IdentityMode.None,
            string.Empty,
            ["Each row must include Hardware Hash, Windows Product ID, or Device Serial Number + Manufacturer name + Device model."]);
    }

    internal static string CreateTupleKey(string serial, string manufacturer, string model)
        => string.Join("\u001F", serial, manufacturer, model);
}

public sealed class AutopilotRowValidationResult
{
    public IReadOnlyList<ValidatedAutopilotRow> Items { get; init; } = Array.Empty<ValidatedAutopilotRow>();
    public int Total { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public bool IsValid => Failed == 0;
}

public sealed class ValidatedAutopilotRow
{
    public AutopilotCsvRow Row { get; init; } = new();
    public string ImportStatus { get; set; } = "pending";
    public string? UserErrorReason { get; set; }
    public string? FailureCode { get; set; }
}

internal sealed record IdentityDescriptor(IdentityMode Mode, string Key, IReadOnlyList<string> Errors);

internal enum IdentityMode
{
    None,
    HardwareHash,
    WindowsProductId,
    SerialManufacturerModel
}
