using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Files;

namespace Platform.API.Services.Billing;

internal sealed record CatalogTerm(string TermDuration, string BillingPlan);
internal sealed record CatalogItem(string ProductId, string SkuId, string ProductTitle, string Title, string Description,
    string Category, bool Trial, CatalogTerm[] Terms);

// Only this projection goes to object storage. Dates stay in the projection so that eligibility
// can change at midnight without reparsing the export or publishing another upload.
internal sealed record CatalogRow(string ProductId, string SkuId, string ProductTitle, string Title, string Description,
    bool Trial, CatalogTerm Term, DateOnly Start, DateOnly? End);

public sealed class LicenseCatalog(IObjectStorageService storage, IMemoryCache cache, ILogger<LicenseCatalog> logger)
{
    // One cold read at a time bounds peak memory for large archives. Warm reads never wait.
    private readonly SemaphoreSlim _reader = new(1, 1);

    internal static Task<PriceListUpload?> LatestAsync(PlatformDbContext db, string market, DateOnly today, CancellationToken token) =>
        db.PriceListUploads.AsNoTracking().Where(x => x.Market == market && x.Active && x.Month <= today)
            .OrderByDescending(x => x.Month).FirstOrDefaultAsync(token);

    internal async Task<CatalogRow[]> RowsAsync(PriceListUpload upload, CancellationToken token)
    {
        var key = $"uploads/billing/{upload.Id:N}/catalog-v1.json";
        if (cache.TryGetValue(key, out CatalogRow[]? rows) && rows != null) return rows;
        await _reader.WaitAsync(token);
        try
        {
            if (cache.TryGetValue(key, out rows) && rows != null) return rows;
            try
            {
                await using var saved = await storage.OpenReadAsync(key, token);
                rows = JsonSerializer.Deserialize<CatalogRow[]>(saved) ?? throw new JsonException();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                await using var source = await storage.OpenReadAsync(PriceListImport.Key(upload.Id), token);
                await PriceListReader.VerifyAsync(source, upload, token);
                rows = Derive(source, upload, token);
                try
                {
                    // A large ZIP can expand to hundreds of MiB. Avoid another copy of the complete
                    // catalogue on the managed heap while the storage service stages the new object.
                    await using var buffer = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                    JsonSerializer.Serialize(buffer, rows);
                    buffer.Position = 0;
                    // FileSystemObjectStorageService publishes by atomic rename after the stream is complete.
                    await storage.UploadAsync(key, buffer, "application/json", token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Could not save catalogue for upload {Id} ({Type})", upload.Id, error.GetType().Name);
                }
            }
            return cache.Set(key, rows, TimeSpan.FromMinutes(15));
        }
        finally { _reader.Release(); }
    }

    // A comparison can span two large catalogues. Stream saved projections on cold reads.
    internal async Task VisitAsync(PriceListUpload upload, DateOnly day, Action<CatalogRow> visit, CancellationToken token)
    {
        void Read(CatalogRow row)
        {
            token.ThrowIfCancellationRequested();
            if (row.Start <= day && (row.End == null || row.End >= day)) visit(row);
        }

        var key = $"uploads/billing/{upload.Id:N}/catalog-v1.json";
        if (!cache.TryGetValue(key, out CatalogRow[]? rows) || rows == null)
        {
            try
            {
                await using var saved = await storage.OpenReadAsync(key, token);
                await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<CatalogRow>(saved, cancellationToken: token))
                    if (row != null) Read(row);
                return;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                // Held imports have no projection. Derive it without publishing or caching a full list.
                await using var source = await storage.OpenReadAsync(PriceListImport.Key(upload.Id), token);
                await PriceListReader.VerifyAsync(source, upload, token);
                Project(source, upload, Read, token);
                return;
            }
        }
        foreach (var row in rows) Read(row);
    }

    internal static CatalogRow[] Derive(Stream source, PriceListUpload upload, CancellationToken token)
    {
        // Collapse currencies and duplicate tiers before caching. No monetary field enters a row.
        var rows = new HashSet<CatalogRow>();
        Project(source, upload, row => rows.Add(row), token);
        return rows.ToArray();
    }

    private static void Project(Stream source, PriceListUpload upload, Action<CatalogRow> visit, CancellationToken token)
    {
        PriceListReader.Read(source, upload, (item, text) =>
        {
            if (item.Segment != "COMMERCIAL") return;
            var product = Clean(text.ProductTitle, 200, item.ProductId);
            var title = Clean(text.SkuTitle, 200, item.SkuId);
            var trial = item.BillingPlan == "NONE" || text.Tags.Split(';', StringSplitOptions.TrimEntries)
                .Any(tag => tag.Equals("Trial", StringComparison.OrdinalIgnoreCase) || tag.Equals("Free", StringComparison.OrdinalIgnoreCase));
            var plan = item.BillingPlan switch
            {
                "MONTHLY" => "Monthly", "ANNUAL" => "Annual", "TRIENNIAL" => "Triennial", "NONE" => "None",
                _ => item.BillingPlan
            };
            visit(new(item.ProductId, item.SkuId, product, title, Clean(text.Description, 1024), trial,
                new(item.TermDuration, plan), item.EffectiveStart, item.EffectiveEnd));
        }, token);
    }

    private static string Clean(string value, int limit, string fallback = "")
    {
        if (value.Length == 0) return fallback;
        if (value.Length <= limit && !value.Any(char.IsControl)) return value;
        var text = new string(value.Where(c => !char.IsControl(c)).Take(limit).ToArray()).Trim();
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text.Length == 0 ? fallback : text;
    }

    internal static CatalogItem[] Effective(CatalogRow[] rows, DateOnly today) =>
        rows.Where(r => r.Start <= today && (r.End == null || r.End >= today))
            .GroupBy(r => (r.ProductId, r.SkuId))
            .Select(group =>
            {
                var current = group.OrderBy(r => r.End ?? DateOnly.MaxValue).ThenByDescending(r => r.Start).First();
                return new CatalogItem(current.ProductId, current.SkuId, current.ProductTitle, current.Title,
                    current.Description, Category(current.ProductTitle), group.All(r => r.Trial),
                    group.Select(r => r.Term).Distinct().ToArray());
            }).ToArray();

    internal static string Category(string productTitle)
    {
        bool Has(params string[] keywords) => keywords.Any(k => productTitle.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (Has("Copilot", "Agent 365", "AI Builder", "AI assistant")) return "Copilot & AI";
        if (Has("Dynamics 365", "Business Central", "eCommerce", "IoT Intelligence")) return "Dynamics 365";
        if (Has("Defender", "Entra", "Purview", "identity", "security", "privacy", "audit", "eDiscovery", "insider risk",
                "protection", "loss prevention", "data residency", "Cloud PKI", "compliance")) return "Security & identity";
        if (Has("Windows", "Virtual Desktop", "Intune", "Universal Print", "Autopilot")) return "Windows & devices";
        if (Has("Power BI", "Power Apps", "Power Platform", "Power Automate", "Power Pages", "Dataverse", "Fabric",
                "Business Apps")) return "Power Platform";
        if (Has("Calling", "Audio Conferencing", "Skype", "Advanced Communications", "eCDN") ||
            (Has("Teams") && !Has("no Teams", "without Teams"))) return "Teams & voice";
        if (Has("Microsoft 365", "Office 365", "M365", "Exchange", "SharePoint", "OneDrive", "Project", "Visio", "Viva",
                "Planner", "Clipchamp", "Microsoft Stream", "Excel", "Cross-tenant")) return "Microsoft 365 & Office";
        return "Other";
    }
}
