using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

/// <summary>
/// Labels that partner staff put on customers. Only exact Partner.Admin reads or changes them, and no answer
/// to a customer, to a device operator or to another system ever contains them.
/// </summary>
public static class CustomerTagRoutes
{
    private const string Root = "/api/v1/admin/customers";
    private sealed record Selection(string[]? Tags, string[]? Original);
    private sealed record TagUse(string Name, int Customers);
    private sealed record Spelling(string Value);

    internal static Task<List<string>> InUseAsync(PlatformDbContext db, CancellationToken token) =>
        db.Database.SqlQuery<Spelling>($"SELECT DISTINCT unnest(tags) AS \"Value\" FROM customers").Select(s => s.Value).ToListAsync(token);

    public static void MapCustomerTagRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        IResult Forbidden() => jsonMessage(403, "Only partner administrators can use customer tags.");

        // Every tag that a customer has, once. A tag that no customer has any longer is not listed.
        app.MapGet(Root + "/tags", async Task<IResult> (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            if (http.Request.Query.Count != 0) return jsonMessage(400, "Reload the page and try again.");
            var items = await db.Database.SqlQuery<TagUse>($"""
                SELECT t AS "Name", count(*)::int AS "Customers"
                FROM customers c CROSS JOIN LATERAL unnest(c.tags) AS t
                GROUP BY t ORDER BY lower(t), t
                """).ToListAsync(token);
            return Results.Ok(new { items });
        }).RequireAuthorization();

        app.MapPut(Root + "/{customerId:guid}/tags", async Task<IResult> (Guid customerId, Selection input, HttpContext http,
            PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            if (input.Original is not { } original || original.Any(tag => tag == null))
                return jsonMessage(400, "Reload the page to include the original tags.");

            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // One change at a time, so two spellings of a tag cannot appear together and no change is lost.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('styrimp.customer-tags', 0))", token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR UPDATE")
                .SingleOrDefaultAsync(token);
            if (customer == null) return jsonMessage(404, "This customer is unavailable. Choose another customer.");
            if (!CustomerTags.SameSet(customer.Tags, original))
                return Results.Json(new { message = "The tags changed in the meantime. Check them and save again.", tags = customer.Tags }, statusCode: 409);
            var inUse = await InUseAsync(db, token);
            if (CustomerTags.Prepare(input.Tags, inUse, out var tags) is { } problem) return jsonMessage(400, problem);

            var (added, removed) = CustomerTags.Difference(customer.Tags, tags);
            if (added.Length + removed.Length > 0)
            {
                customer.Tags = tags;
                customer.UpdatedAt = DateTimeOffset.UtcNow;
                await audit.WriteAsync(customerId, actor.UserId, "customer.tags.changed", "customer", customerId, "success",
                    new { added, removed }, token);
            }
            await transaction.CommitAsync(token);
            return Results.Ok(new { id = customerId, tags = customer.Tags });
        }).RequireAuthorization();
    }
}
