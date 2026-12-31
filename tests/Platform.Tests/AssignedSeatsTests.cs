using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Tests;

public sealed class AssignedSeatsTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Scenario(SignedInCustomer Owner, HttpClient Admin, Guid Id)
    {
        public Guid CustomerId => Owner.Customer.Id;
        public string Actions => $"/api/v1/customers/{CustomerId}/licenses/actions";
        public string Staff => $"/api/v1/admin/customers/{CustomerId}/licenses/actions";
        public string Seats => $"{Staff}/{Id}/assigned-seats";
        public Task<HttpResponseMessage> Put(int? seats, DateTimeOffset? readAt, DateTimeOffset? entered = null,
            HttpClient? client = null) =>
            (client ?? Admin).PostAsJsonAsync(Seats, new { assignedSeats = seats, readAt, expectedEnteredAt = entered }, Token);
    }

    // The request row is written the way an older version stored it: no marker and no reading. `before` is the
    // seat count recorded with the request; without it an absolute total does not say which way it goes.
    private async Task<Scenario> Seed(string status = "pending_approval", int? quantity = 6, int? delta = null, int? before = 10)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncSuccessAt = now;
            c.LicensesCommerceMode = "approval_required";
        });
        var test = new Scenario(owner, await host.AddPartnerAsync(), Guid.NewGuid());
        await host.UseDatabaseAsync(async db =>
        {
            db.LicenseSubscriptions.Add(new()
            {
                Id = Guid.NewGuid(), CustomerId = test.CustomerId, PartnerCenterSubscriptionId = "sub", Quantity = 10,
                Status = "active", LastSeenAt = now, FriendlyName = "Business Premium"
            });
            db.LicenseCommerceActions.Add(new()
            {
                Id = test.Id, CustomerId = test.CustomerId, Status = status, ActionType = "change_quantity",
                PartnerCenterSubscriptionId = "sub", RequestedQuantity = quantity, RequestedSeatDelta = delta,
                CreatedByUserId = await db.Users.Where(u => u.CustomerId == test.CustomerId).Select(u => u.Id).SingleAsync(Token),
                CreatedAt = now.AddDays(-1), UpdatedAt = now.AddDays(-1),
                Metadata = JsonSerializer.Serialize(new
                {
                    legacy = "kept", note = "No Microsoft purchase or change was made.",
                    requestedChange = before == null ? null : new { before = new { seats = before } }
                })
            });
            return await db.SaveChangesAsync(Token);
        });
        return test;
    }

    private Task<LicenseCommerceAction> Stored(Guid id) =>
        host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == id, Token));

    private async Task<JsonElement> Metadata(Guid id) => JsonSerializer.Deserialize<JsonElement>((await Stored(id)).Metadata!);

    private Task<string[]> SeatEvents(Guid id) => host.UseDatabaseAsync(db => db.AuditEvents
        .Where(e => e.TargetId == id && e.Action.Contains("seats_")).OrderBy(e => e.CreatedAt).Select(e => e.Action).ToArrayAsync(Token));

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);

    private static async Task<JsonElement> Evidence(Scenario test)
    {
        var list = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token);
        return list.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == test.Id).GetProperty("seatEvidence");
    }

    [Fact]
    public async Task An_older_reduction_shows_the_seats_as_not_known_on_every_staff_view()
    {
        var test = await Seed();
        var evidence = await Evidence(test);
        Assert.Equal(10, evidence.GetProperty("purchasedSeats").GetInt32());
        Assert.Equal(6, evidence.GetProperty("requestedTotal").GetInt32());
        Assert.Equal(JsonValueKind.Null, evidence.GetProperty("assigned").ValueKind);
        Assert.False(evidence.GetProperty("belowAssigned").GetBoolean());
        Assert.True(evidence.GetProperty("canEdit").GetBoolean());
        foreach (var path in new[] { test.Staff + "/page", "/api/v1/admin/requests/page?requestId=" + test.Id })
        {
            var page = await test.Admin.GetFromJsonAsync<JsonElement>(path, Token);
            var row = page.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == test.Id);
            Assert.Equal(6, row.GetProperty("seatEvidence").GetProperty("requestedTotal").GetInt32());
        }
        var all = await test.Admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/requests", Token);
        Assert.True(all.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == test.Id)
            .TryGetProperty("seatEvidence", out _));
    }

    [Fact]
    public async Task A_missing_subscription_leaves_the_purchased_seats_and_total_unknown()
    {
        var test = await Seed(quantity: null, delta: -4);
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == test.CustomerId).ExecuteDeleteAsync(Token));
        var evidence = await Evidence(test);
        Assert.Equal(JsonValueKind.Null, evidence.GetProperty("purchasedSeats").ValueKind);
        Assert.Equal(JsonValueKind.Null, evidence.GetProperty("requestedTotal").ValueKind);
        var entered = (await Json(await test.Put(8, DateTimeOffset.UtcNow))).GetProperty("seatEvidence");
        Assert.False(entered.GetProperty("belowAssigned").GetBoolean());
    }

    [Fact]
    public async Task Approving_an_older_reduction_keeps_its_direction()
    {
        var test = await Seed();
        (await test.Admin.PostAsJsonAsync($"{test.Staff}/{test.Id}/decision", new { decision = "approve" }, Token)).EnsureSuccessStatusCode();
        Assert.True((await Metadata(test.Id)).GetProperty("seatReduction").GetBoolean());
        Assert.Equal(6, (await Evidence(test)).GetProperty("requestedTotal").GetInt32());
    }

    [Fact]
    public async Task An_increase_has_no_entry_and_accepts_none()
    {
        var test = await Seed(quantity: 12);
        var list = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token);
        Assert.False(list[0].TryGetProperty("seatEvidence", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Put(3, DateTimeOffset.UtcNow)).StatusCode);
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Fact]
    public async Task The_total_is_flagged_only_below_the_assigned_seats_and_old_readings_are_marked()
    {
        var test = await Seed();
        var before = await Stored(test.Id);
        var readAt = DateTimeOffset.UtcNow.AddDays(-6);
        DateTimeOffset? entered = null;
        foreach (var (seats, below) in new[] { (7, true), (6, false), (0, false) })
        {
            var evidence = (await Json(await test.Put(seats, readAt, entered))).GetProperty("seatEvidence");
            Assert.Equal(below, evidence.GetProperty("belowAssigned").GetBoolean());
            var assigned = evidence.GetProperty("assigned");
            Assert.Equal(seats, assigned.GetProperty("seats").GetInt32());
            Assert.Equal(readAt, assigned.GetProperty("readAt").GetDateTimeOffset());
            Assert.Equal("Test user", assigned.GetProperty("enteredBy").GetString());
            Assert.False(assigned.GetProperty("olderThanSevenDays").GetBoolean());
            entered = assigned.GetProperty("enteredAt").GetDateTimeOffset();
        }
        var old = await Json(await test.Put(7, DateTimeOffset.UtcNow.AddDays(-8), entered));
        Assert.True(old.GetProperty("seatEvidence").GetProperty("assigned").GetProperty("olderThanSevenDays").GetBoolean());
        var after = await Stored(test.Id);
        // The warning never blocks, and the request itself did not change.
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal("kept", (await Metadata(test.Id)).GetProperty("legacy").GetString());
        var approved = await Json(await test.Admin.PostAsJsonAsync($"{test.Staff}/{test.Id}/decision",
            new { decision = "approve", expectedUpdatedAt = before.UpdatedAt }, Token));
        Assert.True(approved.GetProperty("seatEvidence").GetProperty("belowAssigned").GetBoolean());
        var done = await Json(await test.Admin.PostAsJsonAsync($"{test.Staff}/{test.Id}/decision", new { decision = "complete" }, Token));
        Assert.False(done.GetProperty("seatEvidence").GetProperty("canEdit").GetBoolean());
        Assert.Equal(7, (await Metadata(test.Id)).GetProperty("assignedSeats").GetProperty("seats").GetInt32());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(6)]
    public async Task An_older_total_without_a_starting_count_has_no_known_direction(int total)
    {
        var test = await Seed(quantity: total, before: null);
        // Purchased seats above the request must not turn it into a reduction afterwards.
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == test.CustomerId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Quantity, 20), Token));
        var list = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token);
        Assert.False(list[0].TryGetProperty("seatEvidence", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Put(3, DateTimeOffset.UtcNow)).StatusCode);
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Theory]
    [InlineData(12, null)]
    [InlineData(null, 2)]
    public async Task A_recorded_increase_never_becomes_a_reduction(int? total, int? delta)
    {
        var test = await Seed("rejected");
        var id = (await Json(await test.Admin.PostAsJsonAsync(test.Staff, new { actionType = "change_quantity",
            partnerCenterSubscriptionId = "sub", requestedQuantity = total, requestedSeatDelta = delta }, Token)))
            .GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.False, (await Metadata(id)).GetProperty("seatReduction").ValueKind);
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == test.CustomerId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Quantity, 20), Token));
        var list = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token);
        Assert.False(list.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id).TryGetProperty("seatEvidence", out _));
        var put = await test.Admin.PostAsJsonAsync($"{test.Staff}/{id}/assigned-seats",
            new { assignedSeats = 3, readAt = DateTimeOffset.UtcNow }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Empty(await SeatEvents(id));
    }

    [Theory]
    [InlineData("not_returned")]
    [InlineData("deleted")]
    public async Task A_subscription_that_is_no_longer_listed_leaves_the_purchased_seats_unknown(string status)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == test.CustomerId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, status), Token));
        var listed = await Evidence(test);
        var saved = (await Json(await test.Put(8, DateTimeOffset.UtcNow))).GetProperty("seatEvidence");
        foreach (var evidence in new[] { listed, saved })
        {
            Assert.Equal(JsonValueKind.Null, evidence.GetProperty("purchasedSeats").ValueKind);
            Assert.Equal(6, evidence.GetProperty("requestedTotal").GetInt32());
        }
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1_000_001, 0)]
    [InlineData(5, 10)]
    [InlineData(5, null)]
    [InlineData(null, 0)]
    public async Task Wrong_numbers_and_times_are_refused_without_a_trace(int? seats, int? minutesAhead)
    {
        var test = await Seed();
        var before = await Stored(test.Id);
        var response = await test.Put(seats, minutesAhead is { } ahead ? DateTimeOffset.UtcNow.AddMinutes(ahead) : null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before.Metadata, (await Stored(test.Id)).Metadata);
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Fact]
    public async Task A_browser_clock_a_few_minutes_ahead_and_the_limit_are_accepted()
    {
        var test = await Seed();
        (await test.Put(1_000_000, DateTimeOffset.UtcNow.AddMinutes(3))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Staff_correct_and_remove_an_open_entry_and_each_change_is_audited()
    {
        var test = await Seed("approved");
        var readAt = DateTimeOffset.UtcNow;
        var first = await Json(await test.Put(8, readAt));
        var entered = first.GetProperty("seatEvidence").GetProperty("assigned").GetProperty("enteredAt").GetDateTimeOffset();
        var second = await Json(await test.Put(5, readAt, entered));
        entered = second.GetProperty("seatEvidence").GetProperty("assigned").GetProperty("enteredAt").GetDateTimeOffset();
        var removed = await Json(await test.Put(null, null, entered));
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("seatEvidence").GetProperty("assigned").ValueKind);
        Assert.False((await Metadata(test.Id)).TryGetProperty("assignedSeats", out _));
        // Removing nothing again changes and records nothing.
        (await test.Put(null, null)).EnsureSuccessStatusCode();
        Assert.Equal(["licenses.commerce_action.seats_recorded", "licenses.commerce_action.seats_recorded",
            "licenses.commerce_action.seats_removed"], await SeatEvents(test.Id));
        var detail = await host.UseDatabaseAsync(db => db.AuditEvents
            .Where(e => e.TargetId == test.Id && e.Action.EndsWith("seats_removed")).Select(e => e.Detail).SingleAsync(Token));
        Assert.Equal(5, JsonSerializer.Deserialize<JsonElement>(detail!).GetProperty("previousAssignedSeats").GetInt32());
    }

    [Theory]
    [InlineData("executed")]
    [InlineData("rejected")]
    [InlineData("cancelled")]
    public async Task A_closed_request_keeps_its_entry(string status)
    {
        var test = await Seed(status);
        Assert.Equal(HttpStatusCode.Conflict, (await test.Put(3, DateTimeOffset.UtcNow)).StatusCode);
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Fact]
    public async Task Customer_routes_never_return_or_accept_the_entry()
    {
        var test = await Seed();
        (await test.Put(8, DateTimeOffset.UtcNow)).EnsureSuccessStatusCode();
        // A partner administrator on a customer route sees what the customer route shows.
        foreach (var client in new[] { test.Owner.Client, test.Admin })
            foreach (var path in new[] { test.Actions, test.Actions + "/page" })
            {
                var body = await (await client.GetAsync(path, Token)).EnsureSuccessStatusCode().Content.ReadAsStringAsync(Token);
                Assert.Contains(test.Id.ToString(), body);
                Assert.DoesNotContain("seatEvidence", body);
                Assert.DoesNotContain("assigned", body, StringComparison.OrdinalIgnoreCase);
            }
        var activity = await test.Owner.Client.GetStringAsync($"/api/v1/customers/{test.CustomerId}/activity", Token);
        Assert.DoesNotContain("assigned seats", activity, StringComparison.OrdinalIgnoreCase);
        // No customer route writes it. The API answers an unknown customer path with a refusal.
        Assert.False((await test.Owner.Client.PostAsJsonAsync($"{test.Actions}/{test.Id}/assigned-seats",
            new { assignedSeats = 1 }, Token)).IsSuccessStatusCode);
        Assert.Equal(8, (await Metadata(test.Id)).GetProperty("assignedSeats").GetProperty("seats").GetInt32());

        var count = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a => a.CustomerId == test.CustomerId, Token));
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == test.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, "rejected"), Token));
        foreach (var client in new[] { test.Owner.Client, test.Admin })
        {
            var refused = await client.PostAsJsonAsync(test.Actions, new { actionType = "change_quantity",
                partnerCenterSubscriptionId = "sub", requestedQuantity = 4, assignedSeats = 2, assignedSeatsReadAt = DateTimeOffset.UtcNow }, Token);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Equal(count, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a => a.CustomerId == test.CustomerId, Token)));
    }

    [Theory]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("Customer.Admin")]
    public async Task Only_a_partner_administrator_writes(string role)
    {
        var test = await Seed();
        var client = role == "Customer.Admin" ? test.Owner.Client : await host.AddPartnerAsync(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await test.Put(3, DateTimeOffset.UtcNow, client: client)).StatusCode);
        var created = await client.PostAsJsonAsync(test.Staff, new { actionType = "change_quantity",
            partnerCenterSubscriptionId = "sub", requestedQuantity = 4, assignedSeats = 2, assignedSeatsReadAt = DateTimeOffset.UtcNow }, Token);
        Assert.Equal(HttpStatusCode.Forbidden, created.StatusCode);
        Assert.False((await Metadata(test.Id)).TryGetProperty("assignedSeats", out _));
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Fact]
    public async Task Another_customers_path_does_not_reach_the_request()
    {
        var test = await Seed();
        var other = await Seed();
        var crossed = await test.Admin.PostAsJsonAsync($"{other.Staff}/{test.Id}/assigned-seats",
            new { assignedSeats = 3, readAt = DateTimeOffset.UtcNow }, Token);
        Assert.Equal(HttpStatusCode.NotFound, crossed.StatusCode);
        Assert.False((await Metadata(test.Id)).TryGetProperty("assignedSeats", out _));
        Assert.Empty(await SeatEvents(test.Id));
    }

    [Theory]
    [InlineData(null, -3)]
    [InlineData(4, null)]
    public async Task Staff_enter_the_reading_with_a_new_reduction(int? total, int? delta)
    {
        var test = await Seed("rejected");
        var readAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var created = await Json(await test.Admin.PostAsJsonAsync(test.Staff, new { actionType = "change_quantity",
            partnerCenterSubscriptionId = "sub", requestedQuantity = total, requestedSeatDelta = delta,
            assignedSeats = 8, assignedSeatsReadAt = readAt }, Token));
        var id = created.GetProperty("id").GetGuid();
        Assert.True(created.GetProperty("seatEvidence").GetProperty("belowAssigned").GetBoolean());
        Assert.Equal(8, (await Metadata(id)).GetProperty("assignedSeats").GetProperty("seats").GetInt32());
        Assert.Equal(["licenses.commerce_action.seats_recorded"], await SeatEvents(id));
    }

    [Fact]
    public async Task A_new_request_with_a_reading_that_does_not_fit_is_not_recorded()
    {
        var test = await Seed("rejected");
        foreach (var body in new object[]
        {
            new { actionType = "change_quantity", partnerCenterSubscriptionId = "sub", requestedQuantity = 14, assignedSeats = 8,
                assignedSeatsReadAt = DateTimeOffset.UtcNow },
            new { actionType = "cancel", partnerCenterSubscriptionId = "sub", assignedSeats = 8, assignedSeatsReadAt = DateTimeOffset.UtcNow },
            new { actionType = "change_quantity", partnerCenterSubscriptionId = "sub", requestedQuantity = 4, assignedSeats = -1,
                assignedSeatsReadAt = DateTimeOffset.UtcNow },
            new { actionType = "change_quantity", partnerCenterSubscriptionId = "sub", requestedQuantity = 4, assignedSeats = 2,
                assignedSeatsReadAt = DateTimeOffset.UtcNow.AddHours(1) }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await test.Admin.PostAsJsonAsync(test.Staff, body, Token)).StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a => a.CustomerId == test.CustomerId, Token)));
    }

    [Fact]
    public async Task A_stale_entry_version_is_refused()
    {
        var test = await Seed();
        var readAt = DateTimeOffset.UtcNow;
        (await test.Put(8, readAt)).EnsureSuccessStatusCode();
        foreach (var stale in new DateTimeOffset?[] { null, DateTimeOffset.UtcNow.AddDays(-1) })
        {
            Assert.Equal(HttpStatusCode.Conflict, (await test.Put(2, readAt, stale)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await test.Put(null, null, stale)).StatusCode);
        }
        Assert.Equal(8, (await Metadata(test.Id)).GetProperty("assignedSeats").GetProperty("seats").GetInt32());
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("approve")]
    public async Task Writers_that_wait_on_the_same_request_lose_nothing(string competitor)
    {
        var test = await Seed();
        var answers = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM license_commerce_actions WHERE id = {test.Id} FOR UPDATE", Token);
            var first = test.Put(8, DateTimeOffset.UtcNow);
            await GuestSuspensionTests.WaitForLock(db, first);
            var second = competitor == "entry" ? test.Put(2, DateTimeOffset.UtcNow)
                : test.Admin.PostAsJsonAsync($"{test.Staff}/{test.Id}/decision", new { decision = "approve" }, Token);
            await WaitForBoth(db);
            await tx.CommitAsync(Token);
            return await Task.WhenAll(first, second);
        });
        var metadata = await Metadata(test.Id);
        if (competitor == "entry")
        {
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
            Assert.Single(await SeatEvents(test.Id));
        }
        else
        {
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            Assert.Equal("approved", (await Stored(test.Id)).Status);
            Assert.Equal(8, metadata.GetProperty("assignedSeats").GetProperty("seats").GetInt32());
            Assert.Equal("approve", metadata.GetProperty("decisions")[0].GetProperty("decisionType").GetString());
        }
    }

    private static async Task WaitForBoth(PlatformDbContext db)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await db.Database.SqlQuery<int>($"""
                SELECT count(DISTINCT second.pid)::int AS "Value"
                FROM pg_locks first, pg_locks second
                WHERE NOT first.granted AND NOT second.granted
                  AND pg_backend_pid() = ANY(pg_blocking_pids(first.pid))
                  AND first.pid = ANY(pg_blocking_pids(second.pid))
                """).SingleAsync(Token) > 0) return;
            await Task.Delay(50, Token);
        }
        Assert.Fail("Expected both writers to wait for locks.");
    }

    [Fact]
    public async Task An_audit_failure_stores_no_entry()
    {
        var test = await Seed();
        var before = await Stored(test.Id);
        await host.RejectAuditEventsAsync(test.CustomerId);
        Assert.Equal(HttpStatusCode.InternalServerError, (await test.Put(3, DateTimeOffset.UtcNow)).StatusCode);
        Assert.Equal(before.Metadata, (await Stored(test.Id)).Metadata);
    }
}
