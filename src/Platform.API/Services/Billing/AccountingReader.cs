namespace Platform.API.Services.Billing;

internal interface IAccountingReader
{
    Task<AccountingInfo> InfoAsync(CancellationToken token);
    Task<InvoicePage> ListAsync(string customerNumber, string? cursor, CancellationToken token);
    Task<BalanceRead> BalanceAsync(string customerNumber, CancellationToken token);
    Task<ExternalDocument> OpenAsync(string customerNumber, string id, long version, CancellationToken token);
}

internal sealed record AccountingInfo(int InterfaceVersion, string Source, string TimeZone);
internal sealed record InvoicePage(string CustomerNumber, DateTimeOffset ReadAt, int Page,
    ExternalInvoice[] Invoices, bool End, string? NextCursor);
internal sealed record BalanceRead(string CustomerNumber, DateTimeOffset ReadAt, ExternalBalance[] Balances);
internal enum AccountingInvoiceKind { Invoice, CreditNote }
internal sealed record ExternalInvoice(string CustomerNumber, string Id, long Version, string Number,
    AccountingInvoiceKind Kind, DateOnly Date, DateOnly Due, string Currency, decimal Total, decimal Open,
    bool Disputed, bool Cancelled, bool HasDocument);
internal sealed record ExternalBalance(string CustomerNumber, string Currency, decimal Open);
internal sealed record ExternalDocument(string CustomerNumber, string Id, long Version, string ContentType, byte[] Bytes);

internal sealed record AccountingLink(Guid CustomerId, string CustomerNumber);
internal enum PaymentState { Open, PartPaid, Paid, Overpaid, CreditNote, Cancelled }
internal enum DueState { NotApplicable, Upcoming, Today, Overdue }
internal sealed record InvoiceView(ExternalInvoice Invoice, PaymentState Payment, DueState Timing);
internal sealed record AccountView(DateTimeOffset? LastGoodRead, InvoiceView[]? Invoices,
    IReadOnlyDictionary<string, decimal>? Balances, TimeSpan? RetryAfter = null)
{
    internal bool Unknown => Balances is null;
}
internal sealed record InvoicePdf(string FileName, byte[] Bytes);
internal sealed class TryLater(TimeSpan delay) : Exception("Try again later.")
{
    internal TimeSpan Delay => delay;
}

internal static class AccountingReader
{
    internal const int MaxPdfBytes = 10 * 1024 * 1024;
    internal const int MaxPages = 100, MaxRows = 5000;

    // Supply all links for this connection, not just the requested customer's rows.
    private static string? Resolve(Guid customerId, IReadOnlyList<AccountingLink> links)
    {
        var matches = links.Where(x => x.CustomerId == customerId).ToArray();
        if (customerId == Guid.Empty || matches.Length != 1) return null;
        var number = matches[0].CustomerNumber;
        return Identifier(number) && links.Count(x => x.CustomerNumber == number) == 1 ? number : null;
    }

    internal static bool Identifier(string value) => value is { Length: > 0 and <= 128 } and not ("." or "..")
        && value == value.Trim() && value.All(c => c is >= ' ' and <= '~');
    private static bool Currency(string code) => code is { Length: 3 } && code.All(char.IsAsciiLetterUpper);

    internal static async Task<AccountView> ReadAsync(IAccountingReader reader, Guid customerId,
        IReadOnlyList<AccountingLink> links, Func<DateTimeOffset> utcNow, TimeSpan maxAge, DateTimeOffset? lastGoodRead,
        CancellationToken token)
    {
        var unknown = new AccountView(lastGoodRead, null, null);
        var number = Resolve(customerId, links);
        if (number == null) return unknown;
        try
        {
            var info = await reader.InfoAsync(token);
            if (info.InterfaceVersion != 1 || string.IsNullOrWhiteSpace(info.Source)
                || !TimeZoneInfo.TryFindSystemTimeZoneById(info.TimeZone, out var zone)) return unknown;

            var invoices = new Dictionary<string, ExternalInvoice>();
            var cursors = new HashSet<string>();
            DateTimeOffset? snapshot = null;
            string? cursor = null;
            for (var index = 1; ; index++)
            {
                var page = await reader.ListAsync(number, cursor, token);
                snapshot ??= page.ReadAt;
                if (page.CustomerNumber != number || page.Page != index || page.ReadAt != snapshot ||
                    page.Invoices.Length > MaxRows - invoices.Count) return unknown;
                foreach (var item in page.Invoices)
                    if (item.CustomerNumber != number || !Identifier(item.Id) || item.Version < 0 ||
                        string.IsNullOrWhiteSpace(item.Number) || !Currency(item.Currency) ||
                        !Enum.IsDefined(item.Kind) || !invoices.TryAdd(item.Id, item)) return unknown;
                cursor = page.NextCursor;
                if (page.End && cursor == null) break;
                if (page.End || index >= MaxPages || page.Invoices.Length == 0 ||
                    string.IsNullOrWhiteSpace(cursor) || cursor.Length > 512 || !cursors.Add(cursor)) return unknown;
            }

            var balance = await reader.BalanceAsync(number, token);
            var now = utcNow();
            bool Current(DateTimeOffset time) => time <= now && now - time <= maxAge &&
                (lastGoodRead == null || time >= lastGoodRead);
            if (balance.CustomerNumber != number || !Current(snapshot.Value) || !Current(balance.ReadAt)
                || balance.Balances.Length is 0 or > MaxRows) return unknown;

            var amounts = new Dictionary<string, decimal>();
            foreach (var item in balance.Balances)
                if (item.CustomerNumber != number || !Currency(item.Currency) || !amounts.TryAdd(item.Currency, item.Open))
                    return unknown;
            if (invoices.Values.Any(x => !x.Cancelled && x.Open != 0 && !amounts.ContainsKey(x.Currency))) return unknown;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            return new(snapshot < balance.ReadAt ? snapshot : balance.ReadAt,
                invoices.Values.Select(x => Show(x, today)).ToArray(), amounts);
        }
        catch (TryLater later) { return unknown with { RetryAfter = later.Delay }; }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return unknown;
        }
    }

    private static InvoiceView Show(ExternalInvoice item, DateOnly today)
    {
        var payment = item switch
        {
            { Cancelled: true } => PaymentState.Cancelled,
            { Kind: AccountingInvoiceKind.CreditNote } => PaymentState.CreditNote,
            { Open: < 0 } => PaymentState.Overpaid,
            { Open: 0 } => PaymentState.Paid,
            _ when item.Open < item.Total => PaymentState.PartPaid,
            _ => PaymentState.Open
        };
        var timing = payment is not (PaymentState.Open or PaymentState.PartPaid) ? DueState.NotApplicable
            : item.Due < today ? DueState.Overdue : item.Due == today ? DueState.Today : DueState.Upcoming;
        return new(item, payment, timing);
    }

    internal static async Task<InvoicePdf?> DownloadAsync(IAccountingReader reader, Guid customerId,
        IReadOnlyList<AccountingLink> links, string id, long version, Func<DateTimeOffset> utcNow, TimeSpan maxAge,
        DateTimeOffset? lastGoodRead, CancellationToken token, Func<Task<bool>>? stillLinked = null)
    {
        var number = Resolve(customerId, links);
        if (number == null) return null;
        var account = await ReadAsync(reader, customerId, links, utcNow, maxAge, lastGoodRead, token);
        if (account.RetryAfter is { } delay) throw new TryLater(delay);
        if (account.Invoices?.Any(x => x.Invoice.Id == id && x.Invoice.Version == version && x.Invoice.HasDocument) != true
            || Resolve(customerId, links) != number || stillLinked != null && !await stillLinked()) return null;
        try
        {
            var file = await reader.OpenAsync(number, id, version, token);
            if (file.CustomerNumber != number || file.Id != id || file.Version != version
                || !string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                || file.Bytes.Length > MaxPdfBytes || !file.Bytes.AsSpan().StartsWith("%PDF-"u8)
                || !file.Bytes.AsSpan().TrimEnd(" \t\n\r\f"u8).EndsWith("%%EOF"u8)
                || Resolve(customerId, links) != number) return null;
            return new("document.pdf", file.Bytes);
        }
        catch (TryLater) { throw; }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
