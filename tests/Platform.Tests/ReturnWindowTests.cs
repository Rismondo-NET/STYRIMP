using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class ReturnWindowTests
{
    private static DateTimeOffset At(string instant) => DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);
    private static ReturnWindowCandidate Unread(string id) => new(id, null);
    private static ReturnWindowCandidate Window(string id, DateTimeOffset until) => new(id, until);

    [Theory]
    [InlineData("2027-01-02T12:00:00Z", "2027-01-02T12:00:00Z", false)] // exactly at the deadline the window is closed
    [InlineData("2027-01-02T12:00:00Z", "2027-01-02T12:00:01Z", true)]
    [InlineData("2027-01-02T12:00:00Z", "2027-01-02T11:59:59Z", false)]
    public void A_window_is_open_until_the_deadline_itself(string now, string deadline, bool open) =>
        Assert.Equal(open, ReturnWindows.IsOpen(At(deadline), At(now)));

    [Fact]
    public void Missing_deadlines_are_never_open() => Assert.False(ReturnWindows.IsOpen(null, At("2027-01-02T12:00:00Z")));

    [Theory]
    [InlineData("2027-01-02T12:00:00Z", "2027-01-04T12:00:00Z", true)] // exactly 48 hours counts
    [InlineData("2027-01-02T12:00:00Z", "2027-01-04T12:00:01Z", false)]
    [InlineData("2027-01-02T12:00:00Z", "2027-01-02T12:00:01Z", true)]
    [InlineData("2027-01-02T12:00:00Z", "2027-01-02T12:00:00Z", false)]
    // 28.03.2027: Vienna moves from 02:00 to 03:00 at 01:00 UTC. The window is 48 hours of real time, whatever the wall clock says.
    [InlineData("2027-03-27T13:30:00Z", "2027-03-29T13:30:00Z", true)]
    [InlineData("2027-03-27T13:30:00Z", "2027-03-29T13:30:01Z", false)]
    [InlineData("2027-03-28T00:30:00Z", "2027-03-30T00:30:00Z", true)]
    // 31.10.2027: Vienna moves from 03:00 back to 02:00 at 01:00 UTC.
    [InlineData("2027-10-29T12:30:00Z", "2027-10-31T12:30:00Z", true)]
    [InlineData("2027-10-29T12:30:00Z", "2027-10-31T12:30:01Z", false)]
    [InlineData("2027-10-30T23:30:00Z", "2027-11-01T23:30:00Z", true)]
    // 23:30 UTC is already the next day in Vienna. It stays a UTC instant for the comparison.
    [InlineData("2027-06-14T23:30:00Z", "2027-06-16T23:30:00Z", true)]
    [InlineData("2027-06-14T22:29:00Z", "2027-06-16T23:30:00Z", false)]
    public void A_window_closes_soon_within_48_hours_of_real_time(string now, string deadline, bool soon) =>
        Assert.Equal(soon, ReturnWindows.ClosesSoon(At(deadline), At(now)));

    [Theory]
    [InlineData("2027-03-27T23:30:00Z", "2027-03-28T00:30:00+01:00")] // 23:30 UTC is 00:30 the next day in Vienna
    [InlineData("2027-03-28T23:30:00Z", "2027-03-29T01:30:00+02:00")] // after the clock change
    [InlineData("2027-10-30T23:30:00Z", "2027-10-31T01:30:00+02:00")]
    [InlineData("2027-10-31T23:30:00Z", "2027-11-01T00:30:00+01:00")]
    public void A_deadline_is_the_same_instant_in_every_offset(string utc, string local)
    {
        var payload = $$"""{"cancellationAllowedUntilDate":"{{local}}"}""";
        var read = SubscriptionDates.Read(payload).CancellationAllowedUntilDate;
        Assert.Equal(At(utc), read);
        Assert.Equal(TimeSpan.Zero, read!.Value.Offset);
    }

    [Theory]
    [InlineData("2027-01-04T12:00:00Z", true)]  // synced exactly 48 hours ago
    [InlineData("2027-01-04T11:59:59Z", false)]
    [InlineData("2027-01-06T12:00:00Z", true)]
    [InlineData("2027-01-06T12:00:01Z", false)] // from the future
    public void Freshness_follows_the_renewal_rule(string sync, bool fresh) =>
        Assert.Equal(fresh, ReturnWindows.Fresh(At(sync), At("2027-01-06T12:00:00Z")));

    [Fact]
    public void Never_synced_is_not_fresh() => Assert.False(ReturnWindows.Fresh(null, At("2027-01-06T12:00:00Z")));

    [Theory]
    [InlineData("active", true)]
    [InlineData(" Active ", true)]
    [InlineData("suspended", false)]
    [InlineData("deleted", false)]
    [InlineData("not_returned", false)]
    [InlineData("disabled", false)]
    [InlineData(null, false)]
    public void Only_active_subscriptions_count(string? status, bool counts) => Assert.Equal(counts, ReturnWindows.Counts(status));

    private static StoredReturnWindows Stored(DateTimeOffset sync, params ReturnWindowCandidate[] rows) => new(sync, rows);

    [Fact]
    public void Windows_are_listed_by_deadline_and_only_up_to_48_hours()
    {
        var now = At("2027-01-02T12:00:00Z");
        var summary = ReturnWindows.Summarize(true, Stored(now.AddHours(-1),
            Window("later", now.AddHours(30)), Window("soon", now.AddHours(2)), Window("edge", now.AddHours(48)),
            Window("far", now.AddHours(48).AddSeconds(1)), Window("closed", now), Window("past", now.AddHours(-3)),
            Window("tie-b", now.AddHours(30)), Window("tie-a", now.AddHours(30)), Unread("unread")), now);
        Assert.NotNull(summary);
        Assert.False(summary.SyncNeeded);
        Assert.Equal(["soon", "later", "tie-a", "tie-b", "edge"], summary.Closing.Select(w => w.Id));
        Assert.Equal(5, summary.Count);
        Assert.Equal(now.AddHours(-1), summary.SyncedAt);
    }

    [Fact]
    public void Old_data_keeps_recorded_deadlines_until_they_pass_but_a_future_sync_is_unchecked()
    {
        var now = At("2027-01-02T12:00:00Z");
        var summary = ReturnWindows.Summarize(true, Stored(now.AddHours(-49), Window("a", now.AddHours(1)), Window("b", now)), now);
        Assert.NotNull(summary);
        Assert.False(summary.SyncNeeded);
        Assert.Equal(1, summary.Count);
        Assert.Equal(now.AddHours(1), Assert.Single(summary.Closing).Until);
        Assert.Equal(now.AddHours(-49), summary.SyncedAt);
        // A sync from the future is not a sync.
        Assert.True(ReturnWindows.Summarize(true, Stored(now.AddMinutes(1), Unread("a")), now)!.SyncNeeded);
    }

    [Fact]
    public void Nothing_is_said_when_nothing_closes_soon_or_the_customer_is_not_checked()
    {
        var now = At("2027-01-02T12:00:00Z");
        Assert.Null(ReturnWindows.Summarize(true, null, now));
        Assert.Null(ReturnWindows.Summarize(true, Stored(now), now));
        Assert.Null(ReturnWindows.Summarize(true, Stored(now, Window("far", now.AddDays(5)), Window("past", now.AddHours(-1))), now));
        Assert.Null(ReturnWindows.Summarize(false, Stored(now, Window("soon", now.AddHours(2))), now));
        Assert.Null(ReturnWindows.Summarize(false, Stored(now.AddDays(-3), Unread("soon")), now));
    }

    [Theory]
    [InlineData("""{"cancellationAllowedUntilDate":"2027-01-03T10:00:00Z"}""", true)]
    [InlineData("""{"cancellationAllowedUntilDate":"2027-01-03"}""", false)]                // a day without a time is not a deadline
    [InlineData("""{"cancellationAllowedUntilDate":"9999-12-31T23:59:59Z"}""", false)]      // Microsoft's "no end" marker
    [InlineData("""{"cancellationAllowedUntilDate":"0001-01-01T00:00:00Z"}""", false)]
    [InlineData("""{"cancellationAllowedUntilDate":"soon"}""", false)]
    [InlineData("""{"cancellationAllowedUntilDate":null}""", false)]
    [InlineData("{}", false)]
    [InlineData("not json", false)]
    public void Only_a_complete_stored_deadline_is_read(string payload, bool known) =>
        Assert.Equal(known, SubscriptionDates.Read(payload).CancellationAllowedUntilDate != null);
}
