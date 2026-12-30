using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class CustomerModuleTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed record Option(string Key, bool Enabled);

    [Fact]
    public async Task Only_the_own_customer_admin_can_read_or_replace_the_selection()
    {
        var owner = await host.AddCustomerAsync();
        var id = owner.Customer.Id;
        var path = $"/api/v1/customers/{id}/modules";
        var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == id, Token));
        foreach (var role in new[] { "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader", "Customer.Viewer+customer.admin" })
            await Refused(host.CreateClient(user.EntraOid, user.HomeTenantId, role));
        await Refused((await host.AddCustomerAsync()).Client);
        await Refused(await host.AddPartnerAsync());
        await Refused(await host.AddPartnerAsync("Partner.DeviceOperator"));
        await Refused(await host.AddPartnerAsync("Partner.Admin+Customer.Admin"));

        async Task Refused(HttpClient client)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, new { enabledModules = Array.Empty<string>() }, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Stale_partner_switch_cannot_restore_withdrawn_billing_access()
    {
        var (customer, _) = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["costs"]);
        var partner = await host.AddPartnerAsync();
        var path = $"/api/admin/customers/{customer.Id}/modules";
        var stale = new { originalAllowedModules = new[] { "costs", "azure-costs" }, allowedModules = new[] { "azure-costs" } };
        Assert.Equal(HttpStatusCode.Conflict, (await partner.PatchAsJsonAsync(path, stale, Token)).StatusCode);
        Assert.Equal(["costs"], await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id)
            .Select(c => c.AllowedModules).SingleAsync(Token)));
    }

    [Fact]
    public async Task A_partner_change_waits_for_the_customer_and_returns_the_stored_choice()
    {
        var id = (await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses"])).Customer.Id;
        var partner = await host.AddPartnerAsync();
        var answer = await host.UseDatabaseAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"UPDATE customers SET disabled_modules = ARRAY['licenses'] WHERE id = {id}", Token);
            var change = partner.PatchAsJsonAsync($"/api/admin/customers/{id}/modules", new { allowedModules = new[] { "licenses", "azure" } }, Token);
            await Task.Delay(500, Token);
            Assert.False(change.IsCompleted);
            await transaction.CommitAsync(Token);
            return await (await change).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        });
        Assert.Contains("\"disabledModules\":[\"licenses\"]", answer.GetRawText());
    }

    [Fact]
    public async Task All_off_applies_immediately_but_leaves_settings_partner_access_and_sync_available()
    {
        var (customer, client) = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["autopilot", "licenses", "azure", "costs", "azure-costs", "prices"]);
        var root = $"/api/v1/customers/{customer.Id}";
        var settings = root + "/modules";
        var off = new { enabledModules = Array.Empty<string>(), original = await client.GetFromJsonAsync<Option[]>(settings, Token) };
        var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer.Id, Token));
        var viewer = host.CreateClient(user.EntraOid, user.HomeTenantId, "Customer.Viewer");
        var subscriptions = root + "/licenses/subscriptions";
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(subscriptions, Token)).StatusCode);
        (await client.PutAsJsonAsync(settings, off, Token)).EnsureSuccessStatusCode();
        var options = await client.GetFromJsonAsync<Option[]>(settings, Token);
        (await client.PutAsJsonAsync(settings, new { off.enabledModules, original = options }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(6, options!.Length);
        Assert.All(options, option => Assert.False(option.Enabled));
        var manifest = await client.GetFromJsonAsync<Option[]>("/api/v1/modules", Token);
        Assert.All(manifest!, option => Assert.False(option.Enabled));
        var me = await viewer.GetFromJsonAsync<JsonElement>("/api/v1/me", Token);
        var disabled = me.GetProperty("customer").GetProperty("disabledModules").Deserialize<string[]>();
        Assert.Equal(new[] { "autopilot", "azure", "licenses", "prices" }, disabled!.Order());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(subscriptions, Token)).StatusCode);
        foreach (var route in new[] { "/billing/estimate", "/azure/costs", "/billing/prices", "/devices/overview", "/azure/actions" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(root + route, Token)).StatusCode);
        var partner = await host.AddPartnerAsync();
        Assert.Equal(HttpStatusCode.OK, (await partner.GetAsync(subscriptions, Token)).StatusCode);
        var detail = await partner.GetFromJsonAsync<JsonElement>($"/api/admin/customers/{customer.Id}", Token);
        Assert.Equal(6, detail.GetProperty("customer").GetProperty("disabledModules").GetArrayLength());
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.CustomerId == customer.Id && e.Action == "customer.disabled_modules.changed", Token));
        using var change = JsonDocument.Parse(audit.Detail!);
        Assert.Equal(0, change.RootElement.GetProperty("before").GetArrayLength());
        Assert.Equal(6, change.RootElement.GetProperty("after").GetArrayLength());
        host.PartnerCenter.Subscriptions[customer.PartnerCenterId] = [];
        var refresh = host.Factory.Services.GetRequiredService<InventoryRefresh>();
        Assert.Equal("synced", (await refresh.RunAsync(customer.Id, false, RefreshReason.Scheduled, token: Token)).Outcome);
        (await client.PutAsJsonAsync(settings, new { enabledModules = new[] { "azure" }, original = options }, Token)).EnsureSuccessStatusCode();
        var alerts = await client.GetFromJsonAsync<JsonElement>(root + "/attention", Token);
        var row = alerts.GetProperty("customers")[0];
        Assert.Equal(JsonValueKind.Object, row.GetProperty("azureRequests").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("licenses").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("devices").ValueKind);
    }

    [Fact]
    public async Task Withdrawn_choices_survive_other_edits_and_cannot_be_enabled_until_granted()
    {
        var (customer, client) = await host.AddCustomerAsync();
        var partner = await host.AddPartnerAsync();
        var path = $"/api/v1/customers/{customer.Id}/modules";
        var grant = $"/api/admin/customers/{customer.Id}/modules";
        async Task<HttpResponseMessage> Save(params string[] enabledModules) =>
            await client.PutAsJsonAsync(path, new { enabledModules, original = await client.GetFromJsonAsync<Option[]>(path, Token) }, Token);
        (await Save("licenses")).EnsureSuccessStatusCode();
        (await partner.PatchAsJsonAsync(grant, new { allowedModules = new[] { "licenses" } }, Token)).EnsureSuccessStatusCode();
        foreach (var key in new[] { "autopilot", "unknown" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(key)).StatusCode);
        Assert.Equal(new Option("licenses", true), Assert.Single((await client.GetFromJsonAsync<Option[]>(path, Token))!));
        (await Save()).EnsureSuccessStatusCode();
        (await partner.PatchAsJsonAsync(grant, new { customer.AllowedModules }, Token)).EnsureSuccessStatusCode();
        Assert.Equal([new Option("autopilot", false), new Option("licenses", false)], (await client.GetFromJsonAsync<Option[]>(path, Token))!);
    }

    [Fact]
    public async Task A_new_grant_or_changed_choice_requires_a_reload()
    {
        var (customer, client) = await host.AddCustomerAsync();
        var path = $"/api/v1/customers/{customer.Id}/modules";
        var original = await client.GetFromJsonAsync<Option[]>(path, Token);
        var enabledModules = Array.Empty<string>();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, new { enabledModules }, Token)).StatusCode);
        var partner = await host.AddPartnerAsync();
        (await partner.PatchAsJsonAsync($"/api/admin/customers/{customer.Id}/modules",
            new { allowedModules = new[] { "licenses", "autopilot", "azure" } }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, new { original, enabledModules }, Token)).StatusCode);
        original = await client.GetFromJsonAsync<Option[]>(path, Token);
        Assert.All(original!, item => Assert.True(item.Enabled));
        (await client.PutAsJsonAsync(path, new { original, enabledModules }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, new { original, enabledModules = new[] { "azure" } }, Token)).StatusCode);
        Assert.Single(await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == customer.Id && e.Action == "customer.disabled_modules.changed").ToListAsync(Token)));
    }
}

// Downgrading drops the installation counter. Keep this database separate from sign-in tests.
// Each test changes the schema, so each gets a database of its own. The order must not matter.
public sealed class CustomerModuleMigrationTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Azure_markup_round_trip_preserves_license_rates_and_portal_access()
    {
        var (customer, _) = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["azure", "costs"];
            c.BillingMarkupPercent = 12.34m;
            c.AzureMarkupPercent = 0;
        });
        await host.UseDatabaseAsync(async db =>
        {
            Assert.False(db.Database.HasPendingModelChanges());
            await db.BillingSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.MarkupPercent, 23m)
                .SetProperty(x => x.AzureMarkupPercent, 19m), Token);
            await db.Database.MigrateAsync("20261229061106_AddAzureCosts", Token);
            await db.Database.MigrateAsync(Token);
            var upgraded = await db.Customers.SingleAsync(c => c.Id == customer.Id, Token);
            var settings = await db.BillingSettings.SingleAsync(Token);
            Assert.Equal(customer.AllowedModules, upgraded.AllowedModules);
            Assert.Equal(12.34m, upgraded.BillingMarkupPercent);
            Assert.Equal(23m, settings.MarkupPercent);
            Assert.Null(settings.AzureMarkupPercent);
            Assert.Null(upgraded.AzureMarkupPercent);
            return true;
        });
    }

    [Fact]
    public async Task Upgrade_keeps_existing_access()
    {
        var (customer, _) = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            await db.Database.MigrateAsync("20261228045540_AddCustomerMailBrandingAndSilencedAlerts", Token);
            await db.Database.MigrateAsync(Token);
            var upgraded = await db.Customers.SingleAsync(c => c.Id == customer.Id, Token);
            Assert.Empty(upgraded.DisabledModules);
            Assert.Equal(customer.AllowedModules, upgraded.AllowedModules);
            return true;
        });
    }
}
