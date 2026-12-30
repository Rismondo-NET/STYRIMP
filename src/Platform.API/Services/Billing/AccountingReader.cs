namespace Platform.API.Services.Billing;

// One connection per reader. Adapters return complete snapshots, never a single page.
// ReadAt is the source observation time. Versions increase per document ID.
internal interface IAccountingReader
{
    Task<AccountingRead<ExternalInvoice[]>> ListAsync(string customerNumber, CancellationToken token);
    Task<AccountingRead<ExternalBalance[]>> BalanceAsync(string customerNumber, CancellationToken token);
    Task<ExternalDocument?> OpenAsync(string customerNumber, string id, long version, CancellationToken token);
}

internal enum ReadStatus { Unknown, Complete, Disconnected, Forbidden, Partial }
internal sealed record AccountingRead<T>(string CustomerNumber, ReadStatus Status, DateTimeOffset ReadAt, T Data);
internal enum InvoiceKind { Unknown, Invoice, CreditNote }
internal sealed record ExternalInvoice(string CustomerNumber, string Id, long Version, InvoiceKind Kind,
    string Currency, decimal Total, decimal Open, DateOnly Due, bool Disputed = false, bool Cancelled = false);
internal sealed record ExternalBalance(string CustomerNumber, string Currency, decimal Open);

// Adapters must bound the response while reading, before buffering it.
internal sealed record ExternalDocument(string CustomerNumber, string Id, long Version, string ContentType, byte[] Bytes);

internal sealed record AccountingLink(Guid CustomerId, string CustomerNumber);
internal enum PaymentState { Open, PartPaid, Paid, Overpaid, CreditNote, Cancelled }
internal enum DueState { NotApplicable, Upcoming, Today, Overdue }
internal sealed record InvoiceView(string Id, long Version, string Currency, decimal Total, decimal Open,
    DateOnly Due, PaymentState Payment, DueState Timing, bool Disputed);
internal sealed record AccountView(DateTimeOffset? LastGoodRead, InvoiceView[]? Invoices,
    IReadOnlyDictionary<string, decimal>? Balances)
{
    internal bool Unknown => Balances is null;
}
internal sealed record InvoicePdf(string FileName, byte[] Bytes);

internal static class AccountingReader
{
    internal const int MaxPdfBytes = 10 * 1024 * 1024;

    // Supply all links for this connection, not just the requested customer's rows.
    private static string? Resolve(Guid customerId, IReadOnlyList<AccountingLink> links)
    {
        var matches = links.Where(x => x.CustomerId == customerId).ToArray();
        if (customerId == Guid.Empty || matches.Length != 1) return null;
        var number = matches[0].CustomerNumber;
        return !string.IsNullOrWhiteSpace(number) && number == number.Trim()
            && links.Count(x => x.CustomerNumber == number) == 1 ? number : null;
    }

    internal static Task<AccountView> ReadAsync(IAccountingReader reader, Guid customerId,
        IReadOnlyList<AccountingLink> links, Func<DateTimeOffset> utcNow, TimeSpan maxAge, DateTimeOffset? lastGoodRead,
        CancellationToken token)
    {
        var number = Resolve(customerId, links);
        return number == null ? Task.FromResult(new AccountView(null, null, null))
            : ReadLinkedAsync(reader, number, utcNow, maxAge, lastGoodRead, token);
    }

    private static async Task<AccountView> ReadLinkedAsync(IAccountingReader reader, string number,
        Func<DateTimeOffset> utcNow, TimeSpan maxAge, DateTimeOffset? lastGoodRead, CancellationToken token)
    {
        AccountingRead<ExternalInvoice[]> list;
        AccountingRead<ExternalBalance[]> balance;
        try
        {
            list = await reader.ListAsync(number, token);
            balance = await reader.BalanceAsync(number, token);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return new(lastGoodRead, null, null);
        }
        return Project(number, list, balance, utcNow(), maxAge, lastGoodRead);
    }

    private static AccountView Project(string number, AccountingRead<ExternalInvoice[]> list,
        AccountingRead<ExternalBalance[]> balance, DateTimeOffset now, TimeSpan maxAge, DateTimeOffset? lastGoodRead)
    {
        var unknown = new AccountView(lastGoodRead, null, null);
        bool Current<T>(AccountingRead<T> read) => read.CustomerNumber == number && read.Status == ReadStatus.Complete
            && read.ReadAt <= now && now - read.ReadAt <= maxAge && (lastGoodRead == null || read.ReadAt >= lastGoodRead);
        if (!Current(list) || !Current(balance) || balance.Data.Length == 0) return unknown;

        var amounts = new Dictionary<string, decimal>();
        foreach (var item in balance.Data)
            if (item.CustomerNumber != number || !Currency(item.Currency) || !amounts.TryAdd(item.Currency, item.Open))
                return unknown;

        var latest = new Dictionary<string, ExternalInvoice>();
        var seen = new Dictionary<(string, long), ExternalInvoice>();
        foreach (var item in list.Data)
        {
            if (item.CustomerNumber != number || !Identifier(item.Id) || item.Version < 0 || !Currency(item.Currency)
                || item.Kind is not (InvoiceKind.Invoice or InvoiceKind.CreditNote)) return unknown;
            var key = (item.Id, item.Version);
            if (!seen.TryAdd(key, item) && seen[key] != item) return unknown;
            if (!latest.TryGetValue(item.Id, out var previous) || item.Version > previous.Version)
                latest[item.Id] = item;
        }

        if (latest.Values.Any(x => !x.Cancelled && x.Open != 0 && !amounts.ContainsKey(x.Currency))) return unknown;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna")).DateTime);
        return new(list.ReadAt < balance.ReadAt ? list.ReadAt : balance.ReadAt,
            latest.Values.Select(x => Show(x, today)).ToArray(), amounts);
    }

    private static bool Identifier(string id) => id is { Length: > 0 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool Currency(string code) => code is { Length: 3 } && code.All(char.IsAsciiLetterUpper);

    private static InvoiceView Show(ExternalInvoice item, DateOnly today)
    {
        var payment = item switch
        {
            { Cancelled: true } => PaymentState.Cancelled,
            { Kind: InvoiceKind.CreditNote } => PaymentState.CreditNote,
            { Open: < 0 } => PaymentState.Overpaid,
            { Open: 0 } => PaymentState.Paid,
            _ when item.Open < item.Total => PaymentState.PartPaid,
            _ => PaymentState.Open
        };
        var timing = payment is not (PaymentState.Open or PaymentState.PartPaid) ? DueState.NotApplicable
            : item.Due < today ? DueState.Overdue : item.Due == today ? DueState.Today : DueState.Upcoming;
        return new(item.Id, item.Version, item.Currency, item.Total, item.Open, item.Due, payment, timing, item.Disputed);
    }

    internal static async Task<InvoicePdf?> DownloadAsync(IAccountingReader reader, Guid customerId,
        IReadOnlyList<AccountingLink> links, string id, long version, Func<DateTimeOffset> utcNow, TimeSpan maxAge, CancellationToken token)
    {
        var number = Resolve(customerId, links);
        if (number == null) return null;
        var account = await ReadLinkedAsync(reader, number, utcNow, maxAge, null, token);
        if (account.Invoices?.Any(x => x.Id == id && x.Version == version) != true) return null;
        try
        {
            var file = await reader.OpenAsync(number, id, version, token);
            if (file == null || file.CustomerNumber != number || file.Id != id || file.Version != version
                || !string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                || file.Bytes.Length > MaxPdfBytes || !file.Bytes.AsSpan().StartsWith("%PDF-"u8)) return null;
            return new($"document-{id}.pdf", file.Bytes);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
