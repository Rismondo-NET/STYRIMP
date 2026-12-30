using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class FirstCustomerTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    private const string Login = "/api/auth/sync-login";
    private const string Secret = "/api/v1/admin/client-secrets/" + ClientSecretKeys.Customer;
    private const string Recovery = "/api/v1/admin/access-recovery";

    private async Task Audit(string action, int count = 1) =>
        Assert.Equal(count, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(e => e.Action == action && e.Result == "success", Token)));

    [Fact]
    public async Task From_empty_installation_to_access_review_and_guest_rollback()
    {
        var connection = await db.UseDatabaseAsync(async d =>
        {
            Assert.False(await d.Users.AnyAsync(Token));
            Assert.False(await d.Customers.AnyAsync(Token));
            // DatabaseFactory enables guests for older tests. Restore the installation default.
            await d.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.NewGuests, false), Token);
            return d.Database.GetConnectionString();
        });
        using var storage = new RotationFixture();
        using var factory = new ApiFactory();
        using var app = Create(factory, connection, realHold: true, storage: storage);
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        var login = await (await staff.PostAsync(Login, null, Token)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True(login.GetProperty("isProvisioned").GetBoolean());
        Assert.Equal("Partner.Admin", Assert.Single(login.GetProperty("roles").EnumerateArray()).GetString());
        await Audit("user.provisioned");

        var tenant = Guid.NewGuid().ToString();
        db.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "contoso" };
        (await staff.PostAsJsonAsync("/api/admin/customers", new { tenantId = tenant, name = "Contoso" }, Token)).EnsureSuccessStatusCode();
        var customer = await db.UseDatabaseAsync(d => d.Customers.SingleAsync(Token));
        await Audit("customer.created");
        async Task SaveApp()
        {
            var result = await staff.PutAsJsonAsync(Secret, new
            {
                clientId = portal, value = "synthetic", expiresAt = DateTimeOffset.UtcNow.AddDays(40),
                expectedRevision = storage.Store.Read(true).Revision
            }, Token);
            result.EnsureSuccessStatusCode();
            Assert.Equal(Guid.Parse(portal), storage.Store.CustomerId());
        }
        Assert.Null(storage.Store.CustomerId());
        await SaveApp();
        Assert.Equal(1, storage.Validator.Calls);
        await Audit("client_secret.success");
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{Settings}/{customer.Id}",
            new { enabled = true, expectedEnabled = false }, Token)).StatusCode);
        await Audit("customer_sign_in.changed");

        // Without the delegated scope there is no evidence of consent. Token roles alone never grant access.
        using var unscoped = Client(app, Jwt(tenant, c => c.Remove("scp")));
        Assert.Equal(Unauthorized, (await unscoped.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await unscoped.GetAsync(Me, Token)).StatusCode);
        Assert.False(await db.UseDatabaseAsync(d => d.CustomerIdentities.AnyAsync(Token)));
        HttpClient Person(string? email) => Client(app, Jwt(tenant, c =>
        {
            c["name"] = "Contoso member";
            if (email != null) c["email"] = email;
        }));
        using var client = Person("member@contoso.test");
        async Task Blocked() => Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        await Blocked();
        for (var n = 0; n < 2; n++)
            Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        await Blocked();
        await Audit("customer_identity.requested");
        var identity = await db.UseDatabaseAsync(d => d.CustomerIdentities.SingleAsync(Token));
        var path = $"/api/v1/admin/customers/{customer.Id}/identities";
        var changes = 0;
        async Task Decide(string action, string expectedState, string? role = null)
        {
            Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{path}/{identity.Id}/{action}", new { expectedState, role }, Token)).StatusCode);
            await Audit("customer_identity.changed", ++changes);
        }
        Assert.Equal(BadRequest, (await staff.PostAsJsonAsync($"{path}/{identity.Id}/approve", new { expectedState = "Pending" }, Token)).StatusCode);
        await Blocked();
        await Decide("approve", "Pending", "Customer.LicenseManager");
        async Task Profile(string role)
        {
            var me = await client.GetFromJsonAsync<JsonElement>(Me, Token);
            Assert.Equal(role, Assert.Single(me.GetProperty("roles").EnumerateArray()).GetString());
            Assert.Equal(customer.Id, me.GetProperty("customerId").GetGuid());
        }
        async Task<string[]> Modules() => (await client.GetFromJsonAsync<JsonElement[]>("/api/v1/modules", Token))!
            .Where(m => m.GetProperty("enabled").GetBoolean()).Select(m => m.GetProperty("key").GetString()!).ToArray();
        Task<string?> Contact() => db.UseDatabaseAsync(d => d.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.ContactEmail).SingleAsync(Token));
        await Profile("Customer.LicenseManager");
        Assert.Empty(await Modules());
        Assert.Equal("member@contoso.test", await Contact());
        foreach (var email in new[] { null, "new@contoso.test", "Contoso <a@contoso.test>", "new@contoso.test" })
        {
            using var next = Person(email);
            (await next.PostAsync(SignIn, null, Token)).EnsureSuccessStatusCode();
            Assert.Equal(email == "new@contoso.test" ? email : null, await Contact());
        }
        await Audit("user.updated", 4);
        (await staff.PatchAsJsonAsync($"/api/admin/customers/{customer.Id}/modules",
            new { allowedModules = new[] { "autopilot", "licenses" } }, Token)).EnsureSuccessStatusCode();
        await Audit("customer.allowed_modules.updated");
        Assert.Equal(["licenses"], await Modules());
        await Decide("change-role", "Approved", "Customer.Viewer");
        await Profile("Customer.Viewer");
        Assert.Equal(["autopilot", "licenses"], await Modules());
        await Decide("suspend", "Approved");
        (await client.PostAsync(SignIn, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal("new@contoso.test", await Contact());
        await Blocked();
        await Decide("revoke", "Suspended");
        await Blocked();
        await Decide("allow-request", "Revoked");
        (await client.PostAsync(SignIn, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal("new@contoso.test", await Contact());
        await Blocked();
        await Decide("approve", "Pending", "Customer.Viewer");
        Assert.Equal("new@contoso.test", await Contact());
        await Profile("Customer.Viewer");

        (await staff.PostAsJsonAsync(Secret + "/installation", new { expectedRevision = storage.Store.Read(true).Revision }, Token)).EnsureSuccessStatusCode();
        await Audit("client_secret.success", 2);
        Assert.Null(storage.Store.CustomerId());
        Assert.Equal(NotFound, (await client.GetAsync(SignIn, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.True(await db.UseDatabaseAsync(d => d.Access.RunAsync("stage", token: Token)));
        await Audit("access.paused");
        await SaveApp();
        await Audit("client_secret.success", 3);
        await Blocked();
        var review = await staff.GetFromJsonAsync<AccessReview>(Recovery, Token);
        (await staff.PostAsJsonAsync(Recovery + "/check", new RecoveryConfirmation(review!.Revision, []), Token)).EnsureSuccessStatusCode();
        await Blocked();
        await Audit("access.checked");
        review = await staff.GetFromJsonAsync<AccessReview>(Recovery, Token);
        (await staff.PostAsJsonAsync(Recovery + "/open-all", new RecoveryConfirmation(review!.Revision,
            [Assert.Single(review.Customers).Fingerprint]), Token)).EnsureSuccessStatusCode();
        await Audit("access.opened");
        await Profile("Customer.Viewer");

        // Rollback requires a previous guest, separate from the first customer-native user.
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(Settings + "/new-guests", new { enabled = true, expectedEnabled = false }, Token)).StatusCode);
        await Audit("new_guests.changed");
        var guestKey = Guid.NewGuid().ToString();
        using var guest = Client(app, Jwt(Partner, c =>
        {
            c["azp"] = c["aud"] = Staff;
            c["sub"] = c["oid"] = guestKey;
            c["idp"] = Issuer(tenant);
            c["roles"] = new[] { "Customer.Viewer" };
            c["email"] = "guest@contoso.test";
        }));
        var guestId = (await (await guest.PostAsync(Login, null, Token)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token))
            .GetProperty("userId").GetGuid();
        await Audit("user.provisioned", 2);
        using var linked = Client(app, Jwt(tenant, c =>
        {
            c["oid"] = Guid.NewGuid().ToString();
            c["email"] = "native@contoso.test";
        }));
        (await linked.PostAsync(SignIn, null, Token)).EnsureSuccessStatusCode();
        await Audit("customer_identity.requested", 2);
        identity = await db.UseDatabaseAsync(d => d.CustomerIdentities.SingleAsync(i => i.Status == IdentityState.Pending, Token));
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{path}/{identity.Id}/approve",
            new { expectedState = "Pending", guestId, role = "Customer.Viewer" }, Token)).StatusCode);
        await Audit("customer_identity.changed", ++changes);
        Assert.Equal("native@contoso.test", await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == guestId).Select(u => u.ContactEmail).SingleAsync(Token)));
        Assert.Equal(Forbidden, (await guest.PostAsync(Login, null, Token)).StatusCode);
        Assert.Equal(guestId, (await linked.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid());
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{path}/{identity.Id}/return-to-guest", new { expectedState = "Approved" }, Token)).StatusCode);
        await Audit("customer_identity.returned");
        Assert.Equal(Forbidden, (await linked.GetAsync(Me, Token)).StatusCode);
        (await guest.PostAsync(Login, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(guestId, (await guest.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid());
    }
}
