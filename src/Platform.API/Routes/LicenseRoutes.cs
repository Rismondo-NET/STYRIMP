using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static partial class LicenseRoutes
{
    public static IEndpointRouteBuilder MapLicenseRoutes(this IEndpointRouteBuilder app)
    {
        MapSubscriptionReads(app);
        MapFavourites(app);
        app.MapGet("/api/v1/admin/customers/{customerId:guid}/licenses/catalog",
            (Guid customerId, HttpContext context, PlatformDbContext db, LicenseCatalog catalog) =>
            {
                if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                    return Task.FromResult(Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403));
                return CatalogAsync(customerId, context, db, catalog);
            }).RequireAuthorization();

        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/catalog", CatalogAsync)
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        app.MapGet("/api/v1/admin/licenses/sync/schedule", (HttpContext context, IConfiguration configuration) =>
        {
            if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                return Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403);
            context.Response.Headers.CacheControl = "no-store";
            var jobsEnabled = configuration.GetValue("Hangfire:ServerEnabled", true);
            return Results.Ok(new { jobsEnabled, nextRunAt = jobsEnabled ? LicenseSyncJob.NextRun(DateTimeOffset.UtcNow) : (DateTimeOffset?)null });
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/licenses/export", async (Guid? customerId, string? status, string? search, string? renewal, HttpContext context, ILicenseCommerceService licenseCommerceService, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();
            if (!HasPartnerRole(requestContext.Roles))
            {
                return Results.Json(new { message = "You do not have access to the partner console." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (renewal is not (null or "30" or "60" or "90" or "ending" or "renewing" or ReturnWindows.Filter))
                return Results.Json(new { message = "Choose a valid renewal filter." }, statusCode: 400);
            if (renewal == ReturnWindows.Filter && !requestContext.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Results.Json(new { message = "You do not have access to return windows." }, statusCode: StatusCodes.Status403Forbidden);
            if (status is not (null or "all" or "active" or "suspended" or "deleted") ||
                (customerId is null && context.Request.Query.ContainsKey("customerId")))
                return Results.Json(new { message = "Choose a customer and a valid subscription status." }, statusCode: 400);

            try
            {
                var exportResult = await licenseCommerceService.ExportSubscriptionsCsvAsync(ToActorContext(requestContext), customerId, status, search, renewal, cancellationToken);
                context.Response.Headers.CacheControl = "no-store";
                return Results.File(exportResult.Content, "text/csv; charset=utf-8", exportResult.FileName);
            }
            catch (KeyNotFoundException)
            {
                return Results.Json(new { message = "Customer not found. Choose another customer." }, statusCode: 404);
            }
            catch
            {
                return Results.Problem("Could not export license subscriptions right now.");
            }
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/licenses/catalog/products", async (HttpContext context, ILicenseCommerceService licenseCommerceService, string country, string? targetView, string? targetSegment, string? search, int? take, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();
            if (!HasPartnerRole(requestContext.Roles))
            {
                return Results.Json(new { message = "You do not have access to the partner console." }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var result = await licenseCommerceService.ListCatalogProductsAsync(country, string.IsNullOrWhiteSpace(targetView) ? "OnlineServices" : targetView, targetSegment, search, take ?? 50, cancellationToken);
                return Results.Ok(new
                {
                    country = country.Trim().ToUpperInvariant(),
                    targetView = string.IsNullOrWhiteSpace(targetView) ? "OnlineServices" : targetView.Trim(),
                    targetSegment = string.IsNullOrWhiteSpace(targetSegment) ? null : targetSegment.Trim(),
                    providerWriteAttempted = false,
                    message = "Read-only Partner Center catalog discovery. No Microsoft purchase, order, or change was made.",
                    items = result
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (PartnerCenterBusy.Is(ex))
            {
                return Results.Json(new { message = PartnerCenterBusy.Answer(context, ex) }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (PartnerCenterAuthorizationException)
            {
                return Results.Json(new { message = "Partner Center rejected the catalog request. Please check the Partner Center integration permissions." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (PartnerCenterApiException)
            {
                return Results.Json(new { message = "Could not load the Partner Center catalog right now." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch
            {
                return Results.Problem("Could not load the license catalog right now.");
            }
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/licenses/catalog/products/{productId}/skus", async (string productId, HttpContext context, ILicenseCommerceService licenseCommerceService, string country, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();
            if (!HasPartnerRole(requestContext.Roles))
            {
                return Results.Json(new { message = "You do not have access to the partner console." }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var result = await licenseCommerceService.ListCatalogSkusAsync(productId, country, cancellationToken);
                return Results.Ok(new
                {
                    productId,
                    country = country.Trim().ToUpperInvariant(),
                    providerWriteAttempted = false,
                    message = "Read-only Partner Center SKU discovery. No Microsoft purchase, order, or change was made.",
                    items = result
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (PartnerCenterBusy.Is(ex))
            {
                return Results.Json(new { message = PartnerCenterBusy.Answer(context, ex) }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (PartnerCenterAuthorizationException)
            {
                return Results.Json(new { message = "Partner Center rejected the SKU request. Please check the Partner Center integration permissions." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (PartnerCenterApiException)
            {
                return Results.Json(new { message = "Could not load the Partner Center SKUs right now." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch
            {
                return Results.Problem("Could not load license SKUs right now.");
            }
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/licenses/catalog/products/{productId}/skus/{skuId}/availabilities", async (string productId, string skuId, HttpContext context, ILicenseCommerceService licenseCommerceService, string country, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();
            if (!HasPartnerRole(requestContext.Roles))
            {
                return Results.Json(new { message = "You do not have access to the partner console." }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var result = await licenseCommerceService.ListCatalogAvailabilitiesAsync(productId, skuId, country, cancellationToken);
                return Results.Ok(new
                {
                    productId,
                    skuId,
                    country = country.Trim().ToUpperInvariant(),
                    providerWriteAttempted = false,
                    message = "Read-only Partner Center availability discovery. No Microsoft purchase, order, or change was made.",
                    items = result
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (PartnerCenterBusy.Is(ex))
            {
                return Results.Json(new { message = PartnerCenterBusy.Answer(context, ex) }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (PartnerCenterAuthorizationException)
            {
                return Results.Json(new { message = "Partner Center rejected the availability request. Please check the Partner Center integration permissions." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (PartnerCenterApiException)
            {
                return Results.Json(new { message = "Could not load the Partner Center availabilities right now." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch
            {
                return Results.Problem("Could not load license availabilities right now.");
            }
        }).RequireAuthorization();


        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus", async (Guid customerId, string productId, HttpContext context, ILicenseCommerceService licenseCommerceService, PlatformDbContext db, string country, CancellationToken cancellationToken) =>
        {
            if (await OtherMarketAsync(db, customerId, country, cancellationToken) is { } refusal) return refusal;

            try
            {
                var result = await licenseCommerceService.ListCatalogSkusAsync(productId, country, cancellationToken);
                return Results.Ok(new
                {
                    productId,
                    country = country.Trim().ToUpperInvariant(),
                    providerWriteAttempted = false,
                    message = "Read-only Partner Center SKU discovery. No Microsoft purchase, order, or change was made.",
                    items = result
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (PartnerCenterBusy.Is(ex))
            {
                return Results.Json(new { message = PartnerCenterBusy.Answer(context, ex) }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (PartnerCenterAuthorizationException)
            {
                return Results.Json(new { message = "Partner Center rejected the SKU request. Please check the Partner Center integration permissions." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (PartnerCenterApiException)
            {
                return Results.Json(new { message = "Could not load the Partner Center SKUs right now." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch
            {
                return Results.Problem("Could not load license SKUs right now.");
            }
        }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus/{skuId}/availabilities", async (Guid customerId, string productId, string skuId, HttpContext context, ILicenseCommerceService licenseCommerceService, PlatformDbContext db, string country, CancellationToken cancellationToken) =>
        {
            if (await OtherMarketAsync(db, customerId, country, cancellationToken) is { } refusal) return refusal;

            try
            {
                var result = await licenseCommerceService.ListCatalogAvailabilitiesAsync(productId, skuId, country, cancellationToken);
                return Results.Ok(new
                {
                    productId,
                    skuId,
                    country = country.Trim().ToUpperInvariant(),
                    providerWriteAttempted = false,
                    message = "Read-only Partner Center availability discovery. No Microsoft purchase, order, or change was made.",
                    items = result
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (PartnerCenterBusy.Is(ex))
            {
                return Results.Json(new { message = PartnerCenterBusy.Answer(context, ex) }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (PartnerCenterAuthorizationException)
            {
                return Results.Json(new { message = "Partner Center rejected the availability request. Please check the Partner Center integration permissions." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (PartnerCenterApiException)
            {
                return Results.Json(new { message = "Could not load the Partner Center availabilities right now." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch
            {
                return Results.Problem("Could not load license availabilities right now.");
            }
        }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/capabilities", async (Guid customerId, HttpContext context, ICustomerAdminService customerAdminService, IOptions<LicenseOptions> licenseOptions, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();
            var hasWriteRole = CanRequestLicenses(requestContext.Roles);
            var customer = await customerAdminService.GetCustomerAsync(customerId, cancellationToken);
            var commerceMode = customer?.Customer.LicensesCommerceMode ?? LicenseRequestPolicy.ViewOnlyMode;
            var requestsAllowed = LicenseRequestPolicy.AllowsRequests(commerceMode);

            return Results.Ok(new
            {
                canManageActions = hasWriteRole && requestsAllowed,
                providerWritesEnabled = licenseOptions.Value.ProviderWritesEnabled,
                commerceMode,
                message = !hasWriteRole
                    ? "You need the License manager role to request license changes."
                    : requestsAllowed
                        ? "Provider execution is disabled. Actions are saved locally and are not submitted to Microsoft."
                        : "License requests are turned off for this customer."
            });
        }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/subscriptions", async (Guid customerId, HttpContext context, ILicenseCommerceService licenseCommerceService, CancellationToken cancellationToken) =>
        {
            var requestContext = context.GetRequiredResolvedRequestContext();

            try
            {
                var result = await licenseCommerceService.ListSubscriptionsAsync(customerId, requestContext.CanOpen("azure"), staff: false, cancellationToken);
                return Results.Ok(result);
            }
            catch
            {
                return Results.Problem("Could not load subscriptions right now.");
            }
        }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        app.MapGet("/api/v1/admin/customers/{customerId:guid}/licenses/subscriptions/{subscriptionId:guid}/reducible-seats",
            (Guid customerId, Guid subscriptionId, HttpContext context, ReducibleSeatsService seats) =>
            {
                if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                    return Task.FromResult(Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403));
                return ReadSeatsAsync(customerId, subscriptionId, context, seats, staff: true);
            }).RequireAuthorization();

        app.MapGet("/api/v1/customers/{customerId:guid}/licenses/subscriptions/{subscriptionId:guid}/reducible-seats",
            (Guid customerId, Guid subscriptionId, HttpContext context, ReducibleSeatsService seats) =>
                ReadSeatsAsync(customerId, subscriptionId, context, seats, staff: false))
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");

        return app;
    }

    private static async Task<IResult> ReadSeatsAsync(Guid customerId, Guid subscriptionId, HttpContext context, ReducibleSeatsService seats, bool staff)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await seats.ReadAsync(customerId, subscriptionId, context.GetRequiredResolvedRequestContext().CanOpen("azure"), context.RequestAborted, staff));
        }
        catch (ReducibleSeatsException ex)
        {
            if (ex.RetryAfter is not null) context.Response.Headers.RetryAfter = ex.RetryAfter;
            // Staff pages date the failed end-of-term attempt by the server. Customers see no end of term.
            return staff && ex.AttemptedAt is { } attemptedAt
                ? Results.Json(new { message = ex.Message, attemptedAt }, statusCode: ex.StatusCode)
                : Results.Json(new { message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    private static async Task<IResult> CatalogAsync(Guid customerId, HttpContext context, PlatformDbContext db, LicenseCatalog catalog)
    {
        context.Response.Headers.CacheControl = "no-store";
        var read = await ReadCatalogAsync(customerId, context, db, catalog);
        return read.Refusal ?? Results.Ok(new { read.Market, listMonth = read.Month, items = read.Items });
    }

    private sealed record CatalogRead(IResult? Refusal, string Market, DateOnly? Month, CatalogItem[] Items);

    // The one way to read a customer's current catalogue, so the shop and everything that refers to it agree.
    private static async Task<CatalogRead> ReadCatalogAsync(Guid customerId, HttpContext context, PlatformDbContext db, LicenseCatalog catalog)
    {
        var token = context.RequestAborted;
        CatalogRead Refuse(IResult result) => new(result, "", null, []);
        try
        {
            var customer = await db.Customers.AsNoTracking().Where(c => c.Id == customerId)
                .Select(c => new { c.Status, Market = c.BillingMarket ?? db.BillingSettings.Select(s => s.Market).Single() })
                .SingleOrDefaultAsync(token);
            if (customer == null) return Refuse(Results.Json(new { message = "Customer not found. Choose another customer." }, statusCode: 404));
            if (customer.Status != "active") return Refuse(Results.Json(new { message = "Licenses are unavailable for this customer." }, statusCode: 403));
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var upload = await LicenseCatalog.LatestAsync(db, customer.Market, today, token);
            CatalogItem[] items = upload == null ? [] : LicenseCatalog.Effective(await catalog.RowsAsync(upload, token), today);
            return new(null, customer.Market, upload?.Month, items);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            context.RequestServices.GetRequiredService<ILogger<LicenseCatalog>>()
                .LogError("Could not read the license catalogue ({Type})", ex.GetType().Name);
            return Refuse(Results.Json(new { message = "The license catalogue is unavailable. Try again in a few minutes." }, statusCode: 503));
        }
    }

    // A customer reads the catalogue of its own market only. The caller never chooses another one.
    private static async Task<IResult?> OtherMarketAsync(PlatformDbContext db, Guid customerId, string country, CancellationToken token)
    {
        var market = await db.Customers.Where(c => c.Id == customerId)
            .Select(c => c.BillingMarket ?? db.BillingSettings.Select(s => s.Market).Single()).SingleOrDefaultAsync(token);
        return string.Equals(country.Trim(), market, StringComparison.OrdinalIgnoreCase) ? null
            : Results.Json(new { message = $"Products are available for your market only ({market})." }, statusCode: 400);
    }

    private static bool HasPartnerRole(IEnumerable<string> roles)
    {
        return roles.Any(role => string.Equals(role, "Partner.Admin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "Partner.DeviceOperator", StringComparison.OrdinalIgnoreCase));
    }

    private static bool CanRequestLicenses(IEnumerable<string> roles)
    {
        return HasPartnerRole(roles) || CustomerRoles.CanRequestLicenses(roles);
    }

    private static AuthenticatedUserContext ToActorContext(ResolvedRequestContext requestContext)
    {
        return new AuthenticatedUserContext
        {
            UserId = requestContext.UserId,
            EntraOid = requestContext.EntraOid,
            Customer = null,
            Roles = requestContext.Roles,
            IsProvisioned = true,
            IsPartnerUser = requestContext.IsPartnerUser
        };
    }
}
