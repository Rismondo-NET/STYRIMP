using Platform.API.Services.Billing;
using Platform.Core.Entities;
using static Platform.API.Services.Billing.InvoiceReconciliation;
using static Platform.API.Services.Billing.Coverage;

namespace Platform.Tests;

public sealed class InvoiceReconciliationTests
{
    private static readonly ChargeKey Usage = new(new Guid("00000000-0000-0000-0000-000000000001"), "usage", "EUR");
    private static readonly ChargeKey License = Usage with
    {
        Subscription = "seats", License = new("PRODUCT", "1", "P1Y", "MONTHLY", "COMMERCIAL")
    };
    private static readonly HashSet<Guid> Known = [Usage.Tenant];
    private static readonly DateOnly Start = new(2026, 6, 18);
    private static PriceListItem Price(decimal price) => new()
    {
        Market = "AT", Currency = "EUR", ProductId = "PRODUCT", SkuId = "1", Segment = "COMMERCIAL",
        TermDuration = "P1Y", BillingPlan = "MONTHLY", UnitPrice = price, EffectiveStart = Start
    };

    [Theory]
    [InlineData(true, 10, 12, 11960)]
    [InlineData(false, 12, 8, -3760)]
    public void A_change_refunds_old_seats_and_rebills_through_the_inclusive_last_day(
        bool due, int opening, int changed, int cents)
    {
        var result = Seats(License, opening, Start, Start.AddDays(29), due, [new(Start.AddDays(2), changed)],
            Complete, "AT", Start, [Price(120.96m)], Complete);
        Assert.Equal(cents / 100m, result.Amount);
    }

    [Fact]
    public void Price_uses_locked_date_correct_market_term_plan_and_each_quantity_tier()
    {
        var low = Price(12);
        low.TierMax = 4;
        var high = Price(6);
        high.TierMin = 5;
        var later = Price(100);
        later.EffectiveStart = Start.AddDays(1);
        var other = Price(200);
        other.Market = "DE";
        var annual = Price(300);
        annual.BillingPlan = "ANNUAL";
        var cycle = Start.AddMonths(1);
        var result = Seats(License, 4, cycle, cycle.AddDays(29), true, [new(cycle.AddDays(15), 6)],
            Complete, "AT", Start, [low, high, later, other, annual], Complete);
        Assert.Equal(3.5m, result.Amount);
    }

    [Theory]
    [InlineData("inventory", "inventory is stale")]
    [InlineData("list", "list is partial")]
    [InlineData("tie", "unique price")]
    [InlineData("quantity", "opening quantity")]
    [InlineData("dates", "change dates")]
    public void Uncertain_inputs_never_yield_a_seat_estimate(string fault, string reason)
    {
        var result = Seats(License, fault == "quantity" ? null : 1, Start, Start.AddDays(29), true,
            fault == "dates" ? [new(Start.AddDays(30), 2)] : [], fault == "inventory" ? Stale : Complete,
            "AT", Start, fault == "tie" ? [Price(1), Price(2)] : [Price(1)], fault == "list" ? Partial : Complete);
        Assert.Null(result.Amount);
        Assert.Contains(reason, result.Problem);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(-3, false)]
    public void Tolerance_is_one_cent_per_signed_line_before_tax(int cents, bool match)
    {
        var invoice = new InvoiceSnapshot("invoice", 1, [new(Usage, 12, 3), new(Usage, -2, -1)]);
        var check = Assert.Single(Compare(invoice, Known, [AzureUsage(Usage, 10 - cents / 100m, Complete)]));
        Assert.Equal(match ? Comparison.Match : Comparison.Difference, check.Result);
        Assert.Equal(0.02m, check.Tolerance);
        Assert.Equal(10, check.Billed);
        Assert.Equal(2, check.Tax);
        Assert.Equal(cents / 100m, check.Delta);
    }

    [Fact]
    public void No_netting_across_currencies_tenants_or_subscriptions()
    {
        var usd = Usage with { Currency = "USD" };
        var unknown = Usage with { Tenant = Guid.Empty };
        var missing = Usage with { Subscription = "other" };
        var invoice = new InvoiceSnapshot("invoice", 1, [new(Usage, 3, 0), new(usd, 4, 0), new(unknown, 5, 0)]);
        var checks = Compare(invoice, Known, [new(Usage, 3), new(missing, 4)]).ToDictionary(c => c.Key);
        Assert.Equal(Comparison.Match, checks[Usage].Result);
        Assert.Equal(Comparison.CannotCheck, checks[usd].Result);
        Assert.Contains("Unknown customer", checks[unknown].Reason);
        Assert.Equal(Comparison.Difference, checks[missing].Result);
        Assert.Equal(-4, checks[missing].Delta);
    }

    [Fact]
    public void Unresolved_plan_cannot_create_a_false_missing_entitlement_difference()
    {
        var plan = Usage with { Subscription = "plan" };
        var invoice = new InvoiceSnapshot("invoice", 1, [new(plan, 3, 0, Mapped: false)]);
        var checks = Compare(invoice, Known, [AzureUsage(Usage, 3, Complete)]).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.All(checks, c => Assert.Equal(Comparison.CannotCheck, c.Result));
    }

    [Fact]
    public void Partial_export_does_not_turn_absence_into_zero()
    {
        var check = Assert.Single(Compare(new("invoice", 1, [], false), Known, [new(Usage, 4)]));
        Assert.Null(check.Billed);
        Assert.Null(check.Delta);
        Assert.Contains("verified import", check.Reason);
    }

    [Fact]
    public void Incomplete_usage_suppresses_even_an_exact_match()
    {
        var check = Assert.Single(Compare(new("invoice", 1, [new(Usage, 2, 0)]), Known, [AzureUsage(Usage, 2, Partial)]));
        Assert.Equal(Comparison.CannotCheck, check.Result);
        Assert.Contains("usage is partial", check.Reason);
    }

    [Fact]
    public void Reimport_preserves_identical_lines_but_does_not_stack_revisions()
    {
        var old = new InvoiceSnapshot("invoice", 1, [new(License, 10, 0)]);
        var amended = new InvoiceSnapshot("invoice", 2, [new(Usage, 5, 0), new(Usage, 5, 0)]);
        var invoice = Current([amended, amended with { Lines = [.. amended.Lines] }, old]);
        Assert.Equal(10, Assert.Single(Compare(invoice, Known, [new(Usage, 10)])).Billed);
        Assert.Throws<ArgumentException>(() => Current([amended, old with { Revision = 2 }]));
    }
}
