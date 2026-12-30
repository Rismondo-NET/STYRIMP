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
