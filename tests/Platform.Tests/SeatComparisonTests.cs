using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class SeatComparisonTests
{
    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly DateTimeOffset First = new(2027, 1, 31, 22, 59, 0, TimeSpan.Zero);
    private static readonly SeatSubscription Item = new(Customer, "sub", "A:001", "Office kit", 7, "active", "P1Y", false, false);

    private static SeatObservation Read(params SeatSubscription[] rows) => new(Customer, First, true, rows);
    private static SeatObservation Next(params SeatSubscription[] rows) => Read(rows) with { ReadAt = First.AddMinutes(1) };

    [Fact]
    public void Sums_across_terms_and_renames_without_merging_different_products()
    {
        var result = SeatComparison.Compare(Customer,
            Read(Item, Item with { SubscriptionId = "second", Term = "P1M", Quantity = 3, SkuKey = " a:1 " }),
            Next(Item with { Name = "Renamed", Status = " ACTIVE " }, Item with { SubscriptionId = "third", SkuKey = "B:001" }));
        Assert.Equal(2, result.Rows.Count);
        var row = result.Rows[0];
        Assert.Equal("Renamed", row.Name);
        Assert.Equal("A:001", row.SkuKey);
        Assert.Equal(10L, row.Before.Quantity);
        Assert.Equal(7L, row.After.Quantity);
        Assert.Equal(-3L, row.Delta);
        Assert.Equal(new SeatCount(SeatState.Absent, 0), result.Rows[1].Before);
        Assert.Equal(7L, result.Rows[1].Delta);
    }

    [Fact]
    public void Missing_or_partial_reads_never_prove_absence_or_a_total()
    {
        foreach (var before in new SeatObservation?[] { null, Read() with { Complete = false }, Read(Item) with { Complete = false } })
        {
            var result = SeatComparison.Compare(Customer, before, Next(Item));
            Assert.Equal(before?.Complete, result.Before?.Complete);
            var row = Assert.Single(result.Rows);
            Assert.Equal(new SeatCount(SeatState.Unknown, null), row.Before);
            Assert.Null(row.Delta);
        }
        var missing = SeatComparison.Compare(Customer, null, null);
        Assert.Null(missing.After);
        Assert.Empty(missing.Rows);
    }

    [Fact]
    public void One_null_poisons_only_its_own_sku_and_zero_is_distinct_from_absence()
    {
        var result = SeatComparison.Compare(Customer, Read(Item),
            Next(Item, Item with { SubscriptionId = "second", Quantity = null },
                Item with { SubscriptionId = "third", SkuKey = "B:002", Quantity = 0 }));
        Assert.Equal(new SeatCount(SeatState.Unknown, null), result.Rows[0].After);
        Assert.Null(result.Rows[0].Delta);
        Assert.Equal(new SeatCount(SeatState.Present, 0), result.Rows[1].After);
        Assert.Equal(0L, result.Rows[1].Delta);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("deleted")]
    [InlineData("expired")]
    [InlineData("not_returned")]
    [InlineData(null)]
    public void Only_active_seats_count(string? status)
    {
        var row = Assert.Single(SeatComparison.Compare(Customer, Read(Item), Next(Item with { Status = status })).Rows);
        Assert.Equal(new SeatCount(SeatState.Absent, 0), row.After);
        Assert.Equal(-7L, row.Delta);
    }

    [Fact]
    public void Excludes_plans_and_metered_usage_but_keeps_seated_Azure_products()
    {
        var result = SeatComparison.Compare(Customer, Read(), Next(
            Item with { Name = "Azure Active Directory Premium" },
            Item with { SubscriptionId = "plan", IsAzurePlan = true },
            Item with { SubscriptionId = "meter", IsUsageBased = true, Quantity = null }));
        Assert.Equal(7L, Assert.Single(result.Rows).Delta);
    }

    [Theory]
    [InlineData(1, 22)]
    [InlineData(7, 21)]
    public void Keeps_actual_read_times_and_uses_Vienna_months(int month, int hour)
    {
        var instant = new DateTimeOffset(2027, month, 31, hour, 59, 0, TimeSpan.Zero);
        var before = Read() with { ReadAt = instant };
        var after = Read() with { ReadAt = instant.AddMinutes(1) };
        var result = SeatComparison.Compare(Customer, before, after);
        Assert.Equal(instant, result.Before!.ReadAt);
        Assert.Equal(after.ReadAt, result.After!.ReadAt);
        Assert.Equal(new DateOnly(2027, month + 1, 1), result.After.Month);
        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, after, before));
        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, before, before));
    }

    [Fact]
    public void Rejects_foreign_reads_and_rows_even_when_partial_or_excluded()
    {
        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, Read() with { CustomerId = Other }, null));
        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, Read(Item),
            Next(Item with { CustomerId = Other, IsAzurePlan = true }) with { Complete = false }));
    }

    [Fact]
    public void Rejects_missing_and_repeated_ids_within_one_read()
    {

        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, Read(Item with { SubscriptionId = "" }), null));
        Assert.Throws<ArgumentException>(() => SeatComparison.Compare(Customer, null,
            Next(Item, Item with { SubscriptionId = " SUB ", SkuKey = "B:001", Status = "deleted" })));
    }

    [Fact]
    public void Unqualified_products_are_separate_unknowns_even_for_the_same_subscription()
    {
        var result = SeatComparison.Compare(Customer, Read(Item with { SkuKey = null }),
            Next(Item with { SkuKey = "001" }, Item with { SubscriptionId = "second", SkuKey = " " }));
        Assert.Equal(3, result.Rows.Count);
        Assert.All(result.Rows, row =>
        {
            Assert.Null(row.SkuKey);
            Assert.Equal("Unknown product", row.Name);
            Assert.Equal(SeatState.Unknown, row.Before.State);
            Assert.Equal(SeatState.Unknown, row.After.State);
            Assert.Null(row.Delta);
        });
    }

    [Fact]
    public void An_unidentified_product_prevents_claiming_absence_in_either_direction()
    {
        var unknown = Item with { SkuKey = null };
        var added = SeatComparison.Compare(Customer, Read(unknown), Next(Item)).Rows[0];
        var removed = SeatComparison.Compare(Customer, Read(Item), Next(unknown)).Rows[0];
        Assert.Equal(SeatState.Unknown, added.Before.State);
        Assert.Equal(SeatState.Unknown, removed.After.State);
        Assert.Null(added.Delta);
        Assert.Null(removed.Delta);
    }
}
