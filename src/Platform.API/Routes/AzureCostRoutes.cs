using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class AzureCostRoutes
{
    public static void MapAzureCostRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").RequireAuthorization();
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Results.Json(new { message = "Only partner administrators can manage Azure usage." }, statusCode: 403);
            return await BillingRoutes.HandleAsync(context, next);
        });
        var uploads = admin.MapGroup("/billing/azure-costs/uploads");
        uploads.MapGet("", async (PlatformDbContext db, CancellationToken token) =>
            Results.Ok((await db.AzureCostUploads.AsNoTracking().OrderByDescending(x => x.Month).ThenByDescending(x => x.Active)
                .Select(x => new { x.Id, x.Month, x.Billed, x.Currency, x.DataThrough, x.FileName, x.UploadedAt,
                    UploadedBy = db.Users.Where(u => u.Id == x.UploadedBy).Select(u => u.DisplayName).FirstOrDefault(),
                    x.RowCount, x.UnmatchedCustomers, x.Active }).ToListAsync(token))
                .Select(x => new { x.Id, month = x.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture), x.Billed,
                    x.Currency, x.DataThrough, x.FileName, x.UploadedAt, x.UploadedBy, x.RowCount, x.UnmatchedCustomers, x.Active })));
        uploads.MapPost("", async (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            var actor = http.GetRequiredResolvedRequestContext().UserId;
            try
            {
                if (http.Request.ContentLength > PriceListReader.MaxFile) throw new BillingError("Choose a file up to 96 MB.", 413);
                if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = PriceListReader.MaxFile;
                var name = Uri.UnescapeDataString(http.Request.Headers["X-File-Name"].ToString());
                var id = await new AzureCostImport(db, audit).UploadAsync(http.Request.Body, name, actor, token);
                return Results.Ok(new { id });
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                await audit.WriteAsync(null, actor, "billing.azure_usage.failed", "azure_usage", null, "failure", new { }, token);
                throw;
            }
        });
        async Task<IResult> Change(Guid id, HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token)
        {
            await new AzureCostImport(db, audit).ChangeAsync(id, HttpMethods.IsDelete(http.Request.Method),
                http.GetRequiredResolvedRequestContext().UserId, token);
            return Results.Ok(new { id });
        }
        uploads.MapPost("/{id:guid}/activate", Change);
        uploads.MapDelete("/{id:guid}", Change);
        admin.MapGet("/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, PlatformDbContext db, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, true, token));
        app.MapGet("/api/v1/customers/{customerId:guid}/azure/costs", (Guid customerId, string? month, PlatformDbContext db, CancellationToken token) =>
            AzureCostReport.ReadAsync(db, customerId, month, false, token))
            .RequireAuthorization().RequireCustomerScope().RequireModule("azure").RequireModule("costs")
            .AddEndpointFilter(async (context, next) =>
            {
                var user = context.HttpContext.GetRequiredResolvedRequestContext();
                // Middleware enforces the last module. This report also requires Azure access.
                if (!user.CanOpen("azure") || !(user.IsPartnerUser || CustomerRoles.CanReadBilling(user.Roles)))
                    return Results.Json(new { message = "You need access to Azure and Billing." }, statusCode: 403);
                return await BillingRoutes.HandleAsync(context, next);
            });
    }
}
