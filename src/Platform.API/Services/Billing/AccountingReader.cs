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
internal sealed class TryLater(TimeSpan delay, bool local = false) : Exception("Try again later.")
{
    internal bool Local => local;
    internal TimeSpan Delay => delay > AccountingReads.MaxPause ? AccountingReads.MaxPause : delay;
}

internal sealed class ForeignCustomer : Exception;
internal enum AccountingFailure { Timeout, RefusedCredentials, Unreachable, Throttled, InvalidAnswer, ForeignCustomerNumber, Changed, Internal }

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
    internal static bool DisplayText(string text, int limit) => !string.IsNullOrWhiteSpace(text)
        && text.Length <= limit && !text.Any(char.IsControl);

    internal static AccountingFailure Reason(Exception error) => error switch
    {
        ForeignCustomer => AccountingFailure.ForeignCustomerNumber,
        OperationCanceledException or TimeoutException => AccountingFailure.Timeout,
        UnauthorizedAccessException => AccountingFailure.RefusedCredentials,
        TryLater => AccountingFailure.Throttled,
        HttpRequestException or IOException => AccountingFailure.Unreachable,
        _ => AccountingFailure.InvalidAnswer
    };

    private static bool Currency(string code) => code is { Length: 3 } && code.All(char.IsAsciiLetterUpper);

    internal static async Task<AccountView> ReadAsync(IAccountingReader reader, Guid customerId,
        IReadOnlyList<AccountingLink> links, Func<DateTimeOffset> utcNow, TimeSpan maxAge, DateTimeOffset? lastGoodRead,
        CancellationToken token, Action<AccountingFailure>? failed = null)
    {
        AccountView Unknown(AccountingFailure reason = AccountingFailure.InvalidAnswer)
        {
            failed?.Invoke(reason);
            return new(lastGoodRead, null, null);
        }
        var number = Resolve(customerId, links);
        if (number == null) return Unknown();
        try
        {
            var info = await reader.InfoAsync(token);
            if (info.InterfaceVersion != 1 || !DisplayText(info.Source, 200)
                || !TimeZoneInfo.TryFindSystemTimeZoneById(info.TimeZone, out var zone)) return Unknown();

            var invoices = new Dictionary<string, ExternalInvoice>();
            var cursors = new HashSet<string>();
            DateTimeOffset? snapshot = null;
            string? cursor = null;
            for (var index = 1; ; index++)
            {
                var page = await reader.ListAsync(number, cursor, token);
                snapshot ??= page.ReadAt;
                if (page.CustomerNumber != number) return Unknown(AccountingFailure.ForeignCustomerNumber);
                if (page.Page != index || page.ReadAt != snapshot ||
                    page.Invoices.Length > MaxRows - invoices.Count) return Unknown();
                foreach (var item in page.Invoices)
                {
                    if (item.CustomerNumber != number) return Unknown(AccountingFailure.ForeignCustomerNumber);
                    if (!Identifier(item.Id) || item.Version < 0 ||
                        !DisplayText(item.Number, 128) || !Currency(item.Currency) ||
                        !Enum.IsDefined(item.Kind) ||
                        (item.Kind == AccountingInvoiceKind.Invoice ? item.Total < 0 : item.Total > 0 || item.Open > 0) ||
                        !invoices.TryAdd(item.Id, item)) return Unknown();
                }
                cursor = page.NextCursor;
                if (page.End && cursor == null) break;
                if (page.End || index >= MaxPages || page.Invoices.Length == 0 ||
                    string.IsNullOrWhiteSpace(cursor) || cursor.Length > 512 || !cursors.Add(cursor)) return Unknown();
            }

            var balance = await reader.BalanceAsync(number, token);
            var now = utcNow();
            bool Current(DateTimeOffset time) => time - now <= TimeSpan.FromSeconds(60) && now - time <= maxAge &&
                (lastGoodRead == null || time >= lastGoodRead);
            if (balance.CustomerNumber != number) return Unknown(AccountingFailure.ForeignCustomerNumber);
            if (!Current(snapshot.Value) || !Current(balance.ReadAt)
                || balance.Balances.Length is 0 or > MaxRows) return Unknown();

            var amounts = new Dictionary<string, decimal>();
            foreach (var item in balance.Balances)
            {
                if (item.CustomerNumber != number) return Unknown(AccountingFailure.ForeignCustomerNumber);
                if (!Currency(item.Currency) || !amounts.TryAdd(item.Currency, item.Open))
                    return Unknown();
            }
            if (invoices.Values.Any(x => !x.Cancelled && x.Open != 0 && !amounts.ContainsKey(x.Currency))) return Unknown();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            var observed = snapshot.Value < balance.ReadAt ? snapshot.Value : balance.ReadAt;
            return new(observed < now ? observed : now,
                invoices.Values.Select(x => Show(x, today)).ToArray(), amounts);
        }
        catch (TryLater later) { return new(lastGoodRead, null, null, later.Delay); }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            return Unknown(Reason(error));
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
        DateTimeOffset? lastGoodRead, CancellationToken token, Func<Task<bool>>? stillLinked = null,
        Action<AccountingFailure>? failed = null)
    {
        var number = Resolve(customerId, links);
        if (number == null) return null;
        var account = await ReadAsync(reader, customerId, links, utcNow, maxAge, lastGoodRead, token, failed);
        if (account.RetryAfter is { } delay) throw new TryLater(delay);
        if (account.Invoices?.Any(x => x.Invoice.Id == id && x.Invoice.Version == version && x.Invoice.HasDocument) != true
            || Resolve(customerId, links) != number || stillLinked != null && !await stillLinked()) return null;
        try
        {
            var file = await reader.OpenAsync(number, id, version, token);
            if (file.CustomerNumber != number) throw new ForeignCustomer();
            if (file.Id != id || file.Version != version
                || !string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                || file.Bytes.Length > MaxPdfBytes || !file.Bytes.AsSpan().StartsWith("%PDF-"u8)
                || !file.Bytes.AsSpan().TrimEnd(" \t\n\r\f"u8).EndsWith("%%EOF"u8)
                || Resolve(customerId, links) != number) throw new InvalidDataException();
            return new("document.pdf", file.Bytes);
        }
        catch (TryLater) { throw; }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            failed?.Invoke(Reason(error));
            return null;
        }
    }
}
