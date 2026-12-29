using System.Text;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed class AutopilotCsvParserTests
{
    [Fact]
    public void Parses_hardware_hash_only_file()
    {
        var rows = Parse("Hardware Hash\n  HASH-1  \n");

        var row = Assert.Single(rows);
        Assert.Equal("HASH-1", row.HardwareHash);
        Assert.Equal(string.Empty, row.WindowsProductId);
        Assert.Equal(string.Empty, row.Serial);
        Assert.Equal(string.Empty, row.Manufacturer);
        Assert.Equal(string.Empty, row.Model);
        Assert.Null(row.GroupTag);
    }

    [Fact]
    public void Parses_windows_product_id_only_file()
    {
        var row = Assert.Single(Parse("Windows Product ID\nPID-1\n"));

        Assert.Equal("PID-1", row.WindowsProductId);
        Assert.Equal(string.Empty, row.HardwareHash);
    }

    [Fact]
    public void Parses_serial_manufacturer_model_file()
    {
        var row = Assert.Single(Parse("Device Serial Number,Manufacturer name,Device model\nSN-1,Contoso,Laptop 7\n"));

        Assert.Equal("SN-1", row.Serial);
        Assert.Equal("Contoso", row.Manufacturer);
        Assert.Equal("Laptop 7", row.Model);
        Assert.Equal(string.Empty, row.HardwareHash);
    }

    [Fact]
    public void Parses_legacy_five_column_template_with_group_tag()
    {
        var csv = "Device Serial Number,Windows Product ID,Hardware Hash,Manufacturer name,Device model,Group Tag\n"
            + "SN-1,PID-1,HASH-1,Contoso,Laptop 7,  Sales  \n";

        var row = Assert.Single(Parse(csv));

        Assert.Equal("SN-1", row.Serial);
        Assert.Equal("PID-1", row.WindowsProductId);
        Assert.Equal("HASH-1", row.HardwareHash);
        Assert.Equal("Sales", row.GroupTag);
    }

    [Fact]
    public void Header_matching_ignores_case_and_surrounding_whitespace()
    {
        var row = Assert.Single(Parse(" hardware hash ,group tag\nHASH-1,\n"));

        Assert.Equal("HASH-1", row.HardwareHash);
        Assert.Null(row.GroupTag);
    }

    [Theory]
    [InlineData("Device Serial Number,Manufacturer name\nSN-1,Contoso\n")]
    [InlineData("Group Tag\nSales\n")]
    [InlineData("")]
    public void Rejects_files_without_a_complete_identity_mode(string csv)
    {
        Assert.Throws<AutopilotCsvValidationException>(() => Parse(csv));
    }

    [Fact]
    public void Skips_blank_lines()
    {
        var rows = Parse("Hardware Hash\nHASH-1\n\nHASH-2\n");

        Assert.Equal(["HASH-1", "HASH-2"], rows.Select(row => row.HardwareHash));
    }

    private static IReadOnlyList<AutopilotCsvRow> Parse(string csv)
        => AutopilotCsvParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(csv)));
}
