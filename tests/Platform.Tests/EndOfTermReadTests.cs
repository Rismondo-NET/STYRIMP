using System.Globalization;
using System.Net;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class EndOfTermReadTests
{
    // 03:15 UTC on 15.01.2027, the same day in Vienna.
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 3, 15, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2027, 1, 15);

    [Fact]
    public void Only_active_customers_with_the_module_and_sync_on_are_read()
    {
        var good = Customer();
        var suspended = Customer();
        suspended.Status = "suspended";
        var noModule = Customer();
        noModule.AllowedModules = ["autopilot"];
        var noSync = Customer();
        noSync.LicensesSyncEnabled = false;

        var plan = Choose(Candidate(good), Candidate(suspended), Candidate(noModule), Candidate(noSync));

        Assert.Equal(good.Id, Assert.Single(plan).CustomerId);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void The_term_has_to_end_within_60_days(int days, bool chosen) =>
        Assert.Equal(chosen ? 1 : 0, Choose(Candidate(Customer(), days)).Count);

    [Fact]
    public void Rows_without_a_readable_term_or_without_seats_are_left_out()
    {
        var customer = Customer();
        EndOfTermCandidate Changed(Action<LicenseSubscription> change)
        {
            var candidate = Candidate(customer);
            change(candidate.Subscription);
            return candidate;
        }

        Assert.Empty(Choose(
            Changed(s => s.Status = "suspended"),
            Changed(s => s.Status = "deleted"),
            Changed(s => s.Status = "not_returned"),
            Changed(s => s.IsAzurePlan = true),
            Changed(s => s.CommitmentEndAt = null),
            Changed(s => s.RawPayload = "{"),
            Changed(s => s.PartnerCenterSubscriptionId = "not-an-id"),
            Changed(s => s.CustomerId = Guid.NewGuid())));
    }

    [Fact]
    public void One_provider_subscription_stored_twice_is_read_once()
    {
        var customer = Customer();
        var old = Candidate(customer);
        var current = Candidate(customer);
        current.Subscription.PartnerCenterSubscriptionId = old.Subscription.PartnerCenterSubscriptionId.ToUpperInvariant();
        current.Subscription.LastSeenAt = Now;

        Assert.Equal(current.Subscription.Id, Assert.Single(Choose(old, current)).SubscriptionId);

        current.Subscription.Status = "deleted";
        Assert.Empty(Choose(old, current));
    }

    [Fact]
    public void Never_read_comes_first_then_the_oldest_read_then_the_sooner_end()
    {
        var customer = Customer();
        var yesterday = Read(Candidate(customer, 5), Now.AddDays(-1));
        var lastWeek = Read(Candidate(customer, 50), Now.AddDays(-7));
        var later = Candidate(customer, 40);
        var sooner = Candidate(customer, 10);

        var plan = Choose(yesterday, lastWeek, later, sooner);

        Assert.Equal(Ids(sooner, later, lastWeek, yesterday), plan.Select(r => r.SubscriptionId));
    }

    [Fact]
    public void The_order_does_not_depend_on_the_order_of_the_input()
    {
        var customers = Enumerable.Range(0, 7).Select(_ => Customer()).ToArray();
        var candidates = Enumerable.Range(0, 140).Select(i => Candidate(customers[i % 7], i % 3)).ToArray();

        var expected = EndOfTermReadPlan.Choose(candidates, Now);
        var shuffled = EndOfTermReadPlan.Choose(candidates.OrderBy(c => c.Subscription.Id).Reverse(), Now);

        Assert.Equal(expected, shuffled);
    }

    [Fact]
    public void A_run_has_at_most_50_reads_and_one_large_customer_does_not_take_them_all()
    {
        var large = Customer();
        // The large customer's terms end first, so plain ordering would give it every place.
        var candidates = Enumerable.Range(0, 200).Select(_ => Candidate(large, 1))
            .Concat(Enumerable.Range(0, 45).Select(_ => Candidate(Customer(), 30))).ToArray();

        var plan = EndOfTermReadPlan.Choose(candidates, Now);

        Assert.Equal(50, plan.Count);
        Assert.Equal(EndOfTermReadPlan.PerCustomer, plan.Count(r => r.CustomerId == large.Id));
        Assert.Equal(40, plan.Count(r => r.CustomerId != large.Id));
    }

    [Fact]
    public void Free_places_go_to_the_large_customer()
    {
        var large = Customer();
        var candidates = Enumerable.Range(0, 200).Select(_ => Candidate(large))
            .Append(Candidate(Customer())).ToArray();

        var plan = EndOfTermReadPlan.Choose(candidates, Now);

        Assert.Equal(50, plan.Count);
        Assert.Equal(49, plan.Count(r => r.CustomerId == large.Id));
    }

    [Fact]
    public void Customers_alternate_when_nothing_else_separates_their_subscriptions()
    {
        var customers = Enumerable.Range(0, 6).Select(_ => Customer()).ToArray();

        var plan = EndOfTermReadPlan.Choose(Enumerable.Range(0, 120).Select(i => Candidate(customers[i % 6])), Now);

        Assert.All(customers, c => Assert.InRange(plan.Count(r => r.CustomerId == c.Id), 8, 9));
    }

    [Fact]
    public void Every_subscription_gets_a_turn_over_the_following_days()
    {
        var large = Customer();
        var candidates = Enumerable.Range(0, 120).Select(_ => Candidate(large, 40))
            .Concat(Enumerable.Range(0, 80).Select(_ => Candidate(Customer(), 40))).ToArray();
        var seen = new HashSet<Guid>();

        // Ten a day for the large customer, after a first day on which others may go first.
        for (var day = 0; day < 13; day++)
        {
            var now = Now.AddDays(day);
            foreach (var read in EndOfTermReadPlan.Choose(candidates, now))
            {
                seen.Add(read.SubscriptionId);
                var i = Array.FindIndex(candidates, c => c.Subscription.Id == read.SubscriptionId);
                candidates[i] = Read(candidates[i], now);
            }
        }

        Assert.Equal(200, seen.Count);
    }

    [Fact]
    public void A_subscription_is_tried_once_per_Vienna_day()
    {
        var customer = Customer();
        // 23:30 UTC on 14.01. is already 15.01. in Vienna.
        var today = Now.AddHours(-3).AddMinutes(-45);
        var yesterday = Now.AddHours(-4).AddMinutes(-45);

        Assert.Empty(Choose(Read(Candidate(customer), today)));
        Assert.Empty(Choose(Candidate(customer) with { Stored = new(FailedAt: today) }));
        Assert.Single(Choose(Read(Candidate(customer), yesterday)));
        Assert.Single(Choose(Candidate(customer) with { Stored = new(FailedAt: yesterday) }));
    }

    [Fact]
    public void Failing_subscriptions_wait_behind_older_reads()
    {
        var customer = Customer();
        var failing = Candidate(customer, 1) with { Stored = new(FailedAt: Now.AddDays(-1)) };
        var old = Read(Candidate(customer, 50), Now.AddDays(-3));
        var never = Candidate(customer, 50);

        Assert.Equal(Ids(never, old, failing), Choose(failing, old, never).Select(r => r.SubscriptionId));
    }

    [Fact]
    public void A_read_far_in_the_future_counts_as_not_read()
    {
        var customer = Customer();
        var wrong = Read(Candidate(customer, 40), Now.AddDays(3));
        var failed = Candidate(customer, 41) with { Stored = new(FailedAt: Now.AddDays(3)) };
        var old = Read(Candidate(customer, 1), Now.AddDays(-30));

        Assert.False(wrong.Stored!.Reading!.IsCurrent(wrong.Subscription, Now));
        Assert.Equal(Ids(wrong, failed, old), Choose(old, failed, wrong).Select(r => r.SubscriptionId));
        // A few minutes of drift are still a read of today.
        Assert.Empty(Choose(Read(Candidate(customer), Now.AddMinutes(4))));
    }

    [Fact]
    public void A_changed_or_ended_term_makes_the_stored_read_obsolete()
    {
        var customer = Customer();
        var candidate = Read(Candidate(customer, 20), Now.AddDays(-1));
        var older = Read(Candidate(customer, 1), Now.AddDays(-10));
        var reading = candidate.Stored!.Reading!;
        Assert.True(reading.IsCurrent(candidate.Subscription, Now));
        Assert.False(reading.IsCurrent(candidate.Subscription, Now.AddDays(21)));

        candidate.Subscription.CommitmentEndAt = End(21);
        Assert.False(reading.IsCurrent(candidate.Subscription, Now));
        // It now counts as never read, so it comes before a much older read.
        Assert.Equal(Ids(candidate, older), Choose(older, candidate).Select(r => r.SubscriptionId));
    }

    [Fact]
    public void A_term_that_started_after_the_read_makes_it_obsolete()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var reading = new EndOfTermReading("renew", Today.AddDays(20), null, Now.AddDays(-2));
        item.RawPayload = $$"""{"commitmentStartDate":"2027-01-14T00:00:00Z","commitmentEndDate":"{{Today.AddDays(20):yyyy-MM-dd}}T00:00:00Z"}""";

        Assert.False(reading.IsCurrent(item, Now));
        Assert.True((reading with { ReadAt = Now }).IsCurrent(item, Now));
    }

    [Theory]
    [InlineData("renew", null)]
    [InlineData("change", 7)]
    [InlineData("extended", null)]
    [InlineData("cancel", null)]
    [InlineData("unknown", null)]
    public void Only_action_date_seats_and_read_time_are_kept(string state, int? quantity)
    {
        var details = new SubscriptionDetails(new(3, []), new(state, quantity, Now.AddDays(10)), false, Now.AddDays(10), Now);

        var value = EndOfTermReading.From(details, Today.AddDays(10), Now)!;

        Assert.Equal(new(state, Today.AddDays(10), quantity, Now), value);
        var json = value.ToJson();
        Assert.Equal($$"""{"action":"{{state}}","effectiveDate":"2027-01-25","quantity":{{quantity?.ToString() ?? "null"}}}""", json);
        Assert.Equal(value, EndOfTermReading.Parse(json, Now));
    }

    [Fact]
    public void An_answer_has_to_belong_to_the_term_that_was_planned()
    {
        var last = Today.AddDays(10);
        EndOfTermReading? From(DateTimeOffset? effective, DateTimeOffset? end) =>
            EndOfTermReading.From(new(null, new("cancel", null, effective), null, end), last, Now);

        Assert.NotNull(From(null, End(10)));
        Assert.NotNull(From(End(10), null));
        // The day the next term starts.
        Assert.Equal(last, From(End(11), End(10))!.EffectiveDate);
        Assert.Null(From(null, null));
        Assert.Null(From(null, End(11)));
        Assert.Null(From(End(12), End(10)));
        Assert.Null(From(End(9), null));
        Assert.Null(EndOfTermReading.From(new(null, new("change"), null, End(10)), last, Now));
        Assert.Null(EndOfTermReading.From(new(null, new("surprise"), null, End(10)), last, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"action":"renew"}""")]
    [InlineData("""{"action":"other","effectiveDate":"2027-01-25"}""")]
    [InlineData("""{"action":"renew","effectiveDate":"25.01.2027"}""")]
    [InlineData("""{"action":"change","effectiveDate":"2027-01-25"}""")]
    [InlineData("""{"action":"change","effectiveDate":"2027-01-25","quantity":"5"}""")]
    [InlineData("""{"action":"cancel","effectiveDate":"2027-01-25","quantity":5}""")]
    [InlineData("""{"action":"cancel","action":"renew","effectiveDate":"2027-01-25"}""")]
    public void A_broken_stored_value_counts_as_never_read(string? json) =>
        Assert.Null(EndOfTermReading.Parse(json, Now));

    [Fact]
    public void A_stored_value_without_a_read_time_counts_as_never_read() =>
        Assert.Null(EndOfTermReading.Parse("""{"action":"renew","effectiveDate":"2027-01-25"}""", null));

    [Fact]
    public void A_failed_read_keeps_the_last_good_value_and_only_a_newer_value_replaces_it()
    {
        var read = new EndOfTermRead(Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(), Guid.NewGuid(), Today);
        var good = new EndOfTermReading("cancel", Today, null, Now.AddDays(-2));
        var stored = new EndOfTermStored(good);

        foreach (var result in new[] { EndOfTermResult.Unknown, EndOfTermResult.RenewalInProgress })
            Assert.Equal(new(good, Now), stored.Apply(new(read, result, Now), Now));

        var older = good with { Action = "renew", ReadAt = Now.AddDays(-3) };
        Assert.Equal(stored, stored.Apply(new(read, EndOfTermResult.Read, older.ReadAt, older), Now));
        var newer = good with { Action = "renew", ReadAt = Now };
        Assert.Equal(new(newer), new EndOfTermStored(good, Now.AddDays(-1)).Apply(new(read, EndOfTermResult.Read, Now, newer), Now));
        // A value dated far ahead must not block every later one.
        var wrong = new EndOfTermStored(good with { ReadAt = Now.AddDays(5) });
        Assert.Equal(new(newer), wrong.Apply(new(read, EndOfTermResult.Read, Now, newer), Now));
    }

    [Fact]
    public void A_changed_term_does_not_allow_a_second_attempt_on_the_same_day()
    {
        var customer = Customer();
        // Read this morning for a term that a sync has replaced since. 23:00 UTC is already today in Vienna.
        var candidate = Candidate(customer, 40);
        var read = new DateTimeOffset(2027, 1, 14, 23, 0, 0, TimeSpan.Zero);
        var stored = new EndOfTermStored(new("cancel", Today.AddDays(3), null, read));

        Assert.Empty(Choose(candidate with { Stored = stored }));
        // The next day it is read again, ahead of the subscriptions whose value still holds.
        var held = Read(Candidate(customer, 5), Now.AddDays(-7));
        Assert.Equal(Ids(candidate, held),
            EndOfTermReadPlan.Choose([held, candidate with { Stored = stored }], Now.AddDays(1)).Select(r => r.SubscriptionId));
    }

    [Fact]
    public void A_read_just_before_midnight_is_not_repeated_just_after_it()
    {
        var customer = Customer();
        // 00:15 in Vienna on 16.01.
        var night = new DateTimeOffset(2027, 1, 15, 23, 15, 0, TimeSpan.Zero);
        var recent = Read(Candidate(customer), night.AddMinutes(-30));
        var failed = Candidate(customer) with { Stored = new(FailedAt: night.AddMinutes(-90)) };
        var older = Read(Candidate(customer), night.AddHours(-3));

        Assert.Equal(older.Subscription.Id, Assert.Single(EndOfTermReadPlan.Choose([recent, failed, older], night)).SubscriptionId);
    }

    [Fact]
    public void The_stored_form_keeps_the_value_and_the_last_failure()
    {
        var reading = new EndOfTermReading("change", Today.AddDays(5), 4, Now.AddDays(-1));
        var failedAt = Now.AddHours(-1);

        foreach (var stored in new[] { new EndOfTermStored(reading), new(reading, failedAt), new(FailedAt: failedAt) })
            Assert.Equal(stored, EndOfTermStored.Parse(stored.ToJson(), stored.Reading?.ReadAt));
        Assert.Null(new EndOfTermStored().ToJson());
        // The reading is read by the same parser, with or without a failure beside it.
        Assert.Equal(reading, EndOfTermReading.Parse(new EndOfTermStored(reading, failedAt).ToJson(), reading.ReadAt));
        Assert.Equal(new(), EndOfTermStored.Parse("{", Now));
        Assert.Equal(new(), EndOfTermStored.Parse("""{"failedAt":7}""", null));
    }

    [Fact]
    public void An_old_obsolete_or_failed_value_is_unknown_with_its_times()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var reading = new EndOfTermReading("cancel", Today.AddDays(20), null, Now.AddHours(-47));

        Assert.Equal(new("cancel", null, reading.ReadAt, null, reading.ReadAt, reading.ReadAt.AddHours(48), Today.AddDays(20)),
            new EndOfTermStored(reading).View(item, Now));
        // A failure before the value says nothing about it.
        Assert.Equal("cancel", new EndOfTermStored(reading, Now.AddHours(-48)).View(item, Now)!.State);
        Assert.Equal(new("unknown", null, reading.ReadAt, Now.AddHours(-1), Now.AddHours(-1), null, Today.AddDays(20)),
            new EndOfTermStored(reading, Now.AddHours(-1)).View(item, Now));
        Assert.Equal("unknown", new EndOfTermStored(reading).View(item, Now.AddHours(2))!.State);
        Assert.Equal(new("unknown", null, null, Now, Now, null, Today.AddDays(20)), new EndOfTermStored(FailedAt: Now).View(item, Now));
        Assert.Null(new EndOfTermStored().View(item, Now));

        item.CommitmentEndAt = End(21);
        Assert.Equal(new("unknown", null, reading.ReadAt, null, reading.ReadAt, null, Today.AddDays(21)), new EndOfTermStored(reading).View(item, Now));
        item.Status = "deleted";
        Assert.Null(new EndOfTermStored(reading).View(item, Now));
    }

    // The page takes the term from the inventory. A live answer is shown beside it only when it fits that term.
    [Theory]
    [InlineData("""{"commitmentEndDate":"2027-01-25","commitmentStartDate":null}""", 10, "unknown")]
    [InlineData("""{"commitmentEndDate":"2027-01-25","commitmentStartDate":"2027-02-01"}""", 10, "unknown")]
    [InlineData("{}", 10, "unknown")]
    [InlineData("""{"commitmentEndDate":"9999-12-31"}""", null, "unknown")]
    [InlineData(null, null, "cancel")]
    [InlineData("{}", null, "cancel")]
    public void A_live_answer_is_shown_without_an_inventory_term_only_when_none_is_named(string? payload, int? storedEnd, string state)
    {
        var item = Candidate(Customer(), 10).Subscription;
        item.RawPayload = payload;
        item.CommitmentEndAt = storedEnd is { } days ? SubscriptionDates.StoredEnd(payload, End(days)) : SubscriptionDates.StoredEnd(payload);
        var live = new SubscriptionDetails(null, new("cancel"), null, End(375));

        Assert.Equal(state, new EndOfTermStored().Displayed(item, live, Now, Now).State);
    }

    // The last day of a term is over at midnight in Vienna, which is 22:00 or 23:00 UTC, also next to a change of the clocks.
    [Theory]
    [InlineData("2027-01-15", "2027-01-15T23:00:00Z")]
    [InlineData("2027-03-27", "2027-03-27T23:00:00Z")]
    [InlineData("2027-03-28", "2027-03-28T22:00:00Z")]
    [InlineData("2027-10-30", "2027-10-30T22:00:00Z")]
    [InlineData("2027-10-31", "2027-10-31T23:00:00Z")]
    public void A_value_holds_until_48_hours_or_the_end_of_the_last_Vienna_day(string lastDay, string over)
    {
        var last = DateOnly.Parse(lastDay, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(over, CultureInfo.InvariantCulture);
        var item = Candidate(Customer()).Subscription;
        item.CommitmentEndAt = new(last.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var late = new EndOfTermStored(new EndOfTermReading("cancel", last, null, end.AddHours(-1)));
        Assert.Equal(end, late.Reading!.ExpiresAt);
        Assert.NotNull(late.Usable(item, end.AddTicks(-1)));
        Assert.Null(late.Usable(item, end));

        var early = new EndOfTermStored(new EndOfTermReading("cancel", last, null, end.AddHours(-72)));
        Assert.Equal(end.AddHours(-24), early.Reading!.ExpiresAt);
        Assert.NotNull(early.Usable(item, end.AddHours(-24).AddTicks(-1)));
        Assert.Null(early.Usable(item, end.AddHours(-24)));
    }

    [Fact]
    public void An_attempt_that_could_not_be_stored_hides_the_value_until_the_row_catches_up()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var reading = new EndOfTermReading("cancel", Today.AddDays(20), null, Now.AddHours(-3));
        void Keep(EndOfTermStored stored) => (item.EndOfTerm, item.EndOfTermReadAt) = (stored.ToJson(), stored.Reading?.ReadAt);
        Keep(new(reading));

        // A value that could not be saved: the older one is out of date, but nothing failed.
        EndOfTermUnsaved.Note(item.CustomerId, item.Id, Now.AddHours(-2), failed: false);
        var view = EndOfTermStored.Read(item).View(item, Now)!;
        Assert.Equal(("unknown", null, Now.AddHours(-2)), (view.State, view.FailedAt, view.AttemptedAt!.Value));

        // A later failure that could not be saved either.
        EndOfTermUnsaved.Note(item.CustomerId, item.Id, Now.AddHours(-1), failed: true);
        view = EndOfTermStored.Read(item).View(item, Now)!;
        Assert.Equal(("unknown", Now.AddHours(-1), Now.AddHours(-1)), (view.State, view.FailedAt!.Value, view.AttemptedAt!.Value));

        // The row has a newer read again, and the entry is gone for good.
        Keep(new(reading with { ReadAt = Now }));
        Assert.Equal("cancel", EndOfTermStored.Read(item).View(item, Now)!.State);
        Keep(new(reading));
        Assert.Equal("cancel", EndOfTermStored.Read(item).View(item, Now)!.State);

        // An entry is dropped once every value from before it has expired.
        EndOfTermUnsaved.Note(item.CustomerId, item.Id, Now.AddHours(-2), failed: true);
        EndOfTermUnsaved.Note(item.CustomerId, Guid.NewGuid(), Now.AddHours(47), failed: true);
        Assert.Equal("cancel", EndOfTermStored.Read(item).View(item, Now)!.State);
    }

    [Fact]
    public void Unknown_wins_on_equal_times_of_a_value_and_a_failure_also_below_a_microsecond()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var at = Now.AddHours(-1);
        var value = new EndOfTermReading("cancel", Today.AddDays(20), null, at);
        var live = new SubscriptionDetails(null, new("cancel"), null, End(20));

        Assert.Null(new EndOfTermStored(value, at).Usable(item, Now));
        Assert.Equal("unknown", new EndOfTermStored(value, at).View(item, Now)!.State);
        // A cached answer asked within the same microsecond as a stored failure, and the other way round.
        Assert.Equal("unknown", new EndOfTermStored(FailedAt: at).Displayed(item, live, at.AddTicks(5), Now).State);
        item.RawPayload = null;
        item.CommitmentEndAt = null;
        Assert.Equal("unknown", new EndOfTermStored(FailedAt: at).Displayed(item, live, at, Now).State);
    }

    [Fact]
    public void An_answer_without_an_instruction_wins_on_equal_times_in_either_order()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var read = new EndOfTermRead(item.CustomerId, "customer", item.Id, Guid.NewGuid(), Today.AddDays(20));
        var at = Now.AddHours(-1);
        var known = new EndOfTermReading("cancel", Today.AddDays(20), null, at);
        var unknown = known with { Action = "unknown" };

        foreach (var (first, second) in new[] { (known, unknown), (unknown, known) })
        {
            var stored = new EndOfTermStored(first);
            Assert.Equal("unknown", stored.Apply(new(read, EndOfTermResult.Read, at, second), Now).View(item, Now)!.State);
            Assert.Equal("unknown", stored.Displayed(item, new(null, new(second.Action), null, End(20)), at, Now).State);
        }
        // Two known answers of the same time: the stored one stays.
        Assert.Equal("cancel", new EndOfTermStored(known)
            .Apply(new(read, EndOfTermResult.Read, at, known with { Action = "renew" }), Now).View(item, Now)!.State);
    }

    [Fact]
    public void An_unsaved_failure_at_the_time_of_the_stored_value_is_unknown()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var at = Now.AddHours(-1);
        var value = new EndOfTermStored(new EndOfTermReading("cancel", Today.AddDays(20), null, at));
        (item.EndOfTerm, item.EndOfTermReadAt) = (value.ToJson(), at);

        EndOfTermUnsaved.Note(item.CustomerId, item.Id, at, failed: true);

        Assert.Equal("unknown", EndOfTermStored.Read(item).View(item, Now)!.State);
    }

    [Fact]
    public void An_unsaved_attempt_by_provider_ID_concerns_only_its_own_customer()
    {
        var item = Candidate(Customer(), 20).Subscription;
        var other = Candidate(Customer(), 20).Subscription;
        var provider = Guid.NewGuid();
        item.PartnerCenterSubscriptionId = other.PartnerCenterSubscriptionId = provider.ToString();
        var value = new EndOfTermStored(new EndOfTermReading("cancel", Today.AddDays(20), null, Now.AddHours(-2)));
        foreach (var row in new[] { item, other }) (row.EndOfTerm, row.EndOfTermReadAt) = (value.ToJson(), value.Reading!.ReadAt);

        EndOfTermUnsaved.Note(item.CustomerId, provider, Now.AddHours(-1), failed: true);

        Assert.Equal("unknown", EndOfTermStored.Read(item).View(item, Now)!.State);
        Assert.Equal("cancel", EndOfTermStored.Read(other).View(other, Now)!.State);
    }

    [Fact]
    public async Task Each_result_is_handed_over_before_the_next_read()
    {
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();
        var steps = new List<string>();
        var run = await Finish(EndOfTermReadRunner.RunAsync(Plan(clock, 3), (read, token) =>
        {
            steps.Add("read");
            if (steps.Count == 5) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Answer(read);
        }, clock, stop.Token, _ =>
        {
            steps.Add("keep");
            return Task.CompletedTask;
        }), clock);

        Assert.True(run.Cancelled);
        Assert.Equal(["read", "keep", "read", "keep", "read"], steps);
    }

    [Fact]
    public async Task Reads_are_spaced()
    {
        var clock = new ManualClock();
        var times = new List<DateTimeOffset>();
        var run = EndOfTermReadRunner.RunAsync(Plan(clock, 3), (read, _) =>
        {
            times.Add(clock.GetUtcNow());
            return Answer(read);
        }, clock, Token);

        Assert.Single(times);
        clock.Advance(EndOfTermReadRunner.Spacing - TimeSpan.FromMilliseconds(50));
        Assert.Single(times);

        var result = await Finish(run, clock);

        Assert.Equal(3, result.Results.Count);
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.True(pair.Second - pair.First >= EndOfTermReadRunner.Spacing));
        Assert.All(result.Results, r => Assert.Equal("renew", r.Reading!.Action));
        Assert.Null(result.RetryAt);
    }

    [Fact]
    public async Task A_throttle_stops_the_run_and_names_the_retry_time()
    {
        var clock = new ManualClock();
        var calls = 0;
        var result = await Finish(EndOfTermReadRunner.RunAsync(Plan(clock, 5), (read, _) => ++calls == 3
            ? throw new PartnerCenterApiException("busy", null, HttpStatusCode.TooManyRequests, "600")
            : Answer(read), clock, Token), clock);

        Assert.Equal(3, calls);
        Assert.Equal(2, result.Results.Count);
        Assert.InRange(result.RetryAt!.Value - clock.GetUtcNow(), TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
        Assert.False(result.Cancelled);
    }

    [Fact]
    public async Task A_throttled_sign_in_stops_the_run_too()
    {
        var clock = new ManualClock();
        var calls = 0;
        var result = await Finish(EndOfTermReadRunner.RunAsync(Plan(clock, 3), (_, _) =>
        {
            calls++;
            throw new PartnerCenterAuthorizationException("no", null, HttpStatusCode.TooManyRequests);
        }, clock, Token), clock);

        Assert.Equal(1, calls);
        Assert.Empty(result.Results);
        Assert.NotNull(result.RetryAt);
    }

    [Fact]
    public async Task Failed_reads_are_unknown_and_the_run_goes_on()
    {
        var clock = new ManualClock();
        var errors = new Exception[]
        {
            new PartnerCenterApiException("gone", "raw", HttpStatusCode.NotFound),
            new PartnerCenterApiException("renewing", "raw", HttpStatusCode.Conflict),
            new PartnerCenterAuthorizationException("no access", "raw", HttpStatusCode.Forbidden),
            new HttpRequestException("offline"),
            new System.Text.Json.JsonException("broken"),
            new TaskCanceledException("timeout"),
            new InvalidOperationException("odd")
        };
        var plan = Plan(clock, errors.Length + 2);
        var calls = 0;

        var result = await Finish(EndOfTermReadRunner.RunAsync(plan, (read, _) =>
        {
            var i = calls++;
            if (i < errors.Length) throw errors[i];
            // The last but one is no longer eligible.
            return i == errors.Length ? Task.FromResult<SubscriptionDetails?>(null) : Answer(read);
        }, clock, Token), clock);

        Assert.Equal(errors.Length + 1, result.Results.Count);
        Assert.Equal(EndOfTermResult.RenewalInProgress, result.Results[1].Result);
        Assert.Equal("Renewal is in progress. Check again tomorrow.", result.Results[1].Message);
        Assert.All(result.Results.Where((_, i) => i != 1).SkipLast(1), r =>
        {
            Assert.Equal(EndOfTermResult.Unknown, r.Result);
            Assert.Null(r.Reading);
        });
        Assert.Equal(EndOfTermResult.Read, result.Results[^1].Result);
        Assert.Equal(plan[^1], result.Results[^1].Read);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_keeps_finished_reads(bool duringTheRead)
    {
        var clock = new ManualClock();
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var run = EndOfTermReadRunner.RunAsync(Plan(clock, 4), (read, token) =>
        {
            if (++calls == 2 && duringTheRead) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Answer(read);
        }, clock, stop.Token);
        // Otherwise the cancellation arrives in the pause after the first read.
        if (!duringTheRead) stop.Cancel();

        var result = await Finish(run, clock);

        Assert.True(result.Cancelled);
        Assert.Single(result.Results);
        Assert.Equal(duringTheRead ? 2 : 1, calls);
    }

    [Fact]
    public async Task A_run_never_makes_more_than_50_reads()
    {
        var clock = new ManualClock();
        var calls = 0;
        await Finish(EndOfTermReadRunner.RunAsync(Plan(clock, 60), (read, _) =>
        {
            calls++;
            return Answer(read);
        }, clock, Token), clock);

        Assert.Equal(50, calls);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<EndOfTermRun> Finish(Task<EndOfTermRun> run, ManualClock clock)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!run.IsCompleted)
        {
            clock.Advance(EndOfTermReadRunner.Spacing);
            await Task.Delay(1, limit.Token);
        }
        return await run;
    }

    private static EndOfTermRead[] Plan(TimeProvider clock, int count)
    {
        var last = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(10);
        return Enumerable.Range(0, count)
            .Select(_ => new EndOfTermRead(Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(), Guid.NewGuid(), last))
            .ToArray();
    }

    private static Task<SubscriptionDetails?> Answer(EndOfTermRead read) =>
        Task.FromResult<SubscriptionDetails?>(new(null, new("renew"), null,
            new DateTimeOffset(read.LastDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));

    private static DateTimeOffset End(int days) =>
        new(Today.AddDays(days).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static Customer Customer() => new()
    {
        Id = Guid.NewGuid(), PartnerCenterId = Guid.NewGuid().ToString(), Status = "active",
        AllowedModules = ["licenses"], LicensesSyncEnabled = true
    };

    private static EndOfTermCandidate Candidate(Customer customer, int days = 30) => new(customer, new LicenseSubscription
    {
        Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(),
        Status = "active", CommitmentEndAt = End(days), LastSeenAt = Now.AddHours(-1)
    });

    private static EndOfTermCandidate Read(EndOfTermCandidate candidate, DateTimeOffset at) => candidate with
    {
        Stored = new(new("renew", DateOnly.FromDateTime(candidate.Subscription.CommitmentEndAt!.Value.UtcDateTime), null, at))
    };

    private static IReadOnlyList<EndOfTermRead> Choose(params EndOfTermCandidate[] candidates) =>
        EndOfTermReadPlan.Choose(candidates, Now);

    private static IEnumerable<Guid> Ids(params EndOfTermCandidate[] candidates) => candidates.Select(c => c.Subscription.Id);
}
