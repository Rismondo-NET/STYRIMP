using System.Globalization;
using System.Text;
namespace Platform.Core.Modules.Customers;

public sealed record ChangeCheck(string Code, string Label);

public static class AccountRequestPolicy
{
    public static readonly string[] Kinds =
    [
        "assign_license", "remove_license", "create_user", "disable_user", "enable_user",
        "create_shared_mailbox", "add_mailbox_member", "remove_mailbox_member", "create_distribution_group",
        "add_group_member", "remove_group_member", "add_group_owner", "remove_group_owner"
    ];

    public static ChangeCheck[] Checklist(string kind)
    {
        if (!Kinds.Contains(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        List<ChangeCheck> checks = [new("tenant", "I verified the customer tenant and all target addresses in Microsoft 365.")];
        if (kind.StartsWith("create_", StringComparison.Ordinal))
            checks.Add(new("available", "The domain is verified and accepted, and the address is unused and not reserved."));
        if (kind is not ("create_user" or "create_shared_mailbox"))
        {
            checks.Add(new("unprotected", "No target is privileged, an emergency or partner account, or the last administrator."));
            checks.Add(new("cloud", "No target is synchronised from an on-premises directory."));
        }
        if (kind.Contains("mailbox", StringComparison.Ordinal))
        {
            checks.Add(new("blocked", "The shared mailbox has sign-in blocked. I checked the 50 GB limit (100 GB with Exchange Online Plan 2) and licensing for archive and hold."));
            if (kind != "create_shared_mailbox")
                checks.Add(new("delegate", kind == "add_mailbox_member"
                    ? "I verified the delegate and mailbox license. Only Full Access changed."
                    : "I verified the delegate. Only Full Access changed."));
        }
        if (kind.Contains("group", StringComparison.Ordinal))
            checks.Add(new("distribution", "I verified a static distribution group without security roles and an eligible recipient or owner."));
        switch (kind)
        {
            case "create_user": checks.Add(new("handover", "I arranged separate initial password handover without assigning or buying a license.")); break;
            case "assign_license": checks.Add(new("free_seat", "I verified usage location and an available seat before assignment. I did not buy a license.")); break;
            case "remove_license": checks.Add(new("direct", "I verified a direct assignment and reviewed the impact of removal.")); break;
            case "remove_group_owner": checks.Add(new("remaining_owner", "At least one other group owner remains.")); break;
            case "create_distribution_group": checks.Add(new("initial_owner", "I verified the initial internal owner.")); break;
        }
        checks.Add(new("verified", "I made the requested change manually and verified the result."));
        return checks.ToArray();
    }

    // Intentionally narrow subset shared by user principal names and Exchange addresses.
    public static bool ValidName(string? value) => value?.Trim().Length is > 0 and <= 120 && !value.EnumerateRunes().Any(r =>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

    public static bool ValidAddress(string? value)
    {
        if (value is null or { Length: > 113 } || value.Split('@') is not [var name, var domain]) return false;
        return name.Length is > 0 and <= 64 && name[0] != '.' && name[^1] != '.' && !name.Contains("..") &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
            domain.Length <= 48 && domain.Contains('.') && domain.Split('.').All(label =>
                label.Length > 0 && label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    public static bool Reserved(string value) => value.Split('@')[0].ToLowerInvariant() is
        "admin" or "administrator" or "postmaster" or "abuse" or "hostmaster" or "webmaster" or "root";
}
