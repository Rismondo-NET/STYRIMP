using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed class AutopilotRowValidationTests
{
    [Theory]
    [InlineData("T0GabcD=", "T0GabcD=", 2)]
    [InlineData("T0GabcD=", "T0GABCD=", 0)]
    public async Task Hardware_hashes_are_compared_with_their_case(string first, string second, int failed)
    {
        // Rows are compared with each other only, so no database is used.
        var service = new AutopilotRowValidationService(null!);
        var result = await service.ValidateRowsAsync(
            Guid.NewGuid(),
            [new AutopilotCsvRow { HardwareHash = first }, new AutopilotCsvRow { HardwareHash = second }],
            includeHistoricalDuplicates: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(failed, result.Failed);
    }
}
