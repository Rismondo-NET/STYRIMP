using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

internal static class CustomerIdentityRoutes
{
    private sealed record Decision(string? ExpectedState, string? Role, Guid? GuestId, string? ExpectedRevision, bool? MayRequestChanges);

    internal static void MapCustomerIdentityRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> message)
    {
        var signIn = app.MapGroup("/api/v1/customer-sign-in").RequireAuthorization().SkipResolvedRequestContext()
            .OpenToCustomers().WithMetadata(new FlytimpRoutes.NoStore(), new CustomerAppRequired());
        signIn.MapGet("", Status);
        signIn.MapPost("", Status);

        async Task<IResult> Status(HttpContext http, CustomerRequestLimit limit)
        {
            if (http.Features.Get<CustomerPerson>() is not { } person)
                return message(403, "Use customer sign-in to check access.");
            var service = http.Identities();
            var token = http.RequestAborted;
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (!limit.Allow(person))
                    return message(429, "Too many sign-in requests. Try again in a minute.");
                await service.RequestAsync(person, token);
            }
            var facts = await service.ReadAsync(person, token);
            if (facts != null && IdentityStates.RoleOf(facts) != null)
                return Results.Ok(new { status = "approved", message = "You can open the customer portal." });
            if (facts is { State: IdentityState.Pending, SameTenant: true, CustomerActive: true, SignInEnabled: true, Hold: false })
                return Results.Ok(new { status = "pending", message = "Your partner is reviewing your request." });
            if (facts is { SameTenant: true, State: IdentityState.Approved or IdentityState.Suspended })
            {
                var reason = facts.State == IdentityState.Suspended ? "person_suspended"
                    : !facts.CustomerActive ? "organisation_suspended"
                    : facts.Hold && facts.SignInEnabled ? "recovery_hold" : null;
                if (reason != null)
                    return Results.Ok(new { status = "refused", message = "Access was refused. Contact your partner.", reason });
            }
            return Results.Ok(new { status = "refused", message = "Access was refused. Contact your partner." });
        }

        var admin = app.MapGroup("/api/v1/admin/customers/{customerId:guid}/identities")
            .RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore(), new CustomerAppRequired());
        admin.MapGet("", async (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return message(403, "Only partner administrators can review sign-in requests.");
            return Results.Ok(await (await SignInAccounts.IdentitiesAsync(db, token)).AsNoTracking().Where(i => i.CustomerId == customerId)
                .OrderByDescending(i => i.RequestedAt).Select(i => new
                {
                    i.Id, i.UserId, i.ObjectId, i.DisplayName, i.Email, status = i.Status.ToString(), i.Role, i.MayRequestChanges, revision = CustomerIdentityService.DecisionRevision(i.DecidedAt, i.MayRequestChanges),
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
        // This retired command also answers when the portal app is absent.
        app.MapPost("/api/v1/admin/customers/{customerId:guid}/identities/{identityId:guid}/return-to-guest",
            (HttpContext http) => http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal)
                ? message(410, "Guest sign-in has ended. Use organisation sign-in instead.")
                : message(403, "Only partner administrators can change customer sign-in."))
            .RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());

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
                    input.MayRequestChanges.HasValue && (input.ExpectedRevision == null || change is not (IdentityChange.Approve or IdentityChange.ChangeRole)) ||
                    input.GuestId != null && change != IdentityChange.Approve)
                    return message(400, "Check the current state, role and selected record and try again.");
                var service = http.Identities();
                return await service.ChangeAsync(customerId, identityId, actor.UserId, expected, change, input.Role, input.GuestId, token, input.ExpectedRevision, input.MayRequestChanges)
                    ? Results.NoContent() : service.SuspendedGuestLink
                        ? message(409, "This record is suspended. Approve the request without continuing it.")
                        : message(409, "This change is no longer available. Reload the request and check its status.");
            });
        }
    }
}

// The API sees only the web server's address, and anyone in any tenant can hold a valid token.
// So every counter belongs to one person or tenant, and nobody can use up the limit of another customer.
internal sealed class CustomerRequestLimit(TimeProvider clock)
{
    private readonly Dictionary<(Guid Tenant, Guid Person), int> counts = [];
    private long minute;

    internal bool Allow(CustomerPerson person)
    {
        lock (counts)
        {
            var now = clock.GetUtcNow().ToUnixTimeSeconds() / 60;
            if (now != minute)
            {
                counts.Clear();
                minute = now;
            }
            var self = (person.TenantId, person.ObjectId);
            var tenant = (person.TenantId, Guid.Empty);
            var byPerson = counts.GetValueOrDefault(self);
            var byTenant = counts.GetValueOrDefault(tenant);
            if (byPerson >= 10 || byTenant >= 300) return false;
            counts[self] = byPerson + 1;
            counts[tenant] = byTenant + 1;
            return true;
        }
    }
}
