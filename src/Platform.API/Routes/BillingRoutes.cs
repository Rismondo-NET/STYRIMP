using Platform.API.Services;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class BillingRoutes
{
    private sealed record Replacement([property: JsonRequired] Guid ActiveId);
    private record Markup([property: JsonRequired] decimal? MarkupPercent)
    {
        // Older clients omit the field. Only an explicit null restores inheritance.
        [JsonIgnore] public bool HasAzureMarkup { get; private init; }
        public decimal? AzureMarkupPercent
        {
            get;
            init { field = value; HasAzureMarkup = true; }
        }
        /// <summary>The values the sender started from. When given, a change made in the meantime is refused, not overwritten.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Starting? Original { get; init; }
    }
    private sealed record Starting([property: JsonRequired] decimal? MarkupPercent,
        [property: JsonRequired] decimal? AzureMarkupPercent, string? Market = null);
    private const string PricesChanged = "These prices were changed in the meantime. Reload the page, then make your change again.";
    private sealed record Overrides(decimal? MarkupPercent,
        [property: JsonRequired] string? Market, bool? Enabled, bool? ShowPrices, bool? AzureEnabled = null) : Markup(MarkupPercent);
    private sealed record Change(string Market, string Currency, int? Customers, int? Products);
    private sealed record Impact(int Customers, int Products);

    public static void MapBillingRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin/billing").RequireAuthorization();
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var roles = http.GetRequiredResolvedRequestContext().Roles;
            if (!roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Error(403, "You do not have permission to manage billing.");
            return await HandleAsync(context, next);
        });
        admin.MapGet("/customers/{customerId:guid}/requests/{requestId:guid}/estimate",
            async (Guid customerId, Guid requestId, EstimateService estimates, LicenseCatalog catalog, CancellationToken token) =>
                Results.Ok(await estimates.RequestAsync(customerId, requestId, catalog, token)));
        admin.MapGet("/lists", ListsAsync);
        admin.MapGet("/lists/{id:guid}/changes", async (Guid id, Guid? against, string? kind, string? search,
            int? page, PlatformDbContext db, LicenseCatalog catalog, CancellationToken token) =>
            Results.Ok(await PriceListChanges.CompareAsync(db, catalog, id, against, kind, search, page ?? 1, token)));
        admin.MapGet("/lists/{id:guid}/review", async (Guid id, PriceListImport importer, CancellationToken token) =>
            Results.Ok(await importer.ReviewAsync(id, token)));
        admin.MapPost("/lists/{id:guid}/activate", async (Guid id, HttpContext http, PriceListImport importer, CancellationToken token) =>
        {
            var review = await ReadAsync<Replacement>(http, token);
            await importer.ActivateAsync(id, review.ActiveId, http.GetRequiredResolvedRequestContext().UserId, token);
            return Results.Ok(new { id });
        });
        admin.MapGet("/settings", async (PlatformDbContext db, CancellationToken token) =>
        {
            var s = await db.BillingSettings.AsNoTracking().SingleAsync(token);
            return Results.Ok(new { s.Market, s.Currency, s.MarkupPercent, s.AzureMarkupPercent, countries = Regions.Countries, month = Regions.Month });
        });
        admin.MapGet("/customers", async (PlatformDbContext db, CancellationToken token) =>
        {
            var defaults = await db.BillingSettings.AsNoTracking().SingleAsync(token);
            var customers = await db.Customers.AsNoTracking().OrderBy(c => c.Name).ToListAsync(token);
            return Results.Ok(customers.Select(c => CustomerPrice(c, defaults)));
        });
        admin.MapGet("/customers/{customerId:guid}", async (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (http.Request.Query.Count != 0) return Error(400, "Use the customer link without extra parameters.");
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token);
            if (customer == null) return Error(404, "This customer is unavailable. Choose another customer.");
            return Results.Ok(CustomerPrice(customer, await db.BillingSettings.AsNoTracking().SingleAsync(token)));
        });
        admin.MapGet("/recurring-sales", async (EstimateService estimates, CancellationToken token) =>
            Results.Ok(await estimates.RecurringSalesAsync(token)));
        admin.MapGet("/customers/{customerId:guid}/estimate", async (Guid customerId, EstimateService estimates, CancellationToken token) =>
            Results.Ok(await estimates.EstimateAsync(customerId, token)));
        admin.MapGet("/customers/{customerId:guid}/estimate-options", async (Guid customerId, string? quantity, string? search,
            EstimateService estimates, LicenseCatalog catalog, CancellationToken token) =>
        {
            // As a string, so that the role check runs before a missing or invalid number is refused.
            _ = int.TryParse(quantity, NumberStyles.None, CultureInfo.InvariantCulture, out var count);
            return Results.Ok(await estimates.OptionsAsync(customerId, count, search, catalog, token));
        });
        admin.MapPost("/customers/{customerId:guid}/estimate-pdf", async (Guid customerId, HttpContext http,
            EstimateService estimates, LicenseCatalog catalog, IAuditService audit, CancellationToken token) =>
        {
            var input = await ReadAsync<EstimateInput>(http, token, 128 * 1024);
            var document = await estimates.DocumentAsync(customerId, input, catalog, token);
            var pdf = EstimatePdf.Render(document);
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId, "billing.estimate.generated",
                "customer", customerId, "success", new
                {
                    lines = document.Lines.Length, validUntil = document.ValidUntil,
                    currency = document.Currency,
                    totals = document.Totals.Select(t => new { cycle = t.BillingCycle, amount = t.Amount })
                }, token);
            return Results.File(pdf, "application/pdf", $"STYRIMP-estimate-{document.Created:yyyyMMdd}.pdf");
        });
        admin.MapPost("/uploads", UploadAsync);
        admin.MapPost("/markup", MarkupAsync);
        admin.MapPost("/customers/{customerId:guid}", CustomerAsync);
        admin.MapPost("/region/impact", (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
            RegionAsync(http, db, audit, true, token));
        admin.MapPost("/region", (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
            RegionAsync(http, db, audit, false, token));

        var own = app.MapGroup("/api/v1/customers/{customerId:guid}/billing")
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("costs");
        own.AddEndpointFilter(async (context, next) =>
        {
            var user = context.HttpContext.GetRequiredResolvedRequestContext();
            return user.IsPartnerUser || CustomerRoles.CanReadBilling(user.Roles) ? await HandleAsync(context, next)
                : Error(403, "You need the Billing reader role to open Billing.");
        });
        own.MapGet("/estimate", async (Guid customerId, EstimateService estimates, CancellationToken token) =>
            Results.Ok((await estimates.EstimateAsync(customerId, token)).ForCustomer()));
        // Prices in the license store have their own switch, independent of the Billing page.
        var store = app.MapGroup("/api/v1/customers/{customerId:guid}/billing")
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("prices");
        store.AddEndpointFilter(HandleAsync);
        store.MapPost("/seat-prices", async (Guid customerId, HttpContext http, EstimateService estimates, CancellationToken token) =>
        {
            var user = http.GetRequiredResolvedRequestContext();
            if (!user.CanOpen("licenses") || user.IsPartnerUser && !user.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Error(403, "You do not have permission to view subscription prices.");
            var items = await ReadAsync<SeatSelection[]>(http, token, 32 * 1024);
            if (items.Length is 0 or > 100 || items.Any(i => i == null || i.SubscriptionId == Guid.Empty ||
                i.CurrentQuantity < 1 || i.Quantity <= i.CurrentQuantity))
                return Error(400, "Provide 1 to 100 subscriptions with a current seat count and a higher total.");
            return Results.Ok(await estimates.SeatPricesAsync(customerId, items, token));
        });
        store.MapGet("/price", async (Guid customerId, string? productId, string? skuId, string? termDuration,
            string? billingPlan, string? segment, int? quantity, EstimateService estimates, CancellationToken token) =>
        {
            if (string.IsNullOrWhiteSpace(productId) || string.IsNullOrWhiteSpace(skuId) || quantity <= 0 ||
                productId.Length > 100 || skuId.Length > 100)
                return Error(400, "Provide product and SKU IDs and a positive quantity.");
            var key = new ProductKey(productId.Trim().ToUpperInvariant(), Pricing.Sku(skuId.Trim()),
                (termDuration ?? "P1Y").ToUpperInvariant(), Pricing.Plan(billingPlan ?? "Monthly"),
                (segment ?? "Commercial").ToUpperInvariant());
            return Results.Ok(await estimates.LookupAsync(customerId, key, quantity ?? 1, token));
        });
        store.MapGet("/prices", async (Guid customerId, string[] product, int[] quantity, EstimateService estimates, CancellationToken token) =>
        {
            if (quantity.Length != 0 && (quantity.Length != product.Length || quantity.Any(n => n < 1)))
                return Error(400, "Provide one positive quantity per product or omit all quantities.");
            var offers = product.Select((value, i) => (Value: value, Quantity: quantity.Length == 0 ? 1 : quantity[i]))
                .Distinct().Select(pair => (pair.Value, pair.Quantity, Parts: pair.Value.Split(':'))).ToArray();
            if (product.Length is 0 or > 100 || offers.Any(x => x.Parts.Length is not (2 or 4) ||
                x.Parts.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 100)))
                return Error(400, "Provide 1 to 100 products as product:sku or product:sku:term:plan.");
            return Results.Ok(await estimates.OffersAsync(customerId, offers.Select(x => (x.Value, new ProductKey(
                x.Parts[0].Trim().ToUpperInvariant(), Pricing.Sku(x.Parts[1].Trim()),
                x.Parts.Length == 4 ? x.Parts[2].Trim().ToUpperInvariant() : "P1Y",
                x.Parts.Length == 4 ? Pricing.Plan(x.Parts[3]) : "MONTHLY", "COMMERCIAL"), x.Quantity)).ToArray(), token));
        });
    }

    internal static async ValueTask<object?> HandleAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try { return await next(context); }
        catch (BillingError ex) { return Error(ex.Status, ex.Message); }
        catch (JsonException) { return Error(400, "Check the billing fields and try again."); }
        catch (BadHttpRequestException ex) { return Error(ex.StatusCode, "Check the file size and request format."); }
        catch (Exception ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Billing")
                .LogError("Billing operation failed ({ExceptionType})", ex.GetType().Name);
            return Error(503, "Billing data is unavailable. Try again in a few minutes.");
        }
    }

    private static object CustomerPrice(Customer c, BillingSettings defaults) => new
    {
        c.Id, c.Name, market = c.BillingMarket, markupPercent = c.BillingMarkupPercent,
        effectiveMarket = c.BillingMarket ?? defaults.Market, effectiveCurrency = defaults.Currency,
        effectiveMarkup = c.BillingMarkupPercent ?? defaults.MarkupPercent,
        c.AzureMarkupPercent, effectiveAzureMarkup = Pricing.AzureMarkup(c, defaults),
        azureEnabled = HasModule(c, "azure-costs"),
        enabled = HasModule(c, "costs"), showPrices = HasModule(c, "prices"), c.LicensesCommerceMode
    };

    private static bool HasModule(Customer customer, string key) => customer.AllowedModules.Contains(key, StringComparer.OrdinalIgnoreCase);

    private static void SetModule(Customer customer, string key, bool? enabled)
    {
        if (enabled == null || enabled == HasModule(customer, key)) return;
        customer.AllowedModules = enabled.Value ? [..customer.AllowedModules, key] :
            customer.AllowedModules.Where(m => !m.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static IResult Error(int status, string message) => Results.Json(new { message }, statusCode: status);

    private static async Task<IResult> ListsAsync(PlatformDbContext db, CancellationToken token)
    {
        var month = Regions.Month;
        var uploads = await db.PriceListUploads.AsNoTracking().OrderByDescending(x => x.UploadedAt).Take(50).ToListAsync(token);
        var active = await db.PriceListUploads.AsNoTracking().Where(x => x.Active && x.Month <= month)
            .OrderByDescending(x => x.Month).ToListAsync(token);
        var latest = active.DistinctBy(x => x.Market).ToArray();
        var ids = latest.Select(x => x.Id).ToArray();
        var currencies = await db.PriceListItems.Where(x => ids.Contains(x.UploadId))
            .Select(x => new { x.UploadId, x.Currency }).Distinct().ToListAsync(token);
        var regions = await Regions.InUseAsync(db, token);
        var countries = regions.Select(r => r.Market).Union(latest.Select(x => x.Market)).Order().Select(market =>
        {
            var list = latest.FirstOrDefault(x => x.Market == market);
            var available = currencies.Where(c => c.UploadId == list?.Id).Select(c => c.Currency).Order().ToArray();
            var needed = regions.Where(r => r.Market == market).Select(r => r.Currency).Order().ToArray();
            return new { market, list, available, needed, current = list?.Month == month };
        });
        return Results.Ok(new { countries, uploads, month, asOf = DateTimeOffset.UtcNow });
    }

    private static async Task<IResult> UploadAsync(HttpContext http, PriceListImport importer, IConfiguration config, CancellationToken token)
    {
        var market = http.Request.Query["market"].ToString();
        var fileName = Uri.UnescapeDataString(http.Request.Headers["X-File-Name"].ToString());
        if (!DateOnly.TryParseExact(http.Request.Query["month"] + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var month)) return Error(400, "Choose the price list month.");
        if (http.Request.ContentLength > PriceListReader.MaxFile) return Error(413, "Choose a file up to 96 MB.");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = PriceListReader.MaxFile;
        var upload = await importer.StageAsync(http.Request.Body, market, month, fileName, http.GetRequiredResolvedRequestContext().UserId, token);
        if (!config.GetValue("Hangfire:ServerEnabled", true))
        {
            await importer.RunAsync(upload.Id, CancellationToken.None);
            return Results.Ok(new { upload.Id });
        }
        try
        {
            var jobs = http.RequestServices.GetRequiredService<IBackgroundJobClient>();
            jobs.Enqueue<PriceListImport>(job => job.RunAsync(upload.Id, CancellationToken.None));
        }
        catch (Exception ex)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Billing")
                .LogError("Could not queue upload {UploadId} ({ExceptionType})", upload.Id, ex.GetType().Name);
            await importer.FailAsync(upload.Id, "The import could not start. Check the job server and upload again.", 0, CancellationToken.None);
            return Error(503, "The import could not start. Check the job server and upload again.");
        }
        return Results.Accepted(value: new { upload.Id });
    }

    internal static async Task<T> ReadAsync<T>(HttpContext http, CancellationToken token, int maxBytes = 8192) where T : class
    {
        if (!http.Request.HasJsonContentType()) throw new BillingError("Send billing settings as JSON.", 415);
        if (http.Request.ContentLength > maxBytes) throw new BillingError("The billing request is too large.", 413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = maxBytes;
        return await http.Request.ReadFromJsonAsync<T>(token) ?? throw new BillingError("Enter billing settings.");
    }

    private static async Task<BillingSettings> LockSettingsAsync(PlatformDbContext db, CancellationToken token)
    {
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM billing_settings WHERE id = 1 FOR UPDATE", token);
        return await db.BillingSettings.SingleAsync(token);
    }

    private static void Validate(decimal? markup, string? market, string? currency)
    {
        if (!Pricing.ValidMarkup(markup)) throw new BillingError("Enter 0 to 1,000 percent with at most two decimal places.");
        if (market != null && !Regions.Countries.ContainsKey(market)) throw new BillingError("Choose a country from the list.");
        if (currency != null && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)))
            throw new BillingError("Enter a three-letter currency such as EUR.");
    }

    private static async Task<IResult> MarkupAsync(HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        var input = await ReadAsync<Markup>(http, token);
        var value = input.MarkupPercent;
        Validate(input.AzureMarkupPercent, null, null);
        Validate(value, null, null);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var settings = await LockSettingsAsync(db, token);
        var previous = settings.MarkupPercent;
        var previousAzure = settings.AzureMarkupPercent;
        if (input.Original is { } start && (start.MarkupPercent != previous || start.AzureMarkupPercent != previousAzure))
            return Error(409, PricesChanged);
        settings.MarkupPercent = value;
        if (input.HasAzureMarkup) settings.AzureMarkupPercent = input.AzureMarkupPercent;
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "billing.markup.changed",
            "billing_settings", null, "success", new { previous, value, previousAzure, settings.AzureMarkupPercent }, token);
        await tx.CommitAsync(token);
        return Results.Ok(new { markupPercent = value, settings.AzureMarkupPercent });
    }

    private static async Task<IResult> CustomerAsync(Guid customerId, HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        var input = await ReadAsync<Overrides>(http, token);
        Validate(input.MarkupPercent, input.Market, null);
        Validate(input.AzureMarkupPercent, null, null);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await LockSettingsAsync(db, token);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customerId} FOR NO KEY UPDATE", token);
        var c = await db.Customers.SingleOrDefaultAsync(c => c.Id == customerId, token);
        if (c == null) return Error(404, "Customer not found. Choose another customer.");
        if (input.Original is { } start && (start.MarkupPercent != c.BillingMarkupPercent
            || start.AzureMarkupPercent != c.AzureMarkupPercent || start.Market != c.BillingMarket)) return Error(409, PricesChanged);
        var previous = new Overrides(c.BillingMarkupPercent, c.BillingMarket,
            HasModule(c, "costs"), HasModule(c, "prices"), HasModule(c, "azure-costs")) { AzureMarkupPercent = c.AzureMarkupPercent };
        if (input.HasAzureMarkup) c.AzureMarkupPercent = input.AzureMarkupPercent;
        input = input with { AzureMarkupPercent = c.AzureMarkupPercent, Original = null };
        c.BillingMarkupPercent = input.MarkupPercent;
        c.BillingMarket = input.Market;
        SetModule(c, "costs", input.Enabled);
        SetModule(c, "azure-costs", input.AzureEnabled);
        SetModule(c, "prices", input.ShowPrices);
        c.UpdatedAt = DateTimeOffset.UtcNow;
        await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId, "billing.customer.changed", "customer",
            customerId, "success", new { previous, value = input with { Enabled = input.Enabled ?? previous.Enabled,
                AzureEnabled = input.AzureEnabled ?? previous.AzureEnabled, ShowPrices = input.ShowPrices ?? previous.ShowPrices } }, token);
        await tx.CommitAsync(token);
        return Results.Ok(input);
    }

    private static async Task<IResult> RegionAsync(HttpContext http, PlatformDbContext db, IAuditService audit, bool preview, CancellationToken token)
    {
        var input = await ReadAsync<Change>(http, token);
        if (input.Market == null || input.Currency == null) return Error(400, "Choose a country and currency.");
        Validate(null, input.Market, input.Currency);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var s = await LockSettingsAsync(db, token);
        var customers = await db.Customers.AsNoTracking().Select(c => new { c.BillingMarket }).ToArrayAsync(token);
        var affected = customers.Select(c => (Old: new Region(c.BillingMarket ?? s.Market, s.Currency),
            New: new Region(c.BillingMarket ?? input.Market, input.Currency))).Where(x => x.Old != x.New).ToArray();
        var pairs = affected.SelectMany(x => new[] { x.Old, x.New }).Distinct().Select(r => r.Market + r.Currency).ToArray();
        var month = Regions.Month;
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var products = await (from item in db.PriceListItems
            join list in db.PriceListUploads on item.UploadId equals list.Id
            where list.Month == month && list.Active && pairs.Contains(item.Market + item.Currency) &&
                item.EffectiveStart <= day && (item.EffectiveEnd == null || item.EffectiveEnd >= day) && item.BillingPlan != "NONE"
            select new { item.ProductId, item.SkuId }).Distinct().CountAsync(token);
        var impact = new Impact(affected.Length, products);
        if (preview) return Results.Ok(impact);
        if (input.Customers != impact.Customers || input.Products != impact.Products)
            return Error(409, "The impact has changed. Check the affected customers and products again.");
        var previous = new Region(s.Market, s.Currency);
        s.Market = input.Market;
        s.Currency = input.Currency;
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "billing.region.changed",
            "billing_settings", null, "success", new { previous, value = input }, token);
        await tx.CommitAsync(token);
        return Results.Ok(impact);
    }
}
