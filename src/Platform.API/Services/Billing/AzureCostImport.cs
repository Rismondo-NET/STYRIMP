using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Billing;

internal sealed class AzureCostImport(PlatformDbContext db)
{
    private static readonly string[] Dates = ["M/d/yyyy", "yyyy-MM-dd", "M/d/yyyy'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    // GZipStream alone can return EOF for a truncated member. Verify both footer fields.
    private static void Read(Stream part, Action<ReadOnlyMemory<byte>> accept, CancellationToken token)
    {
        part.Seek(-8, SeekOrigin.End);
        Span<byte> footer = stackalloc byte[8];
        part.ReadExactly(footer);
        part.Position = 0;
        using var gzip = new GZipStream(part, CompressionMode.Decompress, true);
        var buffer = new byte[65536];
        var line = new byte[256 * 1024];
        int offset = 0, bytes = 0;
        uint crc = uint.MaxValue;
        int n;
        while ((n = gzip.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if ((bytes += n) > PriceListReader.MaxExpanded) throw new InvalidDataException();
            foreach (var b in buffer.AsSpan(0, n))
            {
                crc = PriceListReader.CsvStream.CrcTable[(byte)(crc ^ b)] ^ crc >> 8;
                if (b == 10)
                {
                    accept(line.AsMemory(0, offset));
                    offset = 0;
                }
                else if (offset >= line.Length) throw new InvalidDataException();
                else line[offset++] = b;
            }
        }
        if (offset > 0) accept(line.AsMemory(0, offset));
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != ~crc ||
            BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != bytes) throw new InvalidDataException();
    }

    private static void Parse(IEnumerable<Stream> parts, AzureCostSnapshot snapshot, Dictionary<Guid, Guid> tenants,
        NpgsqlConnection connection, CancellationToken token)
    {
        var unknown = new HashSet<Guid>();
        using var copy = connection.BeginBinaryImport("COPY usage_batch FROM STDIN (FORMAT BINARY)");
        foreach (var part in parts)
        {
            Read(part, line =>
            {
                if (++snapshot.RowCount > PriceListReader.MaxRows) throw new InvalidDataException();
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                string Field(string key)
                {
                    if (!doc.RootElement.TryGetProperty(key, out var item) || item.ValueKind == JsonValueKind.Null) return "";
                    var value = item.ValueKind == JsonValueKind.Number ? item.GetRawText() : item.GetString()!.Trim();
                    return value.Length > 400 || value.Any(char.IsControl) ? throw new InvalidDataException() : value;
                }
                Guid Id(string key) => Guid.TryParse(Field(key), out var id) && id != Guid.Empty ? id : throw new InvalidDataException();
                DateOnly Date(string key) => DateTime.TryParseExact(Field(key), Dates, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var date) ? DateOnly.FromDateTime(date) : throw new InvalidDataException();
                var start = Date("ChargeStartDate");
                var month = new DateOnly(start.Year, start.Month, 1);
                var day = Date("UsageDate");
                if (snapshot.RowCount == 1) snapshot.Month = month;
                if (snapshot.Month != month || snapshot.Currency != Field("BillingCurrency") || Field("InvoiceNumber") != "")
                    throw new InvalidDataException();
                if (day > snapshot.DataThrough) snapshot.DataThrough = day;
                var text = Field("BillingPreTaxTotal");
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) ||
                    amount is <= -1e16m or >= 1e16m) throw new InvalidDataException();
                var tenant = Id("CustomerId");
                var subscription = Id("EntitlementId");
                var service = Field("MeterCategory");
                if (service == "") service = Field("SkuName");
                if (service == "") throw new InvalidDataException();
                var name = Field("EntitlementDescription");
                if (!tenants.TryGetValue(tenant, out var customer)) { unknown.Add(tenant); return; }
                copy.StartRow();
                copy.Write(customer);
                copy.Write(subscription);
                copy.Write(day);
                copy.Write(service);
                copy.Write(name);
                // Sum the original decimals in PostgreSQL before rounding to the column scale.
                copy.Write(text);
            }, token);
        }
        copy.Complete();
        snapshot.UnmatchedCustomers = unknown.Count;
    }

    internal async Task Publish(IEnumerable<Stream> parts, string period, string currency, int generation, CancellationToken token)
    {
        var snapshot = new AzureCostSnapshot { Currency = currency };
        var customers = await db.Customers.Select(x => new { x.Id, x.TenantId }).ToListAsync(token);
        var tenants = customers.Where(x => Guid.TryParse(x.TenantId, out _)).ToDictionary(x => Guid.Parse(x.TenantId), x => x.Id);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE usage_batch (customer_id uuid, subscription_id uuid, day date, service text,
                name text, amount text) ON COMMIT DROP
            """, token);
        Parse(parts, snapshot, tenants, (NpgsqlConnection)db.Database.GetDbConnection(), token);
        await AzureCostJob.Lock(db, token);
        await AzureCostJob.Check(db, generation, token);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM billing_settings WHERE id = 1 FOR UPDATE", token);
        if (!await db.BillingSettings.AnyAsync(x => x.Currency == currency, token)) throw new SyncProblem("currency");
        var month = snapshot.RowCount == 0 ? Regions.Month.AddMonths(period == "last" ? -1 : 0) : snapshot.Month;
        var prior = await db.AzureCostSnapshots.SingleOrDefaultAsync(x => x.Month == month, token);
        if (snapshot.RowCount == 0 || prior != null && (snapshot.DataThrough < prior.DataThrough ||
            period == "last" && snapshot.RowCount < prior.RowCount))
        {
            if (prior != null) prior.KeptEarlierData = true;
        }
        else
        {
            if (prior != null)
            {
                if (prior.Currency != currency) throw new SyncProblem("currency");
                db.Remove(prior);
                await db.SaveChangesAsync(token);
            }
            snapshot.SyncedAt = DateTimeOffset.UtcNow;
            db.AzureCostSnapshots.Add(snapshot);
            await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO azure_costs (snapshot_id, customer_id, azure_subscription_id, usage_date, service, subscription_name, cost)
                SELECT {snapshot.Id}, customer_id, subscription_id, day, service, max(name), sum(amount::numeric)
                FROM usage_batch GROUP BY customer_id, subscription_id, day, service
                """, token);
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }
}
