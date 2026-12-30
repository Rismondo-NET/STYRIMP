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

    [Theory]
    [InlineData("0", null, StaffStatus.Member)]
    [InlineData("0", "https://login.example.test/federated", StaffStatus.Member)]
    [InlineData(null, "https://login.example.test/federated", StaffStatus.Unknown)]
    [InlineData("1", null, StaffStatus.Guest)]
    [InlineData("0", "mail", StaffStatus.Guest)]
    [InlineData("0", "google.com", StaffStatus.Guest)]
    [InlineData(null, "live.com", StaffStatus.Guest)]
    [InlineData("0", "https://sts.example.test/" + Partner + "/", StaffStatus.Member)]
    [InlineData("0", "https://sts.example.test/00000000-0000-0000-0000-000000000033/", StaffStatus.Guest)]
    [InlineData("2", null, StaffStatus.Unknown)]
    public void Classifies_the_validated_claims(string? acct, string? idp, StaffStatus expected) =>
        Assert.Equal(expected, StaffMembership.Classify(acct == null ? [] : [acct], idp == null ? [] : [idp], Partner));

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
                c => c["idp"] = new[] { Issuer(Partner), "mail" },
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
        using var client = db.CreateClient(user.EntraOid, Partner, "Partner.Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(c.Id, await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == user.Id).Select(u => u.CustomerId).SingleAsync(Token)));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(Login, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Me, Token)).StatusCode);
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
    public async Task Proof_is_bound_to_the_installation_and_the_cutover_is_recorded_once()
    {
        var app = Guid.NewGuid().ToString();
        var tenant = DatabaseFactory.Partner;
        Task<bool> Ready() => host.UseDatabaseAsync(d => StaffCutover.ReadyAsync(d, app, tenant));
        Assert.True(await Ready());
        await host.AddPartnerAsync();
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
        await Proof(app, tenant, -1);
        Assert.True(await Ready());
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => host.UseDatabaseAsync(async d =>
        {
            await StaffCutover.RecordAsync(d, new AuditService(d), false);
            return true;
        })));
        await host.UseDatabaseAsync(async d =>
        {
            Assert.Equal(1, await d.AuditEvents.CountAsync(e => e.Action == "staff_membership.cutover", Token));
            await d.AuditEvents.Where(e => e.Action == "staff_membership.confirmed").ExecuteDeleteAsync(Token);
            Assert.True(await d.Access.RunAsync("migrate", token: Token));
            Assert.True((await d.AccessStates.SingleAsync(Token)).NewGuests);
            Assert.True(await d.GuestUsers().AnyAsync(u => u.CustomerId == legacy.Customer.Id, Token));
            Assert.True(await d.CustomerIdentities.AnyAsync(i => i.GuestBlocked && i.MayRequestChanges && i.Role == "Customer.Admin" &&
                i.CustomerId == approved.Customer.Id && i.UserId != null, Token));
            return true;
        });
        Assert.True(await Ready());
        Assert.Equal(before, await File.ReadAllBytesAsync(file, Token));
    }
}
