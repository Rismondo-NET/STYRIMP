using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class LicenseSeatPolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly SeatScope Scope = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly SeatTarget Target = new(Scope, Guid.NewGuid(), Guid.NewGuid(), SeatAction.Assign);
    private static readonly SeatRequest Request = new(Guid.NewGuid(), Target);
    private static readonly Guid Plan = Guid.NewGuid();

    private static SeatFacts Facts(SeatTarget target, DateTimeOffset at, params SeatAssignment[] assignments) =>
        new(new(target, at, new(Scope, "Customer.SeatRequester", false)),
            new(new(target, at, new(true, "Member", "US", false)), new(target, at, false),
                new(target, at, assignments), new(target, at, new(5, 2, 4, [Plan])), new(target, at, false)),
            new(target, at, []));

    private static readonly SeatFacts Fresh = Facts(Target, Now);
    private static readonly SeatDirectoryRead Read = Fresh.Directory;

    private static void Expect(SeatDecision result, string reason, SeatVerdict verdict = SeatVerdict.Refused)
    {
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(reason, result.Code);
        Assert.NotEmpty(result.Message);
    }

    private static SeatDecision Check(SeatDirectoryRead directory) =>
        LicenseSeatPolicy.Check(Request, Fresh with { Directory = directory }, Now);

    [Fact]
    public void Only_enabled_units_count_and_impact_lists_the_plans_once()
    {
        var result = Check(Read with { Sku = new(Target, Now, new(5, 2, 4, [Plan, Plan])) });
        Expect(result, "allowed", SeatVerdict.Allowed);
        Assert.Equal(1, result.FreeSeats);
        Assert.Equal([Plan], result.AffectedPlans);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    public void Exhausted_capacity_stops_here(int consumed)
    {
        var result = Check(Read with { Sku = new(Target, Now, new(5, 2, consumed, [Plan])) });
        Expect(result, "no_free_seat");
        Assert.Equal(0, result.FreeSeats);
        Assert.Contains("no free seat", result.Message);
    }

    [Fact]
    public void Rejects_foreign_facts_and_actors()
    {
        foreach (var other in new[] { Scope with { CustomerId = Guid.NewGuid() }, Scope with { TenantId = Guid.NewGuid() } })
        {
            var foreign = Target with { Scope = other };
            Expect(Check(Read with { Sku = Read.Sku! with { Target = foreign } }), "target_mismatch");
            Expect(Check(Read with { User = Read.User! with { Target = foreign } }), "target_mismatch");
            Expect(LicenseSeatPolicy.Check(Request, Fresh with
            {
                Actor = new(Target, Now, new(other, "Customer.SeatRequester", false))
            }, Now), "access_denied");
        }
        Expect(Check(Read with { Assignments = new(Target with { UserId = Guid.NewGuid() }, Now, []) }), "target_mismatch");
    }

    [Theory]
    [InlineData("Customer.LicenseManager", false)]
    [InlineData("Customer.Admin", false)]
    [InlineData("Customer.SeatRequester", true)]
    public void Requires_explicit_customer_role(string role, bool partner) =>
        Expect(LicenseSeatPolicy.Check(Request, Fresh with { Actor = new(Target, Now, new(Scope, role, partner)) }, Now),
            "access_denied");

    [Theory]
    [InlineData(false, "Member", "US", false, "disabled_user")]
    [InlineData(true, "Guest", "US", false, "non_member")]
    [InlineData(true, "Member", null, false, "missing_location")]
    [InlineData(true, "Member", "US", true, "protected_user")]
    public void Checks_account(bool enabled, string type, string? location, bool partner, string reason) =>
        Expect(Check(Read with { User = new(Target, Now, new(enabled, type, location, partner)) }), reason);

    [Fact]
    public void Requires_complete_current_information()
    {
        Expect(Check(Read with { HasDirectoryRole = new(Target, Now, null) }), "unknown_roles", SeatVerdict.Unknown);
        Expect(Check(Read with { HasDirectoryRole = new(Target, Now, true) }), "protected_user");
        Expect(Check(Read with { HasPlanConflict = new(Target, Now, true) }), "plan_conflict");
        Expect(Check(Read with { HasPlanConflict = new(Target, Now, null) }), "missing_data", SeatVerdict.Unknown);
        Expect(Check(Read with { Assignments = null }), "missing_data", SeatVerdict.Unknown);
        Expect(Check(Read with { Sku = new(Target, Now, new(null, 0, 0, [Plan])) }), "incomplete_inventory", SeatVerdict.Unknown);
        Expect(Check(Read with { User = Read.User! with { ReadAt = Now.AddMinutes(-6) } }), "stale_data", SeatVerdict.Unknown);
        Expect(Check(Read with { Sku = Read.Sku! with { ReadAt = Now.AddSeconds(1) } }), "stale_data", SeatVerdict.Unknown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Existing_assignment_blocks_assignment(bool group) =>
        Expect(Check(Facts(Target, Now, new SeatAssignment(Target.SkuId, group)).Directory), "already_assigned");

    [Fact]
    public void Removal_requires_a_single_direct_assignment_even_when_full()
    {
        var target = Target with { Action = SeatAction.Remove };
        SeatDecision Remove(params SeatAssignment[] assignments) => RemoveFrom(true, assignments);
        SeatDecision RemoveFrom(bool enabled, params SeatAssignment[] assignments)
        {
            var facts = Facts(target, Now, assignments);
            return LicenseSeatPolicy.Check(Request with { Target = target }, facts with
            {
                Directory = facts.Directory with
                {
                    Sku = new(target, Now, new(5, 0, 5, [Plan])),
                    User = new(target, Now, new(enabled, "Member", null, false))
                }
            }, Now);
        }
        var direct = new SeatAssignment(target.SkuId, false);
        var group = direct with { FromGroup = true };
        Expect(Remove(), "not_assigned");
        Expect(Remove(group), "group_assignment");
        Expect(Remove(direct, group), "group_assignment");
        Expect(Remove(direct, direct), "duplicate_assignment", SeatVerdict.Unknown);
        Expect(Remove(direct), "allowed", SeatVerdict.Allowed);
        Expect(RemoveFrom(false, direct), "allowed", SeatVerdict.Allowed);
    }

    [Fact]
    public void Distinguishes_replay_from_another_open_request()
    {
        SeatDecision Submit(Guid id) =>
            LicenseSeatPolicy.Check(Request, Fresh with { MatchingOpenRequestIds = new(Target, Now, [id]) }, Now);
        Expect(Submit(Request.Id), "duplicate_request");
        Expect(Submit(Guid.NewGuid()), "request_pending");
    }

    [Fact]
    public void Fulfilment_requires_new_reads_and_an_unchanged_decision()
    {
        var approved = Check(Read);
        var start = Now.AddSeconds(1);
        var fresh = Facts(Target, start) with { MatchingOpenRequestIds = new(Target, start, [Request.Id]) };
        SeatDecision Review(SeatFacts facts) => LicenseSeatPolicy.Recheck(approved, facts, start, start);
        Expect(Review(fresh), "allowed", SeatVerdict.Allowed);
        Expect(Review(Fresh), "stale_data", SeatVerdict.Unknown);
        Expect(Review(Facts(Target, start)), "request_closed");
        Expect(Review(fresh with { Directory = fresh.Directory with { HasDirectoryRole = new(Target, start, true) } }),
            "protected_user");
        SeatDecision With(SeatSku sku) =>
            Review(fresh with { Directory = fresh.Directory with { Sku = new(Target, start, sku) } });
        Expect(With(new(6, 0, 4, [Plan])), "allowed", SeatVerdict.Allowed);
        Expect(With(new(5, 0, 5, [Plan])), "no_free_seat");
        Expect(With(new(5, 0, 4, [Guid.NewGuid()])), "decision_changed");
    }
}
