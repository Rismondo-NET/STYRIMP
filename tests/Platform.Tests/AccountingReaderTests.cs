using Platform.API.Services.Billing;

namespace Platform.Tests;

public sealed class AccountingReaderTests
{
    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly AccountingLink[] Links = [new(Customer, "001"), new(Guid.NewGuid(), "002")];
    private static readonly DateTimeOffset Now = new(2026, 6, 8, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Last = Now.AddDays(-1);
    private static readonly TimeSpan Age = TimeSpan.FromMinutes(15);
    private static readonly ExternalInvoice Bill = new("001", "A-1", 2, InvoiceKind.Invoice, "EUR", 10.35m, 10.35m, new(2026, 6, 9));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Fake : IAccountingReader
    {
        internal AccountingRead<ExternalInvoice[]> List = new("001", ReadStatus.Complete, Now, [Bill]);
        internal AccountingRead<ExternalBalance[]> Balance = new("001", ReadStatus.Complete, Now, [new("001", "EUR", 10.35m)]);
        internal ExternalDocument File = new("001", "A-1", 2, "application/pdf", "%PDF-1.7\n%%EOF"u8.ToArray());
        internal bool Fail;
        internal bool FailDownload;
        internal int Calls;
        internal string? Requested;

        public Task<AccountingRead<ExternalInvoice[]>> ListAsync(string customerNumber, CancellationToken token)
        {
            Calls++;
            Requested = customerNumber;
            if (Fail) throw new IOException("https://example.invalid/raw");
            return Task.FromResult(List);
        }

        public Task<AccountingRead<ExternalBalance[]>> BalanceAsync(string customerNumber, CancellationToken token)
            => Task.FromResult(Balance);

        public Task<ExternalDocument?> OpenAsync(string customerNumber, string id, long version, CancellationToken token)
        {
            Calls++;
            if (FailDownload) throw new IOException("https://example.invalid/raw");
            return Task.FromResult<ExternalDocument?>(File);
        }
    }

    private static Task<AccountView> Read(Fake fake, AccountingLink[]? links = null) =>
        AccountingReader.ReadAsync(fake, Customer, links ?? Links, () => Now, Age, Last, Token);

    private static Task<InvoicePdf?> Download(Fake fake, string id = "A-1", long version = 2) =>
        AccountingReader.DownloadAsync(fake, Customer, Links, id, version, () => Now, Age, Token);

    private static void Unknown(AccountView result)
    {
        Assert.True(result.Unknown);
        Assert.Equal(Last, result.LastGoodRead);
        Assert.Null(result.Invoices);
        Assert.Null(result.Balances);
    }

    [Fact]
    public async Task Only_explicit_unique_links_are_used()
    {
        var fake = new Fake();
        AccountingLink[][] invalid = [[], [Links[1]], [Links[0], Links[0]], [Links[0], new(Customer, "003")],
            [Links[0], new(Guid.NewGuid(), "001")], [new(Customer, " ")], [new(Customer, "001 ")]];
        foreach (var links in invalid)
        {
            Assert.True((await Read(fake, links)).Unknown);
            Assert.Null(await AccountingReader.DownloadAsync(fake, Customer, links, "A-1", 2, () => Now, Age, Token));
        }
        Assert.Equal(0, fake.Calls);
        Assert.False((await Read(fake)).Unknown);
        Assert.Equal("001", fake.Requested);
    }

    [Fact]
    public async Task Rejects_foreign_envelopes_balances_and_even_superseded_invoices()
    {
        var fake = new Fake();
        var list = fake.List;
        fake.List = list with { CustomerNumber = "002" };
        Unknown(await Read(fake));
        fake.List = list with { Data = [Bill, Bill with { CustomerNumber = "002", Version = 1 }] };
        Unknown(await Read(fake));
        Assert.Null(await Download(fake));
        fake.List = list;
        fake.Balance = fake.Balance with { Data = [new("002", "EUR", 1)] };
        Unknown(await Read(fake));
        fake.Balance = new Fake().Balance with { CustomerNumber = "002" };
        Unknown(await Read(fake));
    }

    [Fact]
    public async Task Provider_balances_are_decimal_independent_and_never_inferred()
    {
        var fake = new Fake();
        fake.Balance = fake.Balance with { Data = [new("001", "EUR", 0m), new("001", "USD", -3.015m)] };
        var view = await Read(fake);
        Assert.Equal(Now, view.LastGoodRead);
        Assert.Equal(0m, view.Balances!["EUR"]);
        Assert.Equal(-3.015m, view.Balances["USD"]);
        fake.Balance = fake.Balance with { Data = [new("001", "EUR", 2), new("001", "EUR", 3)] };
        Unknown(await Read(fake));
        fake.Balance = fake.Balance with { Data = [new("001", "USD", 0)] };
        Unknown(await Read(fake));
        fake.Balance = fake.Balance with { Data = [] };
        Unknown(await Read(fake));
    }

    [Fact]
    public async Task Incomplete_failed_and_stale_reads_keep_only_the_last_good_time()
    {
        foreach (var status in Enum.GetValues<ReadStatus>().Where(x => x != ReadStatus.Complete))
        {
            var fake = new Fake();
            fake.List = fake.List with { Status = status };
            Unknown(await Read(fake));
            fake.List = new Fake().List;
            fake.Balance = fake.Balance with { Status = status };
            Unknown(await Read(fake));
        }
        var old = new Fake();
        old.List = old.List with { ReadAt = Now - Age - TimeSpan.FromSeconds(1) };
        Unknown(await Read(old));
        old.List = new Fake().List;
        old.Balance = old.Balance with { ReadAt = Last };
        Unknown(await Read(old));
        Unknown(await Read(new Fake { Fail = true }));
    }

    [Fact]
    public async Task Freshness_uses_the_older_read_and_rejects_time_regression()
    {
        var fake = new Fake();
        fake.List = fake.List with { ReadAt = Now - Age };
        var first = await Read(fake);
        Assert.Equal(Now - Age, first.LastGoodRead);
        var previous = Now.AddMinutes(-1);
        var result = await AccountingReader.ReadAsync(fake, Customer, Links, () => Now, Age, previous, Token);
        Assert.True(result.Unknown);
        Assert.Equal(previous, result.LastGoodRead);
        fake.List = fake.List with { ReadAt = Now.AddSeconds(1) };
        Unknown(await Read(fake));
        Assert.Null(await Download(fake));
    }

    [Fact]
    public async Task Winter_due_date_changes_at_Vienna_midnight()
    {
        var midnight = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);
        var fake = new Fake();
        fake.List = fake.List with { ReadAt = midnight.AddMinutes(-1), Data = [Bill with { Due = new(2026, 12, 9) }] };
        fake.Balance = fake.Balance with { ReadAt = fake.List.ReadAt };
        var before = await AccountingReader.ReadAsync(fake, Customer, Links, () => midnight.AddSeconds(-1), Age, null, Token);
        var after = await AccountingReader.ReadAsync(fake, Customer, Links, () => midnight, Age, null, Token);
        Assert.Equal(DueState.Today, Assert.Single(before.Invoices!).Timing);
        Assert.Equal(DueState.Overdue, Assert.Single(after.Invoices!).Timing);
    }

    [Fact]
    public async Task Latest_version_per_id_wins_and_conflicting_replays_fail_closed()
    {
        var fake = new Fake();
        var older = Bill with { Version = 1, Open = 2 };
        fake.List = fake.List with { Data = [older, Bill, Bill, older, Bill with { Id = "B" }] };
        var items = (await Read(fake)).Invoices!;
        Assert.Equal(2, items.Length);
        Assert.Equal(10.35m, Assert.Single(items, x => x.Id == Bill.Id).Open);
        fake.List = fake.List with { Data = [Bill, Bill with { Open = 1 }] };
        Unknown(await Read(fake));
    }

    [Fact]
    public async Task Only_external_invoice_and_credit_note_kinds_are_displayable()
    {
        var fake = new Fake();
        fake.List = fake.List with { Data = [Bill with { Kind = InvoiceKind.Unknown }] };
        Unknown(await Read(fake));
        Assert.Null(await Download(fake));
        Assert.True(new CustomerEstimate(Now, null, [], [], null, null).IsEstimate);
    }

    [Fact]
    public async Task Payment_dispute_and_Vienna_due_date_are_independent()
    {
        var fake = new Fake();
        fake.List = fake.List with { Data = [Bill,
            Bill with { Id = "B", Open = 2, Due = Bill.Due.AddDays(-1), Disputed = true },
            Bill with { Id = "C", Open = 0 },
            Bill with { Id = "D", Open = -1 },
            Bill with { Id = "E", Open = -5, Total = -5, Kind = InvoiceKind.CreditNote },
            Bill with { Id = "F", Cancelled = true, Due = Bill.Due.AddDays(-1) },
            Bill with { Id = "G", Due = Bill.Due.AddDays(1) }] };
        var items = (await Read(fake)).Invoices!.ToDictionary(x => x.Id);
        Assert.Equal(PaymentState.Open, items["A-1"].Payment);
        Assert.Equal(DueState.Today, items["A-1"].Timing);
        Assert.Equal(PaymentState.PartPaid, items["B"].Payment);
        Assert.Equal(DueState.Overdue, items["B"].Timing);
        Assert.True(items["B"].Disputed);
        Assert.Equal(PaymentState.Paid, items["C"].Payment);
        Assert.Equal(PaymentState.Overpaid, items["D"].Payment);
        Assert.Equal(PaymentState.CreditNote, items["E"].Payment);
        Assert.Equal(PaymentState.Cancelled, items["F"].Payment);
        Assert.Equal(DueState.Upcoming, items["G"].Timing);
        foreach (var id in new[] { "C", "D", "E", "F" }) Assert.Equal(DueState.NotApplicable, items[id].Timing);
    }

    [Fact]
    public async Task Download_requires_list_membership_and_exact_returned_owner_id_and_version()
    {
        var fake = new Fake();
        Assert.Null(await Download(fake, "other"));
        Assert.Null(await Download(fake, version: 1));
        Assert.Equal(2, fake.Calls);
        var file = fake.File;
        fake.File = file with { CustomerNumber = "002" };
        Assert.Null(await Download(fake));
        fake.File = file with { Id = "other" };
        Assert.Null(await Download(fake));
        fake.File = file with { Version = 1 };
        Assert.Null(await Download(fake));
        Assert.Null(await Download(new Fake { FailDownload = true }));
    }

    [Fact]
    public async Task Only_bounded_PDF_with_safe_local_name_is_returned()
    {
        var fake = new Fake();
        var file = fake.File;
        Assert.Equal("document-A-1.pdf", (await Download(fake))!.FileName);
        fake.File = file with { ContentType = "text/html" };
        Assert.Null(await Download(fake));
        fake.File = file with { Bytes = "<html>"u8.ToArray() };
        Assert.Null(await Download(fake));
        var oversized = new byte[AccountingReader.MaxPdfBytes + 1];
        file.Bytes.CopyTo(oversized, 0);
        fake.File = file with { Bytes = oversized };
        Assert.Null(await Download(fake));
        fake.List = fake.List with { Data = [Bill with { Id = "https://example.invalid/raw" }] };
        Unknown(await Read(fake));
    }
}
