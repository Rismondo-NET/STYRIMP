using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

internal static class CustomerIdentityRoutes
{
    private sealed record Decision(string? ExpectedState, string? Role, Guid? GuestId);

    internal static void MapCustomerIdentityRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> message)
    {
        var signIn = app.MapGroup("/api/v1/customer-sign-in").RequireAuthorization().SkipResolvedRequestContext()
            .OpenToCustomers().WithMetadata(new FlytimpRoutes.NoStore());
        signIn.MapGet("", Status);
        signIn.MapPost("", Status);

        async Task<IResult> Status(HttpContext http, CustomerRequestLimit limit)
        {
            if (http.Features.Get<CustomerPerson>() is not { } person)
                return message(403, "Use customer sign-in to check access.");
            var service = http.Identities()!;
            var token = http.RequestAborted;
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (!limit.Allow(person, http.Connection.RemoteIpAddress?.ToString() ?? "unknown"))
                    return message(429, "Too many sign-in requests. Try again in a minute.");
                await service.RequestAsync(person, token);
            }
            var facts = await service.ReadAsync(person, token);
            if (facts != null && IdentityStates.RoleOf(facts) != null)
                return Results.Ok(new { status = "approved", message = "You can open the customer portal." });
            if (facts is { State: IdentityState.Pending, SameTenant: true, CustomerActive: true, SignInEnabled: true, Hold: false })
                return Results.Ok(new { status = "pending", message = "Your partner is reviewing your request." });
            return Results.Ok(new { status = "refused", message = "Access was refused. Contact your partner." });
        }

        var admin = app.MapGroup("/api/v1/admin/customers/{customerId:guid}/identities")
            .RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        admin.MapGet("", async (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return message(403, "Only partner administrators can review sign-in requests.");
            return Results.Ok(await db.CustomerIdentities.AsNoTracking().Where(i => i.CustomerId == customerId)
                .OrderByDescending(i => i.RequestedAt).Select(i => new
                {
                    i.Id, i.UserId, i.ObjectId, i.DisplayName, i.Email, status = i.Status.ToString(), i.Role,
                    i.RequestedAt, i.LastSignInAt, i.DecidedAt, i.GuestBlocked
                }).ToListAsync(token));
        });

        Map("approve", IdentityChange.Approve);
        Map("reject", IdentityChange.Reject);
        Map("change-role", IdentityChange.ChangeRole);
        Map("suspend", IdentityChange.Suspend);
        Map("reactivate", IdentityChange.Reactivate);
        Map("revoke", IdentityChange.Revoke);
        Map("allow-request", IdentityChange.AllowRequest);
        Map("return-to-guest", IdentityChange.ReturnToGuest);

        void Map(string action, IdentityChange change)
        {
            admin.MapPost("/{identityId:guid}/" + action, async (Guid customerId, Guid identityId, Decision input,
                HttpContext http, CancellationToken token) =>
            {
                var actor = http.GetRequiredResolvedRequestContext();
                if (!actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                    return message(403, "Only partner administrators can change customer sign-in.");
                if (!Enum.TryParse<IdentityState>(input.ExpectedState, out var expected) || expected.ToString() != input.ExpectedState ||
                    !Enum.IsDefined(expected) ||
                    (change is IdentityChange.Approve or IdentityChange.ChangeRole ? !IdentityStates.IsAssignable(input.Role) : input.Role != null) ||
                    input.GuestId != null && change != IdentityChange.Approve)
                    return message(400, "Check the current state, role and guest selection and try again.");
                if (http.Identities() is not { } service)
                    return message(403, "Customer access cannot be checked. Contact your administrator.");
                return await service.ChangeAsync(customerId, identityId, actor.UserId, expected, change, input.Role, input.GuestId, token)
                    ? Results.NoContent() : message(409, "This change is no longer available. Reload the request and check its status.");
            });
        }
    }
}

// Minute windows like the certificate API. The web server can be the only address the API sees,
// so one person gets far less than an address and cannot keep others from signing in.
// Count each attempt once, even when both the person and the address are new.
internal sealed class CustomerRequestLimit(TimeProvider clock)
{
    private readonly Dictionary<string, int> counts = [];
    private long minute;
    private int total;

    internal bool Allow(CustomerPerson person, string address)
    {
        var key = $"{person.TenantId}/{person.ObjectId}";
        lock (counts)
        {
            var now = clock.GetUtcNow().ToUnixTimeSeconds() / 60;
            if (now != minute)
            {
                counts.Clear();
                total = 0;
                minute = now;
            }
            var byPerson = counts.GetValueOrDefault(key);
            var byAddress = counts.GetValueOrDefault(address);
            if (total >= 300 || byPerson >= 10 || byAddress >= 120) return false;
            counts[key] = byPerson + 1;
            counts[address] = byAddress + 1;
            total++;
            return true;
        }
    }
}
