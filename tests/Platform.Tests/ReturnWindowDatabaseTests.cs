using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

/// <summary>Return windows in Overview and in the subscription list, over HTTP with a real database. Nothing reaches Partner Center.</summary>
public sealed class ReturnWindowDatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow;

    private static LicenseSubscription Row(Guid customer, string id, string? until, string status = "active", bool azure = false, string? raw = null) => new()
    {
        Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id, Status = status, IsAzurePlan = azure,
        FriendlyName = id, Quantity = 7, LastSeenAt = Start, CreatedAt = Start, UpdatedAt = Start,
        RawPayload = raw ?? (until == null ? "{}" : JsonSerializer.Serialize(new { cancellationAllowedUntilDate = until, private_note = "withheld" }))
    };
    private static string In(TimeSpan span) => Start.Add(span).UtcDateTime.ToString("O");

    private async Task<Guid> AddAsync(Action<Customer> configure, params Func<Guid, LicenseSubscription>[] subscriptions)
    {
        var customer = await host.AddCustomerAsync(configure: configure);
        await host.UseDatabaseAsync(db =>
        {
            // A sync stores the same time on the customer and on every subscription it saw.
            db.LicenseSubscriptions.AddRange(subscriptions.Select(s => s(customer.Customer.Id)).Select(row =>
            {
                if (row.LastSeenAt == Start) row.LastSeenAt = customer.Customer.LicensesLastSyncSuccessAt ?? Start;
                return row;
            }));
            return db.SaveChangesAsync(Token);
        });
        return customer.Customer.Id;
    }

    private static Func<Guid, LicenseSubscription>[] Mixed() =>
    [
        c => Row(c, "later", In(TimeSpan.FromHours(30))),
        c => Row(c, "soon", In(TimeSpan.FromHours(5))),
        c => Row(c, "far", In(TimeSpan.FromDays(5))),
        c => Row(c, "closed", In(TimeSpan.FromMinutes(-1))),
        c => Row(c, "deleted", In(TimeSpan.FromHours(3)), "deleted"),
        c => Row(c, "gone", In(TimeSpan.FromHours(3)), "not_returned"),
        c => Row(c, "suspended", In(TimeSpan.FromHours(3)), "suspended"),
        c => Row(c, "disabled", In(TimeSpan.FromHours(3)), "disabled"),
        c => Row(c, "no-date", null),
        c => Row(c, "date-only", DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd")),
        c => Row(c, "malformed", "next week"),
        c => Row(c, "unlimited", "9999-12-31T23:59:59Z"),
        c => Row(c, "plan", In(TimeSpan.FromHours(10)), azure: true),
        c => Row(c, "plan-no-date", null, azure: true),
        c => Row(c, "not-json", null, raw: "[]"),
    ];

    private static JsonElement License(JsonElement attention, Guid id) =>
        attention.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("licenses");

    [Fact]
    public async Task Overview_lists_the_windows_that_close_within_48_hours_for_staff_only()
    {
        var fresh = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), Mixed());
        var old = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-50), c => Row(c, "soon", In(TimeSpan.FromHours(5))),
            c => Row(c, "far", In(TimeSpan.FromDays(5))));
        var never = await AddAsync(_ => { }, c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var off = await AddAsync(c => { c.LicensesLastSyncSuccessAt = Start; c.LicensesSyncEnabled = false; }, c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var noModule = await AddAsync(c => { c.LicensesLastSyncSuccessAt = Start; c.AllowedModules = ["autopilot"]; }, c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var suspended = await AddAsync(c => { c.LicensesLastSyncSuccessAt = Start; c.Status = "suspended"; }, c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var nothing = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start, c => Row(c, "far", In(TimeSpan.FromDays(5))), c => Row(c, "closed", In(TimeSpan.FromMinutes(-1))));
        var behind = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), c =>
        {
            var row = Row(c, "older", In(TimeSpan.FromHours(5)));
            row.LastSeenAt = Start.AddHours(-9);
            return row;
        });
        var admin = await host.AddPartnerAsync();
        var attention = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);

        var windows = License(attention, fresh).GetProperty("returnWindows");
        Assert.False(windows.GetProperty("syncNeeded").GetBoolean());
        Assert.Equal(3, windows.GetProperty("count").GetInt32());
        var closing = windows.GetProperty("closing").EnumerateArray().ToArray();
        Assert.Equal(["soon", "plan", "later"], closing.Select(w => w.GetProperty("id").GetString()));
        Assert.Equal(["soon", "plan", "later"], closing.Select(w => w.GetProperty("name").GetString()));
        Assert.Equal(Start.AddHours(-1).ToUnixTimeMilliseconds(), windows.GetProperty("syncedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.All(closing, w => Assert.True(w.GetProperty("until").GetDateTimeOffset() > Start));
        Assert.True(closing[0].GetProperty("until").GetDateTimeOffset() < closing[1].GetProperty("until").GetDateTimeOffset());

        // Overview retains the recorded deadline even though the open-window filter requires a recent sync.
        var stale = License(attention, old).GetProperty("returnWindows");
        Assert.False(stale.GetProperty("syncNeeded").GetBoolean());
        Assert.Equal(1, stale.GetProperty("count").GetInt32());
        var deadline = Assert.Single(stale.GetProperty("closing").EnumerateArray());
        Assert.Equal("soon", deadline.GetProperty("id").GetString());
        Assert.Equal(Start.AddHours(5), deadline.GetProperty("until").GetDateTimeOffset());

        // Rows that the customer's last sync did not store are older data, whatever the sync time says.
        foreach (var manual in new[] { off, noModule })
            Assert.Single(License(attention, manual).GetProperty("returnWindows").GetProperty("closing").EnumerateArray());
        foreach (var silent in new[] { never, suspended, nothing, behind })
            Assert.Equal(JsonValueKind.Null, License(attention, silent).GetProperty("returnWindows").ValueKind);

        // Neither the private payload nor a seat number reaches the answer.
        Assert.DoesNotContain("withheld", attention.GetRawText());
        Assert.DoesNotContain("private_note", attention.GetRawText());
        Assert.DoesNotContain("seats", License(attention, fresh).GetProperty("returnWindows").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("quantity", License(attention, fresh).GetProperty("returnWindows").GetRawText(), StringComparison.OrdinalIgnoreCase);

        // Staff only. A device operator has no licenses at all, and a customer reads nothing about windows.
        var operatorView = await (await host.AddPartnerAsync("Partner.DeviceOperator")).GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        Assert.All(operatorView.GetProperty("customers").EnumerateArray(), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("licenses").ValueKind));
        Assert.DoesNotContain("returnWindows", operatorView.GetRawText());
        var customer = await host.AddCustomerAsync("Customer.Admin", c => c.LicensesLastSyncSuccessAt = Start);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(Row(customer.Customer.Id, "soon", In(TimeSpan.FromHours(5))));
            return db.SaveChangesAsync(Token);
        });
        var own = await customer.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{customer.Customer.Id}/attention", Token);
        Assert.Equal(JsonValueKind.Null, License(own, customer.Customer.Id).GetProperty("returnWindows").ValueKind);
        Assert.DoesNotContain("closing", own.GetRawText());
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task One_throttled_read_preserves_the_last_complete_deadline()
    {
        await using var isolated = new DatabaseFactory();
        await isolated.InitializeAsync();
        var owner = await isolated.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Start);
        var id = owner.Customer.Id;
        await isolated.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(Row(id, "deadline", In(TimeSpan.FromHours(2))));
            return db.SaveChangesAsync(Token);
        });
        using var admin = await isolated.AddPartnerAsync();
        async Task<JsonElement> Read() => License(await admin.GetFromJsonAsync<JsonElement>(
            $"/api/v1/customers/{id}/attention", Token), id);
        var before = (await Read()).GetProperty("returnWindows");
        Assert.Single(before.GetProperty("closing").EnumerateArray());
        isolated.PartnerCenter.OnSubscriptions[owner.Customer.PartnerCenterId] =
            () => throw new PartnerCenterApiException("Busy", null, HttpStatusCode.TooManyRequests, "45");
        using var response = await admin.PostAsync($"/api/v1/admin/customers/{id}/licenses/sync/run", null, Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(45), response.Headers.RetryAfter?.Delta);
        var after = await Read();
        Assert.Equal("failed", after.GetProperty("inventoryState").GetString());
        Assert.Equal(before.GetRawText(), after.GetProperty("returnWindows").GetRawText());
    }

    [Fact]
    public async Task A_customer_page_for_staff_shows_the_windows_of_one_customer()
    {
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var other = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), c => Row(c, "elsewhere", In(TimeSpan.FromHours(4))));
        var admin = await host.AddPartnerAsync();
        var scoped = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{id}/attention", Token);
        var closing = License(scoped, id).GetProperty("returnWindows").GetProperty("closing").EnumerateArray().Select(w => w.GetProperty("id").GetString());
        Assert.Equal(["soon"], closing);
        Assert.NotEqual(other, id);
    }

    [Fact]
    public async Task The_list_filter_shows_every_open_window_most_urgent_first_and_only_to_staff()
    {
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), Mixed());
        var old = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-50), c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var admin = await host.AddPartnerAsync();
        var path = $"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=window";

        var page = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(["soon", "plan", "later", "far"], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()));
        Assert.Equal(4, page.GetProperty("total").GetInt32());
        Assert.False(page.GetProperty("returnWindow").GetProperty("syncNeeded").GetBoolean());
        Assert.DoesNotContain("withheld", page.GetRawText());
        // Only active subscriptions have a window, whatever status is chosen. The older filters carry no new field.
        var everything = await admin.GetFromJsonAsync<JsonElement>(path + "&status=all", Token);
        Assert.Equal(["soon", "plan", "later", "far"], everything.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()));
        var renewing = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=30", Token);
        Assert.False(renewing.TryGetProperty("returnWindow", out _));
        Assert.Equal(JsonValueKind.String, renewing.GetProperty("syncedAt").ValueKind);
        // Paging keeps the order.
        var next = await admin.GetFromJsonAsync<JsonElement>(path + "&direction=desc", Token);
        Assert.Equal(["far", "later", "plan", "soon"], next.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()));

        var staleList = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{old}/licenses/subscriptions/page?renewal=window", Token);
        Assert.Empty(staleList.GetProperty("items").EnumerateArray());
        Assert.True(staleList.GetProperty("returnWindow").GetProperty("syncNeeded").GetBoolean());

        // Customers and device operators do not get the filter.
        var customer = await host.AddCustomerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.GetAsync($"/api/v1/customers/{customer.Customer.Id}/licenses/subscriptions/page?renewal=window", Token)).StatusCode);
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path + "&renewal=window", Token)).StatusCode);
    }

    [Fact]
    public async Task The_export_follows_the_filter()
    {
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), Mixed());
        var old = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-50), c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var admin = await host.AddPartnerAsync();
        static string[] Ids(string csv) => csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(line => line.Split(',')[2]).Order().ToArray();
        Assert.Equal(["far", "later", "plan", "soon"], Ids(await admin.GetStringAsync($"/api/v1/admin/licenses/export?customerId={id}&renewal=window", Token)));
        Assert.Empty(Ids(await admin.GetStringAsync($"/api/v1/admin/licenses/export?customerId={old}&renewal=window", Token)));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/admin/licenses/export?renewal=windows", Token)).StatusCode);
    }

    [Fact]
    public async Task Rows_the_last_sync_did_not_see_are_no_open_window_in_the_list_and_the_export_either()
    {
        // The same rule as Overview: only rows saved by the customer's last complete sync count.
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1),
            c => Row(c, "seen", In(TimeSpan.FromHours(5))),
            c => { var row = Row(c, "older", In(TimeSpan.FromHours(6))); row.LastSeenAt = Start.AddHours(-3); return row; },
            c => { var row = Row(c, "newer", In(TimeSpan.FromHours(7))); row.LastSeenAt = Start.AddMinutes(-5); return row; });
        var admin = await host.AddPartnerAsync();
        var page = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=window", Token);
        Assert.Equal(["seen"], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()));
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        var csv = await admin.GetStringAsync($"/api/v1/admin/licenses/export?customerId={id}&renewal=window", Token);
        Assert.Equal(["seen"], csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(line => line.Split(',')[2]));
        // Sorting by renewal reads the dates too, with the same rule.
        var sorted = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=window&sort=renewal&direction=desc", Token);
        Assert.Equal(["seen"], sorted.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()));
    }

    [Fact]
    public async Task Only_the_exact_administrator_role_reads_windows_in_the_alerts_the_filter_and_the_export()
    {
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1), c => Row(c, "soon", In(TimeSpan.FromHours(5))));
        var exact = await host.AddPartnerAsync("Partner.Admin");
        Assert.NotEqual(JsonValueKind.Null, License(await exact.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token), id).GetProperty("returnWindows").ValueKind);
        // Staff access needs the exact role, so other spellings are refused everywhere.
        foreach (var role in new[] { "partner.admin", "PARTNER.ADMIN" })
        {
            var spelled = await host.AddPartnerAsync(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await spelled.GetAsync("/api/v1/admin/attention", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await spelled.GetAsync($"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=window", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await spelled.GetAsync($"/api/v1/admin/licenses/export?customerId={id}&renewal=window", Token)).StatusCode);
        }
    }

    [Fact]
    public async Task A_page_mark_keeps_deadlines_that_differ_by_less_than_a_second()
    {
        // 130 deadlines within 0.2 seconds: a mark that cut the time to whole seconds would repeat or skip rows.
        var first = Start.AddHours(6).AddTicks(-(Start.AddHours(6).Ticks % TimeSpan.TicksPerSecond));
        var id = await AddAsync(c => c.LicensesLastSyncSuccessAt = Start.AddHours(-1),
            Enumerable.Range(0, 130).Select(n => (Func<Guid, LicenseSubscription>)(c => Row(c, $"w{n:000}", first.AddTicks(n * 12_345).UtcDateTime.ToString("O")))).ToArray());
        var admin = await host.AddPartnerAsync();
        var path = $"/api/v1/admin/customers/{id}/licenses/subscriptions/page?renewal=window";
        foreach (var direction in new[] { "asc", "desc" })
        {
            var seen = new List<string>();
            string? cursor = null;
            do
            {
                var page = await admin.GetFromJsonAsync<JsonElement>(path + "&direction=" + direction + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), Token);
                seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()!));
                cursor = page.GetProperty("nextCursor").GetString();
            } while (cursor != null);
            var expected = Enumerable.Range(0, 130).Select(n => $"w{n:000}");
            Assert.Equal(direction == "asc" ? expected : expected.Reverse(), seen);
        }
    }
}
