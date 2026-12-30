using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class LicenseVerificationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-03-26T14:00:00Z");
    private sealed class Clock(DateTimeOffset time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => time;
    }

    private Task RunAsync(DateTimeOffset? at = null) => host.UseDatabaseAsync(async db =>
    {
        await new LicenseVerificationJob(db, new AuditService(db), new(() => (IPartnerCenterAdapter)host.PartnerCenter),
            host.Factory.Services.GetRequiredService<InventoryRefresh>(), new Clock(at ?? Now)).RunAsync(Token);
        return true;
    });

    [Theory]
    [InlineData("change_quantity", "active", 8, true)]
    [InlineData("change_quantity", "active", 7, false)]
    [InlineData("change_quantity", "not_returned", 8, false)]
    [InlineData("cancel", "deleted", null, true)]
    [InlineData("cancel", "active", null, false)]
    [InlineData("cancel", null, null, false)]
    [InlineData("suspend", "suspended", null, true)]
    [InlineData("suspend", "active", null, false)]
    [InlineData("reactivate", "active", null, true)]
    [InlineData("reactivate", "suspended", null, false)]
    public void Compares_only_the_requested_change_and_waits_for_evidence(string type, string? status, int? seats, bool match)
    {
        var item = new LicenseSubscription { Status = status, Quantity = seats, LastSeenAt = Now.AddHours(26).AddTicks(-1) };
        var first = LicenseCommerceService.ImmediateOutcome(type, 8, item, Now, item.LastSeenAt);
        Assert.Equal(match ? "confirmed" : "pending", first.State);
        item.LastSeenAt = Now.AddHours(26);
        var second = LicenseCommerceService.ImmediateOutcome(type, 8, item, Now, item.LastSeenAt);
        Assert.Equal(match ? "confirmed" : "differs", second.State);
    }

    [Fact]
    public void A_deleted_row_retained_from_an_older_sync_cannot_confirm_immediate_cancellation()
    {
        var item = new LicenseSubscription { Status = "deleted", LastSeenAt = Now.AddDays(-1) };
        var check = LicenseCommerceService.ImmediateOutcome("cancel", null, item, Now.AddDays(-2), Now);
        Assert.Equal("uncheckable", check.State);
        Assert.Equal("No longer listed", check.Observed);
    }

    [Fact]
    public void Missing_is_not_proof_of_immediate_cancellation()
    {
        var item = new LicenseSubscription { Status = "not_returned" };
        Assert.Equal("pending", LicenseCommerceService.ImmediateOutcome("cancel", null, item, Now, Now.AddHours(25)).State);
        Assert.Equal("uncheckable", LicenseCommerceService.ImmediateOutcome("cancel", null, item, Now, Now.AddHours(26)).State);
    }

    [Theory]
    [InlineData("2026-03-28T00:00:00Z", true)]
    [InlineData("2026-03-29T23:59:59Z", true)]
    [InlineData("2026-03-27T23:59:59Z", false)]
    [InlineData(null, false)]
    public void A_scheduled_cancel_is_only_an_observation_for_the_same_UTC_term(string? effective, bool matches)
    {
        var action = new LicenseCommerceAction { ActionType = "cancel", RenewalDate = new(2026, 3, 29), ExecutedAt = Now };
        var item = new LicenseSubscription { Status = "active", CommitmentEndAt = Now.AddDays(2) };
        var details = new SubscriptionDetails(null, new("cancel", null, effective == null ? null : DateTimeOffset.Parse(effective)));
        var result = LicenseVerificationJob.Scheduled(action, null, null, item, details, Now.AddHours(30));
        Assert.Equal("pending", result.State);
        Assert.Equal(matches, result.MatchesAtLastCheck);
    }

    [Theory]
    [InlineData("PRODUCT:1:A", "P1Y", "monthly", 4, "confirmed")]
    [InlineData("OTHER:1:A", "P1Y", "monthly", 4, "differs")]
    [InlineData("PRODUCT:2:A", "P1Y", "monthly", 4, "differs")]
    [InlineData("PRODUCT:1:A", "P1M", "monthly", 4, "differs")]
    [InlineData("PRODUCT:1:A", "P1Y", "annual", 4, "differs")]
    [InlineData("PRODUCT:1:A", "P1Y", "monthly", 5, "differs")]
    [InlineData("PRODUCT:1:A", "P1Y", null, 4, "uncheckable")]
    public void Only_the_requested_new_commitment_can_confirm_seats(string offer, string term, string? cycle, int seats, string state)
    {
        var action = new LicenseCommerceAction { ActionType = "change_quantity", RenewalDate = new(2026, 3, 25) };
        var original = new RenewalOffer("PRODUCT", "1", "P1Y", "MONTHLY");
        var item = new LicenseSubscription { LastSeenAt = Now, Status = "active", OfferId = offer, TermDuration = term,
            BillingCycle = cycle, Quantity = seats, CommitmentEndAt = Now.AddYears(1).AddDays(-2),
            RawPayload = """{"commitmentStartDate":"2026-03-25","commitmentEndDate":"2027-03-24"}""" };
        string Check() => RenewalWorkflow.Outcome(action, 4, original, item, Now).State;
        Assert.Equal(state, Check());
        item.RawPayload = """{"commitmentStartDate":"2026-03-26","commitmentEndDate":"2027-03-24"}""";
        // Another start cannot confirm the renewal. A wrong seat count is still a difference.
        Assert.Equal(seats == 4 ? "uncheckable" : "differs", Check());
    }

    [Fact]
    public void A_conflicting_product_id_cannot_identify_either_the_requested_or_the_renewed_offer()
    {
        var item = new LicenseSubscription { LastSeenAt = Now, Status = "active", OfferId = "ORIGINAL:1:A",
            TermDuration = "P1Y", BillingCycle = "monthly", Quantity = 4, CommitmentEndAt = Now.AddYears(1).AddDays(-2),
            RawPayload = """{"productId":"OTHER","commitmentStartDate":"2026-03-25","commitmentEndDate":"2027-03-24"}""" };
        Assert.Null(RenewalOffer.From(item));
        var action = new LicenseCommerceAction { ActionType = "change_quantity", RenewalDate = new(2026, 3, 25) };
        var expected = new RenewalOffer("ORIGINAL", "1", "P1Y", "MONTHLY");
        Assert.Equal("uncheckable", RenewalWorkflow.Outcome(action, 4, expected, item, Now).State);
    }

    [Fact]
    public async Task Delta_captures_the_original_total_and_concurrent_checks_leave_one_audit_and_no_customer_details()
    {
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesCommerceMode = "self_service";
            c.LicensesSyncEnabled = false;
        });
        var staff = await host.AddPartnerAsync();
        var id = owner.Customer.Id;
        var path = $"/api/v1/customers/{id}/licenses/actions";
        var admin = $"/api/v1/admin/customers/{id}/licenses/actions";
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = "shared",
                Status = "active", Quantity = 10, LastSeenAt = Now });
            return db.SaveChangesAsync(Token);
        });
        var response = await owner.Client.PostAsJsonAsync(path, new { actionType = "change_quantity",
            partnerCenterSubscriptionId = "shared", requestedSeatDelta = -2 }, Token);
        response.EnsureSuccessStatusCode();
        var key = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await RunAsync();
        Assert.Equal("approved", (await staff.GetFromJsonAsync<JsonElement>(admin, Token))[0].GetProperty("status").GetString());
        (await staff.PostAsJsonAsync($"{admin}/{key}/decision", new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == id, Token);
            customer.LicensesSyncEnabled = true;
            customer.LicensesLastSyncSuccessAt = Now.AddHours(-49);
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == id, Token);
            item.Quantity = 8;
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
            action.ExecutedAt = Now.AddHours(-50);
            Assert.Equal(8, JsonDocument.Parse(action.Metadata!).RootElement.GetProperty("expectedTotal").GetInt32());
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.True((await staff.GetFromJsonAsync<JsonElement>(admin, Token))[0].GetProperty("verification").GetProperty("waitingForSync").GetBoolean());
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, Now), Token));
        await Task.WhenAll(RunAsync(), RunAsync());
        await RunAsync();
        var page = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/admin/requests/page?requestId={key}&status=executed", Token);
        var check = page.GetProperty("linked").GetProperty("verification");
        Assert.Equal("confirmed", check.GetProperty("state").GetString());
        Assert.Equal("8 seats", check.GetProperty("observed").GetString());
        var customerResult = (await owner.Client.GetFromJsonAsync<JsonElement>(path, Token))[0];
        Assert.True(customerResult.GetProperty("confirmedByMicrosoft").GetBoolean());
        Assert.False(customerResult.TryGetProperty("verification", out _));
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        var other = await host.AddCustomerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.TargetId == key && a.Action == "licenses.commerce_action.verified", Token)));
    }

    [Theory]
    [InlineData("module")]
    [InlineData("sync")]
    [InlineData("suspension")]
    [InlineData("stale")]
    [InlineData("before")]
    public async Task No_renewal_read_without_eligibility_and_a_fresh_post_completion_sync(string skip)
    {
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncSuccessAt = skip == "stale" ? Now.AddHours(-49) : skip == "before" ? Now.AddHours(-2) : Now;
            if (skip == "module") c.AllowedModules = ["azure"];
            if (skip == "sync") c.LicensesSyncEnabled = false;
        });
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            if (skip == "suspension") (await db.Customers.SingleAsync(c => c.Id == owner.Customer.Id, Token)).Status = "suspended";
            db.LicenseCommerceActions.Add(new() { Id = id, CustomerId = owner.Customer.Id, Status = "executed",
                CreatedAt = Now.AddHours(-51), UpdatedAt = Now.AddHours(-1),
                ExecutedAt = Now.AddHours(skip == "stale" ? -50 : -1), ActionType = "cancel",
                PartnerCenterSubscriptionId = Guid.NewGuid().ToString(), RenewalCommitmentStart = Now.AddMonths(-11),
                RenewalSeats = 2, RenewalDate = new(2026, 3, 29) });
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == owner.Customer.PartnerCenterId);
        Assert.Null(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == id).Select(a => a.Metadata).SingleAsync(Token)));
    }

    [Fact]
    public async Task A_stale_sync_preserves_pending_then_a_newer_mismatch_alerts_only_staff()
    {
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now.AddHours(-2));
        var id = owner.Customer.Id;
        var key = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = "item", Status = "active" });
            db.LicenseCommerceActions.AddRange(new LicenseCommerceAction { Id = key, CustomerId = id,
                ActionType = "suspend", PartnerCenterSubscriptionId = "item", Status = "executed", CreatedAt = Now.AddHours(-28), UpdatedAt = Now.AddHours(-27), ExecutedAt = Now.AddHours(-27),
                Metadata = """{"other":true}""" },
                new LicenseCommerceAction { Id = Guid.NewGuid(), CustomerId = id, ActionType = "change_quantity",
                    RequestedSeatDelta = 2, Status = "executed", CreatedAt = Now.AddHours(-28), UpdatedAt = Now.AddHours(-27), ExecutedAt = Now.AddHours(-27), PartnerCenterSubscriptionId = "legacy" });
            return db.SaveChangesAsync(Token);
        });
        async Task<string?> Metadata() => await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == key)
            .Select(a => a.Metadata).SingleAsync(Token));
        async Task Sync(DateTimeOffset time)
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, time), Token));
            await RunAsync();
        }
        await RunAsync();
        var before = await Metadata();
        Assert.Contains("pending", before);
        await Sync(Now.AddHours(-49));
        Assert.Equal(before, await Metadata());
        await Sync(Now.AddMinutes(-1));
        Assert.Contains("differs", await Metadata());
        Assert.Contains("other", await Metadata());
        var staff = await host.AddPartnerAsync();
        var actions = await staff.GetFromJsonAsync<JsonElement[]>($"/api/v1/admin/customers/{id}/licenses/actions", Token);
        Assert.Contains(actions!, a => a.GetProperty("verification").GetProperty("state").GetString() == "uncheckable");
        var attention = await staff.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        var row = attention.GetProperty("customers").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.Equal(key, row.GetProperty("licenses").GetProperty("differingRequestIds")[0].GetGuid());
        Assert.DoesNotContain(key.ToString(), await owner.Client.GetStringAsync($"/api/v1/customers/{id}/attention", Token));
        Assert.DoesNotContain("verification", await owner.Client.GetStringAsync($"/api/v1/customers/{id}/licenses/actions", Token));
        await RunAsync();
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.TargetId == key && a.Action == "licenses.commerce_action.verified", Token)));
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, "suspended"), Token));
        await Sync(Now);
        Assert.Contains("confirmed", await Metadata());
    }

    [Fact]
    public async Task Malformed_metadata_cannot_confirm_or_block_other_rows_or_the_request_list()
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var bad = new[] { "[]", "42", "null", """{"expectedTotal":"8"}""", """{"expectedTotal":{}}""", """{"verification":false}""",
            """{"expectedTotal":7}""", """{"expectedTotal":8,"verification":{"state":"pending","expectedTotal":9}}""",
            """{"verification":{"state":"confirmed"}}""", """{"verification":{"state":"confirmed","readAt":"2026-03-26T12:00:00Z","observed":"8 seats","expectedTotal":8}}""",
            """{"verification":{"state":"confirmed","readAt":"9999-12-31T12:00:00Z","observed":"8 seats","expectedTotal":8}}""",
            """{"verification":{"state":7}}""", """{"decisions":null}""", """{"expectedTotal":9223372036854775808}""" };
        await host.UseDatabaseAsync(db =>
        {
            foreach (var metadata in bad.Append("""{"expectedTotal":8}"""))
            {
                var id = Guid.NewGuid().ToString();
                db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id,
                    Status = "active", Quantity = 8, LastSeenAt = Now });
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed",
                    ActionType = "change_quantity", PartnerCenterSubscriptionId = id, Metadata = metadata, RequestedQuantity = 8,
                    CreatedAt = Now.AddHours(-3), UpdatedAt = Now.AddHours(-2), ExecutedAt = Now.AddHours(-2) });
            }
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        var staff = await host.AddPartnerAsync();
        var rows = await staff.GetFromJsonAsync<JsonElement[]>($"/api/v1/admin/customers/{customer}/licenses/actions", Token);
        var states = rows!.Select(r => r.GetProperty("verification").GetProperty("state").GetString()).ToArray();
        Assert.Equal(bad.Length, states.Count(s => s == "uncheckable"));
        Assert.Single(states, s => s == "confirmed");
        var publicRows = await user.Client.GetFromJsonAsync<JsonElement[]>($"/api/v1/customers/{customer}/licenses/actions", Token);
        Assert.Single(publicRows!, r => r.TryGetProperty("confirmedByMicrosoft", out _));
    }

    [Fact]
    public void Stored_confirmation_requires_a_read_after_the_requested_end()
    {
        var action = new LicenseCommerceAction { ActionType = "cancel", RenewalDate = new(2026, 3, 29),
            ExecutedAt = Now.AddDays(-2), Metadata = JsonSerializer.Serialize(new { verification = new { state = "confirmed", observed = "Deleted", readAt = Now } }) };
        Assert.Equal("uncheckable", LicenseCommerceService.VerificationData(action, Now.AddDays(5)).Check?.State);
    }

    [Theory]
    [InlineData("Cancels at term end", "uncheckable")]
    [InlineData("Renewed", "uncheckable")]
    [InlineData("Deleted", "confirmed")]
    public void Stored_cancellation_confirmation_requires_a_deletion(string observed, string state)
    {
        var action = new LicenseCommerceAction { ActionType = "cancel", RenewalDate = new(2026, 3, 25),
            ExecutedAt = Now.AddDays(-2), Metadata = JsonSerializer.Serialize(new { verification = new { state = "confirmed", observed, readAt = Now } }) };
        Assert.Equal(state, LicenseCommerceService.VerificationData(action, Now).Check?.State);
    }

    [Fact]
    public async Task A_newer_completion_supersedes_pending_requests_but_differences_still_get_checked()
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = "target",
                Status = "active", Quantity = 8, LastSeenAt = Now });
            int hours = 5;
            foreach (var state in new[] { "pending", "differs", null, null })
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed",
                    ActionType = "change_quantity", PartnerCenterSubscriptionId = "target", RequestedQuantity = 8,
                    Metadata = state == null ? null : JsonSerializer.Serialize(new { verification = new { state } }),
                    CreatedAt = Now.AddHours(-6), UpdatedAt = Now.AddHours(-hours), ExecutedAt = Now.AddHours(-hours--) });
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        var results = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.CustomerId == customer)
            .OrderBy(a => a.ExecutedAt).Select(a => a.Metadata).ToArrayAsync(Token));
        Assert.Contains("uncheckable", results[0]);
        Assert.Contains("confirmed", results[1]);
        Assert.Contains("uncheckable", results[2]);
        Assert.Contains("confirmed", results.Last());
    }

    [Fact]
    public async Task A_newer_completion_during_the_detail_read_prevents_confirmation()
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var id = Guid.NewGuid();
        var key = Guid.NewGuid();
        var end = DateTimeOffset.Parse("2026-03-28T00:00:00Z");
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id.ToString(),
                Status = "active", LastSeenAt = Now, CommitmentEndAt = end });
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = customer, Status = "executed", RequestedQuantity = 4,
                ActionType = "change_quantity", PartnerCenterSubscriptionId = id.ToString(), RenewalCommitmentStart = Now.AddMonths(-11),
                RenewalSeats = 8, RenewalDate = new(2026, 3, 29), CreatedAt = Now.AddHours(-3), UpdatedAt = Now.AddHours(-2), ExecutedAt = Now.AddHours(-2) });
            return db.SaveChangesAsync(Token);
        });
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        host.PartnerCenter.SubscriptionDetailsById[(user.Customer.PartnerCenterId, id)] = () =>
        {
            reading.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30), Token)) throw new TimeoutException();
            return new(null, new("change", 4), false, end);
        };
        var job = Task.Run(() => RunAsync(), Token);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            await host.UseDatabaseAsync(db =>
            {
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed",
                    ActionType = "change_quantity", PartnerCenterSubscriptionId = id.ToString(), RequestedQuantity = 4,
                    RenewalCommitmentStart = Now.AddMonths(-11), RenewalSeats = 8, RenewalDate = new(2026, 3, 29),
                    CreatedAt = Now.AddHours(-1), UpdatedAt = Now, ExecutedAt = Now });
                return db.SaveChangesAsync(Token);
            });
        }
        finally { release.Set(); }
        await job;
        var result = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == key).Select(a => a.Metadata).SingleAsync(Token));
        Assert.Contains("uncheckable", result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cancellation_difference_survives_failed_reads_and_only_its_own_deletion_can_clear_it(bool laterRequest, bool sameTerm)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var id = Guid.NewGuid();
        var end = DateTimeOffset.Parse("2026-03-28T23:59:59Z");
        var key = Guid.NewGuid();
        var calls = 0;
        host.PartnerCenter.SubscriptionDetailsById[(user.Customer.PartnerCenterId, id)] = () => ++calls switch
        {
            1 => new(null, new("cancel"), true, end),
            2 => new(null, new("extended"), false, end),
            3 => throw new PartnerCenterApiException("private", "private", HttpStatusCode.BadGateway),
            _ => new(null, EndOfTerm.Unknown)
        };
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id.ToString(),
                Status = "active", LastSeenAt = Now, CommitmentEndAt = end });
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = customer, Status = "executed",
                ActionType = "cancel", PartnerCenterSubscriptionId = id.ToString(), RenewalCommitmentStart = Now.AddMonths(-11),
                Metadata = """{"verification":{"state":"differs"}}""",
                RenewalSeats = 2, RenewalDate = new(2026, 3, 29), CreatedAt = Now.AddHours(-33), UpdatedAt = Now.AddHours(-32), ExecutedAt = Now.AddHours(-32) });
            return db.SaveChangesAsync(Token);
        });
        var staff = await host.AddPartnerAsync();
        async Task Check(int hours, string state)
        {
            var at = Now.AddHours(hours);
            await RunAsync(at);
            var rows = await staff.GetFromJsonAsync<JsonElement[]>($"/api/v1/admin/customers/{customer}/licenses/actions", Token);
            var check = rows!.Single(r => r.GetProperty("id").GetGuid() == key).GetProperty("verification");
            Assert.Equal(state, check.GetProperty("state").GetString());
            if (hours == 0) Assert.True(check.GetProperty("matchesAtLastCheck").GetBoolean());
            if (state == "differs") Assert.Equal(Now.AddHours(24), check.GetProperty("readAt").GetDateTimeOffset());
            Assert.Equal(state == "differs", (await staff.GetStringAsync("/api/v1/admin/attention", Token)).Contains(key.ToString()));
            var visible = await user.Client.GetFromJsonAsync<JsonElement[]>($"/api/v1/customers/{customer}/licenses/actions", Token);
            Assert.Equal(state == "confirmed", visible!.Single(r => r.GetProperty("id").GetGuid() == key).TryGetProperty("confirmedByMicrosoft", out _));
        }
        await Check(0, "pending");
        await Check(24, "differs");
        await Check(25, "differs");
        await Check(26, "differs");
        foreach (var hours in new[] { 72, 96 })
        {
            await host.UseDatabaseAsync(async db =>
            {
                var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == customer, Token);
                (await db.Customers.SingleAsync(c => c.Id == customer, Token)).LicensesLastSyncSuccessAt = item.LastSeenAt = Now.AddHours(hours);
                item.Status = hours == 72 ? "not_returned" : "deleted";
                if (hours == 96 && !sameTerm) item.CommitmentEndAt = end.AddMonths(1);
                if (hours == 72 && laterRequest)
                    db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed",
                        ActionType = "suspend", PartnerCenterSubscriptionId = id.ToString(),
                        CreatedAt = Now, UpdatedAt = Now.AddDays(1), ExecutedAt = Now.AddDays(1) });
                return await db.SaveChangesAsync(Token);
            });
            await Check(hours, hours == 96 && sameTerm ? "confirmed" : "differs");
        }
        Assert.Equal(4, calls);
    }

    private async Task<(SignedInCustomer User, Guid Key)> EndedCancellation(string status, string? payload = null)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var key = Guid.NewGuid();
        var id = Guid.NewGuid().ToString();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = user.Customer.Id, PartnerCenterSubscriptionId = id,
                Status = status, LastSeenAt = Now, CommitmentEndAt = Now.AddDays(-2), RawPayload = payload });
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = user.Customer.Id, Status = "executed",
                ActionType = "cancel", PartnerCenterSubscriptionId = id, RenewalCommitmentStart = Now.AddMonths(-11),
                RenewalSeats = 2, RenewalDate = new(2026, 3, 25), CreatedAt = Now.AddDays(-4),
                UpdatedAt = Now.AddDays(-3), ExecutedAt = Now.AddDays(-3) });
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        return (user, key);
    }

    [Fact]
    public async Task Still_active_after_renewal_alerts_staff_even_when_the_commitment_dates_are_unusable()
    {
        var (_, key) = await EndedCancellation("active", """{"commitmentEndDate":"bad"}""");
        var staff = await host.AddPartnerAsync();
        Assert.Contains(key.ToString(), await staff.GetStringAsync("/api/v1/admin/attention", Token));
    }

    private async Task<(LicenseCommerceAction Action, Core.Models.LicenseVerification Check)> NextSync(Guid key, int days, string status,
        Action<LicenseSubscription>? change = null)
    {
        var at = Now.AddDays(days);
        await host.UseDatabaseAsync(async db =>
        {
            var customer = (await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token)).CustomerId;
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == customer, Token);
            (await db.Customers.SingleAsync(c => c.Id == customer, Token)).LicensesLastSyncSuccessAt = at;
            item.Status = status;
            if (status != "not_returned") item.LastSeenAt = at;
            change?.Invoke(item);
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync(at);
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AsNoTracking().SingleAsync(a => a.Id == key, Token));
        return (action, LicenseCommerceService.VerificationData(action, at).Check!);
    }

    [Fact]
    public async Task A_cancellation_missing_after_renewal_is_checked_again_when_Microsoft_returns_it()
    {
        var (_, key) = await EndedCancellation("disabled");
        var missing = (await NextSync(key, 1, "not_returned")).Check;
        Assert.Equal("uncheckable", missing.State);
        Assert.True(missing.ChecksAgain);
        Assert.Equal("confirmed", (await NextSync(key, 2, "deleted")).Check.State);
    }

    [Theory]
    [InlineData(0, "confirmed")]
    [InlineData(5, "uncheckable")]
    public async Task A_deletion_long_after_an_active_read_does_not_confirm_the_cancellation(int activeDays, string state)
    {
        var (_, key) = await EndedCancellation("active");
        if (activeDays > 0) Assert.Equal("Still active", (await NextSync(key, activeDays, "active")).Check.Observed);
        var ended = (await NextSync(key, activeDays + 1, "disabled")).Check;
        Assert.Equal(activeDays == 0 ? "pending" : "differs", ended.State);
        var (action, check) = await NextSync(key, activeDays + 2, "deleted");
        Assert.Equal(state, check.State);
        Assert.False(check.ChecksAgain);
        Assert.Contains("verification", action.Metadata);
    }

    [Theory]
    [InlineData("cancel", null, "Auto-renew on without a scheduled action", "differs")]
    [InlineData("cancel", "2026-05-01", null, "uncheckable")]
    public async Task Only_a_later_renewal_request_replaces_a_renewal_request(string type, string? laterRenewal, string? observed, string state)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var id = Guid.NewGuid();
        var key = Guid.NewGuid();
        var end = DateTimeOffset.Parse("2026-04-30T23:59:59Z");
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id.ToString(),
                Status = "active", Quantity = 9, LastSeenAt = Now, CommitmentEndAt = end });
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = customer, Status = "executed", ActionType = type,
                PartnerCenterSubscriptionId = id.ToString(), RenewalCommitmentStart = Now.AddMonths(-11), RenewalSeats = 8,
                RenewalDate = new(2026, 5, 1), CreatedAt = Now.AddDays(-4), UpdatedAt = Now.AddDays(-3), ExecutedAt = Now.AddDays(-3),
                Metadata = """{"verification":{"state":"pending","matchesAtLastCheck":true}}""" });
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed", ActionType = "change_quantity",
                PartnerCenterSubscriptionId = id.ToString(), RequestedQuantity = 9, RenewalSeats = laterRenewal == null ? null : 10,
                RenewalCommitmentStart = laterRenewal == null ? null : Now.AddMonths(-11),
                RenewalDate = laterRenewal == null ? null : DateOnly.Parse(laterRenewal),
                CreatedAt = Now.AddDays(-2), UpdatedAt = Now.AddDays(-2), ExecutedAt = Now.AddDays(-2) });
            return db.SaveChangesAsync(Token);
        });
        host.PartnerCenter.SubscriptionDetailsById[(user.Customer.PartnerCenterId, id)] = () => new(null, EndOfTerm.Unknown, false, end);
        await RunAsync();
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
        var check = LicenseCommerceService.VerificationData(action, Now).Check!;
        Assert.Equal(state, check.State);
        Assert.Equal(observed, check.Observed);
        Assert.Equal(state == "differs", (await (await host.AddPartnerAsync()).GetStringAsync("/api/v1/admin/attention", Token)).Contains(key.ToString()));
    }

    [Theory]
    [InlineData(8, null, null, "differs")]
    [InlineData(4, null, null, "uncheckable")]
    [InlineData(8, "change_quantity", null, "uncheckable")]
    [InlineData(8, "reactivate", null, "differs")]
    [InlineData(8, "change_quantity", "differs", "differs")]
    [InlineData(4, "change_quantity", "differs", "differs")]
    public async Task Wrong_seats_after_renewal_alert_without_dates_unless_seats_changed_again(int seats, string? later, string? stored, string state)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var key = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = "seats",
                Status = "active", Quantity = seats, LastSeenAt = Now, RawPayload = """{"commitmentEndDate":"bad"}""" });
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = customer, Status = "executed", ActionType = "change_quantity",
                PartnerCenterSubscriptionId = "seats", RequestedQuantity = 4, RenewalSeats = 8, RenewalCommitmentStart = Now.AddYears(-1),
                RenewalDate = new(2026, 3, 25), CreatedAt = Now.AddDays(-4), UpdatedAt = Now.AddDays(-3), ExecutedAt = Now.AddDays(-3),
                Metadata = stored == null ? null : JsonSerializer.Serialize(new { verification = new { state = stored, observed = "8 seats", readAt = Now.AddHours(-12), expectedTotal = 4 } }) });
            if (later != null)
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed", ActionType = later,
                    PartnerCenterSubscriptionId = "seats", RequestedQuantity = later == "change_quantity" ? seats : null, CreatedAt = Now.AddHours(-6), UpdatedAt = Now.AddHours(-5), ExecutedAt = Now.AddHours(-5) });
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
        Assert.Equal(state, LicenseCommerceService.VerificationData(action, Now).Check!.State);
    }

    [Theory]
    [InlineData("active", "PRODUCT:1:A", 1, "uncheckable")]
    [InlineData("deleted", "PRODUCT:1:A", 1, "differs")]
    [InlineData("active", "OTHER:1:A", 1, "differs")]
    [InlineData("active", "PRODUCT:1:A", -1, "differs")]
    public async Task Only_complete_evidence_after_the_later_request_clears_a_difference(string status, string offerId, int syncHoursAfter, string state)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var key = Guid.NewGuid();
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            // The later request and the current row use another spelling of the same GUID.
            db.LicenseSubscriptions.AddRange(
                new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id.ToString(), Status = "not_returned", Quantity = 8, LastSeenAt = Now.AddDays(-9) },
                new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = id.ToString("N"), Status = status, Quantity = 4, LastSeenAt = Now,
                    OfferId = offerId, TermDuration = "P1Y", BillingCycle = "monthly", CommitmentEndAt = Now.AddYears(1).AddDays(-2),
                    RawPayload = """{"commitmentStartDate":"2026-03-25","commitmentEndDate":"2027-03-24"}""" });
            db.LicenseCommerceActions.AddRange(
                new() { Id = key, CustomerId = customer, Status = "executed", ActionType = "change_quantity",
                    PartnerCenterSubscriptionId = id.ToString(), RequestedQuantity = 4, RenewalSeats = 8, RenewalCommitmentStart = Now.AddYears(-1),
                    RenewalDate = new(2026, 3, 25), CreatedAt = Now.AddDays(-4), UpdatedAt = Now.AddDays(-3), ExecutedAt = Now.AddDays(-3),
                    Metadata = JsonSerializer.Serialize(new { expectedTotal = 4, renewalOffer = new { product = "PRODUCT", sku = "1", term = "P1Y", cycle = "MONTHLY" },
                        verification = new { state = "differs", observed = "8 seats", readAt = Now.AddHours(-12), expectedTotal = 4 } }) },
                new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed", ActionType = "change_quantity", PartnerCenterSubscriptionId = id.ToString("N"),
                    RequestedQuantity = 4, CreatedAt = Now.AddHours(-6), UpdatedAt = Now, ExecutedAt = Now.AddHours(-syncHoursAfter) });
            return db.SaveChangesAsync(Token);
        });
        await RunAsync(Now.AddHours(2));
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
        Assert.Equal(state, LicenseCommerceService.VerificationData(action, Now.AddHours(2)).Check!.State);
    }

    [Fact]
    public async Task A_cancelled_subscription_active_under_another_GUID_format_raises_an_alert()
    {
        var (user, key) = await EndedCancellation("not_returned");
        var customer = user.Customer.Id;
        await host.UseDatabaseAsync(async db =>
        {
            var old = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == customer, Token);
            old.LastSeenAt = Now.AddDays(-9);
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "active", LastSeenAt = Now.AddDays(1),
                PartnerCenterSubscriptionId = Guid.Parse(old.PartnerCenterSubscriptionId).ToString("N"), CommitmentEndAt = Now.AddDays(-2) });
            (await db.Customers.SingleAsync(c => c.Id == customer, Token)).LicensesLastSyncSuccessAt = Now.AddDays(1);
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync(Now.AddDays(1));
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
        Assert.Equal("differs", LicenseCommerceService.VerificationData(action, Now.AddDays(1)).Check!.State);
    }

    [Theory]
    [InlineData(-240)]
    [InlineData(-180)]
    public async Task A_request_completed_long_before_the_first_check_raises_no_alert(int completedHours)
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now.AddHours(-36));
        var customer = user.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = "old",
                Status = "active", Quantity = 8, LastSeenAt = Now.AddHours(-36) });
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed", ActionType = "change_quantity",
                PartnerCenterSubscriptionId = "old", RequestedQuantity = 8, CreatedAt = Now.AddHours(completedHours), UpdatedAt = Now.AddHours(completedHours), ExecutedAt = Now.AddHours(completedHours) });
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.Contains("uncheckable", await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.CustomerId == customer).Select(a => a.Metadata).SingleAsync(Token)));
    }

    [Fact]
    public void Another_seat_count_weeks_after_the_renewal_is_not_a_difference()
    {
        var action = new LicenseCommerceAction { ActionType = "change_quantity", RenewalDate = new(2026, 3, 25) };
        var item = new LicenseSubscription { Status = "active", OfferId = "PRODUCT:1:A", TermDuration = "P1Y", BillingCycle = "monthly", Quantity = 11,
            RawPayload = """{"commitmentStartDate":"2026-03-25","commitmentEndDate":"2027-03-24"}""", CommitmentEndAt = Now.AddYears(1).AddDays(-2) };
        foreach (var (days, state) in new[] { (1, "differs"), (90, "uncheckable") })
        {
            item.LastSeenAt = Now.AddDays(days);
            Assert.Equal(state, RenewalWorkflow.Outcome(action, 4, new("PRODUCT", "1", "P1Y", "MONTHLY"), item, item.LastSeenAt).State);
        }
    }

    [Theory]
    [InlineData("""{"productId":"PRODUCT","offerId":{"sku":{"id":"0001"}},"skuId":1,"sku":{"id":"1"}}""", true)]
    [InlineData("""{"productId":null,"sku":null}""", true)]
    [InlineData("""{"productId":"PRODUCT","offerId":{"sku":{"id":"1"}},"skuId":"1","sku":{"id":"2"}}""", false)]
    [InlineData("""{"skuId":{"id":"1"}}""", false)]
    [InlineData("""{"productId":5}""", false)]
    [InlineData("""{"productId":{"id":"PRODUCT"}}""", false)]
    public void Conflicting_or_unreadable_product_identifiers_never_make_an_offer(string payload, bool readable)
    {
        var item = new LicenseSubscription { OfferId = "PRODUCT:1:A", SkuId = "1", TermDuration = "P1Y", BillingCycle = "monthly", RawPayload = payload };
        Assert.Equal(readable, RenewalOffer.From(item) != null);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    public async Task Ended_subscriptions_wait_for_deletion_without_reading_a_schedule(string status)
    {
        var (user, key) = await EndedCancellation(status);
        var id = user.Customer.Id;
        async Task<Core.Models.LicenseVerification> Check()
        {
            var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
            return LicenseCommerceService.VerificationData(action, Now.AddDays(90)).Check!;
        }
        var pending = await Check();
        Assert.Equal("pending", pending.State);
        Assert.Equal("Ended, waiting for deletion", pending.Observed);
        await host.UseDatabaseAsync(async db =>
        {
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == id, Token);
            (await db.Customers.SingleAsync(c => c.Id == id, Token)).LicensesLastSyncSuccessAt = item.LastSeenAt = Now.AddDays(90);
            item.Status = "deleted";
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync(Now.AddDays(90));
        Assert.Equal("confirmed", (await Check()).State);
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == user.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task A_pre_renewal_observation_waits_for_the_next_sync_after_midnight_UTC()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date);
        var readAt = midnight.AddMinutes(-1);
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = readAt);
        var id = user.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, Status = "executed", ActionType = "cancel",
                PartnerCenterSubscriptionId = "item", RenewalCommitmentStart = readAt.AddMonths(-11), RenewalSeats = 2,
                RenewalDate = DateOnly.FromDateTime(midnight.UtcDateTime), CreatedAt = readAt.AddDays(-2),
                UpdatedAt = readAt.AddDays(-1), ExecutedAt = readAt.AddDays(-1),
                Metadata = JsonSerializer.Serialize(new { verification = new { state = "pending", matchesAtLastCheck = true,
                    readAt, reason = "STYRIMP will check again until renewal." } }) });
            return db.SaveChangesAsync(Token);
        });
        var staff = await host.AddPartnerAsync();
        var rows = await staff.GetFromJsonAsync<JsonElement[]>($"/api/v1/admin/customers/{id}/licenses/actions", Token);
        var check = Assert.Single(rows!).GetProperty("verification");
        Assert.True(check.GetProperty("waitingForSync").GetBoolean());
        Assert.Equal("Waiting for the next license sync.", check.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Fifty_conflicting_totals_cannot_consume_the_read_budget()
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var customer = user.Customer.Id;
        var valid = Guid.NewGuid();
        var calls = new List<Guid>();
        await host.UseDatabaseAsync(db =>
        {
            for (var i = 0; i <= 50; i++)
            {
                var id = i == 50 ? valid : Guid.NewGuid();
                host.PartnerCenter.SubscriptionDetailsById[(user.Customer.PartnerCenterId, id)] = () =>
                {
                    calls.Add(id);
                    return new(null, EndOfTerm.Unknown);
                };
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer, Status = "executed",
                    ActionType = "change_quantity", PartnerCenterSubscriptionId = id.ToString(), RequestedQuantity = 4,
                    RenewalCommitmentStart = Now.AddMonths(-11), RenewalSeats = 8, RenewalDate = new(2026, 3, 29),
                    Metadata = JsonSerializer.Serialize(new { expectedTotal = id == valid ? 4 : 7,
                        renewalOffer = new RenewalOffer("PRODUCT", "1", "P1Y", "MONTHLY") }),
                    CreatedAt = Now.AddDays(-2), UpdatedAt = Now.AddHours(-1), ExecutedAt = Now.AddDays(-1).AddMinutes(i) });
            }
            return db.SaveChangesAsync(Token);
        });
        await RunAsync();
        await RunAsync(Now.AddHours(1));
        Assert.Equal([valid, valid], calls);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false), Token));
    }

    [Fact]
    public async Task Verification_skips_a_request_locked_by_completion_and_retries_next_run()
    {
        var user = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now);
        var key = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            db.LicenseCommerceActions.Add(new() { Id = key, CustomerId = user.Customer.Id, Status = "executed",
                ActionType = "cancel", PartnerCenterSubscriptionId = "target",
                CreatedAt = Now.AddDays(-3), UpdatedAt = Now.AddDays(-2), ExecutedAt = Now.AddDays(-2) });
            await db.SaveChangesAsync(Token);
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM license_commerce_actions WHERE id = {key} FOR UPDATE", Token);
            await RunAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
            return true;
        });
        Task<string?> Read() => host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == key).Select(a => a.Metadata).SingleAsync(Token));
        Assert.Null(await Read());
        await RunAsync();
        Assert.NotNull(await Read());
    }

}

public sealed class VerificationBudgetTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Renewal_reads_are_bounded_and_stop_for_the_shared_retry_after()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var calls = 0;
        await host.UseDatabaseAsync(db =>
        {
            for (int i = 0; i < 53; i++)
            {
                var id = Guid.NewGuid();
                host.PartnerCenter.SubscriptionDetailsById[(owner.Customer.PartnerCenterId, id)] = () => ++calls switch
                {
                    1 => throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict),
                    2 => new(null, EndOfTerm.Unknown, true, now.AddDays(10)),
                    51 => throw new PartnerCenterApiException("private", "private", HttpStatusCode.TooManyRequests, "600"),
                    _ => new(null, new("cancel"), true, now.AddDays(10))
                };
                db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "active",
                    PartnerCenterSubscriptionId = id.ToString(), LastSeenAt = now, CommitmentEndAt = now.AddDays(10) });
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "executed",
                    CreatedAt = now.AddHours(-3), UpdatedAt = now.AddHours(-2).AddSeconds(i),
                    ExecutedAt = now.AddHours(-2).AddSeconds(i), ActionType = "cancel", PartnerCenterSubscriptionId = id.ToString(),
                    RenewalCommitmentStart = now.AddMonths(-11), RenewalSeats = 5, RenewalDate = DateOnly.FromDateTime(now.UtcDateTime).AddDays(11) });
            }
            return db.SaveChangesAsync(Token);
        });
        async Task Run()
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<LicenseVerificationJob>().RunAsync(Token);
        }
        await Run();
        Assert.Equal(50, calls);
        var results = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Select(a => a.Metadata).ToListAsync(Token));
        Assert.Equal(48, results.Count(m => m?.Contains("pending") == true && m.Contains("Cancels at term end")));
        Assert.DoesNotContain(results, m => m?.Contains("\"confirmed\"") == true);
        Assert.Contains(results, m => m?.Contains("Check again tomorrow") == true);
        Assert.Contains(results, m => m?.Contains("differs") == true);
        Assert.DoesNotContain(results, m => m?.Contains("private") == true);
        await Run();
        Assert.Equal(51, calls);
        await Run();
        Assert.Equal(51, calls);
    }
}

public sealed class VerificationRotationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Fifty_one_differences_all_get_a_turn_without_repeated_audit_events()
    {
        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var calls = new List<Guid>();
        await host.UseDatabaseAsync(db =>
        {
            for (int i = 0; i < 51; i++)
            {
                var id = Guid.NewGuid();
                host.PartnerCenter.SubscriptionDetailsById[(owner.Customer.PartnerCenterId, id)] = () =>
                {
                    calls.Add(id);
                    return new(null, new("extended"), false, now.AddDays(10));
                };
                db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "active",
                    PartnerCenterSubscriptionId = id.ToString(), LastSeenAt = now, CommitmentEndAt = now.AddDays(10) });
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "executed",
                    CreatedAt = now.AddHours(-32), UpdatedAt = now.AddHours(-30), ExecutedAt = now.AddHours(-30).AddSeconds(i),
                    ActionType = "cancel", PartnerCenterSubscriptionId = id.ToString(), RenewalCommitmentStart = now.AddMonths(-11),
                    RenewalSeats = 5, RenewalDate = DateOnly.FromDateTime(now.UtcDateTime).AddDays(11),
                    Metadata = """{"verification":{"state":"differs"}}""" });
            }
            return db.SaveChangesAsync(token);
        });
        for (int run = 1; run <= 2; run++)
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<LicenseVerificationJob>().RunAsync(token);
            Assert.Equal(run * 50, calls.Count);
        }
        Assert.Equal(51, calls.Distinct().Count());
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(a => a.Action == "licenses.commerce_action.verified", token)));
    }
}
