using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class StaffCutoverTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    private const string Login = "/api/auth/sync-login";

    [Fact]
    public async Task Staff_access_tokens_are_checked_on_sign_in_and_every_request()
    {
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        using var factory = new ApiFactory();
        using var app = Create(factory, connection);
        var foreign = Guid.NewGuid().ToString();
        foreach (var role in new[] { "Partner.Admin", "Partner.DeviceOperator" })
        {
            HttpClient StaffClient(Action<Dictionary<string, object>>? edit = null) => Client(app, Jwt(Partner, c =>
            {
                c["azp"] = c["aud"] = Staff;
                c["roles"] = new[] { role };
                edit?.Invoke(c);
            }));
            using var member = StaffClient();
            Assert.Equal(HttpStatusCode.OK, (await member.PostAsync(Login, null, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(Me, Token)).StatusCode);
            var events = await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token));
            foreach (var edit in new Action<Dictionary<string, object>>[] {
                c => c.Remove("acct"), c => c["acct"] = "2", c => c["acct"] = new[] { "0", "0" },
                c => c["acct"] = "1", c => c["idp"] = Issuer(foreign), c => c["idp"] = "live.com",
                c => { c["acct"] = "1"; c["idp"] = Issuer(foreign); },
                c => c["idp"] = new[] { Issuer(Partner), "mail" }, c => c["idp"] = new[] { Issuer(Partner), Issuer(Partner) },
                c => c.Remove("roles"), c => c["roles"] = new[] { "Customer.Admin" },
                c => c["roles"] = new[] { "Partner.Unknown" }, c => c["tid"] = foreign })
            {
                using var refused = StaffClient(edit);
                foreach (var result in new[] { await refused.PostAsync(Login, null, Token), await refused.GetAsync(Me, Token) })
                    Assert.True(result.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, result.StatusCode.ToString());
            }
            Assert.Equal(events, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token)));
            Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(Me, Token)).StatusCode);
        }
        Assert.Empty(db.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Existing_staff_record_and_confirmation_never_open_new_routes_to_guests_or_unknown_accounts()
    {
        var connection = await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString()));
        using var factory = new ApiFactory();
        using var app = Create(factory, connection);
        HttpClient StaffClient(string? acct) => Client(app, Jwt(Partner, c =>
        {
            c["azp"] = c["aud"] = Staff;
            if (acct == null) c.Remove("acct");
            else c["acct"] = acct;
        }));
        using var member = StaffClient("0");
        (await member.PostAsync(Login, null, Token)).EnsureSuccessStatusCode();
        var id = (await db.AddCustomerAsync()).Customer.Id;
        var events = await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token));
        foreach (var acct in new string?[] { null, "1" })
        {
            using var refused = StaffClient(acct);
            foreach (var path in new[] {
                "/api/v1/admin/accounting", "/api/v1/admin/customers/tags", "/api/v1/admin/attention",
                "/api/v1/admin/client-secrets?access=true", $"/api/v1/admin/customers/{id}/quotations",
                $"/api/v1/admin/billing/partner-invoices/customers/{id}/history",
                $"/api/v1/admin/customers/{id}/licenses/favourites", $"/api/v1/customers/{id}/licenses/favourites" })
            {
                var response = await refused.GetAsync(path, Token);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Contains(acct == null ? "acct" : "Guest sign-in has ended", await response.Content.ReadAsStringAsync(Token));
            }
            var change = await refused.PostAsync("/api/v1/admin/client-secrets/CUSTOMER_PORTAL_CLIENT_SECRET/app/prepare", null, Token);
            Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
        }
        Assert.Equal(events, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token)));
        Assert.Empty(db.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Staff_refusal_logs_only_the_reason_without_provisioning()
    {
        var before = await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token));
        var key = Guid.NewGuid().ToString();
        using var client = db.CreateClient(key, Partner, "Customer.Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Login, null, Token)).StatusCode);
        Assert.Contains(db.Logs, line => line.Trim() == "Staff access refused: tenant or role");
        using var unknown = db.CreateClient(key, Partner, "Partner.Unknown");
        Assert.Equal(HttpStatusCode.Forbidden, (await unknown.PostAsync(Login, null, Token)).StatusCode);
        Assert.Contains(db.Logs, line => line.Trim() == "Staff access refused: unknown role");
        Assert.DoesNotContain(db.Logs, line => line.Contains(key) || line.Contains("Partner.Unknown"));
        Assert.False(await db.UseDatabaseAsync(d => d.Users.AnyAsync(u => u.EntraOid == key, Token)));
        Assert.Equal(before, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(Token)));
    }

    [Fact]
    public async Task Missing_partner_configuration_never_provisions_or_resolves()
    {
        await db.UseDatabaseAsync(async d =>
        {
            var service = new IdentityAccessService(d, new AuditService(d), new ConfigurationManager(), NullLogger<IdentityAccessService>.Instance);
            var input = new AuthenticatedUserInput { LoginTenantId = Partner, TenantId = Partner, TokenRoles = ["Partner.Admin"], AccountClaims = ["0"] };
            await Assert.ThrowsAsync<AccessRejectedException>(() => service.GetCurrentUserAsync(input, Token));
            await Assert.ThrowsAsync<AccessRejectedException>(() => service.ResolveRequestContextAsync(input, Token));
            return true;
        });
    }

    [Fact]
    public async Task A_link_is_removed_only_on_staff_sign_in_and_a_blocked_key_stays_blocked()
    {
        var c = (await db.AddLegacyCustomerAsync()).Customer;
        var user = await db.UseDatabaseAsync(async d =>
        {
            var row = await d.Users.SingleAsync(u => u.CustomerId == c.Id, Token);
            row.HomeTenantId = Partner;
            await d.SaveChangesAsync(Token);
            return row;
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        HttpClient StaffClient(bool callback, int minutes = 0)
        {
            var client = Client(app, Jwt(Partner, claims =>
            {
                claims["oid"] = claims["sub"] = user.EntraOid;
                claims["aud"] = claims["azp"] = Staff;
                claims["iat"] = DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds();
            }));
            if (callback) client.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
            return client;
        }
        foreach (var client in new[] { StaffClient(false), StaffClient(true, -11), StaffClient(true, 6) })
        {
            using (client)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Login, null, Token)).StatusCode);
            }
        }
        Assert.Equal(c.Id, await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == user.Id).Select(u => u.CustomerId).SingleAsync(Token)));
        using var fresh = StaffClient(true);
        Assert.Equal(HttpStatusCode.OK, (await fresh.PostAsync(Login, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync(Me, Token)).StatusCode);
        Assert.True(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.UserId == user.Id && e.Action == "user.updated", Token)));

        var moved = await db.AddCustomerAsync();
        var key = Guid.NewGuid().ToString();
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == moved.Customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.GuestKey, key).SetProperty(i => i.GuestHomeTenant, Partner)
                .SetProperty(i => i.GuestBlocked, true).SetProperty(i => i.MayRequestChanges, true), Token));
        using var blocked = db.CreateClient(key, Partner, "Partner.Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await blocked.PostAsync(Login, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await blocked.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await moved.Client.GetAsync(Me, Token)).StatusCode);
    }
}

public sealed class StaffMigrationTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_a_new_database_can_bootstrap_without_confirmation()
    {
        var client = Guid.NewGuid().ToString();
        var tenant = DatabaseFactory.Partner;
        await using var empty = new DatabaseFactory();
        await empty.InitializeAsync(migrate: false);
        Assert.True(await empty.UseDatabaseAsync(d => StaffCutover.MigrateAsync(d, new AuditService(d),
            client, tenant, tenant, false, "0.4.21")));
        Assert.True(await empty.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, client, tenant)));
        await host.AddLegacyCustomerAsync();
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.MigrateAsync(d, new AuditService(d),
            client, tenant, tenant, false, "update-trial")));
        Assert.False(await host.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.Action == "staff_membership.cutover", Token)));
    }

    [Fact]
    public async Task An_interrupted_first_installation_can_finish_but_a_used_or_foreign_database_is_held()
    {
        var tenant = DatabaseFactory.Partner;
        await using var fresh = new DatabaseFactory();
        await fresh.InitializeAsync(migrate: false);
        Task<bool> Migrate(DatabaseFactory target, string? client = null) => target.UseDatabaseAsync(d => StaffCutover.MigrateAsync(d,
            new AuditService(d), client ?? Guid.NewGuid().ToString(), tenant, tenant, false, "0.4.21"));
        Task<int> Run(DatabaseFactory target, string sql) => target.UseDatabaseAsync(d => d.Database.ExecuteSqlRawAsync(sql, Token));

        // Interrupted before the first migration, between two migrations and before the marker was written.
        await Run(fresh, """CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL)""");
        Assert.True(await fresh.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, Guid.NewGuid().ToString(), tenant)));
        await fresh.UseDatabaseAsync(async d =>
        {
            await d.Database.MigrateAsync(d.Database.GetMigrations().ElementAt(2), Token);
            return true;
        });
        Assert.True(await Migrate(fresh));
        await Run(fresh, "DELETE FROM audit_events");
        Assert.True(await Migrate(fresh));
        // The client ID was corrected before anybody signed in. The migrate command also starts the access record.
        await fresh.UseDatabaseAsync(async d => { await d.Access.RunAsync("migrate", token: Token); return true; });
        Assert.True(await fresh.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.Action == "access.initialized", Token)));
        Assert.True(await Migrate(fresh));

        await fresh.UseDatabaseAsync(async d =>
        {
            await new AuditService(d).WriteAsync(null, null, "user.provisioned", "User", null, "success", null, Token);
            return true;
        });
        Assert.False(await Migrate(fresh));

        await using var foreign = new DatabaseFactory();
        await foreign.InitializeAsync(migrate: false);
        await Run(foreign, "CREATE TABLE other (id int)");
        Assert.False(await Migrate(foreign));
        Assert.False(await foreign.UseDatabaseAsync(d => d.Database.SqlQueryRaw<bool>(
            """SELECT to_regclass('public.users') IS NOT NULL AS "Value" """).SingleAsync(Token)));
    }

    [Fact]
    public async Task Restored_database_restarts_without_creating_upgrade_proof()
    {
        var app = Guid.NewGuid().ToString();
        var tenant = DatabaseFactory.Partner;
        using var staff = await host.AddPartnerAsync();
        Task<bool> Migrate(string? version, bool stage = false, string? client = null, string? directory = null) =>
            host.UseDatabaseAsync(d => StaffCutover.MigrateAsync(d, new AuditService(d), client ?? app, directory ?? tenant, tenant, stage, version));
        await host.UseDatabaseAsync(async d =>
        {
            // An earlier installation still needs a migration. A hold must leave it untouched.
            var previous = d.Database.GetMigrations().SkipLast(1).Last();
            await d.Database.MigrateAsync(previous, Token);
            return true;
        });
        Assert.False(await Migrate("update-trial"));
        Assert.False(await Migrate("0.4.21"));
        Assert.Single(await host.UseDatabaseAsync(d => d.Database.GetPendingMigrationsAsync(Token)));
        Assert.True(await Migrate("0.4.21", stage: true));
        Assert.Empty(await host.UseDatabaseAsync(d => d.Database.GetPendingMigrationsAsync(Token)));
        Assert.True(await Migrate("0.4.21"));
        Assert.True(await Migrate("0.4.21-dev.abcdef0"));
        Assert.False(await Migrate("0.4.21", client: Guid.NewGuid().ToString()));
        Assert.False(await Migrate("0.4.21", directory: Guid.NewGuid().ToString()));
        Assert.False(await Migrate("0.4.20-dev.abcdef0"));
        Assert.False(await Migrate("0.4.20"));
        Assert.False(await Migrate("0.4.19"));
        Assert.False(await Migrate("update-trial"));
        Assert.False(await Migrate(null));
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, app, tenant)));
        Assert.False(await host.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.Action.StartsWith("staff_membership."), Token)));

        // An expired confirmation in a backup must neither block a restart nor turn into proof.
        await host.UseDatabaseAsync(async d =>
        {
            await new AuditService(d).WriteAsync(null, null, "staff_membership.confirmed", "application", null,
                "success", new { clientId = app, tenantId = tenant }, Token);
            return await d.AuditEvents.Where(e => e.Action == "staff_membership.confirmed")
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddDays(-8)), Token);
        });
        Assert.True(await Migrate("0.4.21"));
        Assert.False(await Migrate("update-trial"));
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, app, tenant)));
        Assert.Equal(1, await host.UseDatabaseAsync(d => d.AuditEvents.CountAsync(e => e.Action.StartsWith("staff_membership."), Token)));
    }

    [Fact]
    public async Task Proof_is_bound_to_the_installation_and_the_cutover_is_recorded_once()
    {
        var app = Guid.NewGuid().ToString();
        var tenant = DatabaseFactory.Partner;
        Task<bool> Ready() => host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, app, tenant));
        // Nobody uses this installation yet, so there is nobody to lock out.
        Assert.True(await Ready());
        await host.AddPartnerAsync();
        Assert.False(await Ready());
        await host.UseDatabaseAsync(async d =>
        {
            await new AuditService(d).WriteAsync(null, null, "staff_membership.cutover", "installation", null,
                "success", new { restored = true }, Token);
            return true;
        });
        Assert.False(await Ready());
        var legacy = await host.AddLegacyCustomerAsync();
        var approved = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async d =>
        {
            var person = await d.CustomerIdentities.SingleAsync(Token);
            person.GuestKey = Guid.NewGuid().ToString();
            person.GuestHomeTenant = approved.Customer.TenantId;
            person.GuestBlocked = person.MayRequestChanges = true;
            await d.SaveChangesAsync(Token);
            return await d.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.NewGuests, true), Token);
        });
        var file = Path.Combine(host.AccessDirectory, "current.json");
        var before = await File.ReadAllBytesAsync(file, Token);
        async Task Proof(string clientId, string tenantId, int days)
        {
            await host.UseDatabaseAsync(async d =>
            {
                await new AuditService(d).WriteAsync(null, null, "staff_membership.confirmed", "installation", null, "success", new { clientId, tenantId }, Token);
                return await d.AuditEvents.Where(e => e.Action == "staff_membership.confirmed")
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddDays(days)), Token);
            });
        }
        await Proof(Guid.NewGuid().ToString(), tenant, 0);
        Assert.False(await Ready());
        await Proof(app, Guid.NewGuid().ToString(), 0);
        Assert.False(await Ready());
        await Proof(app, tenant, -8);
        Assert.False(await Ready());
        await Proof(app, tenant, 1);
        Assert.False(await Ready());
        await Proof(app, tenant, -7);
        Assert.True(await Ready()); // The seven-day pre-stop check has just expired.
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.MigrateAsync(d, new AuditService(d),
            app, tenant, Guid.NewGuid().ToString(), false, "update-trial")));
        await Proof(app, tenant, -1);
        Assert.True(await Ready());
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => host.UseDatabaseAsync(async d =>
        {
            await StaffCutover.RecordAsync(d, new AuditService(d), Guid.Parse(app), Guid.Parse(tenant));
            return true;
        })));
        await host.UseDatabaseAsync(async d =>
        {
            // The unbound legacy entry stays in history alongside the single bound marker.
            Assert.Equal(2, await d.AuditEvents.CountAsync(e => e.Action == "staff_membership.cutover", Token));
            await d.AuditEvents.Where(e => e.Action == "staff_membership.confirmed").ExecuteDeleteAsync(Token);
            Assert.True(await d.Access.RunAsync("migrate", token: Token));
            Assert.True((await d.AccessStates.SingleAsync(Token)).NewGuests);
            Assert.True(await d.GuestUsers().AnyAsync(u => u.CustomerId == legacy.Customer.Id, Token));
            Assert.True(await d.CustomerIdentities.AnyAsync(i => i.GuestBlocked && i.MayRequestChanges && i.Role == "Customer.Admin" &&
                i.CustomerId == approved.Customer.Id && i.UserId != null, Token));
            return true;
        });
        Assert.True(await Ready());
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, Guid.NewGuid().ToString(), tenant)));
        Assert.False(await host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, app, Guid.NewGuid().ToString())));
        Assert.Equal(before, await File.ReadAllBytesAsync(file, Token));
    }
}
