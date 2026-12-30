using Platform.API.Services;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class CustomerModuleRoutes
{
    private sealed record Option(string Key, [property: System.Text.Json.Serialization.JsonRequired] bool Enabled);
    private sealed record Selection(string[]? EnabledModules, Option[]? Original);

    public static void MapCustomerModuleRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        var modules = app.MapGroup("/api/v1/customers/{customerId:guid}")
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers();
        modules.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            return !actor.IsPartnerUser && actor.Roles.Contains(CustomerRoles.Admin, StringComparer.Ordinal)
                ? await next(context)
                : jsonMessage(403, "Only your organisation’s customer administrators can manage portal modules.");
        });

        modules.MapGet("/modules", async (Guid customerId, PlatformDbContext db, CancellationToken token) =>
            Results.Ok(Options(await db.Customers.AsNoTracking().SingleAsync(c => c.Id == customerId, token))));

        modules.MapPut("/modules", async (Guid customerId, Selection input, HttpContext http, PlatformDbContext db,
            IAuditService audit, CancellationToken token) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR UPDATE")
                .SingleAsync(token);
            if (customer.Status != "active")
                return jsonMessage(403, "Your account has been suspended. Please contact your partner.");
            if (input.Original is not { } original || original.Any(item => item == null))
                return jsonMessage(400, "Reload the page to include the original module settings.");
            var current = Options(customer);
            if (current.Length != original.Length || !current.ToHashSet().SetEquals(original))
                return jsonMessage(409, "The modules changed in the meantime. Reload the page and choose again.");
            var permitted = current.Select(item => item.Key).ToArray();
            if (input.EnabledModules is not { } enabled || enabled.Except(permitted).Any())
                return jsonMessage(400, "Choose only modules offered by your partner. Reload the page to see the current list.");

            // Keep choices for withdrawn modules, even when the administrator changes other switches.
            var before = customer.DisabledModules;
            var after = before.Except(permitted, StringComparer.OrdinalIgnoreCase).Concat(permitted.Except(enabled)).ToArray();
            if (!before.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after))
            {
                customer.DisabledModules = after;
                customer.UpdatedAt = DateTimeOffset.UtcNow;
                await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                    "customer.disabled_modules.changed", "customer", customerId, "success", new { before, after }, token);
            }
            await transaction.CommitAsync(token);
            return Results.Ok(Options(customer));
        });
    }

    // Only choices that the caller can see and the customer can still reverse.
    internal static string[] CustomerDisabled(string[] allowed, string[] disabled, ResolvedRequestContext actor) =>
        disabled.Intersect(allowed, StringComparer.OrdinalIgnoreCase)
            .Where(key => actor.RoleIncludes(key.ToLowerInvariant())).Select(key => key.ToLowerInvariant()).ToArray();

    private static Option[] Options(Customer customer) => CustomerAdminService.PermittedModules(customer)
        .Select(key => new Option(key, !customer.DisabledModules.Contains(key, StringComparer.OrdinalIgnoreCase))).ToArray();
}
