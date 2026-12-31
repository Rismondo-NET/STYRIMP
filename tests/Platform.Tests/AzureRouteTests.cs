using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class AzureRouteTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer customer, bool partner = false) =>
        $"/api/v1/{(partner ? "admin/" : "")}customers/{customer.Id}/azure/subscriptions";

    private Task<SignedInCustomer> ViewerAsync(bool enabled = true, bool synced = true) =>
        host.AddCustomerAsync("Customer.Viewer", customer =>
        {
            customer.AllowedModules = enabled ? ["azure"] : ["licenses"];
            if (synced)
            {
                customer.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow;
                customer.LicensesLastSyncStatus = "success";
            }
        });

    private Task<int> AddPlanAsync(Customer customer, Guid plan, string status = "active", bool flagged = true, string payload = "{}") =>
        host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = plan.ToString(),
                FriendlyName = "Workloads", Status = status, IsAzurePlan = flagged, RawPayload = payload,
                LastSeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            return db.SaveChangesAsync(Token);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task License_access_without_Azure_hides_plans_requests_history_and_alerts(bool customerChoice)
    {
        var (customer, client) = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = customerChoice ? ["licenses", "azure", "costs"] : ["licenses", "costs"];
            if (customerChoice) c.DisabledModules = ["azure"];
        });
        var partner = await host.AddPartnerAsync();
        var root = $"/api/v1/customers/{customer.Id}";
        var orders = root + "/licenses/actions";
        var plan = new { actionType = "azure_plan_create" };
        var created = await partner.PostAsJsonAsync(orders, plan, Token);
        var id = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await AddPlanAsync(customer, Guid.NewGuid(), "suspended");
        await AddPlanAsync(customer, Guid.NewGuid(), "active", false, """{"productType":{"id":"Azure","subType":{"id":"Azure"}}}""");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(orders, plan, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{orders}/{id}/cancel", null, Token)).StatusCode);
        foreach (var reader in new[] { client, partner })
        {
            var visible = reader == partner;
            Assert.Equal(visible ? 1 : 0, (await reader.GetFromJsonAsync<JsonElement>(orders, Token)).GetArrayLength());
            Assert.Equal(visible ? 2 : 0, (await reader.GetFromJsonAsync<JsonElement>(root + "/licenses/subscriptions", Token)).GetArrayLength());
            var alerts = (await reader.GetFromJsonAsync<JsonElement>(root + "/attention", Token)).GetProperty("customers")[0].GetProperty("licenses");
            Assert.Equal(visible, alerts.GetProperty("hasSubscriptions").GetBoolean());
            Assert.Equal(visible ? 1 : 0, alerts.GetProperty("suspended").GetInt32());
            Assert.Equal(visible ? 1 : 0, alerts.GetProperty("waiting").GetInt32());
            Assert.Equal(visible, alerts.GetProperty("newestWaitingAt").ValueKind == JsonValueKind.String);
        }
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(root + "/activity", Token)).GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(root + "/billing/estimate", Token)).GetProperty("subscriptions").GetArrayLength());
    }

    [Fact]
    public async Task Azure_only_customer_requests_use_own_cached_entitlements_and_never_expose_license_requests()
    {
        var customer = await host.AddCustomerAsync("Customer.LicenseManager", c =>
        {
            c.AllowedModules = ["azure"];
            c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow;
        });
        var own = customer.Customer;
        var other = await ViewerAsync();
        var admin = await host.AddPartnerAsync();
        var op = await host.AddPartnerAsync("Partner.DeviceOperator");
        var azure = $"/api/v1/customers/{own.Id}/azure/actions";
        var partner = $"/api/v1/admin/customers/{own.Id}/azure/actions";
        var orders = $"/api/v1/admin/customers/{own.Id}/licenses/actions";
        var subscription = new { actionType = "azure_subscription_create", targetAzureSubscriptionName = "Sandbox" };
        var planRequest = new { actionType = "azure_plan_create" };
        var license = new { actionType = "buy", targetSkuId = "SKU", requestedQuantity = 4, targetAzureSubscriptionName = "Fake" };

        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync($"/api/v1/customers/{own.Id}/licenses/actions", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.PostAsJsonAsync($"/api/v1/customers/{other.Customer.Id}/azure/actions", planRequest, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync(partner, planRequest, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(azure, license, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(azure, subscription, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.PostAsJsonAsync(azure, planRequest, Token)).StatusCode);
        var saved = await admin.PostAsJsonAsync(orders, license, Token);
        var licenseId = (await saved.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await customer.Client.PostAsync($"{azure}/{licenseId}/cancel", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"{partner}/{licenseId}/decision", new { decision = "approve" }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"{partner}/{licenseId}", Token)).StatusCode);

        var plan = Guid.NewGuid();
        var active = Guid.NewGuid();
        var suspended = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        await AddPlanAsync(own, plan);
        await AddPlanAsync(other.Customer, plan);
        host.PartnerCenter.AzureEntitlements[(own.PartnerCenterId, plan)] = () => [new(active, "Production", "active"), new(suspended, "Lab", "suspended")];
        host.PartnerCenter.AzureEntitlements[(other.Customer.PartnerCenterId, plan)] = () => [new(foreign, "Private", "active")];
        await other.Client.GetFromJsonAsync<JsonElement>(PathFor(other.Customer), Token);
        await customer.Client.GetFromJsonAsync<JsonElement>(PathFor(own), Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(azure, planRequest, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(partner, subscription, Token)).StatusCode);

        foreach (var type in new[] { "cancel", "suspend", "reactivate" })
        {
            var id = type == "reactivate" ? suspended : active;
            object Change(Guid target) => new { actionType = type, partnerCenterSubscriptionId = target, targetAzureSubscriptionName = "Spoofed" };
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(azure, Change(foreign), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(orders, Change(id), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(azure, Change(id == active ? suspended : active), Token)).StatusCode);
            var result = await customer.Client.PostAsJsonAsync(azure, Change(id), Token);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var row = await result.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.True(row.GetProperty("azureSubscription").GetBoolean());
            Assert.Equal(type == "reactivate" ? "Lab" : "Production", row.GetProperty("targetAzureSubscriptionName").GetString());
            Assert.False(row.GetProperty("providerWriteAttempted").GetBoolean());
        }
        var rows = await customer.Client.GetFromJsonAsync<JsonElement[]>(azure, Token);
        Assert.Equal(5, rows!.Length);
        Assert.DoesNotContain(rows, row => row.GetProperty("id").GetGuid() == licenseId);
        Assert.Equal(5, (await admin.GetFromJsonAsync<JsonElement[]>(partner, Token))!.Length);
        Assert.Equal(6, (await admin.GetFromJsonAsync<JsonElement[]>(orders, Token))!.Length);
        var change = rows.First(r => r.GetProperty("actionType").GetString() == "suspend").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.PostAsync($"{azure}/{change}/cancel", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{partner}/{change}", Token)).StatusCode);
        var first = rows.First(r => r.GetProperty("actionType").GetString() == "reactivate").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{partner}/{first}/decision", new { decision = "approve" }, Token)).StatusCode);
        var attention = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{own.Id}/attention", Token);
        var counts = attention.GetProperty("customers")[0].GetProperty("licenses");
        Assert.Equal(1, counts.GetProperty("toOrder").GetInt32());
        Assert.Equal(4, counts.GetProperty("waiting").GetInt32());
        Assert.Equal(JsonValueKind.Null, attention.GetProperty("customers")[0].GetProperty("azureRequests").ValueKind);
        var ownAttention = await customer.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{own.Id}/attention", Token);
        Assert.Equal(JsonValueKind.Null, ownAttention.GetProperty("customers")[0].GetProperty("licenses").ValueKind);
        Assert.Equal(3, ownAttention.GetProperty("customers")[0].GetProperty("azureRequests").GetProperty("waiting").GetInt32());
        Assert.Single(host.PartnerCenter.Calls, c => c.CustomerId == own.PartnerCenterId);
        Assert.All(host.PartnerCenter.Calls, call => Assert.Equal(nameof(IPartnerCenterAdapter.GetAzureEntitlementsAsync), call.Method));
    }

    [Fact]
    public async Task Viewer_and_partner_reads_share_only_the_same_customer_snapshot()
    {
        var a = await ViewerAsync();
        var b = await ViewerAsync();
        var plan = Guid.NewGuid();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        await AddPlanAsync(a.Customer, plan);
        await AddPlanAsync(b.Customer, plan);
        var calls = 0;
        host.PartnerCenter.AzureEntitlements[(a.Customer.PartnerCenterId, plan)] = () => { calls++; return [new(firstId, "First", "active")]; };
        host.PartnerCenter.AzureEntitlements[(b.Customer.PartnerCenterId, plan)] = () => [new(secondId, "Second", "suspended")];

        using var partner = await host.AddPartnerAsync();
        var first = await a.Client.GetFromJsonAsync<JsonElement>(PathFor(a.Customer), Token);
        var cached = await partner.GetFromJsonAsync<JsonElement>(PathFor(a.Customer, true), Token);
        var second = await b.Client.GetFromJsonAsync<JsonElement>(PathFor(b.Customer), Token);

        Assert.Equal(1, calls);
        Assert.Equal(first.GetRawText(), cached.GetRawText());
        var firstPlan = first.GetProperty("plans")[0];
        Assert.Equal(plan, firstPlan.GetProperty("id").GetGuid());
        Assert.True(firstPlan.GetProperty("readAt").GetDateTimeOffset() >= first.GetProperty("inventoryReadAt").GetDateTimeOffset());
        Assert.Equal(firstId, firstPlan.GetProperty("subscriptions")[0].GetProperty("id").GetGuid());
        Assert.Equal(secondId, second.GetProperty("plans")[0].GetProperty("subscriptions")[0].GetProperty("id").GetGuid());
        Assert.DoesNotContain(firstId.ToString(), second.GetRawText());
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.GetAsync(PathFor(a.Customer), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(PathFor(a.Customer, true), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await partner.PostAsync(PathFor(a.Customer, true), null, Token)).StatusCode);
        Assert.All(host.PartnerCenter.Calls.Where(c => c.CustomerId == a.Customer.PartnerCenterId),
            call => Assert.Equal(nameof(IPartnerCenterAdapter.GetAzureEntitlementsAsync), call.Method));

        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == a.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, "not_returned"), Token));
        var afterSync = await a.Client.GetFromJsonAsync<JsonElement>(PathFor(a.Customer), Token);
        Assert.Empty(afterSync.GetProperty("plans").EnumerateArray());
    }

    [Fact]
    public async Task A_license_entitlement_is_insufficient_and_removing_Azure_revokes_even_a_cached_read()
    {
        var viewer = await ViewerAsync(enabled: false);
        var customer = viewer.Customer;
        var plan = Guid.NewGuid();
        await AddPlanAsync(customer, plan);
        host.PartnerCenter.AzureEntitlements[(customer.PartnerCenterId, plan)] = () => [];
        using var partner = await host.AddPartnerAsync();
        var modules = $"/api/admin/customers/{customer.Id}/modules";

        async Task<bool> AzureEnabled()
        {
            var manifest = await viewer.Client.GetFromJsonAsync<JsonElement>("/api/v1/modules", Token);
            var azure = Assert.Single(manifest.EnumerateArray(), m => m.GetProperty("key").GetString() == "azure");
            Assert.False(azure.GetProperty("comingSoon").GetBoolean());
            return azure.GetProperty("enabled").GetBoolean();
        }

        Assert.False(await AzureEnabled());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync(PathFor(customer), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync(PathFor(customer, true), Token)).StatusCode);
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == customer.PartnerCenterId);
        Assert.Equal(HttpStatusCode.OK, (await partner.GetAsync(PathFor(customer, true), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await partner.PatchAsJsonAsync(modules, new { allowedModules = new[] { "azure" } }, Token)).StatusCode);
        Assert.True(await AzureEnabled());
        var response = await viewer.Client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token);
        Assert.Empty(response.GetProperty("plans")[0].GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await partner.PatchAsJsonAsync(modules, new { allowedModules = Array.Empty<string>() }, Token)).StatusCode);
        Assert.False(await AzureEnabled());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync(PathFor(customer), Token)).StatusCode);
        Assert.Single(host.PartnerCenter.Calls, c => c.CustomerId == customer.PartnerCenterId);
    }

    [Fact]
    public async Task Suspending_a_customer_stops_the_next_read_even_with_cached_subscriptions()
    {
        var viewer = await ViewerAsync();
        var customer = viewer.Customer;
        var plan = Guid.NewGuid();
        await AddPlanAsync(customer, plan);
        host.PartnerCenter.AzureEntitlements[(customer.PartnerCenterId, plan)] = () => [];
        Assert.Equal(HttpStatusCode.OK, (await viewer.Client.GetAsync(PathFor(customer), Token)).StatusCode);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        using var partner = await host.AddPartnerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Client.GetAsync(PathFor(customer), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await partner.GetAsync(PathFor(customer, true), Token)).StatusCode);
    }

    [Fact]
    public async Task Missing_inventory_differs_from_a_complete_inventory_with_no_current_plan()
    {
        var unsynced = await ViewerAsync(synced: false);
        var empty = await ViewerAsync();
        await AddPlanAsync(empty.Customer, Guid.NewGuid(), "not_returned");
        await AddPlanAsync(empty.Customer, Guid.NewGuid(), "deleted");
        await AddPlanAsync(empty.Customer, Guid.NewGuid(), flagged: false);
        await AddPlanAsync(empty.Customer, Guid.NewGuid(), payload: """{"friendlyName":"Azure plan"}""");
        await AddPlanAsync(empty.Customer, Guid.NewGuid(), payload: """{"productType":{"id":"Azure","subType":{"id":"Other"}}}""");

        var unknown = await unsynced.Client.GetFromJsonAsync<JsonElement>(PathFor(unsynced.Customer), Token);
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("plans").ValueKind);
        var known = await empty.Client.GetFromJsonAsync<JsonElement>(PathFor(empty.Customer), Token);
        Assert.Empty(known.GetProperty("plans").EnumerateArray());
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == empty.Customer.PartnerCenterId || c.CustomerId == unsynced.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task A_missed_renamed_plan_is_found_in_the_stored_snapshot_and_failed_sync_is_visible()
    {
        var viewer = await ViewerAsync();
        var customer = viewer.Customer;
        var plan = Guid.NewGuid();
        await AddPlanAsync(customer, plan, "suspended", false, """{"productType":{"id":"Azure","subType":{"id":"Azure"}},"private":"internal-only"}""");
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncStatus, "failed"), Token));
        host.PartnerCenter.AzureEntitlements[(customer.PartnerCenterId, plan)] = () => [];
        var response = await viewer.Client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token);
        Assert.True(response.GetProperty("inventoryStale").GetBoolean());
        foreach (var (hours, stale) in new[] { (1, false), (49, true) })
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id).ExecuteUpdateAsync(set => set
                .SetProperty(c => c.LicensesLastSyncStatus, "success").SetProperty(c => c.LicensesSyncEnabled, false)
                .SetProperty(c => c.LicensesLastSyncSuccessAt, DateTimeOffset.UtcNow.AddHours(-hours)), Token));
            Assert.Equal(stale, (await viewer.Client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token)).GetProperty("inventoryStale").GetBoolean());
        }
        // A time ahead of the clock proves nothing about the inventory. A little clock drift is accepted.
        foreach (var (minutes, stale) in new[] { (1, false), (60, true) })
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id).ExecuteUpdateAsync(
                set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, DateTimeOffset.UtcNow.AddMinutes(minutes)), Token));
            Assert.Equal(stale, (await viewer.Client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token)).GetProperty("inventoryStale").GetBoolean());
        }
        Assert.Equal("suspended", response.GetProperty("plans")[0].GetProperty("status").GetString());
        Assert.DoesNotContain("internal-only", response.GetRawText());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Failed_reads_are_safe_and_not_cached(HttpStatusCode status)
    {
        var viewer = await ViewerAsync();
        var customer = viewer.Customer;
        var plan = Guid.NewGuid();
        await AddPlanAsync(customer, plan);
        var key = (customer.PartnerCenterId, plan);
        host.PartnerCenter.AzureEntitlements[key] = () => throw new PartnerCenterApiException("private-error", "private-body", status, retryAfter: "30");
        var failure = await viewer.Client.GetAsync(PathFor(customer), Token);
        Assert.Equal(status, failure.StatusCode);
        if (status == HttpStatusCode.TooManyRequests) Assert.Equal(TimeSpan.FromSeconds(30), failure.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain("private-", await failure.Content.ReadAsStringAsync(Token));
        Assert.DoesNotContain(host.Logs, line => line.Contains("private-") || line.Contains(customer.PartnerCenterId) || line.Contains(customer.Id.ToString()));
        host.PartnerCenter.AzureEntitlements[key] = () => [];
        Assert.Equal(HttpStatusCode.OK, (await viewer.Client.GetAsync(PathFor(customer), Token)).StatusCode);
    }
}
