using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class SubscriptionDatesTests
{
    [Theory]
    [InlineData("2027-03-27T23:00:00Z", "2027-03-28")]
    [InlineData("2027-10-30T22:00:00Z", "2027-10-31")]
    public void Windows_include_the_last_Vienna_day_across_clock_changes(string instant, string day)
    {
        var today = SubscriptionDates.LocalDate(DateTimeOffset.Parse(instant));
        Assert.Equal(DateOnly.Parse(day), today);
        foreach (var window in new[] { 30, 60, 90 })
        {
            var dates = SubscriptionDates.Read(null, new DateTimeOffset(today.AddDays(window).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
            Assert.True(dates.Matches(window.ToString(), true, "P1Y", today));
            Assert.False(dates.Matches(window.ToString(), true, "P1Y", today.AddDays(-1)));
            Assert.False(SubscriptionDates.Read(null).Matches(window.ToString(), true, "P1Y", today));
            Assert.False(SubscriptionDates.Read(null, DateTimeOffset.MaxValue).Matches(window.ToString(), true, "P1Y", today));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"commitmentEndDate":"0001-01-01T00:00:00Z","commitmentEndDateTime":"0001-01-01T00:00:00Z","cancellationAllowedUntilDate":"0001-01-01T00:00:00Z"}""")]
    [InlineData("""{"cancellationAllowedUntilDate":"2027-01-01"}""")]
    [InlineData("""{"commitmentEndDate":7,"commitmentEndDateTime":true,"cancellationAllowedUntilDate":{}}""")]
    [InlineData("""{"commitmentEndDate":"invalid","cancellationAllowedUntilDate":"invalid"}""")]
    public void Missing_or_unreadable_dates_are_unknown(string? payload)
    {
        Assert.Equal(default, SubscriptionDates.Read(payload));
    }

    [Fact]
    public void Calendar_day_wins_over_last_utc_second_and_deadline_is_an_instant()
    {
        var dates = SubscriptionDates.Read("""
            {"commitmentEndDate":"2027-06-30","commitmentEndDateTime":"2027-06-30T23:59:59Z",
             "cancellationAllowedUntilDate":"2027-06-14T01:05:00+02:00"}
            """);
        Assert.Equal(new DateOnly(2027, 6, 30), SubscriptionDates.LocalDate(dates.TermEnd!.Value));
        Assert.Equal(new DateTimeOffset(2027, 6, 13, 23, 5, 0, TimeSpan.Zero), dates.CancellationAllowedUntilDate);
        Assert.Equal(TimeSpan.Zero, dates.CancellationAllowedUntilDate!.Value.Offset);
        Assert.Equal(dates.TermEnd, SubscriptionDates.Read("""{"commitmentEndDate":"2027-06-30T23:59:59Z"}""").TermEnd);
        var sentinel = SubscriptionDates.Read("""{"commitmentEndDateTime":"9999-12-10T00:00:00Z"}""", dates.TermEnd);
        Assert.True(sentinel.NoEndDate);
        Assert.Null(sentinel.TermEnd);
        Assert.True(SubscriptionDates.Read(null, DateTimeOffset.MaxValue).NoEndDate);
    }

    [Fact]
    public void Stored_end_keeps_the_sent_instant_and_reads_as_its_day()
    {
        var sent = new DateTimeOffset(2027, 6, 30, 23, 59, 59, TimeSpan.Zero);
        var stored = SubscriptionDates.StoredEnd("""{"commitmentEndDate":"2027-06-30T23:59:59Z"}""");
        Assert.Equal(sent, stored);
        Assert.Equal(sent, SubscriptionDates.StoredEnd("{}", stored));
        Assert.Equal(9999, SubscriptionDates.StoredEnd("""{"commitmentEndDate":"9999-12-10T00:00:00Z"}""")!.Value.Year);
        Assert.Null(SubscriptionDates.StoredEnd("{}", DateTimeOffset.MinValue));
        Assert.Equal(default, SubscriptionDates.Read("{}", DateTimeOffset.MinValue));
        Assert.Equal(new DateOnly(2027, 6, 30), SubscriptionDates.LocalDate(SubscriptionDates.Read("{}", stored).TermEnd!.Value));
    }

    [Theory]
    [InlineData("2027-12-31T23:59:59Z", 12, 31)]
    [InlineData("2027-01-30T22:59:59Z", 1, 30)]
    [InlineData("2027-01-30T23:59:59Z", 1, 30)]
    [InlineData("2027-06-30T00:00:00Z", 6, 30)]
    [InlineData("2027-06-30T23:59:59Z", 6, 30)]
    public void Instant_fallback_uses_the_inclusive_UTC_day(string instant, int month, int day)
    {
        var dates = SubscriptionDates.Read($$"""{"commitmentEndDateTime":"{{instant}}"}""");
        var end = new DateOnly(2027, month, day);
        Assert.Equal(end, SubscriptionDates.LocalDate(dates.TermEnd!.Value));
        Assert.True(dates.Matches("ending", false, "P1M", end));
        Assert.True(dates.Matches("renewing", true, "P12M", end.AddDays(-30)));
        Assert.False(dates.Matches("renewing", true, "P1Y", end.AddDays(-31)));
        Assert.False(dates.Matches("ending", false, null, end.AddDays(1)));
        Assert.False(dates.Matches("renewing", true, "P1M", end));
        Assert.False(dates.Matches("renewing", true, null, end));
        Assert.False(dates.Matches("ending", null, "P1Y", end));
    }
}
