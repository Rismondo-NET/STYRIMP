using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using static Platform.Core.Modules.Customers.RenewalRequestPolicy;

namespace Platform.Tests;

public sealed class RenewalRequestPolicyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2027-01-01T00:00:00Z");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-03-01T12:00:00Z");
    private static readonly DateOnly Target = new(2027, 3, 29);
    private static LicenseSubscription Subscription() => new()
    {
        CustomerId = Guid.NewGuid(), PartnerCenterSubscriptionId = "sample", Quantity = 10,
        Status = "active", AutoRenewEnabled = true, CommitmentEndAt = Now.AddMonths(1),
        RawPayload = """{"commitmentEndDateTime":"2027-03-28T23:59:59Z"}"""
    };
    private static readonly RenewalSnapshot Original = RenewalSnapshot.Capture(Subscription(), true, Start)!;

    [Fact]
    public void Only_confirmed_finite_new_commerce_terms_have_a_target()
    {
        Assert.Equal(Target, Original.RenewalDate);
        var item = Subscription();
        Assert.Null(RenewalSnapshot.Capture(null, true, Start));
        Assert.Null(RenewalSnapshot.Capture(item, false, Start));
        Assert.Null(RenewalSnapshot.Capture(item, true, null));
        item.AutoRenewEnabled = false;
        Assert.Null(RenewalSnapshot.Capture(item, true, Start));
        item.AutoRenewEnabled = true;
        foreach (var payload in new[] { null, "{}", "{", """{"commitmentEndDate":"9999-12-31"}""",
            """{"commitmentEndDate":"0001-01-01"}""", """{"billingType":"usage","commitmentEndDate":"2027-03-28"}""" })
        {
            item.RawPayload = payload;
            Assert.Null(RenewalSnapshot.Capture(item, true, Start));
        }
    }

    [Theory]
    [InlineData("change_quantity", 12, null, true)]
    [InlineData("change_quantity", null, 2, true)]
    [InlineData("change_quantity", 8, null, false)]
    [InlineData("change_quantity", null, -2, false)]
    [InlineData("cancel", null, null, false)]
    public void Only_increases_are_available_now(string action, int? total, int? delta, bool allowedNow)
    {
        void Check(DateOnly? date) => Validate(action, total, delta, 10, date, Original, Now, false);
        Check(Target);
        if (allowedNow) Check(null);
        else Assert.Throws<LicenseRequestRejectedException>(() => Check(null));
    }

    [Theory]
    [InlineData("change_quantity", "pending_approval")]
    [InlineData("cancel", "approved")]
    [InlineData("suspend", "renewal_pending")]
    [InlineData("change_quantity", "renewal_scheduled")]
    [InlineData("cancel", "renewal_review")]
    public void Conflicts_include_immediate_and_renewal_requests_only_in_scope(string action, string status)
    {
        var item = Subscription();
        var request = new LicenseCommerceAction
        {
            CustomerId = item.CustomerId, PartnerCenterSubscriptionId = "SAMPLE", ActionType = action, Status = status
        };
        Assert.True(HasConflict(item, [request]));
    }

    [Fact]
    public void Other_customers_subscriptions_and_closed_requests_do_not_block()
    {
        var item = Subscription();
        var request = new LicenseCommerceAction
        {
            CustomerId = Guid.NewGuid(), PartnerCenterSubscriptionId = "sample", ActionType = "cancel", Status = "approved"
        };
        Assert.False(HasConflict(item, [request]));
        request.CustomerId = item.CustomerId;
        request.PartnerCenterSubscriptionId = "other";
        Assert.False(HasConflict(item, [request]));
        request.PartnerCenterSubscriptionId = "sample";
        foreach (var closed in new[] { "executed", "cancelled", "rejected", "failed" })
        {
            request.Status = closed;
            Assert.False(HasConflict(item, [request]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_request_prevents_both_timings(bool atRenewal)
    {
        var error = Assert.Throws<LicenseRequestRejectedException>(() =>
            Validate("change_quantity", 12, null, 10, atRenewal ? Target : null, Original, Now, true));
        Assert.Contains("open request", error.Message);
    }

    [Fact]
    public void Reject_unconfirmed_or_invalid_changes()
    {
        void Reject(int? total, int? delta, DateOnly date, RenewalSnapshot? fresh, DateTimeOffset now) =>
            Assert.Throws<LicenseRequestRejectedException>(() => Validate("change_quantity", total, delta, 10, date, fresh, now, false));
        Reject(9, null, Target, null, Now);
        Reject(9, null, Target.AddDays(1), Original, Now);
        Reject(9, null, Target, Original with { Seats = 11 }, Now);
        Reject(9, null, Target, Original, Now.AddDays(28));
        Reject(null, -10, Target, Original, Now);
        Reject(null, int.MaxValue, Target, Original, Now);
        Reject(10, null, Target, Original, Now);
        Reject(9, -1, Target, Original, Now);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("not_returned")]
    [InlineData("deleted")]
    public void Inactive_subscriptions_have_no_target(string status)
    {
        var item = Subscription();
        item.Status = status;
        Assert.Null(RenewalSnapshot.Capture(item, true, Start));
    }

    [Fact]
    public void Drift_requires_review_before_and_after_approval()
    {
        foreach (var fresh in new RenewalSnapshot?[] { null, Original with { Seats = 9 },
            Original with { CommitmentStart = Start.AddDays(5) }, Original with { RenewalDate = Target.AddDays(1) },
            Original with { CustomerId = Guid.NewGuid() }, Original with { SubscriptionId = "another" } })
        foreach (var phase in new[] { "renewal_pending", "renewal_scheduled" })
            Assert.Equal(RenewalState.NeedsReview, State(Original, fresh, phase, Now));
        Assert.Equal(RenewalState.NeedsReview, State(Original, Original, "renewal_review", Now));
    }

    [Theory]
    [InlineData("2027-03-21T22:59:59Z", RenewalState.Scheduled, null)]
    [InlineData("2027-03-21T23:00:00Z", RenewalState.DueSoon, RenewalReminder.DueSoon)]
    [InlineData("2027-03-27T23:00:00Z", RenewalState.DueSoon, RenewalReminder.LastTermDay)]
    [InlineData("2027-03-28T22:00:00Z", RenewalState.Due, RenewalReminder.Due)]
    [InlineData("2027-03-29T22:00:00Z", RenewalState.NeedsReview, RenewalReminder.NeedsReview)]
    public void Catch_up_only_the_current_stage_once(string instant, RenewalState state, RenewalReminder? expected)
    {
        var now = DateTimeOffset.Parse(instant);
        Assert.Equal(state, State(Original, Original, "renewal_scheduled", now));
        foreach (var phase in new[] { "renewal_pending", "renewal_scheduled" })
        {
            var queued = new HashSet<RenewalReminder>();
            Assert.Null(Reminder(Original, Original, phase, now, false, queued));
            Assert.Equal(expected, Reminder(Original, Original, phase, now, true, queued));
            if (expected.HasValue) queued.Add(expected.Value);
            Assert.Null(Reminder(Original, Original, phase, now, true, queued));
        }
    }

    [Fact]
    public void Autumn_clock_change_gives_the_last_day_25_hours()
    {
        var term = Original with { RenewalDate = new(2027, 11, 1) };
        var first = DateTimeOffset.Parse("2027-10-30T22:00:00Z");
        var queued = new HashSet<RenewalReminder> { RenewalReminder.DueSoon };
        Assert.Equal(RenewalState.WaitingForApproval, State(term, term, "renewal_pending", first));
        Assert.Equal(RenewalReminder.LastTermDay, Reminder(term, term, "renewal_pending", first, true, queued));
        queued.Add(RenewalReminder.LastTermDay);
        Assert.Null(Reminder(term, term, "renewal_scheduled", first.AddHours(24), true, queued));
        Assert.Equal(RenewalReminder.Due, Reminder(term, term, "renewal_scheduled", first.AddHours(25), true, queued));
        Assert.Equal(RenewalReminder.NeedsReview, Reminder(term, null, "renewal_scheduled", first, true, queued));
    }

    [Theory]
    [InlineData("executed", RenewalState.CompletedByPerson)]
    [InlineData("cancelled", RenewalState.Cancelled)]
    [InlineData("rejected", RenewalState.Cancelled)]
    public void Closed_requests_stay_closed_without_inventory(string status, RenewalState expected)
    {
        Assert.Equal(expected, State(Original, null, status, Now));
        Assert.Null(Reminder(Original, null, status, Now, true, new HashSet<RenewalReminder>()));
    }
}
