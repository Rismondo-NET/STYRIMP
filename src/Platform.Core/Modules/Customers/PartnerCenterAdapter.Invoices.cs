using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Core.Modules.Customers;

public enum InvoiceKind { Billable, Legacy, Void, Unknown }

public sealed record InvoiceHeader(string Number, DateOnly Date, string Currency, decimal Total, InvoiceKind Kind, string? Voids)
{
    // Decimal.TryParse may silently round. Ignore trailing zeros, reject any loss of significant digits.
    public static decimal NumberValue(string text)
    {
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) throw new FormatException();
        var parts = text.TrimStart('+', '-').Split('e', 'E');
        var digits = parts[0].Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return 0;
        var exponent = parts.Length == 1 ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture);
        var scale = parts[0].Contains('.') ? parts[0].Split('.')[1].Length : 0;
        if (digits.TrimEnd('0').Length > 28 || (long)scale - exponent - (digits.Length - digits.TrimEnd('0').Length) > 28)
            throw new FormatException();
        return value;
    }

    public static bool Valid(string number) => Regex.IsMatch(number, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,79}\z");
}

public sealed partial class PartnerCenterAdapter
{
    public async Task<IReadOnlyCollection<InvoiceHeader>> GetInvoicesAsync(CancellationToken token = default)
    {
        static PartnerCenterApiException Invalid() => new("The invoice list is incomplete. Try again later.", null);
        var invoices = new Dictionary<string, InvoiceHeader>(StringComparer.OrdinalIgnoreCase);
        // totalCount describes the outer collection only. An amendment can also appear on its own page.
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Read(JsonElement item)
        {
            string Text(string key) => item.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
            var number = Text("id");
            if (!DateOnly.TryParseExact(Text("invoiceDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                date = DateOnly.FromDateTime(item.GetProperty("invoiceDate").GetDateTimeOffset().UtcDateTime);
            // Microsoft's reference and its samples spell these values differently ("Credit Note", "credit_note").
            string Word(string key) => Text(key).Replace(" ", "").Replace("_", "").ToLowerInvariant();
            var kind = (Word("documentType"), Word("invoiceType")) switch
            {
                ("voidnote", _) => InvoiceKind.Void,
                ("invoice" or "creditnote" or "adjustmentnote", "recurring") => InvoiceKind.Legacy,
                ("invoice" or "creditnote" or "adjustmentnote", "onetime") => InvoiceKind.Billable,
                _ => InvoiceKind.Unknown
            };
            var currency = Text("currencyCode");
            var amount = kind == InvoiceKind.Billable ? InvoiceHeader.NumberValue(item.GetProperty("totalCharges").GetRawText()) : 0;
            var target = kind == InvoiceKind.Void && Text("amendsOf") is { Length: > 0 } id ? id : null;
            if (!InvoiceHeader.Valid(number) || target != null && !InvoiceHeader.Valid(target) ||
                kind == InvoiceKind.Billable && !Regex.IsMatch(currency, @"\A[A-Z]{3}\z")) throw Invalid();
            var header = new InvoiceHeader(number, date, currency, amount, kind, target);
            if (!invoices.TryAdd(number, header) && invoices[number] != header) throw Invalid();
            if (item.TryGetProperty("amendments", out var notes) && notes.ValueKind != JsonValueKind.Null)
                foreach (var note in notes.EnumerateArray()) Read(note);
        }
        var pages = new HashSet<(string Path, string? Token)>();
        (string Path, string? Token)? page = ("/invoices", null);
        int? total = null;
        while (page is { } current)
        {
            if (!pages.Add(current) || pages.Count > 100) throw Invalid();
            var response = await SendGetAsync(current.Path, current.Token, cancellationToken: token, maxAttempts: 1);
            using var doc = JsonDocument.Parse(response.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            var count = root.GetProperty("totalCount").GetInt32();
            var items = root.GetProperty("items");
            var length = items.GetArrayLength();
            if (response.StatusCode != HttpStatusCode.OK || count < length || length == 0 && pages.Count > 1) throw Invalid();
            if (count != length && (total ??= count) != count) throw Invalid();
            foreach (var item in items.EnumerateArray())
            {
                if (!roots.Add(item.GetProperty("id").GetString() ?? "")) throw Invalid();
                Read(item);
            }
            page = NextPage("/invoices", root, response.ContinuationToken, Invalid);
            if (page != null && (length == 0 || roots.Count >= total)) throw Invalid();
        }
        if (total.HasValue && roots.Count != total) throw Invalid();
        return invoices.Values;
    }
}
