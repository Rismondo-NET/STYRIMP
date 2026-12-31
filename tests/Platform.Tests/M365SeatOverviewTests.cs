using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.M365;
using static Platform.Tests.FakeM365Directory;

namespace Platform.Tests;

public sealed class M365SeatOverviewTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Customer Customer = new() { Id = Guid.NewGuid(), TenantId = First };
    private static readonly AuthenticatedUserContext Admin = new() { IsPartnerUser = true, Roles = ["Partner.Admin"] };
    private static readonly M365Sku Sku = new(Product, "TEST", "Test seats", M365SkuStatus.Enabled, 5, 6, 7, 3)
    {
        AppliesTo = M365SkuTarget.User, LockedOut = 8, SubscriptionIds = ["sub-a", "sub-b"]
    };

    private sealed class Clock(int elapsed = 0) : TimeProvider
    {
        private int reads;
        public override DateTimeOffset GetUtcNow() => Now.AddMinutes(reads++ * elapsed);
    }

    private static FakeM365Provider Provider(M365Sku sku) => new FakeM365Provider().AddTenant(First).AddSku(First, sku);

    private static Task<SeatOverview> Read(FakeM365Provider provider, M365Read<SeatObservation>? purchased = null, int elapsed = 0)
        => new SeatOverviewService(provider, new Clock(elapsed)).ReadAsync(Admin, Customer, purchased, Token);

    private static M365Read<SeatObservation> Purchases(int age = 1, bool complete = true)
    {
        SeatSubscription Row(string id, int? count) => new(Customer.Id, id, "TEST:1", "Test seats", count, "active", "P1Y", false, false);
        return new(First, new(Customer.Id, Now.AddHours(-age), complete, [Row("sub-a", 1), Row("sub-b", 1)]));
    }

    [Theory]
    [InlineData(5, 3, 2)]
    [InlineData(5, 5, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(5, 6, null)]
    [InlineData(null, 3, null)]
    [InlineData(5, null, null)]
    [InlineData(-1, 0, null)]
    [InlineData(5, -1, null)]
    public async Task Only_confirmed_enabled_seats_can_be_not_assigned(int? enabled, int? assigned, int? expected)
    {
        var overview = await Read(Provider(Sku with { Enabled = enabled, Consumed = assigned }));
        Assert.Null(overview.Failure);
        Assert.Null(overview.Purchased);
        var row = Assert.Single(overview.Seats!);
        Assert.Equal(expected, row.NotAssigned);
        Assert.Equal(expected.HasValue, row.UnknownReason is null);
        Assert.Equal(enabled >= 0 ? enabled : null, row.Enabled);
        Assert.Equal(assigned >= 0 ? assigned : null, row.Assigned);
        Assert.Equal(6, row.Warning);
        Assert.Equal(7, row.Suspended);
        Assert.Equal(8, row.LockedOut);
        Assert.Equal(Now, row.ReadAt);
    }

    [Fact]
    public async Task The_preview_refuses_company_licenses_and_explains_contradictory_counts()
    {
        async Task<M365PreviewSnapshot> Preview(M365Sku sku)
        {
            var provider = Provider(sku).AddUser(First, new FakeUser(Guid.NewGuid(), "one@first.test"));
            return await new M365PreviewService(provider).PreviewAsync(
                new(Customer.Id, First, "assign_license", "one@first.test", Product), Token);
        }

        var company = await Preview(Sku with { AppliesTo = M365SkuTarget.Company });
        Assert.Equal("company_sku", Assert.Single(company.Refusals).Code);
        Assert.DoesNotContain("seats_free", company.Facts.Keys);
        var over = await Preview(Sku with { Consumed = 6 });
        Assert.False(over.Allowed);
        Assert.Contains("unknown", Assert.Single(over.Refusals).Message);
        Assert.Null(over.Impact);
    }

    [Theory]
    [InlineData(M365SkuStatus.Warning)]
    [InlineData(M365SkuStatus.Suspended)]
    [InlineData(M365SkuStatus.LockedOut)]
    [InlineData(M365SkuStatus.Unknown)]
    [InlineData(M365SkuStatus.Deleted)]
    public async Task An_inactive_sku_does_not_offer_seats(M365SkuStatus status)
    {
        var row = Assert.Single((await Read(Provider(Sku with { Status = status }))).Seats!);
        Assert.Null(row.NotAssigned);
        Assert.NotNull(row.UnknownReason);
    }

    [Fact]
    public async Task Even_matching_names_and_ids_do_not_link_purchases_to_directory_counts()
    {
        var overview = await Read(Provider(Sku with { IsTrial = true }), Purchases());
        var row = Assert.Single(overview.Seats!);
        Assert.True(row.IsTrial);
        Assert.Equal(new[] { "sub-a", "sub-b" }, row.SubscriptionIds);
        Assert.Equal(3, row.Assigned);
        Assert.Equal(2, row.NotAssigned);
        Assert.Equal(new int?[] { 1, 1 }, overview.Purchased!.Rows.Select(r => r.Quantity));
        Assert.Equal(Now.AddHours(-1), overview.Purchased.ReadAt);
    }

    [Fact]
    public async Task Company_and_unknown_targets_are_named_outside_the_counts()
    {
        var overview = await Read(Provider(Sku)
            .AddSku(First, Sku with { SkuId = Guid.NewGuid(), AppliesTo = M365SkuTarget.Company, DisplayName = "Company plan" })
            .AddSku(First, Sku with { SkuId = Guid.NewGuid(), AppliesTo = M365SkuTarget.Unknown, DisplayName = null }));
        Assert.Single(overview.Seats!);
        Assert.Equal(new[] { "Company plan", "TEST" }, overview.Excluded!.Select(s => s.Name));
    }

    [Theory]
    [InlineData(49, true)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task Stale_future_or_partial_purchases_are_unknown(int age, bool complete)
    {
        var overview = await Read(Provider(Sku), Purchases(age, complete));
        Assert.Null(overview.Purchased);
        Assert.Single(overview.Seats!);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(-1)]
    public async Task A_slow_read_or_clock_change_does_not_confirm_seats(int elapsed)
    {
        var overview = await Read(Provider(Sku), elapsed: elapsed);
        Assert.Equal("stale", overview.Failure?.Code);
        Assert.Null(overview.Seats);
    }

    [Theory]
    [InlineData(M365FaultKind.Throttled, "provider_throttled")]
    [InlineData(M365FaultKind.ConsentMissing, "consent_missing")]
    public async Task Failure_is_distinct_from_an_empty_tenant(M365FaultKind fault, string code)
    {
        var provider = new FakeM365Provider().AddTenant(First).ScriptFault(First, fault);
        var overview = await Read(provider, Purchases());
        Assert.Null(overview.Seats);
        Assert.NotNull(overview.Purchased);
        Assert.Equal(code, overview.Failure?.Code);
        Assert.Empty((await Read(provider)).Seats!);
        Assert.Null((await Read(provider.ScriptUnknown(First, FakeOperation.Skus))).Seats);
        Assert.Null((await Read(Provider(Sku).AddSku(First, Sku))).Seats);
    }

    [Fact]
    public async Task A_foreign_read_or_subscription_refuses_both_sets_of_figures()
    {
        var purchases = Purchases();
        var foreign = purchases.Value.Rows[0] with { CustomerId = Guid.NewGuid() };
        var provider = Provider(Sku);
        var results = new[]
        {
            await Read(provider, purchases with { TenantId = Second }),
            await Read(provider, purchases with { Value = purchases.Value with { Rows = [foreign] } }),
            await Read(provider.ScriptAnswersFrom(First, Second), purchases)
        };
        Assert.Single(provider.Calls);
        Assert.All(results, result =>
        {
            Assert.Equal("tenant_mismatch", result.Failure?.Code);
            Assert.Null(result.Seats);
            Assert.Null(result.Purchased);
        });
    }
}
