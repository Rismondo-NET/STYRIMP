using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Core.Modules.Customers;

public sealed record InvoiceHeader(string Number, DateOnly Date, string Currency, decimal Total)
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
                var number = item.GetProperty("id").GetString() ?? "";
                var date = DateOnly.FromDateTime(item.GetProperty("invoiceDate").GetDateTimeOffset().UtcDateTime);
                var currency = item.GetProperty("currencyCode").GetString() ?? "";
                var amount = InvoiceHeader.NumberValue(item.GetProperty("totalCharges").GetRawText());
                if (!InvoiceHeader.Valid(number) || !Regex.IsMatch(currency, @"\A[A-Z]{3}\z") ||
                    !invoices.TryAdd(number, new(number, date, currency, amount))) throw Invalid();
            }
            page = NextPage("/invoices", root, response.ContinuationToken, Invalid);
            if (page != null && (length == 0 || invoices.Count >= total)) throw Invalid();
        }
        if (total.HasValue && invoices.Count != total) throw Invalid();
        return invoices.Values;
    }
}
