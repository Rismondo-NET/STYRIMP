using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class RequestPageTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Page = "/api/v1/admin/requests/page";
    private const string Export = "/api/v1/admin/requests/export";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Subscription_titles_are_scoped_sorted_searchable_and_preserved_after_a_rename()
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        var other = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow;
        LicenseSubscription Subscription(Customer c, string title) => new()
        {
            Id = Guid.NewGuid(), CustomerId = c.Id, PartnerCenterSubscriptionId = "shared", FriendlyName = title,
            Status = "active", Quantity = 10, CreatedAt = now, UpdatedAt = now, LastSeenAt = now
        };
        var sub = Subscription(owner.Customer, "Example Bravo");
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.AddRange(sub, Subscription(other.Customer, "Example Alpha"));
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                Id = Guid.NewGuid(), CustomerId = other.Customer.Id, PartnerCenterSubscriptionId = "shared",
                TargetSkuId = "ZZZ", ActionType = "suspend", Status = "pending_approval", CreatedAt = now, UpdatedAt = now
            });
            return db.SaveChangesAsync(Token);
        });
        var path = $"/api/v1/customers/{owner.Customer.Id}/licenses/actions";
        var response = await owner.Client.PostAsJsonAsync(path,
            new { actionType = "change_quantity", partnerCenterSubscriptionId = "shared", requestedQuantity = 12, productTitle = "Wrong" }, Token);
        response.EnsureSuccessStatusCode();
        var requestId = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        (await owner.Client.PostAsync($"{path}/{requestId}/cancel", null, Token)).EnsureSuccessStatusCode();
        var suspend = await owner.Client.PostAsJsonAsync(path,
            new { actionType = "suspend", partnerCenterSubscriptionId = "shared" }, Token);
        suspend.EnsureSuccessStatusCode();
        Assert.Equal("Example Bravo", (await suspend.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("productTitle").GetString());
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.Id == sub.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.FriendlyName, "Renamed"), Token));
        const string filter = "?status=all&search=Example&sort=request&direction=asc";
        var page = await admin.GetFromJsonAsync<JsonElement>(Page + filter, Token);
        var rows = page.GetProperty("items");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal(other.Customer.Id, rows[0].GetProperty("customerId").GetGuid());
        Assert.Equal("Example Alpha", rows[0].GetProperty("productTitle").GetString());
        Assert.Equal("Example Bravo", rows[1].GetProperty("productTitle").GetString());
        var csv = await admin.GetStringAsync(Export + filter + "&columns=request", Token);
        Assert.Equal("request\nExample Alpha\nExample Bravo\nExample Bravo", csv.ReplaceLineEndings("\n").Trim());
        Assert.Equal("Example Bravo", (await owner.Client.GetFromJsonAsync<JsonElement>(path, Token))[0].GetProperty("productTitle").GetString());
        var decided = await admin.PostAsJsonAsync($"/api/v1/admin/customers/{other.Customer.Id}/licenses/actions/{rows[0].GetProperty("id").GetGuid()}/decision",
            new { decision = "approve" }, Token);
        decided.EnsureSuccessStatusCode();
        Assert.Equal("Example Alpha", (await decided.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("productTitle").GetString());
    }

    [Fact]
    public async Task Large_history_is_pageable_but_oversized_exports_are_refused_in_full()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.Name = "Large inventory");
        var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO license_commerce_actions (id, customer_id, action_type, status, requested_quantity,
                provider_write_attempted, created_at, updated_at, confirmation_note)
            SELECT gen_random_uuid(), {customer.Customer.Id}, 'reactivate', 'executed', n, false,
                   now(), now() - n * interval '1 minute', 'Inventory ' || n FROM generate_series(1, 50000) AS n
            """, Token));
        const string filter = "?type=reactivate&status=all";
        var first = await admin.GetFromJsonAsync<JsonElement>(Page + filter, Token);
        Assert.Equal(50000, first.GetProperty("total").GetInt32());
        var next = await admin.GetFromJsonAsync<JsonElement>(Page + filter + "&cursor=" + first.GetProperty("nextCursor").GetString(), Token);
        Assert.Equal(51, next.GetProperty("items")[0].GetProperty("requestedQuantity").GetInt32());
        var searched = await admin.GetFromJsonAsync<JsonElement>(Page + filter + "&search=Inventory%2049&sort=quantity", Token);
        Assert.Equal(1111, searched.GetProperty("total").GetInt32());
        var result = await admin.GetAsync(Export + filter + "&columns=request", Token);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains("10,000", await result.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Only_exact_partner_admin_can_page_or_export()
    {
        foreach (var client in new[] { (await host.AddCustomerAsync()).Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            foreach (var path in new[] { Page, Export + "?columns=request" })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        var admin = await host.AddPartnerAsync();
        foreach (var path in new[] { Page + "?cursor=bad", Page + "?status=invalid", Page + "?sort=actions", Page + "?direction=x",
            Page + "?type=no", Page + "?search=" + new string('a', 257), Page + "?sort=creator&sort=status", Page + "?limit=200",
            Page + "?requestId=bad", Export, Export + "?columns=request,request", Export + "?columns=metadata", Export + "?cursor=bad" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path, Token)).StatusCode);
    }

    [Fact]
    public async Task Pages_keep_ties_and_counts_across_a_changed_boundary_and_export_the_whole_filter()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.Name = "=Alpine");
        var hidden = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var admin = await host.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow;
        LicenseCommerceAction Row(Customer owner, string status = "draft") => new()
        {
            Id = Guid.NewGuid(), CustomerId = owner.Id, Status = status, CreatedAt = now, UpdatedAt = now,
            Metadata = """{"productTitle":"Office","decisions":[{"note":"Check 100%"}]}""", ProviderResponseRaw = "private-response"
        };
        var rows = Enumerable.Range(0, 123).Select(_ => Row(customer.Customer)).OrderBy(r => r.Id).ToArray();
        var finished = Row(customer.Customer, "executed");
        var suspended = Row(hidden.Customer);
        var other = Row(customer.Customer);
        other.ActionType = "suspend";
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(rows);
            db.LicenseCommerceActions.AddRange(finished, suspended, other);
            return db.SaveChangesAsync(Token);
        });
        const string filter = "?type=buy&search=check%20100%25";
        var first = await admin.GetFromJsonAsync<JsonElement>(Page + filter + "&requestId=" + finished.Id, Token);
        Assert.Equal(123, first.GetProperty("total").GetInt32());
        Assert.Equal(124, first.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(1, first.GetProperty("counts").GetProperty("executed").GetInt32());
        Assert.Equal(finished.Id, first.GetProperty("linked").GetProperty("id").GetGuid());
        Assert.DoesNotContain("private-response", first.GetRawText());
        static IEnumerable<Guid> Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid());
        Assert.Equal(rows.Take(50).Select(r => r.Id), Ids(first));
        var cursor = first.GetProperty("nextCursor").GetString();
        foreach (var change in new[] { "&sort=created", "&direction=asc", "&status=all", "&search=x" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Page + filter + "&cursor=" + cursor + change, Token)).StatusCode);
        foreach (var sort in new[] { "customer", "creator", "quantity", "request", "status", "created", "updated" })
        {
            var url = Page + filter + "&sort=" + sort + "&direction=asc";
            var start = await admin.GetFromJsonAsync<JsonElement>(url, Token);
            var next = await admin.GetFromJsonAsync<JsonElement>(url + "&cursor=" + start.GetProperty("nextCursor").GetString(), Token);
            Assert.Equal(rows.Skip(50).Take(50).Select(r => r.Id), Ids(next));
        }
        var csv = await admin.GetStringAsync(Export + filter + "&columns=customer,request", Token);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(124, lines.Length);
        Assert.Equal("customer,request", lines[0]);
        Assert.All(lines.Skip(1), line => Assert.Equal("'=Alpine,Office", line));
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "licenses.requests.exported", Token)));
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(r => r.Id == rows[49].Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, now.AddMinutes(1)), Token));
        var second = await admin.GetFromJsonAsync<JsonElement>(Page + filter + "&cursor=" + cursor, Token);
        var last = await admin.GetFromJsonAsync<JsonElement>(Page + filter + "&cursor=" + second.GetProperty("nextCursor").GetString() + "&requestId=" + suspended.Id, Token);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("linked").ValueKind);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
        Assert.Equal(rows.Select(r => r.Id), Ids(first).Concat(Ids(second)).Concat(Ids(last)));
        Assert.Empty(host.PartnerCenter.Calls);
    }
}
