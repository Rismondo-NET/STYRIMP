namespace Platform.Core.Modules.M365;

public sealed record M365AssignmentSource(Guid UserId, Guid ProviderRequestId);

public sealed partial record M365PreviewRequest
{
    public M365AssignmentSource? AssignmentToUndo { get; init; }
}

public sealed partial class M365PreviewService
{
    internal IM365AssignmentHistory? AssignmentHistory { get; init; }

    private async Task RemoveLicenseAsync(Evaluation s, M365PreviewRequest request, string address)
    {
        if (request.SkuId is not { } sku || sku == Guid.Empty)
        {
            s.Refuse("sku_not_chosen", "Choose which Microsoft 365 license to remove.");
            return;
        }
        s.Facts["sku_id"] = sku.ToString("D");

        var id = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        if (id == Guid.Empty) { s.Unusable(); return; }
        if (id is not { } user)
        {
            s.Refuse("user_not_found", "This address is not a user of the customer's Microsoft 365 tenant.");
            return;
        }
        s.Facts["user_id"] = user.ToString("D");

        var assignments = await s.Read(t => provider.GetLicenseAssignmentsAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (assignments is null || assignments.Any(a => a.SkuId == Guid.Empty || a.AssignedByGroup == Guid.Empty))
        {
            s.Refuse("assignments_unknown", "Microsoft did not list the user's licenses.");
            return;
        }

        var direct = assignments.Count(a => a.SkuId == sku && a.Direct);
        if (direct > 1) { s.Unusable(); return; }
        var group = assignments.Any(a => a.SkuId == sku && !a.Direct);
        s.Facts["direct_assignment"] = Yes(direct == 1);
        s.Facts["group_assignment"] = Yes(group);
        if (direct == 0)
        {
            if (group) s.Refuse("assigned_by_group", "The user gets this license through a group. Review the group assignment in Microsoft 365.");
            else s.Refuse("not_assigned", "The user does not have this license.");
            return;
        }

        if (group && !assignments.Any(a => a.SkuId == sku && !a.Direct &&
            a is { State: "Active", Error: null or "" or "None" }))
        {
            s.Refuse("group_state_unknown", "Microsoft did not confirm an active group license. Check the group assignment before removal.");
            return;
        }

        // Bind approval to the original assignment. A later manual removal preview must not match this undo.
        if (request.AssignmentToUndo is { } source)
        {
            if (source.UserId != user || source.ProviderRequestId == Guid.Empty ||
                AssignmentHistory?.IsCurrentDirectAssignment(s.Tenant, user, sku, source.ProviderRequestId) != true)
            {
                s.Refuse("assignment_changed", "STYRIMP cannot confirm the original direct assignment. Review the license in Microsoft 365.");
                return;
            }
            s.Facts["assignment_receipt"] = source.ProviderRequestId.ToString("D");
        }

        s.Impact = $"Removes the direct license assignment from {address}. " +
            (group ? "The user keeps the license through a group. " : "The user may lose access to their mailbox and files. ") +
            "The number of purchased seats stays the same.";
    }
}
