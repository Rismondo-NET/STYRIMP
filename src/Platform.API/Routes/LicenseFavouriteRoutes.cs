using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

// Favourites belong to the signed-in person and one customer. The person is never read from the request,
// so partner staff see only their own marks, even on a customer they can open.
public static partial class LicenseRoutes
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record FavouriteOffer(string? ProductId, string? SkuId);

    private static void MapFavourites(IEndpointRouteBuilder app)
    {
        foreach (var method in new[] { "GET", "PUT", "DELETE" })
        {
            app.MapMethods("/api/v1/admin/customers/{customerId:guid}/licenses/favourites", [method],
                (Guid customerId, HttpContext context, PlatformDbContext db, LicenseCatalog catalog, IAuditService audit) =>
                {
                    if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                        return Task.FromResult(Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403));
                    return FavouritesAsync(customerId, context, db, catalog, audit);
                }).RequireAuthorization();

            app.MapMethods("/api/v1/customers/{customerId:guid}/licenses/favourites", [method], FavouritesAsync)
                .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");
        }
    }

    private static IResult FavouriteRefused(string message, int status = 400) => Results.Json(new { message }, statusCode: status);

    private static async Task<IResult> FavouritesAsync(Guid customerId, HttpContext context, PlatformDbContext db, LicenseCatalog catalog, IAuditService audit)
    {
        context.Response.Headers.CacheControl = "no-store";
        var token = context.RequestAborted;
        var user = context.GetRequiredResolvedRequestContext().UserId;
        var method = context.Request.Method;
        try
        {
            if (HttpMethods.IsGet(method))
            {
                // The default view lists favourites in the current catalogue. `view=unavailable` lists the saved ones that have left it,
                // so a person can see what still counts toward the limit and remove it.
                var view = context.Request.Query["view"].ToString();
                if (view is not ("" or "unavailable")) return FavouriteRefused("Choose a list to read.");
                var read = await ReadCatalogAsync(customerId, context, db, catalog);
                if (read.Refusal != null) return read.Refusal;
                var current = read.Items.Select(i => (i.ProductId, i.SkuId)).ToHashSet();
                var saved = await db.LicenseFavourites.AsNoTracking().Where(f => f.UserId == user && f.CustomerId == customerId)
                    .OrderBy(f => f.CreatedAt).ThenBy(f => f.ProductId).ThenBy(f => f.SkuId)
                    .Select(f => new { f.ProductId, f.SkuId }).ToListAsync(token);
                return Results.Ok(new { items = saved.Where(f => current.Contains((f.ProductId, f.SkuId)) == (view == "")) });
            }

            var (offer, invalid) = await ReadFavouriteOfferAsync(context, token);
            if (offer is null) return invalid!;
            var remove = HttpMethods.IsDelete(method);
            if (remove)
            {
                // Removing needs no catalogue: an offer that has left it can still be cleared. The customer's state still applies.
                var status = await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => c.Status).SingleOrDefaultAsync(token);
                if (status == null) return FavouriteRefused("Customer not found. Choose another customer.", 404);
                if (status != "active") return FavouriteRefused("Licenses are unavailable for this customer.", 403);
            }
            else
            {
                var read = await ReadCatalogAsync(customerId, context, db, catalog);
                if (read.Refusal != null) return read.Refusal;
                if (!read.Items.Any(i => i.ProductId == offer.ProductId && i.SkuId == offer.SkuId))
                    return FavouriteRefused("This license is not in the current catalogue, so it cannot be a favourite. Reload the page to see the current list.");
            }

            await using var tx = await db.Database.BeginTransactionAsync(token);
            bool changed;
            if (remove)
            {
                changed = await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM license_favourites WHERE user_id = {user} AND customer_id = {customerId}
                    AND product_id = {offer.ProductId} AND sku_id = {offer.SkuId}
                    """, token) == 1;
            }
            else
            {
                // The lock serializes only this person's list for this customer, so the count below cannot be passed
                // by two devices at once. A second request for the same offer finds the row and adds nothing.
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({user.ToString()}), hashtext({customerId.ToString()}))", token);
                var now = DateTimeOffset.UtcNow;
                changed = await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO license_favourites (user_id, customer_id, product_id, sku_id, created_at)
                    SELECT {user}, {customerId}, {offer.ProductId}, {offer.SkuId}, {now}
                    WHERE (SELECT count(*) FROM license_favourites WHERE user_id = {user} AND customer_id = {customerId}) < {LicenseFavourite.Limit}
                    ON CONFLICT DO NOTHING
                    """, token) == 1;
                if (!changed && !await db.LicenseFavourites.AnyAsync(f => f.UserId == user && f.CustomerId == customerId
                        && f.ProductId == offer.ProductId && f.SkuId == offer.SkuId, token))
                    return FavouriteRefused($"You can keep up to {LicenseFavourite.Limit} favourites for a customer. Remove one to add another.", 409);
            }
            if (changed)
                await audit.WriteAsync(customerId, user, remove ? "licenses.favourite.removed" : "licenses.favourite.added",
                    "license_favourites", null, "success", new { offer.ProductId, offer.SkuId }, token);
            await tx.CommitAsync(token);
            return Results.Ok(new { offer.ProductId, offer.SkuId, favourite = !remove });
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not JsonException)
        {
            context.RequestServices.GetRequiredService<ILogger<LicenseCatalog>>().LogError("Could not save a license favourite ({Type})", ex.GetType().Name);
            return FavouriteRefused("Could not save your favourite. Try again in a few minutes.", 500);
        }
    }

    private static async Task<(FavouriteOffer? Offer, IResult? Invalid)> ReadFavouriteOfferAsync(HttpContext context, CancellationToken token)
    {
        IResult Invalid() => FavouriteRefused("Choose one license from the catalogue.");
        if (!context.Request.HasJsonContentType()) return (null, Invalid());
        var buffer = new byte[4097];
        var length = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (length == buffer.Length) return (null, FavouriteRefused("Choose one license at a time.", 413));
        try
        {
            var body = JsonSerializer.Deserialize<FavouriteOffer>(buffer.AsMemory(0, length).Span, JsonSerializerOptions.Web);
            var product = body?.ProductId?.Trim().ToUpperInvariant();
            var sku = body?.SkuId is { } id ? Pricing.Sku(id.Trim()) : null;
            bool Usable(string? value) => value is { Length: > 0 and <= LicenseFavourite.IdLength } && !value.Any(char.IsControl);
            return Usable(product) && Usable(sku) ? (new FavouriteOffer(product, sku), null) : (null, Invalid());
        }
        catch (JsonException) { return (null, Invalid()); }
    }
}
