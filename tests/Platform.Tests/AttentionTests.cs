using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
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

public sealed class AttentionInventoryTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Route = "/api/v1/admin/attention";

    [Fact]
    public void Age_uses_elapsed_time_across_both_Vienna_clock_changes()
    {
        foreach (var now in new[] { DateTimeOffset.Parse("2027-03-28T03:00:00Z"), DateTimeOffset.Parse("2027-10-31T03:00:00Z") })
        {
            string State(DateTimeOffset? at) => AttentionRoutes.InventoryState("success", at, now);
            Assert.Equal("current", State(now));
            Assert.Equal("current", State(now.AddHours(-6)));
            Assert.Equal("stale", State(now.AddHours(-6).AddTicks(-1)));
            Assert.Equal("unchecked", State(now.AddTicks(1)));
            Assert.Equal("unchecked", State(null));
            Assert.Equal("failed", AttentionRoutes.InventoryState("throttled", now, now));
        }
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Commands : DbCommandInterceptor
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Texts = new();
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Saved_tenant_IDs_are_loaded_only_for_administrators_and_only_for_the_customer_asked_about()
    {
        var commands = new Commands();
        using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(commands))));
        var owner = await host.AddCustomerAsync();
        var customerRoute = $"/api/v1/customers/{owner.Customer.Id}/attention";
        // The statements that load the tenant ID of customers to match sign-in accounts. The customer sign-in
        // lookup reads them with named columns, runs before any route and is not part of the alerts.
        async Task<string[]> Loads(HttpClient user, string route)
        {
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = user.DefaultRequestHeaders.Authorization;
            commands.Texts.Clear();
            (await client.GetAsync(route, Token)).EnsureSuccessStatusCode();
            return commands.Texts.Where(sql => System.Text.RegularExpressions.Regex.IsMatch(sql,
                @"^SELECT (\w+)\.id, \1\.tenant_id\s+FROM customers")).ToArray();
        }
        using var admin = await host.AddPartnerAsync();
        using var operators = await host.AddPartnerAsync("Partner.DeviceOperator");

        Assert.NotEmpty(await Loads(admin, Route));
        Assert.Empty(await Loads(operators, Route));
        Assert.Empty(await Loads(operators, customerRoute));
        Assert.Empty(await Loads(owner.Client, customerRoute));
        var scoped = await Loads(admin, customerRoute);
        Assert.NotEmpty(scoped);
        Assert.All(scoped, sql => Assert.Contains("WHERE", sql));
    }

    [Fact]
    public async Task Mixed_inventories_share_reads_and_newer_sync_replaces_previous_evidence()
    {
        var now = DateTimeOffset.UtcNow;
        using var admin = await host.AddPartnerAsync();
        var reads = new Reads();
        using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(reads))));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var first = owner.Customer.Id;
        async Task<Dictionary<Guid, JsonElement>> Read()
        {
            reads.Count = 0;
            var data = await client.GetFromJsonAsync<JsonElement>(Route, Token);
            return data.GetProperty("customers").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetGuid(), c => c.GetProperty("licenses"));
        }
        await Read();
        // Other tests of this class may have added customers before.
        var before = (await Read()).Count;
        var baseline = reads.Count;
        var cases = new[] { "current", "stale", "failed", "unchecked", "future", "off", "suspended", "ended", "disabled" };
        var customers = Enumerable.Range(0, 180).Select(index =>
        {
            var kind = cases[index % cases.Length];
            return new Customer
            {
                Id = Guid.NewGuid(), Name = $"Example {index}", TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString(),
                Status = kind is "suspended" or "ended" ? kind : "active", AllowedModules = kind == "disabled" ? [] : ["licenses"],
                LicensesSyncEnabled = kind != "off", LicensesLastSyncStatus = kind == "failed" ? "failed" : "success",
                LicensesLastSyncSuccessAt = kind switch { "unchecked" => null, "future" => now.AddHours(1), "stale" => now.AddDays(-1), _ => now }
            };
        }).ToArray();
        var checkedAt = now.AddHours(-2);
        await host.UseDatabaseAsync(db =>
        {
            db.Customers.AddRange(customers);
            foreach (var customer in customers.Append(owner.Customer))
            {
                foreach (var status in new[] { "active", "suspended" })
                    db.LicenseSubscriptions.Add(new LicenseSubscription
                    {
                        Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = status, Status = status,
                        // Simulate a bad success time recorded after the saved suspension.
                        LastSeenAt = status == "suspended" && customer.LicensesLastSyncSuccessAt > now ? now : customer.LicensesLastSyncSuccessAt ?? now,
                        AutoRenewEnabled = false,
                        RawPayload = JsonSerializer.Serialize(new { commitmentEndDateTime = now.AddDays(1),
                            cancellationAllowedUntilDate = now.AddHours(4), currency = status == "active" ? "EUR" : "GBP", privateData = "withheld" })
                    });
            }
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                CustomerId = first, Status = "executed", ActionType = "change_quantity", UpdatedAt = now, CreatedAt = checkedAt,
                Metadata = JsonSerializer.Serialize(new { verification = new { state = "differs", readAt = checkedAt, observed = "withheld" } })
            });
            return db.SaveChangesAsync(Token);
        });
        var rows = await Read();
        Assert.InRange(reads.Count, 1, baseline + 1);
        Assert.Equal(before + customers.Length, rows.Count);
        for (var index = 0; index < customers.Length; index++)
        {
            var row = rows[customers[index].Id];
            var kind = cases[index % cases.Length];
            var expected = kind switch
            {
                "future" or "unchecked" => "unchecked", "stale" or "failed" => kind, _ => "current"
            };
            Assert.Equal(expected, row.GetProperty("inventoryState").GetString());
            Assert.Equal(kind is "suspended" or "ended" or "disabled", row.GetProperty("syncPaused").GetBoolean());
            Assert.Single(row.GetProperty("suspendedIds").EnumerateArray());
            var window = row.GetProperty("returnWindows");
            if (kind is "current" or "off" or "stale" or "failed" or "disabled")
            {
                Assert.False(window.GetProperty("syncNeeded").GetBoolean());
                var closing = Assert.Single(window.GetProperty("closing").EnumerateArray());
                Assert.Equal(now.AddHours(4).ToUnixTimeMilliseconds(), closing.GetProperty("until").GetDateTimeOffset().ToUnixTimeMilliseconds());
                Assert.Single(row.GetProperty("endingKeys").EnumerateArray());
            }
            else if (kind == "future")
            {
                Assert.True(window.GetProperty("syncNeeded").GetBoolean());
                Assert.Empty(window.GetProperty("closing").EnumerateArray());
            }
            else Assert.Equal(JsonValueKind.Null, window.ValueKind);
            Assert.DoesNotContain("withheld", row.GetRawText());
            Assert.DoesNotContain("currency", row.GetRawText());
        }
        var original = rows[first];
        Assert.Equal(1, original.GetProperty("suspended").GetInt32());
        Assert.Single(original.GetProperty("endingKeys").EnumerateArray());
        Assert.Equal(checkedAt.ToUnixTimeMilliseconds(), original.GetProperty("oldestDifferenceAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
        Assert.DoesNotContain("withheld", original.GetRawText());
        var own = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{first}/attention", Token);
        Assert.Equal(JsonValueKind.Null, own.GetProperty("customers")[0].GetProperty("licenses").GetProperty("oldestDifferenceAt").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync(Route, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await host.AddPartnerAsync("partner.admin")).GetAsync(Route, Token)).StatusCode);

        // A later complete inventory did not see either subscription. Even legacy rows retaining their old status are excluded.
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == first)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, DateTimeOffset.UtcNow), Token));
        var refreshed = (await Read())[first];
        Assert.Equal(0, refreshed.GetProperty("suspended").GetInt32());
        Assert.Empty(refreshed.GetProperty("endingKeys").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, refreshed.GetProperty("returnWindows").ValueKind);
        Assert.Empty(host.PartnerCenter.Calls);
    }
}
