using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

public sealed class PriceListImport(PlatformDbContext db, IObjectStorageService storage, IAuditService audit,
    ILogger<PriceListImport> logger, LicenseCatalog catalog)
{
    internal static string Key(Guid id) => $"uploads/billing/{id:N}/source";

    // A small prefix stays in memory. The remainder spools to a temporary file, removed on disposal.
    internal async Task<PriceListUpload> StageAsync(Stream stream, string market, DateOnly month, string? fileName,
        Guid? userId, CancellationToken token)
    {
        if (!Regions.Countries.ContainsKey(market) || month.Day != 1)
            throw new BillingError("Choose a country and list month.");
        if (fileName != null && !PriceListReader.ValidName(fileName))
            throw new BillingError("Choose a CSV or ZIP with a plain file name up to 200 characters.");

        // A list restored while this file is still arriving is the newer decision.
        var started = DateTimeOffset.UtcNow;
        await using var buffer = new FileBufferingReadStream(stream, 65536, PriceListReader.MaxFile, Path.GetTempPath);
        string digest;
        try { digest = Convert.ToHexString(await SHA256.HashDataAsync(buffer, token)); }
        catch (IOException) { throw new BillingError("Could not read the file. Check that it is complete and no larger than 96 MB.", 413); }
        if (buffer.Length < 4) throw new BillingError("The price list is empty or incomplete. Choose another file.");
        buffer.Position = 0;
        var signature = new byte[4];
        await buffer.ReadExactlyAsync(signature, token);
        buffer.Position = 0;
        var extension = signature.AsSpan().SequenceEqual("PK\x03\x04"u8) ? "zip" : "csv";
        var upload = new PriceListUpload
        {
            Market = market, Month = month, FileName = fileName ?? $"{market}-{month:yyyyMM}.{extension}",
            Sha256 = digest, UploadedAt = started, UploadedBy = userId, Automatic = fileName == null
        };
        if (upload.Automatic)
        {
            var same = await db.PriceListUploads.SingleOrDefaultAsync(x => x.Market == market && x.Month == month &&
                x.Active && x.Sha256 == digest, token);
            if (same != null)
            {
                same.LastCheckedAt = DateTimeOffset.UtcNow;
                await AuditAsync(same, "checked", token);
                return same;
            }
        }
        await storage.UploadAsync(Key(upload.Id), buffer, "application/octet-stream", token);
        db.PriceListUploads.Add(upload);
        await AuditAsync(upload, "received", token);
        return upload;
    }

    public async Task RunAsync(Guid id, CancellationToken token)
    {
        var count = 0;
        PriceListUpload upload;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM price_list_uploads WHERE id = {id} FOR UPDATE", token);
            db.ChangeTracker.Clear();
            upload = await db.PriceListUploads.SingleAsync(x => x.Id == id, token);
            if (upload.Status != "pending") return;
            await using var input = await storage.OpenReadAsync(Key(id), token);
            await PriceListReader.VerifyAsync(input, upload, token);

            var currencies = new HashSet<string>();
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            using (var copy = connection.BeginBinaryImport("""
                COPY price_list_items (upload_id, row_number, market, product_id, sku_id, term_duration,
                  billing_plan, segment, currency, effective_start, effective_end, unit_price, erp_price, tier_min, tier_max)
                FROM STDIN (FORMAT BINARY)
                """))
            {
                PriceListReader.Read(input, upload, item =>
                {
                    copy.StartRow();
                    copy.Write(item.UploadId); copy.Write(item.RowNumber); copy.Write(item.Market);
                    copy.Write(item.ProductId); copy.Write(item.SkuId); copy.Write(item.TermDuration);
                    copy.Write(item.BillingPlan); copy.Write(item.Segment); copy.Write(item.Currency);
                    copy.Write(item.EffectiveStart); copy.Write(item.EffectiveEnd, NpgsqlDbType.Date);
                    copy.Write(item.UnitPrice); copy.Write(item.ErpPrice, NpgsqlDbType.Numeric);
                    copy.Write(item.TierMin, NpgsqlDbType.Integer); copy.Write(item.TierMax, NpgsqlDbType.Integer);
                    count++;
                    currencies.Add(item.Currency);
                }, token);
                copy.Complete();
            }

            // Serialize publication, including first publication when no prior upload row exists.
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM billing_settings WHERE id = 1 FOR UPDATE", token);
            var prior = await db.PriceListUploads.Where(x => x.Active && x.Market == upload.Market && x.Month <= upload.Month)
                .OrderByDescending(x => x.Month).FirstOrDefaultAsync(token);
            if (prior?.Month == upload.Month && (prior.UploadedAt > upload.UploadedAt ||
                await db.AuditEvents.AnyAsync(e => e.TargetId == prior.Id && e.CreatedAt > upload.UploadedAt &&
                    (e.Action == "billing.price_list.restored" || e.Action == "billing.price_list.confirmed"), token)))
                throw new BillingError("Another list was published after this upload started. Check the active list.");
            upload.RowCount = count;
            upload.Status = "completed";
            if (upload.Automatic)
            {
                if (prior != null && count * 2 < prior.RowCount)
                    throw new BillingError("The download has fewer than half the previous rows. Check the export before uploading manually.");
                var required = await Regions.InUseAsync(db, token);
                if (required.Any(r => r.Market == upload.Market && !currencies.Contains(r.Currency)))
                    throw new BillingError("The download lacks a required currency. Check the export before uploading manually.");
                upload.LastCheckedAt = DateTimeOffset.UtcNow;
            }
            else if (prior?.Month == upload.Month)
            {
                // A valid but incomplete manual import stays inactive. Keep the parsed rows for review.
                upload.UserErrorReason = await WarningAsync(prior, count, currencies, token);
                if (upload.UserErrorReason != null)
                {
                    await AuditAsync(upload, "review", token, prior);
                    await tx.CommitAsync(token);
                    return;
                }
            }
            if (prior?.Month == upload.Month)
            {
                prior.Active = false;
                await db.SaveChangesAsync(token);
            }
            upload.Active = true;
            await AuditAsync(upload, "published", token, prior);
            await tx.CommitAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (ex is not BillingError)
                logger.LogError("Price list upload {UploadId} failed ({ExceptionType})", id, ex.GetType().Name);
            await FailAsync(id, ex is BillingError error ? error.Message :
                "Could not import this list. Check the CSV or ZIP and try again.", count, token);
            return;
        }

        // Publication is complete and the transaction is closed. A shop read can always retry this work.
        try { await catalog.RowsAsync(upload, token); }
        catch (Exception ex)
        {
            logger.LogWarning("Could not prepare catalogue for upload {Id} ({Type})", id, ex.GetType().Name);
        }
    }

    private async Task<string?> WarningAsync(PriceListUpload active, int count, HashSet<string> currencies, CancellationToken token)
    {
        var before = await db.PriceListItems.Where(i => i.UploadId == active.Id)
            .Select(i => i.Currency).Distinct().ToListAsync(token);
        var missing = before.Except(currencies).Order().ToArray();
        var warnings = new List<string>();
        if (count * 2 < active.RowCount) warnings.Add($"This list has fewer than half the rows ({count} of {active.RowCount}).");
        if (missing.Length > 0) warnings.Add($"Missing currencies include {string.Join(", ", missing)}.");
        return warnings.Count == 0 ? null : string.Join(" ", warnings);
    }

    private async Task<(PriceListUpload Candidate, PriceListUpload Active)> ReplacementAsync(Guid id, CancellationToken token)
    {
        var candidate = await db.PriceListUploads.SingleOrDefaultAsync(x => x.Id == id, token)
            ?? throw new BillingError("Price list not found. Reload recent imports.", 404);
        if (candidate.Status != "completed" || candidate.Active || candidate.RowCount == 0)
            throw new BillingError("Choose a completed, inactive price list.", 409);
        var active = await db.PriceListUploads.SingleOrDefaultAsync(x =>
            x.Active && x.Month == candidate.Month && x.Market == candidate.Market, token)
            ?? throw new BillingError("There is no active list for this country and month. Reload recent imports.", 409);
        return (candidate, active);
    }

    internal async Task<object> ReviewAsync(Guid id, CancellationToken token)
    {
        var (candidate, active) = await ReplacementAsync(id, token);
        var currencies = await db.PriceListItems.Where(i => i.UploadId == id)
            .Select(i => i.Currency).Distinct().ToListAsync(token);
        var warning = await WarningAsync(active, candidate.RowCount, currencies.ToHashSet(), token);
        return new { activeId = active.Id, activeFile = active.FileName, activeRows = active.RowCount, warning };
    }

    internal async Task ActivateAsync(Guid id, Guid activeId, Guid actor, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Share the publication lock with both automatic and manual imports. Never replace a different list.
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM billing_settings WHERE id = 1 FOR UPDATE", token);
        var (candidate, active) = await ReplacementAsync(id, token);
        if (active.Id != activeId)
            throw new BillingError("The active list has changed. Review the replacement again.", 409);
        var confirming = candidate.UserErrorReason != null;
        active.Active = false;
        await db.SaveChangesAsync(token);
        candidate.Active = true;
        candidate.UserErrorReason = null;
        await AuditAsync(candidate, confirming ? "confirmed" : "restored", token, active, actor);
        await tx.CommitAsync(token);
    }

    internal async Task FailAsync(Guid id, string message, int count, CancellationToken token)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM price_list_uploads WHERE id = {id} FOR UPDATE", token);
        var upload = await db.PriceListUploads.SingleAsync(x => x.Id == id, token);
        if (upload.Status != "pending") return;
        upload.Status = "failed";
        upload.RowCount = count;
        upload.UserErrorReason = message;
        await AuditAsync(upload, "failed", token);
        await tx.CommitAsync(token);
    }

    private Task AuditAsync(PriceListUpload upload, string action, CancellationToken token, PriceListUpload? prior = null, Guid? actor = null) =>
        audit.WriteAsync(null, actor ?? upload.UploadedBy, $"billing.price_list.{action}", "price_list", upload.Id,
            action == "failed" ? "failure" : "success", new
            {
                upload.FileName, upload.Market, upload.Month, upload.RowCount, upload.Automatic,
                previousId = prior?.Id, previousRows = prior?.RowCount
            }, token);
}
