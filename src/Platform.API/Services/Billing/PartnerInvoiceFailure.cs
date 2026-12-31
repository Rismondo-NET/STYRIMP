using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Platform.API.Services.Billing;

// Only fixed codes cross the boundary to storage, audit, logs and the console. Read old
// single-code rows too. Never use a field name taken from an answer or an exception.
internal sealed record PartnerInvoiceFailure(string Problem, string Stage, string Reason, string Message, string NextStep)
{
    internal string Stored => Problem == Reason ? Problem : Problem + ":" + Reason;
    internal string Diagnostic => $"STYRIMP partner-invoice stage={Stage} code={Stored}";

    private const string Report = "Copy the support line and send it to support.";
    private const string Compare = "Check the reconciliation file in Partner Center. If the problem persists, send the support line.";
    private const string Wait = "Wait for the next attempt. If the problem persists, send the support line.";
    private const string Slow = "Check how fast this server downloads from Microsoft storage and whether a proxy or firewall slows HTTPS down. The running export tries again by itself once the connection is better. Check now is for after it has finished or expired.";
    private const string Storage = "Check free disk space and the database, then choose Check now.";

    private static readonly Dictionary<string, (string Stage, string Message, string Step)> Known = new()
    {
        ["list"] = ("list", "The invoice list could not be read.", "Try again or enter an invoice number and date."),
        ["incomplete"] = ("list", "The list includes documents that STYRIMP could not import.", "Compare the list with Partner Center and check Activity."),
        ["signin"] = ("signin", "STYRIMP could not sign in to Microsoft.", "Check the integration app and its secret in Settings > App registrations."),
        ["signin-answer"] = ("signin", "STYRIMP could not read the Microsoft sign-in response.", Wait),
        ["permission"] = ("request", "Microsoft refused access to partner billing.", "Check the integration app and billing permission, then try again."),
        ["rejected"] = ("request", "Microsoft did not accept the invoice request.", "Check that the invoice is available in Partner Center."),
        ["temporary"] = ("connection", "Microsoft billing is temporarily unavailable.", Wait),
        ["expired"] = ("operation", "The export expired or is no longer available.", Wait),
        ["failed"] = ("operation", "Microsoft could not prepare the invoice export.", Wait),
        ["invoice-throttled"] = ("operation", "Microsoft asked STYRIMP to slow down.", Wait),
        ["no-data"] = ("operation", "Microsoft reported no data for this invoice.", Compare),
        ["manifest-missing"] = ("manifest", "Microsoft finished the export without a file list or a link to one.", Wait),
        ["file-size"] = ("download", "An invoice file is too large or arrived incomplete.", Wait),
        ["file-damaged"] = ("file", "An invoice file could not be decompressed or failed its integrity check.", Wait),
        ["file-limit"] = ("file", "An invoice file exceeds the size or line limit.", Report),
        ["no-files"] = ("manifest", "The export lists no invoice files.", Compare),
        ["file-empty"] = ("file", "An invoice file contains no lines.", Compare),
        ["row-json"] = ("rows", "An invoice line could not be read as a single JSON object.", Report),
        ["row-amounts"] = ("rows", "A line’s subtotal and tax do not add up to its total within the allowed difference.", Compare),
        ["charge-period"] = ("rows", "A charge starts after its end date.", Compare),
        ["subscription-period"] = ("rows", "A subscription starts after its end date.", Compare),
        ["invoice-old"] = ("invoice", "The invoice is outside the 24 months STYRIMP keeps.", "Check the issue date in Partner Center."),
        ["replacement"] = ("invoice", "The replacement would lose verification, change the date or currency, or remove lines.", Compare),
        ["storage"] = ("storing", "STYRIMP could not read or save invoice data locally.", Storage),
        ["tenant-duplicate"] = ("storing", "Several local customers have the same tenant ID.", "Check the customer records before importing again."),
        ["connection"] = ("connection", "The connection to Microsoft billing was interrupted.", Wait),
        ["unexpected"] = ("unknown", "STYRIMP encountered an unexpected error during import.", Report),
        ["unknown"] = ("unknown", "No further details are available for this failure.", "Check the next import in Activity.")
    };

    private static readonly string[] Fields =
    [
        "InvoiceNumber", "PartnerId", "CustomerId", "Currency", "PricingCurrency", "ChargeType", "SubscriptionId",
        "ProductId", "SkuId", "ProductName", "SkuName", "Quantity", "BillableQuantity", "EffectiveUnitPrice",
        "Subtotal", "TaxTotal", "Total", "ChargeStartDate", "ChargeEndDate", "SubscriptionStartDate",
        "SubscriptionEndDate", "OrderDate", "TermAndBillingCycle", "BillingFrequency", "CreditReasonCode", "PCToBCExchangeRate"
    ];

    internal static PartnerInvoiceFailure From(Exception error, bool list)
    {
        if (list) return Read("list");
        if (error is SyncProblem problem) return Read(problem.Code + ":" + problem.Reason);
        return Read("invalid:" + (error switch
        {
            InvalidDataException => "file-damaged",
            HttpRequestException or HttpIOException or OperationCanceledException => "connection",
            DbException or DbUpdateException or IOException or UnauthorizedAccessException or { InnerException: DbException } => "storage",
            _ => "unexpected"
        }));
    }

    internal static PartnerInvoiceFailure Read(string stored)
    {
        var parts = stored.Split(':', 2);
        var code = parts[0] switch
        {
            "list" or "incomplete" or "signin" or "permission" or "rejected" or "temporary" or "expired" or "failed" or "invalid" => parts[0],
            _ => "invalid"
        };
        var reason = parts.Length == 2 && parts[0] == code ? parts[1] : "";
        if (reason.StartsWith("manifest-", StringComparison.Ordinal) || reason.StartsWith("download-", StringComparison.Ordinal) ||
            reason is "operation-answer" or "export-link")
        {
            var shared = AzureSyncReason.Describe(code + ":" + reason);
            if (shared.Reason != null)
                return new(code, shared.Stage, shared.Reason, shared.Message, shared.Reason == "download-too-slow" ? Slow : code is "temporary" or "expired" ? Wait : Report);
        }
        var detail = reason.Split('.');
        if (detail is [var category, var field] && Fields.Contains(field))
        {
            var message = category switch
            {
                "identity" => $"An invoice line has a missing, invalid or mismatched {field}.",
                "currency" => $"An invoice line has a missing or invalid {field}.",
                "currency-mismatch" => "A line’s billing currency differs from the invoice currency.",
                "amount" => $"An invoice line has a missing or unsupported number in {field}.",
                "date" => $"An invoice line has an unreadable date in {field}.",
                "text" => $"An invoice line has missing or unsupported text in {field}.",
                "type" => $"An invoice line has an unexpected type of value in {field}.",
                _ => null
            };
            if (message != null) return new(code, "rows", reason, message, Compare);
        }
        if (detail is ["invoice-total", "small" or "medium" or "large", "one" or "several"])
        {
            var size = detail[1] switch { "small" => "up to 0.05", "medium" => "over 0.05 and up to 1", _ => "over 1" };
            var lines = detail[2] == "one" ? "one line" : "several lines";
            return new(code, "invoice", reason, $"Neither the total nor the subtotal matches Microsoft’s listed amount. The closer sum differs by {size} in the invoice currency ({lines}).", Compare);
        }
        if (!Known.ContainsKey(reason)) reason = code == "invalid" ? (stored == "invalid" ? "unknown" : "unexpected") : code;
        var (stage, text, step) = Known[reason];
        return new(code, stage, reason, text, step);
    }
}
