using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class RenewalPlannerTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Page(Guid id, bool admin = true) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{id}/licenses/subscriptions/page";
    private static async Task<JsonElement> Row(HttpClient client, string path) =>
        Assert.Single((await client.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("items").EnumerateArray());

    [Fact]
    public async Task Conflicting_raw_identifiers_and_incomplete_history_cannot_be_used_to_plan()
    {
        var now = DateTimeOffset.UtcNow;
        var today = SubscriptionDates.LocalDate(now);
        var end = today.AddDays(8);
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var customer = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var admin = await host.AddPartnerAsync();
        var id = customer.Customer.Id;
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await host.UseDatabaseAsync(db =>
        {
            for (var index = 0; index < ids.Length; index++)
            {
                db.LicenseSubscriptions.Add(new()
                {
                    Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = ids[index], Status = "active",
                    Quantity = 10, AutoRenewEnabled = true, OfferId = "PRODUCT:0001:AVAILABILITY", SkuId = "0001",
                    TermDuration = "P1Y", BillingCycle = "Monthly", LastSeenAt = now,
                    CommitmentEndAt = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    RawPayload = JsonSerializer.Serialize(new
                    {
                        id = index == 0 ? ids[1] : ids[index], productId = index == 1 ? "OTHER" : "PRODUCT",
                        skuId = index == 2 ? "another" : "0001", sku = new { id = index == 3 ? "another" : "0001" },
                        billingType = "license", commitmentStartDate = end.AddMonths(-12), commitmentEndDate = end
                    })
                });
            }
            db.LicenseSeatObservations.Add(new()
            {
                CustomerId = id, Month = month, FormatVersion = 1,
                ReadAt = new DateTimeOffset(month.AddDays(10).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                Rows = JsonSerializer.Serialize(new[] {
                    new StoredSeat(ids[0], null, null, null), new StoredSeat(ids[1], null, null, 0, Departed: true),
                    new StoredSeat(ids[2], null, null, -1) })
            });
            return db.SaveChangesAsync(Token);
        });
        var page = await admin.GetFromJsonAsync<JsonElement>(Page(id) + "?renewal=30", Token);
        Assert.Equal(4, page.GetProperty("total").GetInt32());
        foreach (var row in page.GetProperty("items").EnumerateArray())
        {
            var plan = row.GetProperty("renewalPlan");
            Assert.Contains("IDs", plan.GetProperty("unavailableReason").GetString());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("seatsLastMonth").ValueKind);
            Assert.False(plan.GetProperty("stale").GetBoolean());
        }
    }

    [Fact]
    public async Task Only_staff_see_plans_for_the_selected_customer_and_a_new_request_blocks_another()
    {
        var now = DateTimeOffset.UtcNow;
        var today = SubscriptionDates.LocalDate(now);
        var date = today.AddDays(10);
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var customer = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var other = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        var id = customer.Customer.Id;
        var provider = Guid.NewGuid().ToString();
        var item = new LicenseSubscription
        {
            Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = provider, Status = "active",
            Quantity = 10, AutoRenewEnabled = true, OfferId = "PRODUCT:0001:AVAILABILITY", SkuId = "0001",
            TermDuration = "P1Y", BillingCycle = "Monthly", LastSeenAt = now,
            CommitmentEndAt = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            RawPayload = JsonSerializer.Serialize(new { id = provider, billingType = "license", commitmentStartDate = date.AddMonths(-12),
                commitmentEndDate = date.AddDays(-1) })
        };
        LicenseSeatObservation History(Guid customerId, int quantity) => new()
        {
            CustomerId = customerId, Month = month, FormatVersion = 1,
            ReadAt = new DateTimeOffset(month.AddDays(10).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            Rows = JsonSerializer.Serialize(new[] { new StoredSeat(provider.ToUpperInvariant(), "PRODUCT:0001", "Test", quantity) })
        };
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(item);
            db.LicenseSeatObservations.AddRange(History(id, 7), History(other.Customer.Id, 999));
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = other.Customer.Id,
                PartnerCenterSubscriptionId = provider, ActionType = "cancel", Status = "approved", CreatedAt = now, UpdatedAt = now });
            return db.SaveChangesAsync(Token);
        });
        var path = Page(id) + "?renewal=30";
        foreach (var client in new[] { customer.Client, other.Client, device })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(Page(id, false) + "?renewal=30", Token)).StatusCode);
        Assert.False((await Row(customer.Client, Page(id, false) + "?renewal=30")).TryGetProperty("renewalPlan", out _));
        Assert.False((await Row(admin, Page(id))).TryGetProperty("renewalPlan", out _));
        foreach (var days in new[] { 30, 60, 90 })
        {
            var row = await Row(admin, Page(id) + "?renewal=" + days);
            var plan = row.GetProperty("renewalPlan");
            Assert.Equal(7, plan.GetProperty("seatsLastMonth").GetInt32());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("openRequestId").ValueKind);
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("unavailableReason").ValueKind);
            Assert.False(plan.GetProperty("stale").GetBoolean());
            Assert.True(row.GetProperty("renewalRequest").GetProperty("possible").GetBoolean());
        }
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == id, Token)));
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == customer.Customer.PartnerCenterId);

        var request = new { actionType = "change_quantity", requestedQuantity = 8, partnerCenterSubscriptionId = provider,
            atRenewal = true, renewalDate = date };
        var actions = $"/api/v1/admin/customers/{id}/licenses/actions";
        var created = await admin.PostAsJsonAsync(actions, request, Token);
        created.EnsureSuccessStatusCode();
        var requestId = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var blocked = await Row(admin, path);
        Assert.Equal(requestId, blocked.GetProperty("renewalPlan").GetProperty("openRequestId").GetGuid());
        Assert.False(blocked.GetProperty("renewalRequest").GetProperty("possible").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(actions, request, Token)).StatusCode);

        await host.UseDatabaseAsync(async db =>
        {
            var row = await db.LicenseSubscriptions.SingleAsync(s => s.Id == item.Id, Token);
            row.SkuId = "another";
            row.LastSeenAt = now.AddHours(-49);
            var history = await db.LicenseSeatObservations.SingleAsync(h => h.CustomerId == id, Token);
            history.Rows = JsonSerializer.Serialize(new[] { new StoredSeat(provider, null, null, null) });
            return await db.SaveChangesAsync(Token);
        });
        var stale = (await Row(admin, path)).GetProperty("renewalPlan");
        Assert.True(stale.GetProperty("stale").GetBoolean());
        Assert.Contains("IDs", stale.GetProperty("unavailableReason").GetString());
        Assert.Equal(JsonValueKind.Null, stale.GetProperty("seatsLastMonth").ValueKind);
        await host.UseDatabaseAsync(async db =>
        {
            var row = await db.LicenseSubscriptions.SingleAsync(s => s.Id == item.Id, Token);
            row.LastSeenAt = now;
            row.RawPayload = """{"commitmentEndDate":"invalid"}""";
            (await db.Customers.SingleAsync(c => c.Id == id, Token)).LicensesLastSyncSuccessAt = now.AddHours(-49);
            (await db.LicenseSeatObservations.SingleAsync(h => h.CustomerId == id, Token)).Rows = "[{}]";
            return await db.SaveChangesAsync(Token);
        });
        var invalid = (await Row(admin, path)).GetProperty("renewalPlan");
        Assert.True(invalid.GetProperty("stale").GetBoolean());
        Assert.Contains("dates", invalid.GetProperty("unavailableReason").GetString());
        Assert.Equal(JsonValueKind.Null, invalid.GetProperty("seatsLastMonth").ValueKind);
    }
}
