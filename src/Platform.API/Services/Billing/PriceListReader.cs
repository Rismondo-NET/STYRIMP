using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Platform.Core.Entities;

namespace Platform.API.Services.Billing;

internal sealed class BillingError(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

internal static class PriceListReader
{
    internal const int MaxFile = 96 * 1024 * 1024;
    internal const int MaxExpanded = 256 * 1024 * 1024;
    internal const int MaxRows = 750_000;

    private static readonly string[] Required = ["ProductId", "SkuId", "TermDuration", "BillingPlan",
        "Market", "Currency", "UnitPrice", "EffectiveStartDate", "EffectiveEndDate", "ERP Price"];

    private static readonly string[] TimestampFormats =
    [
        "M/d/yyyy h:mm:ss tt", "M/d/yyyy H:mm", "M/d/yyyy H:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"
    ];

    public static bool ValidName(string name) =>
        name.Length is > 4 and <= 200 && !name.Any(char.IsControl) &&
        name.IndexOfAny(['/', '\\', ':']) < 0 && !name.StartsWith('.') &&
        Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".csv";

    internal static async Task VerifyAsync(Stream input, PriceListUpload upload, CancellationToken token)
    {
        if (input.Length > MaxFile || Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != upload.Sha256)
            throw new BillingError("The saved file has changed. Upload the price list again.");
        input.Position = 0;
    }

    internal readonly record struct CatalogText(string ProductTitle, string SkuTitle, string Description, string Tags);

    public static int Read(Stream input, PriceListUpload upload, Action<PriceListItem> accept, CancellationToken token) =>
        Read(input, upload, (item, _) => accept(item), token, includeText: false);

    internal static int Read(Stream input, PriceListUpload upload, Action<PriceListItem, CatalogText> accept,
        CancellationToken token, bool includeText = true)
    {
        if (!ValidName(upload.FileName) || input.Length is <= 0 or > MaxFile)
            throw new BillingError("Choose a non-empty CSV or ZIP up to 96 MB.");

        var row = 1;
        try
        {
            using var archive = upload.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? OpenArchive(input) : null;
            var entry = archive?.Entries.Single();
            using var expanded = entry?.Open();
            using var bounded = new CsvStream(expanded ?? input, entry?.Length ?? input.Length, entry?.Crc32);
            // Consume only a UTF-8 byte order mark, before parsing even a quoted first header.
            using var reader = new StreamReader(bounded, new UTF8Encoding(true, true), false, 32768);
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                DetectColumnCountChanges = true, MaxFieldSize = 65536, ExceptionMessagesContainRawData = false
            });
            if (!csv.Read() || !csv.ReadHeader()) throw new BillingError("Row 1 needs a CSV header.");
            var headers = csv.HeaderRecord!.Select(x => x.TrimStart('\uFEFF').Trim()).ToArray();
            if (headers.Length > 128) throw new BillingError("Row 1 has more than 128 columns.");
            var positions = new Dictionary<string, int>();
            foreach (var key in Required.Concat(["PricingTierRangeMin", "PricingTierRangeMax", "Segment"]))
            {
                var indices = headers.Index().Where(h => h.Item.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (indices.Length > 1) throw new BillingError($"Row 1 repeats {key}. Use the original export.");
                if (indices.Length == 1) positions[key] = indices[0].Index;
            }
            var missing = Required.Except(positions.Keys).ToArray();
            if (missing.Length != 0) throw new BillingError($"Row 1 is missing {string.Join(", ", missing)}. Choose a comma-separated New Commerce list.");

            // Optional display fields never affect acceptance of a price list.
            if (includeText)
            {
                foreach (var key in new[] { "ProductTitle", "SkuTitle", "SkuDescription", "Tags" })
                {
                    var index = Array.FindIndex(headers, h => h.Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0) positions[key] = index;
                }
            }
            string Text(string key) => positions.TryGetValue(key, out var index) ? csv.GetField(index)?.Trim() ?? "" : "";

            string Field(string key, bool optional = false)
            {
                var value = Text(key);
                if ((!optional && value.Length == 0) || value.Length > 100 || value.Any(char.IsControl))
                    throw Invalid(key);
                return value;
            }
            BillingError Invalid(string key) => new($"Row {row} has an invalid {key}. Check the export and try again.");
            decimal? Money(string key, bool optional = false)
            {
                var text = Field(key, optional);
                if (optional && text == "") return null;
                if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                    || amount >= 1_000_000_000_000m || decimal.Round(amount, 8) != amount) throw Invalid(key);
                return amount;
            }
            int? Tier(string key)
            {
                var text = Field(key, true);
                if (text == "") return null;
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) throw Invalid(key);
                return value;
            }
            DateOnly? Date(string key, bool optional = false)
            {
                var text = Field(key, optional);
                if (optional && text == "") return null;
                if (DateOnly.TryParseExact(text, new[] { "yyyy-MM-dd", "M/d/yyyy", "yyyyMMdd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
                if (DateTimeOffset.TryParseExact(text, TimestampFormats, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp))
                    return DateOnly.FromDateTime(timestamp.UtcDateTime);
                throw Invalid(key);
            }

            var count = 0;
            while (true)
            {
                row++;
                if (!csv.Read()) break;
                token.ThrowIfCancellationRequested();
                if (++count > MaxRows) throw new BillingError($"Row {row} exceeds the 750,000 row limit.");
                if (!Field("Market").Equals(upload.Market, StringComparison.OrdinalIgnoreCase))
                    throw new BillingError($"Row {row} is for another country. Choose the {upload.Market} price list.");
                var currency = Field("Currency").ToUpperInvariant();
                if (currency.Length != 3 || !currency.All(char.IsAsciiLetter)) throw Invalid("Currency");
                var start = Date("EffectiveStartDate")!.Value;
                var end = Date("EffectiveEndDate", true);
                if (end < start) throw Invalid("EffectiveEndDate");
                var min = Tier("PricingTierRangeMin");
                var max = Tier("PricingTierRangeMax");
                if (max < min) throw Invalid("PricingTierRangeMax");
                accept(new PriceListItem
                {
                    UploadId = upload.Id, RowNumber = row, Market = upload.Market,
                    ProductId = Field("ProductId").ToUpperInvariant(), SkuId = Pricing.Sku(Field("SkuId")),
                    TermDuration = Field("TermDuration", true).ToUpperInvariant(),
                    BillingPlan = Pricing.Plan(Field("BillingPlan", true)),
                    Segment = positions.ContainsKey("Segment") ? Field("Segment", true).ToUpperInvariant() : "COMMERCIAL",
                    Currency = currency, UnitPrice = Money("UnitPrice")!.Value, ErpPrice = Money("ERP Price", true),
                    EffectiveStart = start, EffectiveEnd = end, TierMin = min, TierMax = max
                }, includeText ? new(Text("ProductTitle"), Text("SkuTitle"), Text("SkuDescription"), Text("Tags")) : default);
            }
            if (count == 0) throw new BillingError("The price list has no products. Choose a complete export.");
            return count;
        }
        catch (DecoderFallbackException) { throw new BillingError($"Near row {row}, the file is not valid UTF-8. Export a UTF-8 CSV."); }
        catch (CsvHelperException) { throw new BillingError($"Check the commas, quotes and column count near row {row}."); }
        catch (InvalidDataException) { throw new BillingError($"The file is damaged or exceeds a size limit near row {row}. Export it again."); }
    }

    private static ZipArchive OpenArchive(Stream file)
    {
        // Bound central-directory work before ZipArchive allocates an object for every entry.
        if (file.Length < 22) throw new InvalidDataException();
        var tail = new byte[Math.Min(file.Length, 65557)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        var index = tail.AsSpan().LastIndexOf("PK\x05\x06"u8);
        if (index < 0 || index + 22 > tail.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(index + 10)) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index + 12)) > 65536 ||
            (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index + 16)) +
                BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index + 12)) != file.Length - tail.Length + index)
            throw new BillingError("Choose a ZIP containing exactly one CSV.");
        file.Position = 0;
        var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            if (archive.Entries is not [var entry] || !ValidName(entry.FullName) ||
                !entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || entry.IsEncrypted ||
                entry.Length is <= 0 or > MaxExpanded || entry.Length > entry.CompressedLength * 250)
                throw new BillingError("Use one unencrypted CSV in the ZIP root, up to 256 MB expanded and a 250:1 compression ratio.");
            return archive;
        }
        catch { archive.Dispose(); throw; }
    }

    // Also enforce actual bytes and record size. An attacker can lie in the ZIP directory,
    // or supply millions of delimiters without ever exceeding a field limit.
    internal sealed class CsvStream(Stream inner, long expected, uint? checksum) : Stream
    {
        internal static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(i =>
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) == 0 ? value >> 1 : 0xEDB88320 ^ value >> 1;
            return value;
        })];
        // ZipArchive reads an entry without comparing its checksum.
        private uint crc = uint.MaxValue;
        private long bytes;
        private int record;
        private bool quoted;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            bytes += n;
            if (bytes > expected || bytes > MaxExpanded || (n == 0 && (bytes != expected || checksum is { } sum && sum != ~crc))) throw new InvalidDataException();
            foreach (var b in buffer.AsSpan(offset, n))
            {
                crc = CrcTable[(byte)(crc ^ b)] ^ crc >> 8;
                if (b == 0 || ++record > 256 * 1024) throw new InvalidDataException();
                if (b == '"') quoted = !quoted;
                if (!quoted && b is 10 or 13) record = 0;
            }
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => expected;
        public override long Position { get => bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
