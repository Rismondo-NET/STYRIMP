using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class AzureCostImport(PlatformDbContext db, IAuditService audit)
{
    private readonly record struct Key(Guid Customer, Guid Subscription, DateOnly Day, string Service);
    private static readonly string[] Required = ["CustomerId", "EntitlementId", "ChargeStartDate", "UsageDate",
        "BillingCurrency", "BillingPreTaxTotal"];
    private static readonly string[] Dates = ["M/d/yyyy", "yyyy-MM-dd", "M/d/yyyy'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    // Collapse repeated meters in bounded batches. PostgreSQL combines batches before the
    // single conversion to numeric(28,12), retaining sub-cent credits throughout the import.
    private static void Read(Stream input, AzureCostUpload upload, Dictionary<Guid, Guid> tenants,
        NpgsqlConnection connection, CancellationToken token)
    {
        var row = 1;
        var unknown = new HashSet<Guid>();
        var batch = new Dictionary<Key, (string Name, decimal Amount)>();
        void Flush()
        {
            using var copy = connection.BeginBinaryImport("COPY usage_batch FROM STDIN (FORMAT BINARY)");
            foreach (var (key, value) in batch)
            {
                copy.StartRow();
                copy.Write(key.Customer);
                copy.Write(key.Subscription);
                copy.Write(key.Day);
                copy.Write(key.Service);
                copy.Write(value.Name);
                copy.Write(value.Amount);
            }
            copy.Complete();
            batch.Clear();
        }
        try
        {
            using var archive = upload.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? PriceListReader.OpenArchive(input) : null;
            var entry = archive?.Entries.Single();
            using var expanded = entry?.Open();
            using var bounded = new PriceListReader.CsvStream(expanded ?? input, entry?.Length ?? input.Length, entry?.Crc32);
            using var reader = new StreamReader(bounded, new UTF8Encoding(true, true), false, 32768);
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                DetectColumnCountChanges = true, MaxFieldSize = 65536, ExceptionMessagesContainRawData = false
            });
            if (!csv.Read() || !csv.ReadHeader()) throw new BillingError("Row 1 needs a CSV header.");
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (index, header) in csv.HeaderRecord!.Index())
                if (index >= 128 || !columns.TryAdd(header.Trim(), index))
                    throw new BillingError("Row 1 has duplicate columns or more than 128 columns. Use the original export.");
            foreach (var key in Required)
                if (!columns.ContainsKey(key)) throw new BillingError($"Row 1 is missing {key}. Use the daily rated usage export.");
            if (!columns.ContainsKey("MeterCategory") && !columns.ContainsKey("SkuName"))
                throw new BillingError("Row 1 needs MeterCategory or SkuName. Use the daily rated usage export.");

            BillingError Invalid(string key) => new($"Row {row} has an invalid {key}. Check the export and try again.");
            string Field(string key)
            {
                var value = columns.TryGetValue(key, out var i) ? csv.GetField(i)?.Trim() ?? "" : "";
                return value.Length > 400 || value.Any(char.IsControl) ? throw Invalid(key) : value;
            }
            Guid Id(string key) => Guid.TryParse(Field(key), out var id) && id != Guid.Empty ? id : throw Invalid(key);
            DateOnly Date(string key) => DateTime.TryParseExact(Field(key), Dates, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var date) ? DateOnly.FromDateTime(date) : throw Invalid(key);

            while (true)
            {
                token.ThrowIfCancellationRequested();
                row = csv.Parser.RawRow + 1;
                if (!csv.Read()) break;
                row = csv.Parser.RawRow;
                // Reading every field finds broken quotes in unused columns. They could hide the lines that follow.
                _ = csv.Parser.Record;
                if (++upload.RowCount > PriceListReader.MaxRows) throw new BillingError($"Row {row} exceeds the 750,000 line limit.");
                var start = Date("ChargeStartDate");
                var month = new DateOnly(start.Year, start.Month, 1);
                var day = Date("UsageDate");
                var billed = Field("InvoiceNumber") != "";
                if (upload.RowCount == 1) { upload.Month = month; upload.Billed = billed; }
                if (upload.Month != month) throw new BillingError($"Row {row} starts in another month. Export one billing month.");
                if (upload.Billed != billed) throw new BillingError($"Row {row} mixes billed and open usage. Export one state.");
                if (!upload.Currency.Equals(Field("BillingCurrency"), StringComparison.OrdinalIgnoreCase))
                    throw new BillingError($"Row {row} needs the partner billing currency ({upload.Currency}). Check billing settings.");
                if (day > upload.DataThrough) upload.DataThrough = day;
                var text = Field("BillingPreTaxTotal");
                if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var amount) || amount is <= -1e16m or >= 1e16m)
                    throw Invalid("BillingPreTaxTotal");
                var tenant = Id("CustomerId");
                var subscription = Id("EntitlementId");
                var service = Field("MeterCategory");
                if (service == "") service = Field("SkuName");
                if (service == "") throw Invalid("MeterCategory or SkuName");
                var name = Field("EntitlementDescription");
                if (!tenants.TryGetValue(tenant, out var customer)) { unknown.Add(tenant); continue; }
                var key = new Key(customer, subscription, day, service);
                batch.TryGetValue(key, out var prior);
                batch[key] = (name == "" ? prior.Name ?? "" : name, prior.Amount + amount);
                if (batch.Count == 4096) Flush();
            }
            if (upload.RowCount == 0) throw new BillingError("The usage file has no rows. Choose a complete export.");
            upload.UnmatchedCustomers = unknown.Count;
            if (batch.Count > 0) Flush();
        }
        catch (CsvHelperException) { throw new BillingError($"Check the commas, quotes and column count near row {row}."); }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
        { throw new BillingError($"Check the file size and UTF-8 encoding near row {row}. Export it again."); }
    }

    private Task LockAsync(CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("SELECT 1 FROM billing_settings WHERE id = 1 FOR UPDATE", token);

    internal async Task<Guid> UploadAsync(Stream input, string name, Guid actor, CancellationToken token)
    {
        if (!PriceListReader.ValidName(name)) throw new BillingError("Choose a CSV or ZIP with a plain file name up to 200 characters.");
        await using var buffer = new FileBufferingReadStream(input, 65536, PriceListReader.MaxFile, Path.GetTempPath);
        string digest;
        try { digest = Convert.ToHexString(await SHA256.HashDataAsync(buffer, token)); }
        catch (IOException) { throw new BillingError("Check that the file is complete and no larger than 96 MB.", 413); }
        buffer.Position = 0;
        var upload = new AzureCostUpload
        {
            Currency = await db.BillingSettings.Select(x => x.Currency).SingleAsync(token),
            FileName = name, UploadedBy = actor, Sha256 = digest, Active = true
        };
        var customers = await db.Customers.Select(x => new { x.Id, x.TenantId }).ToListAsync(token);
        var tenants = customers.Where(x => Guid.TryParse(x.TenantId, out _)).ToDictionary(x => Guid.Parse(x.TenantId), x => x.Id);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE usage_batch (customer_id uuid, subscription_id uuid, day date, service text,
                name text, amount numeric) ON COMMIT DROP
            """, token);
        Read(buffer, upload, tenants, (NpgsqlConnection)db.Database.GetDbConnection(), token);
        await LockAsync(token);
        var previous = db.AzureCostUploads.Where(x => x.Month == upload.Month);
        if (!await db.BillingSettings.AnyAsync(x => x.Currency == upload.Currency, token) ||
            await previous.AnyAsync(x => x.Currency != upload.Currency, token))
            throw new BillingError("The billing currency changed. Check the existing month and billing settings.", 409);
        if (await previous.AnyAsync(x => x.Sha256 == digest, token))
            throw new BillingError("This file is already uploaded. To read it again, for example after adding a customer, delete that upload first.", 409);
        await previous.Where(x => !x.Active).ExecuteDeleteAsync(token);
        await previous.ExecuteUpdateAsync(s => s.SetProperty(x => x.Active, false), token);
        db.AzureCostUploads.Add(upload);
        await db.SaveChangesAsync(token);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO azure_costs (upload_id, customer_id, azure_subscription_id, usage_date, service, subscription_name, cost)
                SELECT {upload.Id}, customer_id, subscription_id, day, service, max(name), sum(amount)
                FROM usage_batch GROUP BY customer_id, subscription_id, day, service
                """, token);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.NumericValueOutOfRange)
        {
            throw new BillingError("A daily service total exceeds the supported range. Check the export.");
        }
        await audit.WriteAsync(null, actor, "billing.azure_usage.uploaded", "azure_usage", upload.Id, "success",
            new { upload.Month, upload.RowCount, upload.UnmatchedCustomers }, token);
        await tx.CommitAsync(token);
        return upload.Id;
    }

    internal async Task ChangeAsync(Guid id, bool delete, Guid actor, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await LockAsync(token);
        var upload = await db.AzureCostUploads.SingleOrDefaultAsync(x => x.Id == id, token)
            ?? throw new BillingError("Upload not found. Reload Azure usage.", 404);
        var other = await db.AzureCostUploads.SingleOrDefaultAsync(x => x.Month == upload.Month && x.Id != id, token);
        if (delete) db.Remove(upload);
        else if (upload.Active || other == null) throw new BillingError("Choose the previous upload. Reload Azure usage.", 409);
        else other.Active = false;
        await db.SaveChangesAsync(token);
        if (!delete) upload.Active = true;
        else if (upload.Active && other != null)
        {
            other.Active = true;
            await AuditAsync(other, actor, false, token);
        }
        await AuditAsync(upload, actor, delete, token);
        await tx.CommitAsync(token);
    }

    private Task AuditAsync(AzureCostUpload upload, Guid actor, bool delete, CancellationToken token) =>
        audit.WriteAsync(null, actor, delete ? "billing.azure_usage.deleted" : "billing.azure_usage.activated", "azure_usage", upload.Id, "success",
            new { upload.Month, upload.RowCount, upload.UnmatchedCustomers }, token);
}
