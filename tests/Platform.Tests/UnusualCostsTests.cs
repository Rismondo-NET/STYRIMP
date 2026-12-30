using Platform.API.Services.Billing;

namespace Platform.Tests;

public sealed class UnusualCostsTests
{
    private static readonly MonthlyValue Now = new(Guid.Empty, "subscription", new(2026, 2, 1), "EUR", 15, Coverage.Complete);
    private static MonthlyValue Earlier(int months, decimal value) => Now with { Month = Now.Month.AddMonths(-months), Value = value };

    [Theory]
    [InlineData(10, 15, true)]
    [InlineData(100, 110, false)]
    [InlineData(2, 4, false)]
    [InlineData(0, 5, true)]
    [InlineData(-20, -26, false)]
    [InlineData(10, 4, true)]
    public void Both_thresholds_apply_to_absolute_change_from_median(int baseline, int current, bool flag)
    {
        var result = UnusualCosts.Check(Now with { Value = current },
            [Earlier(1, baseline - 1), Earlier(3, baseline), Now, Earlier(2, 1000)], 5, 0.5m);
        Assert.Equal(flag ? ChangeStatus.Unusual : ChangeStatus.Normal, result.Status);
        Assert.Equal(baseline, result.Median);
        Assert.Equal(current - baseline, result.Delta);
        Assert.Contains("5 EUR", result.Reason);
        Assert.Contains("50.0%", result.Reason);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("gap")]
    [InlineData("partial")]
    [InlineData("currency")]
    [InlineData("duplicate")]
    [InlineData("tenant")]
    [InlineData("current")]
    public void Unreliable_months_cannot_produce_a_normal_result(string fault)
    {
        var current = fault == "current" ? Now with { Coverage = Coverage.Partial } : Now;
        var second = Earlier(2, 15);
        var history = new List<MonthlyValue> { Earlier(1, 15), Earlier(3, 15), Earlier(4, 15) };
        if (fault == "duplicate") history.Add(second);
        if (fault != "gap") history.Add(fault switch
        {
            "partial" => second with { Coverage = Coverage.Partial },
            "currency" => second with { Currency = "USD" },
            "tenant" => second with { Tenant = new Guid("00000000-0000-0000-0000-000000000002") },
            _ => second
        });
        if (fault == "new") current = current with { Subscription = "new" };
        Assert.Equal(ChangeStatus.NotEnoughData, UnusualCosts.Check(current, history, 5, 0.5m).Status);
    }

    [Fact]
    public void Seats_and_money_have_independent_history()
    {
        var seats = Now with { Currency = null };
        var history = Enumerable.Range(1, 3).Select(i => Earlier(i, 5) with { Currency = null });
        var result = UnusualCosts.Check(seats, history.Append(Earlier(1, 80)), 10, 1);
        Assert.Equal(ChangeStatus.Unusual, result.Status);
        Assert.Contains("seats", result.Reason);
    }
}
