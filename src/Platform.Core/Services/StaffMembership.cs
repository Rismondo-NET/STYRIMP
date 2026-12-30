namespace Platform.Core.Services;

public enum StaffMembershipClass { Unknown, Guest, Member }

public static class StaffMembership
{
    public static StaffMembershipClass Classify(IReadOnlyList<string> acct, IReadOnlyList<string> idp, string partnerTenantId)
    {
        if (acct.Contains("1")) return StaffMembershipClass.Guest;

        var configured = Guid.TryParse(partnerTenantId, out var partner) && partner != Guid.Empty;
        foreach (var provider in idp)
        {
            if (!Uri.TryCreate(provider, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || uri.Host.Length == 0)
                return StaffMembershipClass.Guest;

            foreach (var segment in uri.AbsolutePath.Split('/'))
                if (Guid.TryParse(segment, out var tenant) && tenant != partner)
                    return StaffMembershipClass.Guest;
        }

        return configured && idp.Count <= 1 && acct is ["0"] ? StaffMembershipClass.Member : StaffMembershipClass.Unknown;
    }
}
