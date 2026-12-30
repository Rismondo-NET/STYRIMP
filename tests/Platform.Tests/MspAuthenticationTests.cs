using System.Net.Http.Json;
using System.Text.Json;
using Platform.Core.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class MspAuthenticationTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    private const string Sync = "/api/auth/sync-login";
    private const string MappedOid = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    private string StaffToken(string subject, Action<Dictionary<string, object>>? edit = null) =>
        Jwt(Partner, c =>
        {
            c["azp"] = c["aud"] = Staff;
            c["sub"] = subject;
            edit?.Invoke(c);
        });

    private Task<Guid> SeedAsync(string key, string home = Partner) => db.UseDatabaseAsync(async d =>
    {
        var user = new User { Id = Guid.NewGuid(), EntraOid = key, HomeTenantId = home, DisplayName = "Existing staff",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        d.Users.Add(user);
        await d.SaveChangesAsync(Token);
        return user.Id;
    });

    private static async Task<JsonElement> SyncAsync(HttpClient client)
    {
        using var response = await client.PostAsync(Sync, null, Token);
        Assert.Equal(OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Fact]
    public async Task Staff_require_one_directory_id_even_when_the_subject_matches_an_existing_user()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        var id = await SeedAsync(oid);
        foreach (var edit in new Action<Dictionary<string, object>>[] {
            c => c.Remove("oid"), c => c["oid"] = "invalid", c => c["oid"] = Guid.Empty.ToString(),
            c => c["oid"] = new[] { oid }, c => c["oid"] = new[] { oid, oid }, c => c[MappedOid] = oid,
            c => c[MappedOid] = Guid.NewGuid().ToString(), c => c["sub"] = new[] { "one", "two" } })
        {
            using var refused = Client(app, StaffToken(oid, edit));
            Assert.Equal(Unauthorized, (await refused.PostAsync(Sync, null, Token)).StatusCode);
            Assert.Equal(Unauthorized, (await refused.GetAsync(Me, Token)).StatusCode);
        }
        Assert.False(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.UserId == id, Token)));
        using var mapped = Client(app, StaffToken("unused", c => { c.Remove("oid"); c[MappedOid] = oid.ToUpperInvariant(); }));
        Assert.Equal(id, (await SyncAsync(mapped)).GetProperty("userId").GetGuid());
        using var noSubject = Client(app, StaffToken("unused", c => c.Remove("sub")));
        Assert.Equal(OK, (await noSubject.GetAsync(Me, Token)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Parallel_first_sign_ins_keep_one_staff_row_and_one_audit(bool existing)
    {
        var subject = "legacy-" + Guid.NewGuid();
        var id = existing ? await SeedAsync(subject) : Guid.Empty;
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        using var client = Client(app, StaffToken(subject));
        if (existing)
        {
            var profile = await client.GetFromJsonAsync<JsonElement>(Me, Token);
            Assert.Equal(id, profile.GetProperty("userId").GetGuid());
            Assert.Equal(oid, profile.GetProperty("oid").GetString());
            Assert.Equal(OK, (await client.GetAsync("/api/v1/admin/updates", Token)).StatusCode);
            Assert.Equal(subject, await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == id).Select(u => u.EntraOid).SingleAsync(Token)));
            Assert.False(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.UserId == id, Token)));
        }
        else Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        var results = await Task.WhenAll(SyncAsync(client), SyncAsync(client));
        var stored = await db.UseDatabaseAsync(d => d.Users.SingleAsync(u =>
            u.HomeTenantId == Partner && (u.EntraOid == subject || u.EntraOid == oid), Token));
        Assert.Equal(oid, stored.EntraOid);
        if (existing) Assert.Equal(id, stored.Id);
        Assert.All(results, result => Assert.Equal(stored.Id, result.GetProperty("userId").GetGuid()));
        Assert.Equal(existing ? 0 : 1, results.Count(r => r.GetProperty("isProvisioned").GetBoolean()));
        var audit = await db.UseDatabaseAsync(d => d.AuditEvents.SingleAsync(e => e.UserId == stored.Id && e.TargetType == "User", Token));
        Assert.Equal(existing ? "user.updated" : "user.provisioned", audit.Action);
        Assert.Equal(existing, JsonDocument.Parse(audit.Detail!).RootElement.GetProperty("directoryKeyAdopted").GetBoolean());
        Assert.DoesNotContain(subject, audit.Detail);
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);
    }

    private sealed class InterruptedAudit(PlatformDbContext context) : IAuditService
    {
        public async Task WriteAsync(Guid? customerId, Guid? userId, string action, string targetType, Guid? targetId,
            string result, object detail, CancellationToken cancellationToken = default)
        {
            await new AuditService(context).WriteAsync(customerId, userId, action, targetType, targetId, result, detail, cancellationToken);
            throw new InvalidOperationException("Interrupted before commit.");
        }
    }

    [Fact]
    public async Task An_interrupted_sign_in_rolls_back_the_adoption_and_its_audit_together()
    {
        var subject = "legacy-" + Guid.NewGuid();
        var id = await SeedAsync(subject);
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        using var interrupted = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IAuditService, InterruptedAudit>()));
        using var first = Client(interrupted, StaffToken(subject));
        Assert.Equal(InternalServerError, (await first.PostAsync(Sync, null, Token)).StatusCode);
        Assert.Equal(subject, await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == id).Select(u => u.EntraOid).SingleAsync(Token)));
        Assert.False(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.UserId == id, Token)));
        using var retry = Client(app, StaffToken(subject));
        Assert.Equal(id, (await SyncAsync(retry)).GetProperty("userId").GetGuid());
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("native")]
    [InlineData("suspended")]
    [InlineData("retired")]
    [InlineData("foreign")]
    [InlineData("both")]
    [InlineData("other directory ID")]
    [InlineData("nameid")]
    public async Task Only_a_same_tenant_unlinked_staff_subject_can_be_adopted(string scenario)
    {
        var subject = scenario == "other directory ID" ? Guid.NewGuid().ToString() : "previous-" + Guid.NewGuid();
        var home = scenario == "foreign" ? Guid.NewGuid().ToString() : Partner;
        var legacy = await SeedAsync(subject, home);
        var canonical = scenario == "both" ? await SeedAsync(oid) : Guid.Empty;
        var customer = (await db.AddCustomerAsync()).Customer;
        await db.UseDatabaseAsync(async d =>
        {
            var user = await d.Users.SingleAsync(u => u.Id == legacy, Token);
            var identity = await d.CustomerIdentities.SingleAsync(i => i.CustomerId == customer.Id, Token);
            if (scenario == "customer") user.CustomerId = customer.Id;
            if (scenario == "suspended") user.GuestSuspendedAt = DateTimeOffset.UtcNow;
            if (scenario == "native") identity.UserId = legacy;
            if (scenario == "retired")
            {
                identity.GuestKey = subject;
                identity.GuestHomeTenant = Partner;
                identity.GuestBlocked = true;
            }
            return await d.SaveChangesAsync(Token);
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        using var client = Client(app, StaffToken(subject, c =>
        {
            if (scenario == "nameid") { c.Remove("sub"); c["nameid"] = subject; }
        }));
        if (scenario == "both")
            Assert.Equal(canonical, (await client.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid());
        else
            Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        if (scenario != "customer") client.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
        if (scenario is "customer" or "native" or "suspended" or "retired")
        {
            Assert.Equal(Forbidden, (await client.PostAsync(Sync, null, Token)).StatusCode);
            Assert.False(await db.UseDatabaseAsync(d => d.Users.AnyAsync(u => u.EntraOid == oid, Token)));
        }
        else
        {
            var result = await SyncAsync(client);
            Assert.Equal(oid, result.GetProperty("oid").GetString());
            Assert.NotEqual(legacy, result.GetProperty("userId").GetGuid());
            if (scenario == "both") Assert.Equal(canonical, result.GetProperty("userId").GetGuid());
        }
        var original = await db.UseDatabaseAsync(d => d.Users.SingleAsync(u => u.Id == legacy, Token));
        Assert.Equal(subject, original.EntraOid);
        Assert.Equal(home, original.HomeTenantId);
        Assert.Equal("Existing staff", original.DisplayName);
        if (scenario == "customer")
        {
            Assert.Equal(customer.Id, original.CustomerId);
            client.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
            Assert.Equal(legacy, (await SyncAsync(client)).GetProperty("userId").GetGuid());
            var adopted = await db.UseDatabaseAsync(d => d.Users.SingleAsync(u => u.Id == legacy, Token));
            Assert.Null(adopted.CustomerId);
            Assert.Equal(oid, adopted.EntraOid);
            var change = await db.UseDatabaseAsync(d => d.AuditEvents.SingleAsync(e => e.UserId == legacy && e.Action == "user.updated", Token));
            using var detail = JsonDocument.Parse(change.Detail!);
            Assert.True(detail.RootElement.GetProperty("linkChanged").GetBoolean());
            Assert.True(detail.RootElement.GetProperty("directoryKeyAdopted").GetBoolean());
            return;
        }
        if (scenario == "suspended") Assert.NotNull(original.GuestSuspendedAt);
        Assert.False(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.UserId == legacy, Token)));
    }

    [Fact]
    public async Task Impact_separates_restricted_and_customer_linked_staff_with_old_keys()
    {
        var subject = "legacy-" + Guid.NewGuid();
        var legacy = await SeedAsync(subject);
        var current = await SeedAsync(Guid.NewGuid().ToString());
        var outside = await SeedAsync("outside-" + Guid.NewGuid(), Guid.NewGuid().ToString());
        var suspended = await SeedAsync("suspended-" + Guid.NewGuid());
        var linked = await SeedAsync("linked-" + Guid.NewGuid());
        var customer = (await db.AddCustomerAsync()).Customer;
        using var storage = new RotationFixture();
        storage.Configuration["AzureAd:TenantId"] = Partner;
        var name = "Staff " + Guid.NewGuid();
        await db.UseDatabaseAsync(async d =>
        {
            foreach (var id in new[] { current, outside })
                (await d.Users.SingleAsync(u => u.Id == id, Token)).DisplayName = "Excluded " + name;
            (await d.Users.SingleAsync(u => u.Id == legacy, Token)).DisplayName = name;
            var restricted = await d.Users.SingleAsync(u => u.Id == suspended, Token);
            restricted.GuestSuspendedAt = DateTimeOffset.UtcNow;
            restricted.DisplayName = "Suspended " + name;
            var customerLink = await d.Users.SingleAsync(u => u.Id == linked, Token);
            customerLink.CustomerId = customer.Id;
            customerLink.DisplayName = "Linked " + name;
            await d.SaveChangesAsync(Token);
            var checks = new AppReplacementChecks(d, null!, storage.Configuration, db.Factory.Services);
            var impact = await checks.ImpactAsync(ClientSecretKeys.AzureAd, Token);
            Assert.Contains(name, impact.LegacyStaff!);
            Assert.DoesNotContain(subject, impact.LegacyStaff!);
            Assert.DoesNotContain("Excluded " + name, impact.LegacyStaff!);
            Assert.DoesNotContain("Linked " + name, impact.LegacyStaff!);
            Assert.DoesNotContain("Suspended " + name, impact.LegacyStaff!);
            Assert.Contains("Linked " + name, impact.RestrictedLegacyStaff!);
            Assert.Contains("Suspended " + name, impact.RestrictedLegacyStaff!);
            Assert.DoesNotContain("Excluded " + name, impact.RestrictedLegacyStaff!);
            Assert.DoesNotContain(name, impact.RestrictedLegacyStaff!);
            Assert.DoesNotContain(restricted.EntraOid, impact.RestrictedLegacyStaff!);
            Assert.DoesNotContain(customerLink.EntraOid, impact.RestrictedLegacyStaff!);
            return true;
        });
    }

    [Fact]
    public async Task PostConfigure_controls_the_real_staff_bearer_on_every_request()
    {
        using var factory = new ApiFactory();
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        using var configured = Create(factory, connection);
        var active = Guid.Parse(Staff);
        using var app = configured.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<MspAudience>(() => active)));
        var next = Guid.NewGuid();
        using var before = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        using var after = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = next.ToString()));
        using var both = Client(app, Jwt(Partner, c => c["aud"] = new[] { Staff, next.ToString() }));
        const string login = "/api/auth/sync-login";
        Assert.Equal(OK, (await before.PostAsync(login, null, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await after.PostAsync(login, null, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await both.GetAsync(Me, Token)).StatusCode);
        active = next;
        Assert.Equal(Unauthorized, (await before.PostAsync(login, null, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await before.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await after.PostAsync(login, null, Token)).StatusCode);
        Assert.Equal(OK, (await after.GetAsync(Me, Token)).StatusCode);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Overdue_switch_refuses_both_staff_apps_until_rollback_even_when_recovery_cannot_write()
    {
        using var factory = new ApiFactory();
        using var storage = new RotationFixture();
        storage.Configuration["AzureAd:ClientId"] = Staff;
        storage.Configuration["AzureAd:TenantId"] = Partner;
        storage.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = portal;
        storage.Configuration["CUSTOMER_PORTAL_CLIENT_SECRET"] = "synthetic-portal";
        var customer = (await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        var clock = new Clock();
        using var configured = Create(factory, connection, storage: storage);
        using var app = configured.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock)));
        using var previous = Client(app, StaffToken(oid));
        var user = (await SyncAsync(previous)).GetProperty("userId").GetGuid();
        using var portalUser = Client(app, Jwt(customer.TenantId));
        Assert.Contains("pending", await (await portalUser.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var identities = $"/api/v1/admin/customers/{customer.Id}/identities";
        var identity = Assert.Single((await previous.GetFromJsonAsync<JsonElement[]>(identities, Token))!).GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await previous.PostAsJsonAsync($"{identities}/{identity}/approve",
            new { expectedState = "Pending", role = "Customer.Viewer" }, Token)).StatusCode);

        const string key = ClientSecretKeys.AzureAd;
        var next = Guid.NewGuid();
        var actor = Guid.Parse(oid);
        var service = new ClientSecretRotationService(storage.Store, storage.Validator, storage.Audit, new MspChecks(), clock);
        async Task<Guid> Revision() => (await service.GetMetadataAsync(Token)).Credentials[0].Revision!.Value;
        await service.ChangeAppAsync(key, "prepare", await Revision(), user, Token, next,
            "synthetic", clock.Now.AddDays(40), objectId: actor);
        var trial = await service.StartTrialAsync(await Revision(), user, actor, Token);
        Assert.Null(await service.CompleteTrialAsync(trial.Ticket, user, actor, (_, _) => Task.FromResult<MspTrialRefusal?>(null), Token));
        await service.ChangeAppAsync(key, "switch", await Revision(), user, Token, objectId: actor);
        var active = storage.Store.Msp();
        var staffToken = StaffToken("new-subject", c => c["azp"] = c["aud"] = next.ToString());
        using var current = Client(app, staffToken);
        clock.Now = active.ConfirmBy!.Value;
        Assert.Equal(OK, (await current.GetAsync(Me, Token)).StatusCode);

        // A directory in place of the lock prevents writes even when tests run as root.
        var path = Path.Combine(storage.Root, "client-secrets.lock");
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);
        clock.Now = clock.Now.AddTicks(1);
        Assert.Equal(Unauthorized, (await current.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await previous.GetAsync(Me, Token)).StatusCode);
        current.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
        Assert.Equal(Unauthorized, (await current.PostAsync(Sync, null, Token)).StatusCode);
        Assert.Equal(OK, (await portalUser.GetAsync(Me, Token)).StatusCode);

        using var warnings = new StringWriter();
        Assert.True(await db.UseDatabaseAsync(async d =>
        {
            await StaffCutover.RecordAsync(d, new AuditService(d), Guid.Parse(Staff), Guid.Parse(Partner));
            return await StaffCutover.StartAsync(d, new AuditService(d), storage.Store, service,
                Partner, Partner, false, false, "0.4.20", warnings);
        }));
        Assert.Contains("recovery is pending", warnings.ToString());
        using var restarted = configured.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock)));
        using var denied = Client(restarted, staffToken);
        using var customerAgain = Client(restarted, Jwt(customer.TenantId));
        Assert.Equal(Unauthorized, (await denied.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await denied.PostAsync(Sync, null, Token)).StatusCode);
        Assert.Equal(OK, (await customerAgain.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(OK, (await customerAgain.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(active, storage.Store.Msp());

        Directory.Delete(path);
        File.Move(path + ".saved", path);
        await service.RecoverMspAsync(Token);
        var restored = storage.Store.Msp();
        Assert.Equal(Guid.Parse(Staff), restored.ClientId);
        Assert.NotEqual(active.Generation, restored.Generation);
        Assert.Null(restored.ConfirmBy);
        Assert.Equal(OK, (await previous.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await denied.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await customerAgain.GetAsync(Me, Token)).StatusCode);
    }

    [Fact]
    public async Task Only_a_signed_fresh_trial_by_the_same_member_can_switch_and_confirm()
    {
        using var factory = new ApiFactory();
        using var storage = new RotationFixture();
        storage.Configuration["AzureAd:ClientId"] = Staff;
        storage.Configuration["AzureAd:TenantId"] = Partner;
        storage.Configuration["CUSTOMER_PORTAL_CLIENT_ID"] = portal;
        storage.Configuration["CUSTOMER_PORTAL_CLIENT_SECRET"] = "synthetic-portal";
        var customer = (await db.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        using var configured = Create(factory, connection, storage: storage);
        var clock = new Clock();
        using var app = configured.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<IAppReplacementChecks, MspChecks>().AddSingleton<TimeProvider>(clock)));
        var next = Guid.NewGuid().ToString();
        string Proposed(Action<Dictionary<string, object>>? edit = null, bool expired = false) =>
            Jwt(Partner, c => { c["azp"] = c["aud"] = next; c["scp"] = "access_as_user"; edit?.Invoke(c); }, expired: expired);
        var original = await SeedAsync("original-subject");
        await db.UseDatabaseAsync(async d =>
        {
            d.LicenseFavourites.Add(new LicenseFavourite { UserId = original, CustomerId = customer.Id,
                ProductId = "OLD", SkuId = "SAVED", CreatedAt = DateTimeOffset.UtcNow });
            d.SilencedAlerts.Add(new SilencedAlert { UserId = original, AlertId = "saved", CreatedAt = DateTimeOffset.UtcNow });
            await new AuditService(d).WriteAsync(null, original, "user.provisioned", "User", original, "success", new { }, Token);
            return true;
        });
        using var before = Client(app, StaffToken("original-subject"));
        var valid = Proposed(c => c["sub"] = "new-subject");
        using var after = Client(app, valid);
        using var devices = Client(app, Jwt(Partner, c => { c["azp"] = c["aud"] = Staff; c["roles"] = new[] { "Partner.DeviceOperator" }; }));
        const string login = "/api/auth/sync-login";
        const string path = "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/app/";
        var first = await SyncAsync(before);
        Assert.Equal(original, first.GetProperty("userId").GetGuid());
        Assert.Equal(oid, first.GetProperty("oid").GetString());
        Assert.False(first.GetProperty("isProvisioned").GetBoolean());
        using var customerClient = Client(app, Jwt(customer.TenantId));
        Assert.Contains("pending", await (await customerClient.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var identities = $"/api/v1/admin/customers/{customer.Id}/identities";
        var identity = Assert.Single((await before.GetFromJsonAsync<JsonElement[]>(identities, Token))!).GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await before.PostAsJsonAsync($"{identities}/{identity}/approve",
            new { expectedState = "Pending", role = "Customer.Viewer" }, Token)).StatusCode);
        Assert.Equal(OK, (await customerClient.GetAsync(Me, Token)).StatusCode);
        async Task<Guid> Revision() => (await storage.Service.GetMetadataAsync(Token)).Credentials[0].Revision!.Value;
        Assert.Equal(OK, (await before.PostAsJsonAsync(path + "prepare", new { expectedRevision = await Revision(),
            clientId = next, value = "synthetic", expiresAt = DateTimeOffset.UtcNow.AddDays(50) }, Token)).StatusCode);
        Assert.Equal(Forbidden, (await devices.PostAsJsonAsync(path + "trial", new { expectedRevision = await Revision() }, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await after.PostAsync(login, null, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await after.GetAsync(Me, Token)).StatusCode);
        using var other = new MspAuthenticationTests(db);
        foreach (var raw in new[] { Proposed(c => c["oid"] = Guid.NewGuid().ToString()), Proposed(c => c["acct"] = "1"),
            Proposed(c => c.Remove("oid")), Proposed(c => c["oid"] = new[] { oid }), Proposed(c => c[MappedOid] = oid),
            Proposed(c => c["roles"] = new[] { "Partner.DeviceOperator" }), Proposed(c => c["roles"] = new[] { "partner.admin" }),
            Proposed(c => c["idp"] = "live.com"), Proposed(c => c["http://schemas.microsoft.com/identity/claims/identityprovider"] = "mail"),
            Proposed(c => c["tid"] = Guid.NewGuid().ToString()), Proposed(c => c["azp"] = Staff),
            Proposed(c => c["aud"] = Staff), Proposed(c => c["acct"] = new[] { "0", "0" }),
            Proposed(c => c.Remove("acct")), Proposed(c => c["iss"] = Issuer(Guid.NewGuid().ToString())), Proposed(expired: true),
            other.Jwt(Partner, c => { c["azp"] = c["aud"] = next; c["oid"] = oid; c["scp"] = "access_as_user"; }), valid })
        {
            var start = await before.PostAsJsonAsync(path + "trial", new { expectedRevision = await Revision() }, Token);
            Assert.Equal(OK, start.StatusCode);
            Assert.True(start.Headers.CacheControl?.NoStore);
            var ticket = (await start.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("ticket").GetString();
            var body = new { ticket, token = raw };
            var result = await before.PostAsJsonAsync(path + "trial-result", body, Token);
            Assert.Equal(OK, result.StatusCode);
            Assert.Equal(Conflict, (await before.PostAsJsonAsync(path + "trial-result", body, Token)).StatusCode);
            if ((await result.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("passed").GetBoolean())
            {
                Assert.True(valid == raw);
                var settings = await before.GetFromJsonAsync<JsonElement>("/api/v1/admin/client-secrets", Token);
                Assert.True(settings.GetProperty("credentials")[0].GetProperty("replacement").GetProperty("provenUntil").GetDateTimeOffset() > DateTimeOffset.UtcNow);
                break;
            }
            Assert.Equal(Conflict, (await before.PostAsJsonAsync(path + "switch", new { expectedRevision = await Revision() }, Token)).StatusCode);
        }
        Assert.Equal(OK, (await before.PostAsJsonAsync(path + "switch", new { expectedRevision = await Revision() }, Token)).StatusCode);
        var active = storage.Store.Msp();
        Assert.NotNull(active.ConfirmBy);
        Assert.True(UpdateGuard.MspBusy(app.Services));
        Assert.True(await db.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, next, Partner, active.Generation)));
        Assert.False(await db.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, next, Partner, Guid.NewGuid())));
        Assert.Equal(Unauthorized, (await before.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await after.PostAsync(login, null, Token)).StatusCode);
        Assert.True(UpdateGuard.MspBusy(app.Services));
        Assert.Equal(active.ConfirmBy, (await after.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("staffAppConfirmBy").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, (await customerClient.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("staffAppConfirmBy").ValueKind);
        using var callback = Client(app, Proposed(c => c["sub"] = "new-subject"));
        callback.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
        Assert.Equal(original, (await SyncAsync(callback)).GetProperty("userId").GetGuid());
        var me = await callback.GetFromJsonAsync<JsonElement>(Me, Token);
        Assert.Equal(JsonValueKind.Null, me.GetProperty("staffAppConfirmBy").ValueKind);
        Assert.Equal(original, me.GetProperty("userId").GetGuid());
        Assert.Equal(oid, me.GetProperty("oid").GetString());
        var favourites = await callback.GetFromJsonAsync<JsonElement>(
            $"/api/v1/admin/customers/{customer.Id}/licenses/favourites?view=unavailable", Token);
        Assert.Equal("SAVED", Assert.Single(favourites.GetProperty("items").EnumerateArray()).GetProperty("skuId").GetString());
        Assert.True(await db.UseDatabaseAsync(d => d.SilencedAlerts.AnyAsync(a => a.UserId == original && a.AlertId == "saved", Token)));
        var history = await db.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.UserId == original).ToListAsync(Token));
        Assert.Contains(history, e => e.Action == "user.provisioned");
        Assert.Contains(history, e => e.Action == "client_secret.trial_passed");
        Assert.Contains(history, e => e.Action == "staff_membership.confirmed" && e.TargetId == active.Generation);
        Assert.Contains(history, e => e.Action == "client_secret.confirmed");
        Assert.False(await db.UseDatabaseAsync(d => d.Users.AnyAsync(u => u.HomeTenantId == Partner &&
            (u.EntraOid == "original-subject" || u.EntraOid == "new-subject"), Token)));
        Assert.False(UpdateGuard.MspBusy(app.Services));
        Assert.Null(storage.Store.Msp().ConfirmBy);
        clock.Now = active.ConfirmBy.Value.AddMinutes(1);
        Assert.Equal(OK, (await callback.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await customerClient.GetAsync(Me, Token)).StatusCode);
        await File.WriteAllTextAsync(Path.Combine(storage.Root, EncryptedClientSecretStore.MspFile), "broken", Token);
        Assert.True(await db.UseDatabaseAsync(d => StaffCutover.StartAsync(d, new AuditService(d), storage.Store,
            storage.Service, Partner, Partner, false, false, "0.4.20")));
        Assert.False(await db.UseDatabaseAsync(d => StaffCutover.StartAsync(d, new AuditService(d), storage.Store,
            storage.Service, Partner, Partner, false, false, "update-trial")));
        // Fresh API process, same database, restored customer approval and damaged staff file.
        using var restarted = Create(factory, connection, storage: storage);
        using var oldStaff = Client(restarted, StaffToken("original-subject"));
        using var newStaff = Client(restarted, valid);
        using var portalUser = Client(restarted, Jwt(customer.TenantId));
        Assert.Equal(Unauthorized, (await oldStaff.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await newStaff.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await portalUser.GetAsync(Me, Token)).StatusCode);
    }
}
