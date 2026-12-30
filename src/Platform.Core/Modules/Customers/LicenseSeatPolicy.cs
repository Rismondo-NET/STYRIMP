namespace Platform.Core.Modules.Customers;

public enum SeatAction { Assign, Remove }
public enum SeatVerdict { Unknown, Refused, Allowed }
public sealed record SeatScope(Guid CustomerId, Guid TenantId);
public sealed record SeatTarget(SeatScope Scope, Guid UserId, Guid SkuId, SeatAction Action);
public sealed record SeatRequest(Guid Id, SeatTarget Target);

// Each fact is one complete, scoped read. Never refresh a timestamp on cached data.
public sealed record SeatFact<T>(SeatTarget Target, DateTimeOffset ReadAt, T Value);
public sealed record SeatActor(SeatScope Scope, string Role, bool IsPartner);
public sealed record SeatUser(bool? Enabled, string? UserType, string? UsageLocation, bool? IsPartner);
public sealed record SeatAssignment(Guid SkuId, bool? FromGroup);
public sealed record SeatSku(int? Enabled, int? Suspended, int? Consumed, IReadOnlyList<Guid>? ServicePlans);
public sealed record SeatFacts(
    SeatFact<SeatActor>? Actor,
    SeatDirectoryRead Directory,
    SeatFact<IReadOnlyList<Guid>>? MatchingOpenRequestIds);

public sealed record SeatDecision(SeatRequest Request, DateTimeOffset CheckedAt, SeatVerdict Verdict,
    string Code, string Message, int? FreeSeats, IReadOnlyList<Guid> AffectedPlans);

public static class LicenseSeatPolicy
{
    public static SeatDecision Check(SeatRequest request, SeatFacts facts, DateTimeOffset now) =>
        Evaluate(request, facts, now, null);

    // Re-read every source after starting fulfilment, including the original requester's access.
    public static SeatDecision Recheck(SeatDecision approved, SeatFacts facts, DateTimeOffset startedAt, DateTimeOffset now) =>
        Evaluate(approved.Request, facts, now, (approved, startedAt));

    private static SeatDecision Evaluate(SeatRequest request, SeatFacts facts, DateTimeOffset now,
        (SeatDecision Decision, DateTimeOffset Start)? review)
    {
        var target = request.Target;
        var directory = facts.Directory;
        int? free = null;
        SeatDecision Refuse(string code, string message) =>
            new(request, now, SeatVerdict.Refused, code, message, free, []);
        SeatDecision Unknown(string code, string message) =>
            new(request, now, SeatVerdict.Unknown, code, message, free, []);

        if (request.Id == Guid.Empty || target.Scope.CustomerId == Guid.Empty || target.Scope.TenantId == Guid.Empty ||
            target.UserId == Guid.Empty || target.SkuId == Guid.Empty || !Enum.IsDefined(target.Action))
            return Refuse("invalid_request", "Select a customer, user, license and action.");
        if (review is { } prior && (prior.Decision.Verdict != SeatVerdict.Allowed || prior.Start <= prior.Decision.CheckedAt))
            return Refuse("invalid_review", "Obtain an allowed decision before fulfilment.");

        SeatDecision? Validate<T>(SeatFact<T>? fact)
        {
            if (fact is null || fact.Value is null || fact.ReadAt == default)
                return Unknown("missing_data", "Refresh the missing information before continuing.");
            if (fact.Target != target)
                return Refuse("target_mismatch", "The information belongs to a different request target.");
            if (fact.ReadAt > now || now - fact.ReadAt > TimeSpan.FromMinutes(5) ||
                (review is { } check && fact.ReadAt < check.Start))
                return Unknown("stale_data", "Read the information again before continuing.");
            return null;
        }

        if (directory.HasDirectoryRole?.Value is null)
            return Unknown("unknown_roles", "Verify directory roles before continuing.");
        if ((Validate(facts.Actor) ?? Validate(directory.User) ?? Validate(directory.HasDirectoryRole) ??
             Validate(directory.Assignments) ?? Validate(directory.Sku) ?? Validate(directory.HasPlanConflict) ??
             Validate(facts.MatchingOpenRequestIds)) is { } error)
            return error;

        var actor = facts.Actor!.Value;
        if (actor.Scope != target.Scope || actor.IsPartner || actor.Role != "Customer.SeatRequester")
            return Refuse("access_denied", "Only a seat requester for this customer can submit the request.");
        var user = directory.User!.Value;
        if (user.IsPartner == true || directory.HasDirectoryRole!.Value == true)
            return Refuse("protected_user", "Partner staff and directory administrators are protected.");
        if (user.Enabled is null || user.IsPartner is null || string.IsNullOrWhiteSpace(user.UserType))
            return Unknown("missing_data", "Refresh the user's account information.");
        if (target.Action == SeatAction.Assign && user.Enabled == false)
            return Refuse("disabled_user", "Select an enabled account.");
        if (user.UserType != "Member")
            return Refuse("non_member", "Select a member account instead of a guest or external account.");

        var sku = directory.Sku!.Value;
        var assignments = directory.Assignments!.Value;
        var open = facts.MatchingOpenRequestIds!.Value;
        if (sku.Enabled is not >= 0 || sku.Suspended is not >= 0 || sku.Consumed is not >= 0 ||
            sku.ServicePlans is not { Count: > 0 } plans || plans.Contains(Guid.Empty) ||
            assignments.Any(a => a.SkuId == Guid.Empty || a.FromGroup is null) || open.Contains(Guid.Empty))
            return Unknown("incomplete_inventory", "Refresh the license and request details.");

        // Enabled and suspended units are separate buckets. Only enabled units provide capacity.
        free = Math.Max(0, sku.Enabled.Value - sku.Consumed.Value);
        if (review is null && open.Contains(request.Id))
            return Refuse("duplicate_request", "This request is already open.");
        if (open.Any(id => id != request.Id))
            return Refuse("request_pending", "An identical request is already open.");
        if (review is not null && !open.Contains(request.Id))
            return Refuse("request_closed", "This request is no longer open.");

        var current = assignments.Where(a => a.SkuId == target.SkuId).ToArray();
        if (target.Action == SeatAction.Assign)
        {
            if (current.Length > 0)
                return Refuse("already_assigned", "This user already has the license.");
            if (free == 0)
                return Refuse("no_free_seat", "There is no free seat for this license.");
            if (string.IsNullOrWhiteSpace(user.UsageLocation))
                return Refuse("missing_location", "Set the user's usage location before assigning a license.");
        }
        else
        {
            if (current.Length == 0)
                return Refuse("not_assigned", "This user does not have the license.");
            if (current.Any(a => a.FromGroup == true))
                return Refuse("group_assignment", "Manage this license through the group that assigns it.");
            if (current.Length > 1)
                return Unknown("duplicate_assignment", "Verify the duplicate direct assignments.");
        }
        if (directory.HasPlanConflict!.Value == true)
            return Refuse("plan_conflict", "Resolve the service plan conflict before continuing.");

        var impact = plans.Distinct().Order().ToArray();
        if (review is { } previous && !previous.Decision.AffectedPlans.SequenceEqual(impact))
            return Refuse("decision_changed", "The service plans changed. Review the request again.");

        return new(request, now, SeatVerdict.Allowed, "allowed",
            target.Action == SeatAction.Assign ? "The existing seat can be assigned." : "The direct license can be removed.",
            free, Array.AsReadOnly(impact));
    }
}
