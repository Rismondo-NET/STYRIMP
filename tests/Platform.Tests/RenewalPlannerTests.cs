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
        const string customerMessage = "Ask your partner to check this subscription.";
        var customerPath = $"/api/v1/customers/{id}/licenses/subscriptions";
        foreach (var suffix in new[] { "", "/lookup?id=" + ids[0], "/page?renewal=30" })
        {
            var result = await customer.Client.GetFromJsonAsync<JsonElement>(customerPath + suffix, Token);
            var rows = suffix.StartsWith("/page", StringComparison.Ordinal) ? result.GetProperty("items") : result;
            Assert.NotEmpty(rows.EnumerateArray());
            Assert.All(rows.EnumerateArray(), row => Assert.Equal(customerMessage,
                row.GetProperty("renewalRequest").GetProperty("reason").GetString()));
        }
        var rejected = await customer.Client.PostAsJsonAsync($"/api/v1/customers/{id}/licenses/actions", new
        {
            actionType = "cancel", partnerCenterSubscriptionId = ids[0], atRenewal = true, renewalDate = end.AddDays(1)
        }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(customerMessage, (await rejected.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString());
        foreach (var row in page.GetProperty("items").EnumerateArray())
        {
            var plan = row.GetProperty("renewalPlan");
            Assert.Contains("IDs", plan.GetProperty("unavailableReason").GetString());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("seatsLastMonth").ValueKind);
            Assert.False(plan.GetProperty("stale").GetBoolean());
            Assert.False(row.GetProperty("renewalRequest").GetProperty("possible").GetBoolean());
            var response = await admin.PostAsJsonAsync($"/api/v1/admin/customers/{id}/licenses/actions", new
            {
                actionType = "cancel", partnerCenterSubscriptionId = row.GetProperty("partnerCenterSubscriptionId").GetString(),
                atRenewal = true, renewalDate = end.AddDays(1)
            }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == id, Token)));
    }

    [Fact]
    public async Task Submit_checks_the_current_sync_and_offer_without_an_open_request()
    {
        var sync = DateTimeOffset.UtcNow.AddMinutes(-1);
        var end = SubscriptionDates.LocalDate(sync).AddDays(10);
        var customer = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = sync);
        var admin = await host.AddPartnerAsync();
        var id = customer.Customer.Id;
        var path = Page(id) + "?renewal=30";
        var provider = Guid.NewGuid().ToString();
        const string offer = "PRODUCT:0001:A";
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new()
            {
                Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = provider, Status = "active",
                Quantity = 10, AutoRenewEnabled = true, OfferId = offer, SkuId = "1", SkuPartNumber = "PRODUCT_STANDARD",
                TermDuration = "P1Y", BillingCycle = "Monthly", LastSeenAt = sync.AddSeconds(-1),
                CommitmentEndAt = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RawPayload = JsonSerializer.Serialize(new
                {
                    id = provider, productId = (string?)null, skuId = (string?)null, sku = new { id = 1 },
                    offerId = new { value = (string?)null, sku = new { id = "001" } },
                    billingType = "license", commitmentStartDate = end.AddMonths(-12), commitmentEndDate = end
                })
            });
            return db.SaveChangesAsync(Token);
        });
        Task<HttpResponseMessage> Submit(string targetOfferId = offer, string targetSkuId = "PRODUCT_STANDARD") =>
            admin.PostAsJsonAsync($"/api/v1/admin/customers/{id}/licenses/actions", new
            {
                actionType = "change_quantity", requestedQuantity = 8, partnerCenterSubscriptionId = provider,
                atRenewal = true, renewalDate = end.AddDays(1), targetOfferId, targetSkuId
            }, Token);

        async Task RecordSync(DateTimeOffset seen, DateTimeOffset successful) =>
            await host.UseDatabaseAsync(async db =>
            {
                await db.Customers.Where(c => c.Id == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, successful), Token);
                return await db.LicenseSubscriptions.Where(s => s.CustomerId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSeenAt, seen), Token);
            });

        foreach (var (seen, successful) in new[]
                 { (sync.AddSeconds(-1), sync), (sync.AddSeconds(1), sync), (sync.AddHours(-49), sync.AddHours(-49)) })
        {
            await RecordSync(seen, successful);
            var stale = await Row(admin, path);
            Assert.True(stale.GetProperty("renewalPlan").GetProperty("stale").GetBoolean());
            Assert.False(stale.GetProperty("renewalRequest").GetProperty("possible").GetBoolean());
            Assert.Equal(HttpStatusCode.BadRequest, (await Submit()).StatusCode);
        }
        await RecordSync(sync, sync);
        var current = await Row(admin, path);
        Assert.Equal(current.GetProperty("lastSeenAt").GetDateTimeOffset(), current.GetProperty("renewalPlan").GetProperty("syncedAt").GetDateTimeOffset());
        Assert.True(current.GetProperty("renewalRequest").GetProperty("possible").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("PRODUCT:0001:B")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit(targetSkuId: "OLD_PART")).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == id, Token)));
        (await Submit()).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        var suspended = (await Row(admin, path)).GetProperty("renewalPlan");
        Assert.Equal(JsonValueKind.Null, suspended.GetProperty("openRequestId").ValueKind);
        Assert.Contains("Open request", suspended.GetProperty("unavailableReason").GetString());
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
        var subscriptionId = Guid.NewGuid();
        var provider = subscriptionId.ToString("D");
        var compact = subscriptionId.ToString("N");
        var item = new LicenseSubscription
        {
            Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = provider, Status = "active",
            Quantity = 10, AutoRenewEnabled = true, OfferId = "PRODUCT:0001:AVAILABILITY", SkuId = "0001",
            TermDuration = "P1Y", BillingCycle = "Monthly", LastSeenAt = now,
            CommitmentEndAt = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            RawPayload = JsonSerializer.Serialize(new { id = compact, billingType = "license", commitmentStartDate = date.AddMonths(-12),
                commitmentEndDate = date.AddDays(-1) })
        };
        LicenseSeatObservation History(Guid customerId, int quantity) => new()
        {
            CustomerId = customerId, Month = month, FormatVersion = 1,
            ReadAt = new DateTimeOffset(month.AddDays(10).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            Rows = JsonSerializer.Serialize(new[] { new StoredSeat(compact.ToUpperInvariant(), "PRODUCT:0001", "Test", quantity) })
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
        // An older request may store the same subscription GUID without hyphens.
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == requestId)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.PartnerCenterSubscriptionId, compact), Token));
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
