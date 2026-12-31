using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Models;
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
                    Result = "success", Detail = """{"Step":"moved","staff":"private"}""" });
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
                            new StoredSeat("private" + m, m == 2 ? "private:01" : "private:1", key == id ? "Product" : "private", m),
                            new StoredSeat("other", "private:2", "Product", null) }) });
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
        Assert.True(report.GetProperty("azure").GetProperty("stale").GetBoolean());
        Assert.Equal(1, report.GetProperty("devices").GetProperty("count").GetInt32());
        Assert.Equal(1, Assert.Single(report.GetProperty("devices").GetProperty("changes").EnumerateArray()).GetProperty("count").GetInt32());
        Assert.Equal(2, report.GetProperty("requests").GetArrayLength());
        Assert.Equal("Completed", report.GetProperty("requests")[0].GetProperty("outcome").GetString());
        Assert.Equal("Waiting for approval", report.GetProperty("requests")[1].GetProperty("outcome").GetString());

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
    public async Task Missing_previous_month_never_means_zero_and_unreadable_history_is_local_to_seats()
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
        var partial = await Read(admin, id);
        Assert.True(partial.GetProperty("seats").GetProperty("unreadable").GetBoolean());
        Assert.False(partial.GetProperty("seats").GetProperty("beforeUnreadable").GetBoolean());
        Assert.Equal(JsonValueKind.Object, partial.GetProperty("licenses").ValueKind);
        Assert.DoesNotContain("private", partial.GetRawText());
    }

    [Fact]
    public async Task Monthly_outcomes_follow_customer_Orders_including_the_last_decision_and_scheduled_cancellations()
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        using var admin = await host.AddPartnerAsync();
        var date = new DateTimeOffset(2024, 3, 5, 0, 0, 0, TimeSpan.Zero);
        string[] statuses = ["draft", "pending_confirmation", "pending_approval", "blocked_provider_writes_disabled",
            "approved", "executing", "executed", "failed", "cancelled", "rejected", "rejected", "renewal_pending",
            "renewal_approved", "executed", "rejected"];
        await host.UseDatabaseAsync(db =>
        {
            for (var i = 0; i < statuses.Length; i++)
            {
                var renewal = i >= 11;
                var at = date.AddHours(i);
                db.LicenseCommerceActions.Add(new()
                {
                    CustomerId = id, Status = statuses[i], CreatedAt = at, UpdatedAt = at,
                    ActionType = renewal ? "cancel" : "buy", RequestedQuantity = renewal ? null : 8,
                    ExecutedAt = statuses[i] == "executed" ? at.AddMinutes(2) : null,
                    RenewalDate = renewal ? new(2024, 5, 1) : null, RenewalSeats = renewal ? 5 : null,
                    PartnerCenterSubscriptionId = renewal ? $"private-{i}" : null,
                    RenewalCommitmentStart = renewal ? date.AddMonths(-10) : null,
                    Metadata = JsonSerializer.Serialize(new
                    {
                        productTitle = "Example plan",
                        decisions = new[]
                        {
                            new { decisionType = "reject", couldNotComplete = i == 9, displayName = "private", note = "private" },
                            new { decisionType = "reject", couldNotComplete = i == 10, displayName = "private", note = "private" }
                        }
                    })
                });
            }
            db.LicenseCommerceActions.AddRange(
                new LicenseCommerceAction { CustomerId = id, CreatedAt = date, ActionType = "azure_subscription_create" },
                new LicenseCommerceAction { CustomerId = id, CreatedAt = date, ActionType = "cancel", Metadata = """{"azureSubscription":true}""" });
            return db.SaveChangesAsync(Token);
        });
        var portal = (await customer.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{id}/licenses/actions", Token))
            .EnumerateArray().OrderBy(row => row.GetProperty("createdAt").GetDateTimeOffset()).ToArray();
        var rows = (await Read(admin, id)).GetProperty("requests");
        Assert.Equal(statuses.Length, portal.Length);
        Assert.Equal(portal.Length, rows.GetArrayLength());
        Assert.DoesNotContain("private", rows.GetRawText());
        Assert.DoesNotContain("couldNotComplete", rows.GetRawText());
        for (var i = 0; i < statuses.Length; i++)
        {
            var order = portal[i];
            var row = rows[i];
            Assert.Equal(statuses[i], order.GetProperty("status").GetString());
            Assert.Equal("Example plan", row.GetProperty("product").GetString());
            Assert.Equal(order.GetProperty("requestedQuantity").ToString(), row.GetProperty("quantity").ToString());
            Assert.Equal(order.GetProperty("createdAt").ToString(), row.GetProperty("createdAt").ToString());
            var label = order.TryGetProperty("couldNotComplete", out var incomplete) && incomplete.GetBoolean()
                ? "Could not complete"
                : order.GetProperty("renewal").ValueKind == JsonValueKind.Object
                    ? order.GetProperty("renewal").GetProperty("state").GetString() switch
                    {
                        "needs_review" => "Check needed", "completed" => "Was scheduled for 01.05.2024", "closed" => "Closed",
                        _ => throw new InvalidDataException()
                    }
                    : statuses[i] switch
                    {
                        "approved" => "Awaiting order", "executing" => "Awaiting an update",
                        "executed" => "Completed", "failed" => "Failed", "cancelled" => "Withdrawn",
                        "rejected" => "Rejected", _ => "Waiting for approval"
                    };
            Assert.Equal(label, row.GetProperty("outcome").GetString());
        }
        Assert.Equal("Rejected", rows[9].GetProperty("outcome").GetString());
        Assert.Equal("Could not complete", rows[10].GetProperty("outcome").GetString());
        Assert.Equal("Was scheduled for 01.05.2024", rows[13].GetProperty("outcome").GetString());
        Assert.Equal("2024-05-01", rows[13].GetProperty("renewalDate").GetString());
        Assert.Equal(JsonValueKind.Null, rows[13].GetProperty("completedAt").ValueKind);
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public void Renewal_outcome_changes_only_after_the_scheduled_day()
    {
        var date = new DateOnly(2026, 11, 12);
        var order = new LicenseCommerceActionSummary { Status = "executed", Renewal = new(date, 5, "completed", null) };
        Assert.Equal("Scheduled", CustomerReportRoutes.Outcome(order, date.AddDays(-1)));
        Assert.Equal("Scheduled", CustomerReportRoutes.Outcome(order, date));
        Assert.Equal("Was scheduled for 12.11.2026", CustomerReportRoutes.Outcome(order, date.AddDays(1)));
    }

    [Fact]
    public async Task Partly_failed_batches_count_individual_successes_and_unreadable_details_warn()
    {
        var sync = DateTimeOffset.UtcNow.AddDays(-3);
        var id = (await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncSuccessAt = sync;
            c.LicensesLastSyncStatus = "failed";
        })).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db =>
        {
            void Event(string action, string result, string detail, DateTimeOffset? at = null) =>
                db.AuditEvents.Add(new() { CustomerId = id, Action = "autopilot." + action, Result = result,
                    Detail = detail, CreatedAt = at ?? new DateTimeOffset(2024, 3, 15, 0, 0, 0, TimeSpan.Zero) });
            Event("partner_center_sync.completed", "success", "{}", sync);
            Event("partner_center_sync.failed", "failure", "{}", sync.AddHours(1));
            Event("upload.result", "failure", """{"Succeeded":49,"Failed":1,"unknown":0}""");
            Event("upload.result", "success", """{"Succeeded":2,"Failed":0,"unknown":0}""");
            Event("partner_center.devices.removed", "requested", "{}");
            Event("partner_center.devices.removed", "failure", """{"succeededCount":8,"failedCount":4,"results":[{"Status":"failed"},{"Status":"not_attempted"}]}""");
            Event("partner_center.devices.removed", "success", """{"succeededCount":10,"results":[{"Status":"success"}]}""");
            Event("move.device_result", "success", """{"Step":"moved"}""");
            foreach (var step in new[] { "failed", "skipped", "restored", "restore_failed" })
                Event("move.device_result", "failure", JsonSerializer.Serialize(new { Step = step }));
            Event("move.restore_result", "success", """{"outcome":"restored"}""");
            return db.SaveChangesAsync(Token);
        });
        var data = await Read(admin, id);
        var devices = data.GetProperty("devices");
        Assert.False(devices.GetProperty("incomplete").GetBoolean());
        Assert.Equal(0, devices.GetProperty("count").GetInt32());
        foreach (var section in new[] { "devices", "licenses" })
        {
            Assert.True(data.GetProperty(section).GetProperty("stale").GetBoolean());
            Assert.True(data.GetProperty(section).GetProperty("syncFailed").GetBoolean());
        }
        var totals = devices.GetProperty("changes").EnumerateArray().ToDictionary(c => c.GetProperty("kind").GetString()!,
            c => c.GetProperty("count").GetInt32());
        Assert.Equal(51, totals["Devices registered"]);
        Assert.Equal(18, totals["Devices removed"]);
        Assert.Equal(1, totals["Devices moved"]);
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new() { CustomerId = id, Action = "autopilot.upload.result", Result = "failure",
                Detail = """{"Succeeded":"private"}""", CreatedAt = new(2024, 3, 17, 0, 0, 0, TimeSpan.Zero) });
            return db.SaveChangesAsync(Token);
        });
        Assert.True((await Read(admin, id)).GetProperty("devices").GetProperty("incomplete").GetBoolean());
    }

    [Fact]
    public async Task Mixed_batches_keep_confirmed_counts_and_flag_remaining_uncertainty()
    {
        var id = (await host.AddCustomerAsync()).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db =>
        {
            void Partial(string action, string detail) => db.AuditEvents.Add(new()
            {
                CustomerId = id, Action = "autopilot." + action, Result = "failure", Detail = detail,
                CreatedAt = new(2024, 3, 17, 0, 0, 0, TimeSpan.Zero)
            });
            Partial("upload.result", """{"Succeeded":4,"Failed":2,"unknown":1}""");
            Partial("partner_center.devices.removed",
                """{"succeededCount":1,"results":[{"status":"success"},{"status":"unconfirmed"},{"status":"not_attempted"}]}""");
            return db.SaveChangesAsync(Token);
        });
        var devices = (await Read(admin, id)).GetProperty("devices");
        var rows = devices.GetProperty("changes").EnumerateArray().ToDictionary(c => c.GetProperty("kind").GetString()!);
        Assert.True(devices.GetProperty("incomplete").GetBoolean());
        Assert.All(rows.Values, row => Assert.True(row.GetProperty("incomplete").GetBoolean()));
        Assert.Equal(4, rows["Devices registered"].GetProperty("count").GetInt32());
        Assert.Equal(1, rows["Devices removed"].GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData("upload.result", "Devices registered", """{"Succeeded":0,"Failed":50,"unknown":50}""", """{"Succeeded":3,"Failed":0,"unknown":0}""", 3)]
    [InlineData("partner_center.devices.removed", "Devices removed", """{"succeededCount":0,"results":[{"Status":"unconfirmed"}]}""", """{"succeededCount":1,"results":[{"Status":"success"}]}""", 1)]
    [InlineData("move.device_result", "Devices moved", """{"Step":"unconfirmed"}""", """{"Step":"moved"}""", 1)]
    public async Task Unconfirmed_device_results_stay_unknown_per_action_even_when_mixed_with_successes(
        string action, string kind, string unknown, string success, int confirmed)
    {
        var id = (await host.AddCustomerAsync()).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        AuditEvent Event(string operation, string result, string detail) => new()
        {
            CustomerId = id, Action = "autopilot." + operation, Result = result, Detail = detail,
            CreatedAt = new(2024, 3, 17, 0, 0, 0, TimeSpan.Zero)
        };
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(Event(action, "failure", unknown));
            return db.SaveChangesAsync(Token);
        });
        var devices = (await Read(admin, id)).GetProperty("devices");
        Assert.True(devices.GetProperty("incomplete").GetBoolean());
        var only = Assert.Single(devices.GetProperty("changes").EnumerateArray());
        Assert.True(only.GetProperty("incomplete").GetBoolean());
        Assert.Equal(0, only.GetProperty("count").GetInt32());
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(Event(action, "success", success));
            db.AuditEvents.Add(action == "move.device_result"
                ? Event("upload.result", "success", """{"Succeeded":1,"Failed":0,"unknown":0}""")
                : Event("move.device_result", "success", """{"Step":"moved"}"""));
            return db.SaveChangesAsync(Token);
        });
        var mixed = (await Read(admin, id)).GetProperty("devices");
        Assert.True(mixed.GetProperty("incomplete").GetBoolean());
        var rows = mixed.GetProperty("changes").EnumerateArray().ToArray();
        var affected = Assert.Single(rows, row => row.GetProperty("kind").GetString() == kind);
        Assert.True(affected.GetProperty("incomplete").GetBoolean());
        Assert.Equal(confirmed, affected.GetProperty("count").GetInt32());
        Assert.False(Assert.Single(rows, row => row.GetProperty("kind").GetString() != kind).GetProperty("incomplete").GetBoolean());
    }

    [Fact]
    public async Task Billing_without_licenses_keeps_the_customer_estimate_and_distinguishes_term_end_states()
    {
        var sync = DateTimeOffset.UtcNow.AddMinutes(-10);
        var id = (await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["costs"];
            c.LicensesLastSyncSuccessAt = sync;
        })).Customer.Id;
        using var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db =>
        {
            void Add(string name, bool? renew, DateTimeOffset? end) =>
                db.LicenseSubscriptions.Add(new() { CustomerId = id, PartnerCenterSubscriptionId = name, FriendlyName = name,
                    AutoRenewEnabled = renew, CommitmentEndAt = end, Status = "active", LastSeenAt = sync });
            Add("Off", false, sync.AddMonths(1));
            Add("Past", true, sync.AddMonths(-1));
            Add("Unknown", null, null);
            Add("Unlimited", true, new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero));
            return db.SaveChangesAsync(Token);
        });
        var data = await Read(admin, id);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("seats").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("requests").ValueKind);
        var licenses = data.GetProperty("licenses");
        Assert.True(licenses.GetProperty("showPrices").GetBoolean());
        Assert.False(licenses.GetProperty("stale").GetBoolean());
        var lines = licenses.GetProperty("items").EnumerateArray().ToDictionary(row => row.GetProperty("name").GetString()!);
        Assert.All(lines.Values, row => Assert.Equal(JsonValueKind.Null, row.GetProperty("renewal").ValueKind));
        Assert.False(lines["Off"].GetProperty("autoRenew").GetBoolean());
        Assert.Equal(sync.AddMonths(1).ToString("yyyy-MM-dd"), lines["Off"].GetProperty("termEnd").GetString());
        Assert.True(lines["Past"].GetProperty("renewalUnknown").GetBoolean());
        Assert.True(lines["Unknown"].GetProperty("renewalUnknown").GetBoolean());
        Assert.True(lines["Unlimited"].GetProperty("noEndDate").GetBoolean());
    }
}
