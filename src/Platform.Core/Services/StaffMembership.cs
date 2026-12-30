namespace Platform.Core.Services;

public enum StaffStatus { Guest, Member, Unknown }

public static class StaffMembership
{
    public static StaffStatus Classify(IReadOnlyList<string> acct, IReadOnlyList<string> idp, string partnerTenantId)
    {
        if (acct.Contains("1")) return StaffStatus.Guest;
        foreach (var provider in idp)
        {
            if (!Uri.TryCreate(provider, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return StaffStatus.Guest;
            foreach (var segment in uri.AbsolutePath.Split('/'))
                if (Guid.TryParse(segment, out var tenant) &&
                    (!Guid.TryParse(partnerTenantId, out var partner) || tenant != partner))
                    return StaffStatus.Guest;
        }
        return acct is ["0"] ? StaffStatus.Member : StaffStatus.Unknown;
    }
}
