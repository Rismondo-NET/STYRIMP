using System.Net.Http.Json;
using System.Text.Json;
using Platform.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class MspAuthenticationTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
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
        using var app = configured.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAppReplacementChecks, MspChecks>()));
        var next = Guid.NewGuid().ToString();
        string Proposed(Action<Dictionary<string, object>>? edit = null, bool expired = false) =>
            Jwt(Partner, c => { c["azp"] = c["aud"] = next; c["scp"] = "access_as_user"; edit?.Invoke(c); }, expired: expired);
        using var before = Client(app, Jwt(Partner, c => { c["azp"] = c["aud"] = Staff; c["sub"] = "original-subject"; }));
        var valid = Proposed(c => c["sub"] = "new-subject");
        using var after = Client(app, valid);
        using var devices = Client(app, Jwt(Partner, c => { c["azp"] = c["aud"] = Staff; c["roles"] = new[] { "Partner.DeviceOperator" }; }));
        const string login = "/api/auth/sync-login";
        const string path = "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/app/";
        Assert.Equal(OK, (await before.PostAsync(login, null, Token)).StatusCode);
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
        using var callback = Client(app, Proposed(c => c["sub"] = "new-subject"));
        callback.DefaultRequestHeaders.Add("X-STYRIMP-Staff-Callback", "1");
        Assert.Equal(OK, (await callback.PostAsync(login, null, Token)).StatusCode);
        Assert.False(UpdateGuard.MspBusy(app.Services));
        Assert.Null(storage.Store.Msp().ConfirmBy);
        Assert.Equal(OK, (await customerClient.GetAsync(Me, Token)).StatusCode);
        await File.WriteAllTextAsync(Path.Combine(storage.Root, EncryptedClientSecretStore.MspFile), "broken", Token);
        Assert.Equal(Unauthorized, (await before.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(Unauthorized, (await after.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await customerClient.GetAsync(Me, Token)).StatusCode);
    }
}
