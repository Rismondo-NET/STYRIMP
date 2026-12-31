using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Platform.API.Services;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public abstract class LocalCustomerAuthentication(DatabaseFactory database) : IDisposable
{
    protected readonly DatabaseFactory db = database;
    protected const string Staff = "00000000-0000-0000-0000-000000000002";
    protected const string Partner = "00000000-0000-0000-0000-000000000001";
    protected const string SignIn = "/api/v1/customer-sign-in";
    protected const string Me = "/api/v1/me";
    protected const string Settings = "/api/v1/admin/customer-sign-in";

    protected readonly string portal = Guid.NewGuid().ToString();
    protected readonly string oid = Guid.NewGuid().ToString();
    private readonly RSA rsa = RSA.Create(2048);
    protected readonly Hold hold = new();
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static string Issuer(string tid) => $"https://login.microsoftonline.com/{tid}/v2.0";
    private RsaSecurityKey Key => new(rsa) { KeyId = "test" };
    public void Dispose() => rsa.Dispose();

    protected sealed class Hold : ICustomerAccessHold
    {
        internal bool Held;
        public Task<bool> IsHeldAsync(CancellationToken token) => Task.FromResult(Held);
    }

    private protected WebApplicationFactory<Program> Create(ApiFactory factory, string? connection = null,
        string? keyTenant = "{tenantid}", bool realHold = false, RotationFixture? storage = null) => factory.WithWebHostBuilder(builder =>
    {
        if (storage == null)
        {
            builder.UseSetting("CustomerPortal:ClientSecret", "synthetic");
            builder.UseSetting("CustomerPortal:ClientId", portal);
        }
        builder.UseSetting("PartnerCenter:TenantId", Partner);
        builder.ConfigureTestServices(services =>
        {
            if (storage != null)
            {
                services.AddSingleton(storage.Store);
                services.AddSingleton<IClientSecretValidator>(storage.Validator);
            }
            if (connection != null)
            {
                services.AddSingleton(new AccessRecordStore(db.AccessDirectory));
                services.RemoveAll<DbContextOptions<PlatformDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<PlatformDbContext>>();
                services.AddDbContext<PlatformDbContext>(o => o.UseNpgsql(connection));
            }
            services.RemoveAll<IPartnerCenterAdapter>();
            services.AddSingleton((IPartnerCenterAdapter)(object)db.PartnerCenter);
            if (!realHold)
            {
                services.RemoveAll<ICustomerAccessHold>();
                services.AddSingleton<ICustomerAccessHold>(hold);
            }
            foreach (var scheme in new[] { "Bearer", CustomerAuthentication.Scheme })
            {
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "test" });
                if (keyTenant != null) jwk.AdditionalData["issuer"] = Issuer(keyTenant);
                var metadata = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer(scheme == "Bearer" ? Partner : "{tenantid}"),
                    JsonWebKeySet = new JsonWebKeySet { Keys = { jwk } },
                    SigningKeys = { jwk }
                };
                services.PostConfigure<JwtBearerOptions>(scheme, options =>
                {
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
                    // The staff issuer validator has its own discovery client, separate from the bearer handler.
                    if (scheme == "Bearer")
                        options.TokenValidationParameters.ValidIssuer = metadata.Issuer;
                });
            }
        });
    });

    protected string Jwt(string tid, Action<Dictionary<string, object>>? edit = null, bool signed = true, bool expired = false)
    {
        var claims = new Dictionary<string, object>
        {
            ["tid"] = tid, ["oid"] = oid, ["sub"] = oid, ["iss"] = Issuer(tid), ["aud"] = portal,
            ["azp"] = portal, ["scp"] = CustomerToken.Scope, ["acct"] = "0", ["amr"] = new[] { "mfa" },
            ["roles"] = new[] { "Partner.Admin" }, ["ver"] = "2.0", ["idp"] = Issuer(Partner)
        };
        edit?.Invoke(claims);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims, NotBefore = DateTime.UtcNow.AddHours(-2), Expires = DateTime.UtcNow.AddHours(expired ? -1 : 1),
            SigningCredentials = signed ? new SigningCredentials(Key, SecurityAlgorithms.RsaSha256) : null
        });
    }

    protected static HttpClient Client(WebApplicationFactory<Program> app, string jwt)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }
}

public sealed class CustomerAuthenticationTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Admin_can_turn_off_without_an_app_but_cannot_enable_it()
    {
        var customer = await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true);
        using var admin = await db.AddPartnerAsync();
        using var devices = await db.AddPartnerAsync("Partner.DeviceOperator");
        var path = $"{Settings}/{customer.Customer.Id}";
        var off = new { expectedEnabled = true, enabled = false, expectedApproved = 0 };
        foreach (var client in new[] { customer.Client, devices })
        {
            foreach (var url in new[] { Settings, Settings + "/requests", Settings + "/guests", path + "/guests" })
                Assert.Equal(Forbidden, (await client.GetAsync(url, Token)).StatusCode);
            Assert.Equal(Forbidden, (await client.PostAsJsonAsync(path, off, Token)).StatusCode);
            Assert.Equal(Forbidden, (await client.PostAsJsonAsync($"{path}/guests/{Guid.NewGuid()}",
                new { expectedSuspendedAt = (string?)null, suspended = true }, Token)).StatusCode);
        }
        var settings = await admin.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.False(settings.GetProperty("configured").GetBoolean());
        Assert.Equal("storage", settings.GetProperty("appProblem").GetString());
        Assert.Equal(NoContent, (await admin.PostAsJsonAsync(path, off, Token)).StatusCode);
        Assert.Equal(Conflict, (await admin.PostAsJsonAsync(path, off, Token)).StatusCode);
        Assert.Equal(Conflict, (await admin.PostAsJsonAsync(path, new { expectedEnabled = false, enabled = true }, Token)).StatusCode);
        Assert.True(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e =>
            e.CustomerId == customer.Customer.Id && e.Action == "customer_sign_in.changed", Token)));
    }

    [Fact]
    public async Task Account_sources_and_observed_activity_follow_identity_and_tenant_even_with_the_same_address()
    {
        var first = (await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var second = (await db.AddLegacyCustomerAsync()).Customer;
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        using var factory = new ApiFactory();
        using var storage = new RotationFixture();
        using var app = Create(factory, connection, storage: storage);
        async Task Save(Guid id) => await storage.Service.ReplaceAsync(ClientSecretKeys.Customer, "synthetic",
            DateTimeOffset.UtcNow.AddDays(10), storage.Revision(true), null, "console", null, Token, id);
        await Save(Guid.Parse(portal));
        using var client = Client(app, Jwt(first.TenantId, c => c["email"] = "user@example.test"));
        using var admin = await db.AddPartnerAsync();
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        // An installation with no app still reports the tenant history.
        var settings = await admin.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("clientId").ValueKind);
        JsonElement Customer(Guid id) => settings.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id);
        Assert.Equal(Customer(first.Id).GetProperty("lastSignInSeen").GetDateTimeOffset(),
            Customer(first.Id).GetProperty("lastRequestSeen").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, Customer(second.Id).GetProperty("lastSignInSeen").ValueKind);
        Assert.True(Customer(first.Id).GetProperty("hasGuestAccounts").GetBoolean());
        var request = await db.UseDatabaseAsync(d => d.CustomerIdentities.SingleAsync(i => i.CustomerId == first.Id, Token));
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        await db.UseDatabaseAsync(async d =>
        {
            d.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            return await d.SaveChangesAsync(Token);
        });
        var replacement = Guid.NewGuid();
        await AppReplacementTests.SwitchCustomerAsync(db, storage, replacement);
        var changed = await staff.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.Equal(replacement, changed.GetProperty("clientId").GetGuid());
        var history = changed.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == first.Id);
        Assert.Equal(Customer(first.Id).GetProperty("lastSignInSeen").GetDateTimeOffset(), history.GetProperty("lastSignInSeen").GetDateTimeOffset());
        Assert.False(history.TryGetProperty("consentVerified", out _));
        var decision = new { expectedState = "Pending", role = "Customer.Viewer" };
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"/api/v1/admin/customers/{first.Id}/identities/{request.Id}/approve", decision, Token)).StatusCode);
        async Task<JsonElement[]> People(Guid id) => (await admin.GetFromJsonAsync<JsonElement>($"/api/admin/customers/{id}", Token))
            .GetProperty("users").EnumerateArray().ToArray();
        var rows = await People(first.Id);
        Assert.Equal(2, rows.Length);
        Assert.All(rows, u => Assert.Equal("user@example.test", u.GetProperty("email").GetString()));
        Assert.Equal("Approved", rows.Single(u => u.GetProperty("accountSource").GetString() == "customer").GetProperty("approvalStatus").GetString());
        Assert.Single(rows, u => u.GetProperty("accountSource").GetString() == "guest");
        Assert.Equal("guest", Assert.Single(await People(second.Id)).GetProperty("accountSource").GetString());
        var guest = rows.Single(u => u.GetProperty("accountSource").GetString() == "guest");
        Assert.False(guest.GetProperty("guestSuspended").GetBoolean());
        Assert.Equal(Gone, (await admin.PostAsJsonAsync($"{Settings}/{first.Id}/guests/{guest.GetProperty("userId").GetGuid()}",
            new { expectedSuspendedAt = (string?)null, suspended = true }, Token)).StatusCode);
        Assert.False((await People(first.Id)).Single(u => u.GetProperty("accountSource").GetString() == "guest").GetProperty("guestSuspended").GetBoolean());
        settings = await admin.GetFromJsonAsync<JsonElement>(Settings, Token);
        Assert.True(Customer(first.Id).GetProperty("hasGuestAccounts").GetBoolean());
        await storage.Service.ClearAppAsync(ClientSecretKeys.Customer, "Restore original", Token);
        await storage.Service.ClearAsync(ClientSecretKeys.Customer, "Remove", Token);
        Assert.Equal("missing", (await staff.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("appProblem").GetString());
        await File.WriteAllTextAsync(Path.Combine(storage.Root, EncryptedClientSecretStore.CustomerFile), "broken", Token);
        Assert.Equal("unreadable", (await staff.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("appProblem").GetString());
        var alert = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{first.Id}/attention", Token);
        Assert.True(alert.GetProperty("customers")[0].GetProperty("signInUnavailable").GetBoolean());
    }

    [Fact]
    public async Task Counts_lists_and_account_details_include_only_the_matching_tenant_in_any_notation()
    {
        // Deliberately inconsistent records cannot share a recovery ledger with other tests.
        await using var isolated = new DatabaseFactory();
        await isolated.InitializeAsync();
        using var admin = await isolated.AddPartnerAsync();
        using var wrongCase = await isolated.AddPartnerAsync("partner.admin");
        using var devices = await isolated.AddPartnerAsync("Partner.DeviceOperator");
        var oid = Guid.NewGuid();
        foreach (var format in new[] { "B", "N", "D", "P", "X", "short", "upper", "spaced", "mismatch" })
        {
            var mismatch = format == "mismatch";
            // Leading zeros can be missing in the hexadecimal notation.
            var tenant = format == "short" ? Guid.Parse("0a0b0c0d-0e0f-0001-0203-040506070809") : Guid.NewGuid();
            var customer = (await isolated.AddLegacyCustomerAsync(configure: c =>
            {
                c.TenantId = format switch
                {
                    "upper" => tenant.ToString().ToUpperInvariant(), "spaced" or "short" or "mismatch" => tenant.ToString(), _ => tenant.ToString(format)
                };
                c.PortalSignInEnabled = true;
            })).Customer;
            var id = customer.Id;
            var home = mismatch ? Guid.NewGuid() : tenant;
            var detail = $"/api/admin/customers/{id}";
            Assert.Equal(Forbidden, (await wrongCase.GetAsync(detail, Token)).StatusCode);
            Assert.Equal(Forbidden, (await devices.GetAsync(detail, Token)).StatusCode);
            await isolated.UseDatabaseAsync(async d =>
            {
                var guest = await d.Users.SingleAsync(u => u.CustomerId == id, Token);
                guest.HomeTenantId = home.ToString();
                var odd = format == "spaced" ? $"\t{tenant} \n" : format == "short" ? " {0xa0b0c0d, 0xE 0F,0x1,{0x2,0x3,0x4,0x5,0x6,0x7,0x8,0x9}}" : null;
                Assert.True(odd == null || Guid.Parse(odd) == tenant);
                if (odd != null) (await d.Customers.SingleAsync(c => c.Id == id, Token)).TenantId = odd;
                var user = new User { Id = Guid.NewGuid(), CustomerId = id, HomeTenantId = home.ToString(),
                    EntraOid = oid.ToString(), Email = "private@example.test", DisplayName = format };
                d.Users.Add(user);
                var now = DateTimeOffset.UtcNow;
                var approved = new CustomerIdentity { Id = Guid.NewGuid(), UserId = user.Id, CustomerId = id, TenantId = home,
                    ObjectId = oid, DisplayName = format, Status = IdentityState.Approved, Role = "Customer.Viewer",
                    CreatedAt = now, UpdatedAt = now, RequestedAt = now, LastSignInAt = now };
                d.CustomerIdentities.AddRange(approved, new CustomerIdentity { Id = Guid.NewGuid(), CustomerId = id,
                    TenantId = home, ObjectId = Guid.NewGuid(), Status = IdentityState.Pending, CreatedAt = now, UpdatedAt = now, RequestedAt = now });
                d.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), CustomerId = id, TargetId = approved.Id,
                    Action = "customer_identity.requested", Result = "success", CreatedAt = now });
                return await d.SaveChangesAsync(Token);
            });
            var settings = await admin.GetFromJsonAsync<JsonElement>(Settings, Token);
            var row = settings.GetProperty("customers").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
            Assert.Equal(mismatch ? 0 : 1, row.GetProperty("approved").GetInt32());
            Assert.Equal(mismatch ? 0 : 1, row.GetProperty("pending").GetInt32());
            Assert.Equal(!mismatch, row.GetProperty("hasGuestAccounts").GetBoolean());
            Assert.Equal(!mismatch, row.GetProperty("hasCustomerAccounts").GetBoolean());
            Assert.Equal(mismatch ? 0 : 1, row.GetProperty("guests").GetInt32());
            foreach (var key in new[] { "lastSignInSeen", "lastRequestSeen", "oldestPendingAt" })
                Assert.Equal(mismatch, row.GetProperty(key).ValueKind == JsonValueKind.Null);
            var requests = await admin.GetFromJsonAsync<JsonElement>($"{Settings}/requests?customerId={id}&state=Approved", Token);
            var guests = await admin.GetFromJsonAsync<JsonElement>($"{Settings}/guests?customerId={id}", Token);
            Assert.Equal(mismatch ? 0 : 1, guests.GetProperty("total").GetInt32());
            var people = (await admin.GetFromJsonAsync<JsonElement>(detail, Token)).GetProperty("users").EnumerateArray().ToArray();
            Assert.Equal(2, people.Length);
            if (mismatch)
            {
                Assert.Empty(requests.GetProperty("items").EnumerateArray());
                Assert.All(people, person =>
                {
                    Assert.Equal(JsonValueKind.Null, person.GetProperty("accountSource").ValueKind);
                    Assert.Equal("Unknown", person.GetProperty("displayName").GetString());
                    foreach (var key in new[] { "email", "role", "entraOid" }) Assert.Empty(person.GetProperty(key).GetString()!);
                });
                var pending = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{id}/pending-access", Token);
                Assert.Equal(JsonValueKind.Null, pending.GetProperty("oldestPendingAt").ValueKind);
                foreach (var path in new[] { "/api/v1/admin/attention", $"/api/v1/customers/{id}/attention" })
                {
                    var alerts = await admin.GetFromJsonAsync<JsonElement>(path, Token);
                    Assert.Equal(JsonValueKind.Null, alerts.GetProperty("customers").EnumerateArray()
                        .Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("oldestPendingAt").ValueKind);
                }
            }
            else
            {
                var request = Assert.Single(requests.GetProperty("items").EnumerateArray());
                Assert.Equal(tenant, request.GetProperty("tenantId").GetGuid());
                Assert.Equal(oid, request.GetProperty("objectId").GetGuid());
                Assert.Equal(format, Assert.Single(people, p => p.GetProperty("accountSource").GetString() == "customer").GetProperty("displayName").GetString());
            }
            var off = new { enabled = false, expectedEnabled = true, expectedApproved = row.GetProperty("approved").GetInt32() };
            Assert.Equal(NoContent, (await admin.PostAsJsonAsync($"{Settings}/{id}", off, Token)).StatusCode);
            var after = (await admin.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("customers").EnumerateArray()
                .Single(r => r.GetProperty("id").GetGuid() == id);
            Assert.False(after.GetProperty("enabled").GetBoolean());
            Assert.Equal(mismatch ? 0 : 1, after.GetProperty("approved").GetInt32());
        }
    }

    [Fact]
    public async Task Missing_app_alert_is_only_for_active_customers_and_exact_partner_admins()
    {
        using var admin = await db.AddPartnerAsync();
        using var devices = await db.AddPartnerAsync("Partner.DeviceOperator");
        const string all = "/api/v1/admin/attention";
        async Task<bool> Alert(HttpClient client, string path, Guid id) =>
            (await client.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("customers").EnumerateArray()
                .Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("signInUnavailable").GetBoolean();
        foreach (var role in Platform.Core.Models.CustomerRoles.All)
        {
            var customer = await db.AddCustomerAsync(role, c => c.PortalSignInEnabled = true);
            using var viewer = customer.Client;
            var id = customer.Customer.Id;
            var scoped = $"/api/v1/customers/{id}/attention";
            Assert.True(await Alert(admin, scoped, id));
            Assert.False(await Alert(viewer, scoped, id));
            Assert.Equal(Forbidden, (await viewer.GetAsync(all, Token)).StatusCode);
            Assert.Equal(Forbidden, (await viewer.GetAsync(Settings, Token)).StatusCode);
            Assert.Equal(Forbidden, (await viewer.GetAsync($"/api/admin/customers/{id}", Token)).StatusCode);
            Assert.False(await Alert(devices, scoped, id));
            Assert.False(await Alert(devices, all, id));
            Assert.True(await Alert(admin, all, id));
        }
        var suspended = (await db.AddLegacyCustomerAsync(configure: c => { c.PortalSignInEnabled = true; c.Status = "suspended"; })).Customer;
        Assert.False(await Alert(admin, all, suspended.Id));
        Assert.False((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{suspended.Id}/pending-access", Token))
            .GetProperty("signInUnavailable").GetBoolean());
    }

    [Fact]
    public async Task Switch_checks_holds_suspension_and_approvals_and_preserves_a_guest_transfer()
    {
        var customer = (await db.AddLegacyCustomerAsync()).Customer;
        var connection = await db.UseDatabaseAsync(async database =>
        {
            database.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            await database.SaveChangesAsync(Token);
            return database.Database.GetConnectionString();
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, connection);
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        using var client = Client(app, Jwt(customer.TenantId));
        var path = $"{Settings}/{customer.Id}";
        async Task<HttpStatusCode> Set(bool enabled, int expectedApproved = 0) =>
            (await staff.PostAsJsonAsync(path, new { enabled, expectedEnabled = !enabled, expectedApproved }, Token)).StatusCode;
        hold.Held = true;
        Assert.Equal(Conflict, await Set(true));
        hold.Held = false;
        async Task Status(string status) => await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, status), Token));
        await Status("suspended");
        Assert.Equal(Conflict, await Set(true));
        await Status("active");
        Assert.Equal(NoContent, await Set(true));
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        async Task Counts(int pending, int approved)
        {
            var summary = await staff.GetFromJsonAsync<JsonElement>(Settings, Token);
            Assert.Equal(JsonValueKind.Null, summary.GetProperty("appProblem").ValueKind);
            var entry = summary.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == customer.Id);
            Assert.Equal(pending, entry.GetProperty("pending").GetInt32());
            Assert.Equal(approved, entry.GetProperty("approved").GetInt32());
            Assert.Equal(1 - approved, entry.GetProperty("guests").GetInt32());
            Assert.Equal(pending == 0, entry.GetProperty("oldestPendingAt").ValueKind == JsonValueKind.Null);
        }
        await Counts(1, 0);
        var guest = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(path + "/guests", Token))!).GetProperty("id").GetGuid();
        var admin = $"/api/v1/admin/customers/{customer.Id}/identities";
        var id = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!).GetProperty("id").GetGuid();
        var guestPath = $"{path}/guests/{guest}";
        var suspend = new { expectedSuspendedAt = (string?)null, suspended = true };
        Assert.Equal(Gone, (await staff.PostAsJsonAsync(guestPath, suspend, Token)).StatusCode);
        var decision = new { expectedState = "Pending", role = "Customer.Viewer", guestId = guest };
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{admin}/{id}/approve", decision, Token)).StatusCode);
        Assert.Equal(Gone, (await staff.PostAsJsonAsync(guestPath, suspend, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Settings + "/guests", Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.PostAsJsonAsync(guestPath, suspend, Token)).StatusCode);
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync($"{admin}/{id}/suspend",
            new { expectedState = "Approved", expectedRevision = "initial" }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Me, Token)).StatusCode);
        await Counts(0, 1);
        // The console sends the revision of the list back with every decision.
        async Task<HttpStatusCode> Decide(string action, string state)
        {
            var list = await staff.GetFromJsonAsync<JsonElement>($"{Settings}/requests?id={id}", Token);
            var expectedRevision = Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("revision").GetString();
            return (await staff.PostAsJsonAsync($"{admin}/{id}/{action}", new { expectedState = state, expectedRevision }, Token)).StatusCode;
        }
        Assert.Equal(NoContent, await Decide("suspend", "Approved"));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(NoContent, await Decide("reactivate", "Suspended"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(path, new { enabled = false, expectedEnabled = true }, Token)).StatusCode);
        Assert.Equal(Conflict, await Set(false));
        hold.Held = true;
        Assert.Equal(NoContent, await Set(false, 1));
        hold.Held = false;
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        var saved = await db.UseDatabaseAsync(d => d.CustomerIdentities.SingleAsync(i => i.Id == id, Token));
        Assert.True(saved.GuestBlocked);
        Assert.Equal(IdentityState.Approved, saved.Status);
        Assert.Equal(guest, saved.UserId);
    }

    [Fact]
    public async Task Paging_survives_tied_times_and_new_arrivals_and_only_admin_sees_pending_attention()
    {
        var customer = await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true);
        using var admin = await db.AddPartnerAsync();
        using var devices = await db.AddPartnerAsync("Partner.DeviceOperator");
        var now = DateTimeOffset.UtcNow;
        Task<Guid[]> Add(int count, DateTimeOffset time) => db.UseDatabaseAsync(async d =>
        {
            var rows = Enumerable.Range(0, count).Select(_ => new CustomerIdentity
            {
                Id = Guid.NewGuid(), TenantId = Guid.Parse(customer.Customer.TenantId), CustomerId = customer.Customer.Id,
                ObjectId = Guid.NewGuid(), Status = IdentityState.Pending, RequestedAt = time, UpdatedAt = time, CreatedAt = time
            }).ToArray();
            d.CustomerIdentities.AddRange(rows);
            await d.SaveChangesAsync(Token);
            return rows.Select(i => i.Id).ToArray();
        });
        var ids = await Add(101, now);
        var url = $"{Settings}/requests?customerId={customer.Customer.Id}&state=Pending";
        var cursor = "";
        var seen = new List<Guid>();
        for (var n = 0; n < 3; n++)
        {
            var page = await admin.GetFromJsonAsync<JsonElement>(url + cursor, Token);
            var items = page.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(n < 2 ? 50 : 1, items.Length);
            seen.AddRange(items.Select(i => i.GetProperty("id").GetGuid()));
            cursor = $"&before={Uri.EscapeDataString(items.Last().GetProperty("requestedAt").GetString()!)}&beforeId={seen.Last()}";
            if (n == 0) await Add(1, now.AddMinutes(1));
        }
        Assert.Equal(ids.Order(), seen.Order());
        var attention = $"/api/v1/customers/{customer.Customer.Id}/attention";
        foreach (var client in new[] { admin, devices })
        {
            var result = await client.GetFromJsonAsync<JsonElement>(attention, Token);
            Assert.Equal(client == admin, result.GetProperty("customers")[0].GetProperty("formerGuestsOnly").GetBoolean());
        }
        using var portal = await db.AddPortalUserAsync(customer.Customer, "Customer.Admin");
        foreach (var client in new[] { admin, devices, portal })
        {
            var result = await client.GetFromJsonAsync<JsonElement>(attention, Token);
            var row = result.GetProperty("customers")[0];
            Assert.Equal(client == admin, row.TryGetProperty("oldestPendingAt", out var date) && date.ValueKind == JsonValueKind.String);
        }
    }

    [Fact]
    public async Task Without_configuration_customer_routes_return_not_found()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(NotFound, (await client.GetAsync(SignIn, Token)).StatusCode);
        Assert.Equal(NotFound, (await client.GetAsync($"/api/v1/admin/customers/{Guid.NewGuid()}/identities", Token)).StatusCode);
    }

    [Fact]
    public async Task Invalid_secret_storage_turns_customer_sign_in_off_and_keeps_staff_requests_working()
    {
        using var factory = new ApiFactory();
        using var configured = Create(factory);
        using var app = configured.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CLIENT_SECRETS_ROOT", Path.GetTempPath());
            builder.UseSetting("CLIENT_SECRETS_ENCRYPTION_KEY", "malformed");
        });
        using var client = Client(app, Jwt(Guid.NewGuid().ToString()));
        Assert.Equal(NotFound, (await client.GetAsync(SignIn, Token)).StatusCode);
        // The staff handler answers. It refuses this token instead of failing the request.
        Assert.Equal(Unauthorized, (await client.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
    }

    [Fact]
    public async Task Saving_changing_and_removing_an_app_takes_effect_on_the_next_request()
    {
        using var storage = new RotationFixture();
        using var factory = new ApiFactory();
        using var configured = Create(factory);
        using var app = configured.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(storage.Store)));
        var tenant = Guid.NewGuid().ToString();
        using var client = Client(app, Jwt(tenant));
        Assert.Equal(NotFound, (await client.GetAsync(SignIn, Token)).StatusCode);
        async Task Save(Guid id) => await storage.Service.ReplaceAsync(ClientSecretKeys.Customer, "synthetic",
            DateTimeOffset.UtcNow.AddDays(10), storage.Revision(true), null, "console", null, Token, id);
        await Save(Guid.Parse(portal));
        Assert.Equal(Forbidden, (await client.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
        var next = Guid.NewGuid();
        await AppReplacementTests.SwitchCustomerAsync(db, storage, next);
        Assert.Equal(Unauthorized, (await client.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
        using var current = Client(app, Jwt(tenant, c => c["azp"] = c["aud"] = next.ToString()));
        Assert.Equal(Forbidden, (await current.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
        await storage.Service.ClearAppAsync(ClientSecretKeys.Customer, "Restore original", Token);
        await storage.Service.ClearAsync(ClientSecretKeys.Customer, "Remove", Token);
        Assert.Equal(NotFound, (await current.GetAsync(SignIn, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await current.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
    }

    [Fact]
    public async Task Invalid_tokens_never_create_requests()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory);
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        foreach (var token in new[]
        {
            Jwt(a, c => c.Remove("aud")), Jwt(a, c => c["aud"] = b), Jwt(a, c => c["aud"] = new[] { portal, Staff }),
            Jwt(a, c => c["azp"] = Staff), Jwt(a, c => c["ver"] = "1.0"), Jwt(a, c => c["oid"] = "invalid"),
            Jwt(a, c => c["iss"] = Issuer(b)), Jwt(b, c => c["iss"] = Issuer(a)), Jwt(a, c => c.Remove("tid")),
            Jwt(a, c => c["idtyp"] = "app"), Jwt(a, c => c.Remove("scp")), Jwt(Partner),
            Jwt("9188040d-6c67-4c5b-b112-36a304b66dad"), Jwt(a, c => c["acct"] = "1"), Jwt(a, c => c.Remove("acct")),
            Jwt(a, signed: false), Jwt(a, expired: true)
        })
        {
            using var invalid = Client(app, token);
            Assert.Equal(Unauthorized, (await invalid.PostAsync(SignIn, null, Token)).StatusCode);
        }
        using var noMfa = Client(app, Jwt(a, c => c.Remove("amr")));
        var response = await noMfa.PostAsync(SignIn, null, Token);
        Assert.Equal(Unauthorized, response.StatusCode);
        Assert.Contains("multifactor", await response.Content.ReadAsStringAsync(Token));
        Assert.Equal("mfa_required", (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Token)).GetProperty("code").GetString());

        using var other = Create(factory, keyTenant: b);
        using var wrongKey = Client(other, Jwt(a));
        Assert.Equal(Unauthorized, (await wrongKey.GetAsync(SignIn, Token)).StatusCode);
        using var unscoped = Create(factory, keyTenant: null);
        using var noIssuer = Client(unscoped, Jwt(a));
        Assert.Equal(Unauthorized, (await noIssuer.GetAsync(SignIn, Token)).StatusCode);
    }

    [Fact]
    public async Task The_pause_after_a_restore_applies_to_the_customer_sign_in()
    {
        var customer = (await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(async database =>
        {
            database.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            await database.SaveChangesAsync(Token);
            return database.Database.GetConnectionString();
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, connection, realHold: true);
        using var client = Client(app, Jwt(customer.TenantId));
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        var admin = $"/api/v1/admin/customers/{customer.Id}/identities";
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var id = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!).GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{admin}/{id}/approve",
            new { expectedState = "Pending", role = "Customer.Viewer" }, Token)).StatusCode);
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);

        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("pause", token: Token)));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Contains("refused", await client.GetStringAsync(SignIn, Token));
        Assert.Equal(OK, (await staff.GetAsync(Me, Token)).StatusCode);

        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("startup", token: Token)));
        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("open", token: Token)));
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);
    }

    [Fact]
    public async Task Customer_access_is_rechecked_for_each_request()
    {
        var customer = (await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(async database =>
        {
            database.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            await database.SaveChangesAsync(Token);
            return database.Database.GetConnectionString();
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, connection);
        using var client = Client(app, Jwt(customer.TenantId));
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        var admin = $"/api/v1/admin/customers/{customer.Id}/identities";
        var own = $"/api/v1/customers/{customer.Id}";
        Assert.Equal(OK, (await staff.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await staff.GetAsync(SignIn, Token)).StatusCode);
        Assert.Equal(Forbidden, (await staff.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        using var unknown = Client(app, Jwt(Guid.NewGuid().ToString()));
        var neutral = await unknown.GetStringAsync(SignIn, Token);
        Assert.Equal(neutral, await client.GetStringAsync(SignIn, Token));
        async Task Reason(string reason)
        {
            var result = await client.GetFromJsonAsync<JsonElement>(SignIn, Token);
            Assert.Equal("refused", result.GetProperty("status").GetString());
            Assert.Equal(reason, result.GetProperty("reason").GetString());
        }
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var row = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!);
        Assert.Equal("Pending", row.GetProperty("status").GetString());
        var id = row.GetProperty("id").GetGuid();
        async Task<HttpStatusCode> Change(string action, string expectedState, string? role = null) =>
            (await staff.PostAsJsonAsync($"{admin}/{id}/{action}", new { expectedState, role }, Token)).StatusCode;
        Assert.Equal(NoContent, await Change("approve", "Pending", "Customer.Viewer"));
        Assert.Equal(Conflict, await Change("reject", "Pending"));
        Assert.Contains("approved", await client.GetStringAsync(SignIn, Token));
        var me = await client.GetFromJsonAsync<JsonElement>(Me, Token);
        Assert.Equal("Customer.Viewer", Assert.Single(me.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal(customer.Id, me.GetProperty("customerId").GetGuid());
        foreach (var path in new[] { admin, "/api/admin/customers", $"/api/v1/customers/{Guid.NewGuid()}/ping", own + "/modules" })
            Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(OK, (await client.GetAsync(own + "/devices/autopilot/capabilities", Token)).StatusCode);
        var user = me.GetProperty("userId").GetGuid();
        var rolePath = $"/api/admin/customers/{customer.Id}/users/{user}/role";
        var changed = await staff.PostAsJsonAsync(rolePath, new { role = "Customer.Admin" }, Token);
        Assert.Equal(OK, changed.StatusCode);
        Assert.Contains("Customer.Admin", await changed.Content.ReadAsStringAsync(Token));
        Assert.Equal(OK, (await client.GetAsync(own + "/modules", Token)).StatusCode);
        Assert.Equal(NoContent, await Change("change-role", "Approved", "Customer.Viewer"));
        Assert.Equal(Forbidden, (await client.GetAsync(own + "/modules", Token)).StatusCode);
        Assert.Equal(NoContent, await Change("suspend", "Approved"));
        await Reason("person_suspended");
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync(rolePath, new { role = "Customer.Admin" }, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(NoContent, await Change("reactivate", "Suspended"));
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);
        hold.Held = true;
        await Reason("recovery_hold");
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        hold.Held = false;
        async Task Update(Action<Customer> change) => await db.UseDatabaseAsync(async database =>
        {
            change(await database.Customers.SingleAsync(c => c.Id == customer.Id, Token));
            return await database.SaveChangesAsync(Token);
        });
        await Update(c => c.DisabledModules = ["autopilot"]);
        Assert.Equal(Forbidden, (await client.GetAsync(own + "/devices/autopilot/capabilities", Token)).StatusCode);
        await Update(c => c.Status = "suspended");
        await Reason("organisation_suspended");
        using var stranger = Client(app, Jwt(customer.TenantId, c => c["oid"] = Guid.NewGuid().ToString()));
        Assert.Equal(neutral, await stranger.GetStringAsync(SignIn, Token));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        await Update(c => { c.Status = "active"; c.PortalSignInEnabled = false; });
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(NoContent, await Change("revoke", "Approved"));
        hold.Held = true;
        Assert.Equal(neutral, await client.GetStringAsync(SignIn, Token));
        hold.Held = false;
        Assert.Equal(NoContent, await Change("allow-request", "Revoked"));
        Assert.Equal(NoContent, await Change("reject", "Pending"));

        // An explicitly linked guest keeps their user history and cannot return to guest sign-in.
        await Update(c => c.PortalSignInEnabled = true);
        var guest = await db.UseDatabaseAsync(database => database.Users.SingleAsync(u => u.CustomerId == customer.Id && u.Id != user, Token));
        var guestRole = $"/api/admin/customers/{customer.Id}/users/{guest.Id}/role";
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync(guestRole, new { role = "Customer.Viewer" }, Token)).StatusCode);
        using var linked = Client(app, Jwt(customer.TenantId, c => c["oid"] = Guid.NewGuid().ToString()));
        Assert.Contains("pending", await (await linked.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        id = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!,
            item => item.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{admin}/{id}/approve",
            new { expectedState = "Pending", guestId = guest.Id, role = "Customer.Admin" }, Token)).StatusCode);
        Assert.Equal(guest.Id, (await linked.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid());
        Assert.Equal(Gone, await Change("return-to-guest", "Approved"));
        Assert.Equal(OK, (await linked.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await staff.PostAsJsonAsync(guestRole, new { role = "Customer.Admin" }, Token)).StatusCode);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public void One_person_or_tenant_cannot_use_up_the_request_limit_of_another()
    {
        var limit = new CustomerRequestLimit(new Clock());
        var person = new CustomerPerson(Guid.NewGuid(), Guid.NewGuid(), null, null);
        for (var i = 0; i < 10; i++) Assert.True(limit.Allow(person));
        Assert.False(limit.Allow(person));
        for (var i = 10; i < 300; i++) Assert.True(limit.Allow(person with { ObjectId = Guid.NewGuid() }));
        Assert.False(limit.Allow(person with { ObjectId = Guid.NewGuid() }));
        Assert.True(limit.Allow(person with { TenantId = Guid.NewGuid() }));
    }

    [Fact]
    public void Only_explicit_routes_accept_customer_tokens()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory);
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var paths = endpoints.Where(e => e.Metadata.GetMetadata<OpenToCustomersMetadata>() != null)
            .Select(e => string.Join(",", e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods) + " " + e.RoutePattern.RawText)
            .Order(StringComparer.Ordinal).ToArray();
        string[] expected =
        [
            "DELETE /api/v1/attention/silenced",
            "DELETE /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices",
            "DELETE /api/v1/customers/{customerId:guid}/licenses/favourites",
            "GET /api/me",
            "GET /api/modules",
            "GET /api/v1/attention/silenced",
            "GET /api/v1/customer-sign-in/",
            "GET /api/v1/customers/{customerId:guid}/accounting/balances",
            "GET /api/v1/customers/{customerId:guid}/accounting/document",
            "GET /api/v1/customers/{customerId:guid}/accounting/invoices",
            "GET /api/v1/customers/{customerId:guid}/activity",
            "GET /api/v1/customers/{customerId:guid}/attention",
            "GET /api/v1/customers/{customerId:guid}/azure/actions",
            "GET /api/v1/customers/{customerId:guid}/azure/actions/page",
            "GET /api/v1/customers/{customerId:guid}/azure/costs",
            "GET /api/v1/customers/{customerId:guid}/azure/subscriptions",
            "GET /api/v1/customers/{customerId:guid}/billing/estimate",
            "GET /api/v1/customers/{customerId:guid}/billing/price",
            "GET /api/v1/customers/{customerId:guid}/billing/prices",
            "GET /api/v1/customers/{customerId:guid}/change-requests/",
            "GET /api/v1/customers/{customerId:guid}/change-requests/products",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/batches/{batchId:guid}",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/capabilities",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename-preflight",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/devices",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/operations",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/operations/{operationId:guid}",
            "GET /api/v1/customers/{customerId:guid}/devices/overview",
            "GET /api/v1/customers/{customerId:guid}/licenses/actions",
            "GET /api/v1/customers/{customerId:guid}/licenses/actions/page",
            "GET /api/v1/customers/{customerId:guid}/licenses/capabilities",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus/{skuId}/availabilities",
            "GET /api/v1/customers/{customerId:guid}/licenses/favourites",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/lookup",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/ownership",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/page",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/seat-comparison",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/{subscriptionId:guid}/reducible-seats",
            "GET /api/v1/customers/{customerId:guid}/modules",
            "GET /api/v1/customers/{customerId:guid}/ping",
            "GET /api/v1/customers/{customerId:guid}/quotations",
            "GET /api/v1/customers/{customerId:guid}/quotations/{id:guid}/pdf",
            "GET /api/v1/customers/{customerId:guid}/software",
            "GET /api/v1/devices/autopilot/template",
            "GET /api/v1/me",
            "GET /api/v1/modules",
            "POST /api/v1/customer-sign-in/",
            "POST /api/v1/customers/{customerId:guid}/azure/actions",
            "POST /api/v1/customers/{customerId:guid}/azure/actions/{actionId:guid}/cancel",
            "POST /api/v1/customers/{customerId:guid}/billing/seat-prices",
            "POST /api/v1/customers/{customerId:guid}/change-requests/",
            "POST /api/v1/customers/{customerId:guid}/change-requests/{id:guid}/withdraw",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/batches",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/devices/move",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/moves",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/moves/preflight",
            "POST /api/v1/customers/{customerId:guid}/devices/refresh",
            "POST /api/v1/customers/{customerId:guid}/licenses/actions",
            "POST /api/v1/customers/{customerId:guid}/licenses/actions/{actionId:guid}/cancel",
            "POST /api/v1/customers/{customerId:guid}/licenses/refresh",
            "POST /api/v1/customers/{customerId:guid}/quotations/{id:guid}/accept",
            "POST /api/v1/customers/{customerId:guid}/quotations/{id:guid}/decline",
            "PUT /api/v1/attention/silenced",
            "PUT /api/v1/customers/{customerId:guid}/licenses/favourites",
            "PUT /api/v1/customers/{customerId:guid}/modules",
        ];
        Assert.Equal(expected, paths);
        var marked = endpoints.First(e => e.Metadata.GetMetadata<OpenToCustomersMetadata>() != null);
        Assert.False(CustomerAuthentication.Allows("/api/v1/admin/billing/partner-invoices", marked));
        Assert.False(CustomerAuthentication.Allows("/API/admin/example", marked));
        Assert.False(CustomerAuthentication.Allows("/API/v1/admin/example", marked));
        Assert.False(CustomerAuthentication.Allows("/api/v1/new", new Endpoint(null, EndpointMetadataCollection.Empty, "new")));
        Assert.True(CustomerAuthentication.Allows(Me, marked));
    }
}
