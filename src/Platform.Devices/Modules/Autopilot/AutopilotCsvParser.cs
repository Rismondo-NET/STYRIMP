using CsvHelper;
using CsvHelper.Configuration;
using System.Globalization;

namespace Platform.Devices.Modules.Autopilot;

internal static class AutopilotCsvParser
{
    private const string SerialHeader = "Device Serial Number";
    private const string WindowsProductIdHeader = "Windows Product ID";
    private const string HardwareHashHeader = "Hardware Hash";
    private const string ManufacturerHeader = "Manufacturer name";
    private const string ModelHeader = "Device model";
    private const string GroupTagHeader = "Group Tag";

    public static IReadOnlyList<AutopilotCsvRow> Parse(Stream stream)
    {
        stream.Position = 0;
        using var reader = new StreamReader(stream, leaveOpen: true);
        var configuration = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            PrepareHeaderForMatch = args => args.Header?.Trim() ?? string.Empty,
            IgnoreBlankLines = true,
            MissingFieldFound = null,
            HeaderValidated = null,
            BadDataFound = null
        };

        using var csv = new CsvReader(reader, configuration);
        if (!csv.Read() || !csv.ReadHeader() || csv.HeaderRecord is null)
        {
            throw new AutopilotCsvValidationException("The CSV file is empty or missing a header row.");
        }

        var headerLookup = csv.HeaderRecord
            .Where(static header => !string.IsNullOrWhiteSpace(header))
            .ToDictionary(header => header.Trim(), header => header, StringComparer.OrdinalIgnoreCase);

        var hasHardwareHash = headerLookup.ContainsKey(HardwareHashHeader);
        var hasWindowsProductId = headerLookup.ContainsKey(WindowsProductIdHeader);
        var hasSerialTuple = headerLookup.ContainsKey(SerialHeader)
            && headerLookup.ContainsKey(ManufacturerHeader)
            && headerLookup.ContainsKey(ModelHeader);

        if (!hasHardwareHash && !hasWindowsProductId && !hasSerialTuple)
        {
            throw new AutopilotCsvValidationException("Your file must include Hardware Hash, Windows Product ID, or Device Serial Number + Manufacturer name + Device model columns. Please check the template and re-upload.");
        }

        var rows = new List<AutopilotCsvRow>();
        while (csv.Read())
        {
            rows.Add(new AutopilotCsvRow
            {
                RowNumber = csv.Parser.Row,
                Serial = GetOptionalTrimmedField(csv, headerLookup, SerialHeader),
                WindowsProductId = GetOptionalTrimmedField(csv, headerLookup, WindowsProductIdHeader),
                HardwareHash = GetOptionalTrimmedField(csv, headerLookup, HardwareHashHeader),
                Manufacturer = GetOptionalExactField(csv, headerLookup, ManufacturerHeader),
                Model = GetOptionalExactField(csv, headerLookup, ModelHeader),
                GroupTag = NormalizeOptional(GetOptionalField(csv, headerLookup, GroupTagHeader))
            });
        }

        return rows;
    }

    private static string GetOptionalTrimmedField(CsvReader csv, IReadOnlyDictionary<string, string> headerLookup, string header)
        => NormalizeOptional(GetOptionalField(csv, headerLookup, header)) ?? string.Empty;

    private static string GetOptionalExactField(CsvReader csv, IReadOnlyDictionary<string, string> headerLookup, string header)
    {
        var value = GetOptionalField(csv, headerLookup, header) ?? string.Empty;
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value;
    }

    private static string? GetOptionalField(CsvReader csv, IReadOnlyDictionary<string, string> headerLookup, string header)
        => headerLookup.TryGetValue(header, out var matchedHeader)
            ? csv.GetField(matchedHeader)
            : null;

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
