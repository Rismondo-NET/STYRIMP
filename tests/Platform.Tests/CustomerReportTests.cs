using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class CustomerReportTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Path(Guid id, string month = "2024-03") =>
        $"/api/v1/admin/customers/{id}/service-report?month={month}";

    private static async Task<JsonElement> Read(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync(Path(id), Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Fact]
    public async Task Only_exact_partner_admin_can_preview_an_active_customer_and_one_valid_month()
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        using var admin = await host.AddPartnerAsync();
        foreach (var other in new[] { customer.Client, (await host.AddCustomerAsync()).Client,
            await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            using var refused = await other.GetAsync(Path(id), Token);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.True(refused.Headers.CacheControl?.NoStore);
        }
        var paused = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Path(paused.Customer.Id), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Path(Guid.NewGuid()), Token)).StatusCode);
        foreach (var month in new[] { "", "2024-3", "2024-13", "9999-12", "2024-03&month=2024-04" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Path(id, month), Token)).StatusCode);
        var report = await Read(admin, id);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("devices").GetProperty("count").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("seats").GetProperty("readAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("licenses").GetProperty("readAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("azure").ValueKind);
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Only_safe_fields_and_own_data_with_Vienna_boundaries_and_separate_billing_switches()
    {
        var at = new DateTimeOffset(2024, 2, 29, 23, 0, 0, TimeSpan.Zero);
        var until = new DateTimeOffset(2024, 3, 31, 22, 0, 0, TimeSpan.Zero);
        var sync = DateTimeOffset.UtcNow.AddHours(-2);
        var customer = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["licenses", "costs", "prices", "azure-costs", "autopilot", "change-requests"];
            c.LicensesLastSyncSuccessAt = sync;
            c.BillingMarkupPercent = 20;
            c.AzureMarkupPercent = 10;
            c.Tags = ["private"];
            c.LicensesLastSyncError = "private";
        });
        var id = customer.Customer.Id;
        var other = (await host.AddCustomerAsync()).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        await BillingDatabaseTests.Import(admin, BillingTests.Header + BillingTests.Row + BillingTests.Row.Replace("Monthly", "Annual"));
        var snapshot = new AzureCostSnapshot { Month = new(2024, 3, 1), Currency = "GBP", SyncedAt = sync,
            DataThrough = new(2024, 3, 31), Billed = true };
        await host.UseDatabaseAsync(async db =>
        {
            var owner = await db.Users.SingleAsync(u => u.CustomerId == id, Token);
            db.ChangeRequests.Add(new() { CustomerId = id, CreatedByUserId = owner.Id, Kind = "disable_user",
                Status = "pending", SubjectAddress = "private@example.test", Note = "private", CreatedAt = at.AddDays(1) });
            db.AzureCostSnapshots.Add(snapshot);
            foreach (var key in new[] { id, other })
            {
                db.AzureCosts.Add(new() { CustomerId = key, SnapshotId = snapshot.Id, Cost = key == id ? 30 : 7000,
                    SubscriptionName = "private", Service = "private", UsageDate = snapshot.Month });
                db.AutopilotPartnerCenterDevices.Add(new() { CustomerId = key, SyncedAt = sync, Serial = "private", UploadedBy = "private" });
                db.AuditEvents.Add(new() { CustomerId = key, Action = "autopilot.move.device_result", CreatedAt = at,
                    Result = "success", Detail = """{"staff":"private"}""" });
                foreach (var date in new[] { at, at.AddSeconds(-1), until })
                    db.LicenseCommerceActions.Add(new() { CustomerId = key, ActionType = "buy", CreatedAt = date,
                        Status = "executed", ConfirmationNote = "private", FailureReason = "private", ProviderResponseRaw = "private" });
                foreach (var cycle in new[] { "Monthly", "Annual" })
                    db.LicenseSubscriptions.Add(new() { CustomerId = key, FriendlyName = key == id ? "Product" : "private",
                        PartnerCenterSubscriptionId = cycle, BillingCycle = cycle, Quantity = 3, Status = "active",
                        AutoRenewEnabled = true, CommitmentEndAt = sync.AddMonths(1), LastSeenAt = sync, TermDuration = "P1Y",
                        OfferId = "FICT-1:0001:AV", RawPayload = """{"secret":"private"}""" });
                foreach (var m in new[] { 2, 3 })
                    db.LicenseSeatObservations.Add(new() { CustomerId = key, Month = new(2024, m, 1), FormatVersion = 1,
                        ReadAt = new(2024, m, 21, 12, 0, 0, TimeSpan.Zero), Rows = JsonSerializer.Serialize(new[] {
                            new StoredSeat("private", "private:1", key == id ? "Product" : "private", m),
                            new StoredSeat("other", "private:1", "Product", null) }) });
            }
            return await db.SaveChangesAsync(Token);
        });
        var report = await Read(admin, id);
        foreach (var forbidden in new[] { "private", "cost", "margin", "markup", "provider", "note", "tags", "staff",
            "userId", "tenantId", "customerId", "rawPayload", "reason", "email", "Test user", "serial", "metadata" })
            Assert.DoesNotContain(forbidden, report.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var seats = report.GetProperty("seats").GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, seats.Length);
        Assert.Contains(seats, x => x.GetProperty("change").ValueKind == JsonValueKind.Null);
        Assert.Contains(seats, x => x.GetProperty("change").ToString() == "1");
        var items = report.GetProperty("licenses").GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.All(items, x =>
        {
            Assert.Equal("EUR", x.GetProperty("currency").GetString());
            Assert.Equal(JsonValueKind.String, x.GetProperty("renewal").ValueKind);
        });
        Assert.Equal(36.03m, items.Single(x => x.GetProperty("cycle").GetString() == "Monthly").GetProperty("sellingPrice").GetDecimal());
        Assert.Equal(432.21m, items.Single(x => x.GetProperty("cycle").GetString() == "Annual").GetProperty("sellingPrice").GetDecimal());
        Assert.Equal("GBP", report.GetProperty("azure").GetProperty("currency").GetString());
        Assert.Equal(33m, report.GetProperty("azure").GetProperty("amount").GetDecimal());
        Assert.Equal(1, report.GetProperty("devices").GetProperty("count").GetInt32());
        Assert.Equal(1, Assert.Single(report.GetProperty("devices").GetProperty("changes").EnumerateArray()).GetProperty("count").GetInt32());
        Assert.Equal(2, report.GetProperty("requests").GetArrayLength());
        Assert.Equal("Completed", report.GetProperty("requests")[0].GetProperty("outcome").GetString());
        Assert.Equal("Pending", report.GetProperty("requests")[1].GetProperty("outcome").GetString());

        await host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(c => c.Id == id, Token)).DisabledModules = ["costs", "autopilot", "change-requests"];
            (await db.AzureCostSnapshots.SingleAsync(x => x.Id == snapshot.Id, Token)).Billed = false;
            return await db.SaveChangesAsync(Token);
        });
        var hidden = await Read(admin, id);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("azure").GetProperty("amount").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("devices").ValueKind);
        Assert.Single(hidden.GetProperty("requests").EnumerateArray());
        Assert.DoesNotContain("EUR", hidden.GetRawText());
        Assert.All(hidden.GetProperty("licenses").GetProperty("items").EnumerateArray(),
            item => Assert.Equal(JsonValueKind.Null, item.GetProperty("sellingPrice").ValueKind));
        await host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(c => c.Id == id, Token)).DisabledModules = ["azure-costs"];
            (await db.AzureCostSnapshots.SingleAsync(x => x.Id == snapshot.Id, Token)).Billed = true;
            return await db.SaveChangesAsync(Token);
        });
        var licenseOnly = await Read(admin, id);
        Assert.Equal(JsonValueKind.Null, licenseOnly.GetProperty("azure").ValueKind);
        Assert.True(licenseOnly.GetProperty("licenses").GetProperty("showPrices").GetBoolean());
        await host.UseDatabaseAsync(async db =>
        {
            var c = await db.Customers.SingleAsync(c => c.Id == id, Token);
            c.AllowedModules = ["prices", "licenses"];
            c.DisabledModules = [];
            return await db.SaveChangesAsync(Token);
        });
        var storeOnly = await Read(admin, id);
        Assert.Equal(JsonValueKind.Null, storeOnly.GetProperty("azure").ValueKind);
        Assert.False(storeOnly.GetProperty("licenses").GetProperty("showPrices").GetBoolean());
        Assert.DoesNotContain("EUR", storeOnly.GetRawText());
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Missing_previous_month_never_means_zero_and_unreadable_history_is_a_failed_read()
    {
        var id = (await host.AddCustomerAsync()).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSeatObservations.Add(new() { CustomerId = id, Month = new(2024, 3, 1), FormatVersion = 1,
                ReadAt = new(2024, 3, 25, 12, 0, 0, TimeSpan.Zero),
                Rows = JsonSerializer.Serialize(new[] { new StoredSeat("s", "item:1", "Subscription", 7) }) });
            return db.SaveChangesAsync(Token);
        });
        var row = Assert.Single((await Read(admin, id)).GetProperty("seats").GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("before").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("change").ValueKind);
        Assert.Equal(7, row.GetProperty("after").GetInt32());
        await host.UseDatabaseAsync(async db =>
        {
            (await db.LicenseSeatObservations.SingleAsync(x => x.CustomerId == id, Token)).Rows = """{"private":true}""";
            return await db.SaveChangesAsync(Token);
        });
        using var response = await admin.GetAsync(Path(id), Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync(Token));
    }
}
