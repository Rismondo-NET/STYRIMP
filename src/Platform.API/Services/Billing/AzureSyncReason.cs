namespace Platform.API.Services.Billing;

/// <summary>
/// Where one export stopped and why. The code is stored per period as "code" or "code:reason".
/// Only constants from this file are stored, logged and shown, never anything Microsoft sent.
/// </summary>
internal static class AzureSyncReason
{
    internal const string Unchanged = "Stored estimates are unchanged for the affected period.";

    private static readonly Dictionary<string, (string Stage, string Message)> Known = new(StringComparer.Ordinal)
    {
        ["export-link"] = ("request", "Microsoft accepted the request without a usable status address."),
        ["operation-answer"] = ("operation", "Microsoft's status answer could not be read."),
        ["manifest-link"] = ("manifest", "Microsoft finished the export without a usable link to its file list."),
        ["manifest-answer"] = ("manifest", "The file list of the export is incomplete or could not be read."),
        ["manifest-tenant"] = ("manifest", "The export belongs to a different partner tenant than the one in Settings."),
        ["manifest-format"] = ("manifest", "The export uses a file format that STYRIMP does not support."),
        ["manifest-files"] = ("manifest", "The file list has too many files, wrong names or a wrong count."),
        ["manifest-storage"] = ("manifest", "The download address is not a Microsoft storage address."),
        ["manifest-refused"] = ("manifest", "Microsoft refused access to the file list. Check the permission for STYRIMP - Partner Center."),
        ["manifest-expired"] = ("manifest", "The file list expired before it was read. The sync will request a new export."),
        ["download-refused"] = ("download", "Microsoft storage refused the download or its access expired. The sync will request a new export."),
        ["download-interrupted"] = ("download", "The download from Microsoft storage was interrupted. The sync will retry."),
        ["file-size"] = ("download", "A usage file has no size, is too large or arrived incomplete."),
        ["file-damaged"] = ("file", "A usage file is damaged."),
        ["file-limit"] = ("file", "The usage files are larger than STYRIMP accepts."),
        ["row-json"] = ("rows", "A usage line could not be read."),
        ["row-months"] = ("rows", "The export mixes several billing months."),
        ["row-invoice"] = ("rows", "The export contains usage that is already billed."),
        ["row-currency"] = ("rows", "The usage has a different currency than the partner billing currency.")
    };

    private static readonly string[] Fields =
        ["ChargeStartDate", "UsageDate", "BillingCurrency", "InvoiceNumber", "BillingPreTaxTotal", "CustomerId",
            "EntitlementId", "MeterCategory", "SkuName", "EntitlementDescription"];

    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
        { "permission", "signin", "currency", "rejected", "temporary", "expired", "failed", "storing", "invalid" };

    /// <summary>
    /// What the administrator can do. Category: "access", "unavailable", "verify", "local" or "unknown".
    /// Link: "app-registrations", "permission-guide", "region-settings" or "failure-guide", resolved by the console.
    /// </summary>
    internal sealed record Guidance(string Category, bool NeedsAction, string Step, string Link, string Retry);

    private const string Report = "Copy the support line below and send it to support.";

    internal static Guidance Guide(string problem)
    {
        var (_, reason, _) = Describe(problem);
        var code = Codes.Contains(Code(problem)) ? Code(problem) : "unknown";
        if (reason is "manifest-expired" or "download-refused" or "download-interrupted")
            return Wait("unavailable", "Microsoft storage or the file list did not answer in time.", "backoff");
        if (reason == "manifest-tenant")
            return new("verify", true, "Compare the partner tenant ID in the settings of STYRIMP - Partner Center with your partner tenant. STYRIMP cannot see which tenant created the export.", "app-registrations", "backoff");
        if (reason == "row-currency")
            return new("verify", true, "Compare the partner billing currency in Settings > Region with the currency in your Partner Center billing.", "region-settings", "backoff");
        return code switch
        {
            "permission" => new("access", true, "Open STYRIMP - Partner Center in App registrations. Check that the application permission PartnerBilling.Read.All is added and that a tenant administrator granted consent. STYRIMP cannot see which of the two Microsoft refused.", "permission-guide", "daily"),
            "signin" => new("access", true, "Open Settings > App registrations. Check the secret of STYRIMP - Partner Center, its expiry date and the tenant and client ID.", "app-registrations", "daily"),
            "rejected" => new("access", true, "Check the partner billing currency in Settings > Region. Ask the CSP administrator whether this partner account has Azure usage billing in the public cloud. STYRIMP cannot see which of them applies.", "region-settings", "backoff"),
            "currency" => new("verify", true, "Check the partner billing currency in Settings > Region, then choose Sync now.", "region-settings", "backoff"),
            "storing" => new("local", true, "Check the free disk space and the database of this installation, then choose Sync now.", "failure-guide", "backoff"),
            "temporary" => Wait("unavailable", "Microsoft billing did not answer, or asked STYRIMP to slow down.", "backoff"),
            "expired" or "failed" => Wait("unavailable", "Microsoft could not complete this export.", "backoff"),
            "invalid" when reason != null => new("verify", true, "Nothing in STYRIMP's settings needs a change. The whole period is refused so that no amount is lost silently. " + Report, "failure-guide", "backoff"),
            _ => new("unknown", true, "STYRIMP does not know the cause. " + Report, "failure-guide", "backoff")
        };
        static Guidance Wait(string category, string what, string retry) =>
            new(category, false, what + " No action is needed. If it stays for more than a day, copy the support line below and send it to support.", "failure-guide", retry);
    }

    /// <summary>
    /// One line for support. It holds only the version, constants of this file and numbers.
    /// Everything else is replaced, so nothing from Microsoft, a customer or a setting can enter it.
    /// </summary>
    internal static string Diagnostic(string? version, string period, string problem, DateTimeOffset? attempt, int failures)
    {
        var (stage, reason, _) = Describe(problem);
        var code = Codes.Contains(Code(problem)) ? Code(problem) : "unknown";
        if (code == "unknown") (stage, reason) = ("unknown", null);
        var when = attempt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return string.Join("; ", $"STYRIMP {(version != null && System.Text.RegularExpressions.Regex.IsMatch(version, @"\A[0-9A-Za-z][0-9A-Za-z.+-]{0,31}\z") ? version : "unknown")}",
            "azure-sync", "period=" + (period is "current" or "last" ? period : "unknown"), "stage=" + stage,
            "code=" + code + (reason == null ? "" : ":" + reason), "attempt=" + when,
            "failures=" + Math.Clamp(failures, 0, 100000).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Every fixed reason, for tests that cover each one.</summary>
    internal static IEnumerable<string> Reasons => Known.Keys.Concat(Fields.Select(x => "row-" + x));

    internal static string Code(string problem) => problem.Split(':', 2)[0];

    internal static (string Stage, string? Reason, string Message) Describe(string problem)
    {
        var parts = problem.Split(':', 2);
        if (parts.Length == 2)
        {
            if (Known.TryGetValue(parts[1], out var known)) return (known.Stage, parts[1], known.Message);
            var field = Fields.FirstOrDefault(x => parts[1] == "row-" + x);
            if (field != null) return ("rows", parts[1], $"A usage line has a missing or unusable {field} value.");
        }
        return parts[0] switch
        {
            "permission" => ("request", null, "Microsoft refused access to partner billing. Check the permission for STYRIMP - Partner Center."),
            "signin" => ("signin", null, "STYRIMP - Partner Center could not sign in. Check its credentials."),
            "currency" => ("storing", null, "Check the partner billing currency before syncing again."),
            "rejected" => ("request", null, "Microsoft did not accept the usage request. Check the partner billing currency and whether this partner account has Azure usage billing."),
            "temporary" => ("connection", null, "Microsoft billing is temporarily unavailable. The sync will retry."),
            "expired" => ("operation", null, "The export expired before it was complete. The sync will request a new one."),
            "failed" => ("operation", null, "Microsoft could not prepare the export. The sync will request a new one."),
            "storing" => ("storing", null, "STYRIMP could not save the usage. Check the free disk space and the database."),
            _ => ("unknown", null, "The usage export could not be verified.")
        };
    }
}
