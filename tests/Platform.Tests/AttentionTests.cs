using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class AttentionTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Attention_reads_only_scoped_stored_counts_and_honours_disabled_modules()
    {
        var customer = await host.AddCustomerAsync("Customer.Viewer");
        var disabled = await host.AddCustomerAsync(configure: c => c.AllowedModules = []);
        var partner = await host.AddPartnerAsync("Partner.DeviceOperator");
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset Edge(int days) => new(SubscriptionDates.LocalDate(now).AddDays(days), TimeOnly.MinValue, TimeSpan.Zero);
        await host.UseDatabaseAsync(db =>
        {
            foreach (var id in new[] { customer.Customer.Id, disabled.Customer.Id })
            {
                db.LicenseSubscriptions.Add(new LicenseSubscription
                {
                    CustomerId = id, PartnerCenterSubscriptionId = "sub", Status = "Suspended",
                    LastSeenAt = now, CreatedAt = now, UpdatedAt = now, RawPayload = "{}"
                });
                void Add(string name, bool? renew, string term = "P1Y", string status = "active", bool azure = false, int days = 10, bool stored = false, DateTimeOffset? at = null)
                {
                    var end = at ?? now.AddDays(days);
                    db.LicenseSubscriptions.Add(new LicenseSubscription
                    {
                        CustomerId = id, PartnerCenterSubscriptionId = name + id, Status = status, IsAzurePlan = azure,
                        TermDuration = term, AutoRenewEnabled = renew, BillingCycle = "monthly",
                        RawPayload = JsonSerializer.Serialize(new { commitmentEndDateTime = end, privateData = "withheld" }),
                        CommitmentEndAt = stored ? end : null
                    });
                }
                Add("ends", false, "P1M");
                Add("renews", true, stored: true);
                // The first and last day that count, at the outer edges of the stored range.
                Add("today", false, stored: true, at: Edge(0));
                Add("last", false, stored: true, at: Edge(30).AddSeconds(86_399));
                Add("too-late", false, stored: true, at: Edge(31));
                Add("later", true, days: 40, stored: true);
                Add("later-unstored", true, days: 40);
                Add("monthly", true, "P1M");
                Add("unknown", null);
                Add("azure", false, azure: true);
                Add("missing", true, status: "not_returned");
                foreach (var state in new[] { "pending_approval", "blocked_provider_writes_disabled", "draft", "pending_confirmation", "approved", "executed" })
                    db.LicenseCommerceActions.Add(new LicenseCommerceAction
                    {
                        CustomerId = id, Status = state, CreatedAt = now, UpdatedAt = now
                    });
                foreach (var serial in new[] { "", "complete" })
                    db.AutopilotPartnerCenterDevices.Add(new AutopilotPartnerCenterDevice
                    {
                        CustomerId = id, PartnerCenterDeviceId = Guid.NewGuid().ToString(), Serial = serial,
                        Manufacturer = "OEM", Model = "Example", SyncedAt = now, CreatedAt = now, UpdatedAt = now
                    });
            }
            return db.SaveChangesAsync(Token);
        });

        const string all = "/api/v1/admin/attention";
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(all, Token)).StatusCode);
        var path = $"/api/v1/customers/{customer.Customer.Id}/attention";
        Assert.Equal(HttpStatusCode.Forbidden, (await disabled.Client.GetAsync(path, Token)).StatusCode);
        var own = await customer.Client.GetFromJsonAsync<JsonElement>(path, Token);
        var row = Assert.Single(own.GetProperty("customers").EnumerateArray());
        Assert.Equal(customer.Customer.Id, row.GetProperty("id").GetGuid());
        void CheckDates(JsonElement result, Guid id)
        {
            static string Key(string name, DateTimeOffset end) => $"{name}:{end.UtcDateTime:yyyy-MM-dd}";
            var end = now.AddDays(10);
            var licenses = result.GetProperty("licenses");
            Assert.Equal(new[] { Key("ends" + id, end), Key("last" + id, Edge(30)), Key("today" + id, Edge(0)) },
                licenses.GetProperty("endingKeys").EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal));
            Assert.Equal(Key("renews" + id, end), Assert.Single(licenses.GetProperty("renewingKeys").EnumerateArray()).GetString());
            Assert.DoesNotContain("withheld", result.GetRawText());
            Assert.DoesNotContain("rawPayload", result.GetRawText());
        }
        CheckDates(row, customer.Customer.Id);
        Assert.Equal(4, row.GetProperty("licenses").GetProperty("waiting").GetInt32());
        Assert.Equal(0, row.GetProperty("licenses").GetProperty("toOrder").GetInt32());
        Assert.Equal("sub", Assert.Single(row.GetProperty("licenses").GetProperty("suspendedIds").EnumerateArray()).GetString());
        Assert.Equal(now.ToUnixTimeMilliseconds(), row.GetProperty("licenses").GetProperty("newestWaitingAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("licenses").GetProperty("newestApprovedAt").ValueKind);
        var admin = await host.AddPartnerAsync();
        var scoped = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(1, scoped.GetProperty("customers")[0].GetProperty("licenses").GetProperty("toOrder").GetInt32());
        Assert.Equal(1, row.GetProperty("licenses").GetProperty("suspended").GetInt32());
        Assert.Equal(1, row.GetProperty("devices").GetProperty("unidentified").GetInt32());
        Assert.DoesNotContain("OEM", own.GetRawText());
        Assert.True(own.GetProperty("readAt").GetDateTimeOffset() >= now);
        var devicesOnly = (await partner.GetFromJsonAsync<JsonElement>(all, Token)).GetProperty("customers").EnumerateArray().ToArray();
        Assert.Equal(2, devicesOnly.Length);
        Assert.All(devicesOnly, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("licenses").ValueKind));
        Assert.All(devicesOnly, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("azureRequests").ValueKind));
        Assert.Equal(1, devicesOnly.Single(r => r.GetProperty("id").GetGuid() == customer.Customer.Id).GetProperty("devices").GetProperty("unidentified").GetInt32());
        var summary = await admin.GetFromJsonAsync<JsonElement>(all, Token);
        var rows = summary.GetProperty("customers").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(1, rows.Single(r => r.GetProperty("id").GetGuid() == customer.Customer.Id).GetProperty("licenses").GetProperty("toOrder").GetInt32());
        var hidden = rows.Single(r => r.GetProperty("id").GetGuid() == disabled.Customer.Id);
        CheckDates(hidden, disabled.Customer.Id);
        Assert.Equal(4, hidden.GetProperty("licenses").GetProperty("waiting").GetInt32());
        Assert.Equal(1, hidden.GetProperty("licenses").GetProperty("approved").GetInt32());
        var disabledPath = $"/api/v1/customers/{disabled.Customer.Id}/attention";
        var staff = (await admin.GetFromJsonAsync<JsonElement>(disabledPath, Token)).GetProperty("customers")[0];
        Assert.Equal(4, staff.GetProperty("licenses").GetProperty("waiting").GetInt32());
        Assert.Equal(1, staff.GetProperty("licenses").GetProperty("toOrder").GetInt32());
        var customerView = (await disabled.Client.GetFromJsonAsync<JsonElement>(disabledPath, Token)).GetProperty("customers")[0];
        Assert.Equal(JsonValueKind.Null, customerView.GetProperty("licenses").ValueKind);
        Assert.Equal(JsonValueKind.Null, customerView.GetProperty("azureRequests").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("devices").ValueKind);
        Assert.Empty(host.PartnerCenter.Calls);
        Assert.False(row.GetProperty("licenses").GetProperty("syncPaused").GetBoolean());
        Assert.True(staff.GetProperty("licenses").GetProperty("syncPaused").GetBoolean());
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        var suspended = (await admin.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("customers")[0];
        Assert.True(suspended.GetProperty("licenses").GetProperty("syncPaused").GetBoolean());
        Assert.Equal(1, suspended.GetProperty("licenses").GetProperty("suspended").GetInt32());
    }
}
