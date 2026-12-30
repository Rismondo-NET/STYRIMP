using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.API.Services.Billing;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class QuotationMigrationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Reversible_without_changes_to_existing_tables()
    {
        var customer = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            var token = TestContext.Current.CancellationToken;
            var migrations = db.Database.GetMigrations().ToList();
            var index = migrations.FindIndex(m => m.EndsWith("_AddQuotations"));
            Assert.True(index > 0);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migrations[index - 1], token);
            Assert.False(await db.Database.SqlQuery<bool>($"SELECT to_regclass('quotations') IS NOT NULL AS \"Value\"").SingleAsync(token));
            Assert.True(await db.Customers.AnyAsync(c => c.Id == customer.Customer.Id, token));
            await db.Database.MigrateAsync(token);
            Assert.Empty(await db.Quotations.ToListAsync(token));
            Assert.False(db.Database.HasPendingModelChanges());
            return true;
        });
    }
}

public sealed class QuotationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>, IDisposable
{
    // Fail even if the application caught an unexpected call to the provider double.
    public void Dispose() => Assert.Empty(host.PartnerCenter.Calls);

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly EstimateItem Monthly = new("FICT-1", "0001", "P1Y", "Monthly", 3);
    private static readonly EstimateItem Annual = new("FICT-2", "1", "P1Y", "Annual", 4);
    private static readonly EstimateInput Estimate = new([Monthly, Annual], Note: "Fictional office");
    private static readonly string Prices = BillingTests.Header.Replace("Extra", "SkuTitle") +
        BillingTests.Row.Replace("120.06", "8743.92").Replace("132,", "98987.43,") +
        BillingTests.Row.Replace("FICT-1", "FICT-2").Replace("Monthly", "Annual");

    private sealed record Scenario(HttpClient Admin, SignedInCustomer Owner)
    {
        public Guid Id => Owner.Customer.Id;
        public string Customer => $"/api/v1/customers/{Id}/quotations";
        public string Staff => $"/api/v1/admin/customers/{Id}/quotations";
        public string Activity => $"/api/v1/customers/{Id}/activity?area=billing";
        public Task<JsonElement> Create() => Ok(Admin.PostAsJsonAsync(Staff, Estimate, Token));
        public Task<HttpResponseMessage> Click(JsonElement row, string action, string? note = null, bool confirm = false,
            HttpClient? client = null)
        {
            var answer = action is "accept" or "decline";
            return (client ?? (answer ? Owner.Client : Admin)).PostAsJsonAsync(
                $"{(answer ? Customer : Staff)}/{row.GetProperty("id")}/{action}",
                new { updatedAt = row.GetProperty("updatedAt"), note, confirm }, Token);
        }
        public Task<JsonElement> Change(JsonElement q, string action) => Ok(Click(q, action));
        public Task<JsonElement> List(bool admin = false, string query = "") =>
            Ok((admin ? Admin : Owner.Client).GetAsync((admin ? Staff : Customer) + query, Token));
    }

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> task)
    {
        var response = await task;
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {body}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private async Task<Scenario> Setup(string mode = "approval_required")
    {
        var admin = await host.AddPartnerAsync();
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarket = "AT";
            c.BillingMarkupPercent = 34.87m;
            c.AllowedModules = ["licenses", "prices"];
            c.LicensesCommerceMode = mode;
        });
        await host.UseDatabaseAsync(db => db.PriceListUploads.ExecuteUpdateAsync(u => u.SetProperty(x => x.Active, false), Token));
        await BillingDatabaseTests.Import(admin, Prices);
        return new(admin, owner);
    }

    [Theory]
    [InlineData("2026-03-29", "2026-03-29T22:00:00Z")]
    [InlineData("2026-10-25", "2026-10-25T23:00:00Z")]
    public void Expiry_is_at_the_end_of_the_Vienna_day(string date, string midnight)
    {
        var until = DateOnly.Parse(date);
        var instant = DateTimeOffset.Parse(midnight);
        Assert.False(QuotationService.Expired(until, instant.AddTicks(-1)));
        Assert.True(QuotationService.Expired(until, instant));
    }

    [Fact]
    public async Task Frozen_server_prices_are_the_only_figures_in_storage_responses_and_pdf()
    {
        var s = await Setup();
        var bad = await s.Admin.PostAsJsonAsync(s.Staff, new EstimateInput([Monthly with { ProductId = "MISSING" }]), Token);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("MISSING:1", await bad.Content.ReadAsStringAsync(Token));
        var input = new { items = new object[] { new { Monthly.ProductId, Monthly.SkuId, Monthly.TermDuration,
            Monthly.BillingPlan, Monthly.Quantity, unitPrice = 99123.45, name = "Injected" }, Annual } };
        var q = await s.Change(await Ok(s.Admin.PostAsJsonAsync(s.Staff, input, Token)), "send");
        Assert.Equal("982.74", q.GetProperty("items")[0].GetProperty("unitPrice").GetString());
        Assert.Equal(2, q.GetProperty("totals").GetArrayLength());
        Assert.Equal("2948.22", q.GetProperty("totals")[0].GetProperty("amount").GetString());
        var path = $"/{q.GetProperty("id")}/pdf";
        var before = await s.Admin.GetByteArrayAsync(s.Staff + path, Token);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.Name, "Renamed").SetProperty(c => c.BillingMarkupPercent, 99m), Token));
        await host.UseDatabaseAsync(db => db.PriceListUploads.ExecuteUpdateAsync(u => u.SetProperty(x => x.Active, false), Token));
        await BillingDatabaseTests.Import(s.Admin, Prices.Replace("8743.92", "234.56"));
        var after = await s.Owner.Client.GetByteArrayAsync(s.Customer + path, Token);
        Assert.Equal(before, after);
        var pdf = Encoding.Latin1.GetString(after);
        Assert.Contains(q.GetProperty("label").GetString()!, pdf);
        Assert.Contains("Non-binding. Accepting does not place an order. Microsoft's prices at the time of ordering apply.", pdf);
        Assert.Contains("982.74", pdf);
        var list = await s.List(query: "?search=Fictional&state=sent");
        Assert.Equal(q, list.GetProperty("items")[0], JsonElement.DeepEquals);
        var saved = await host.UseDatabaseAsync(db => db.Quotations.Where(x => x.CustomerId == s.Id).Select(x => x.Items).SingleAsync(Token));
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == s.Id && e.Action.StartsWith("quotation."))
            .Select(e => e.Detail).ToListAsync(Token));
        foreach (var value in new[] { "8743.92", "8,743.92", "728.66", "34.87", "98987.43", "98,987.43", "99123.45",
            "Injected", "markup", "cost", "erpPrice", "margin" })
            Assert.DoesNotContain(value, saved + list + pdf + string.Join("", events), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Theory]
    [InlineData("Customer.Viewer", true, false)]
    [InlineData("Customer.Admin", true, true)]
    [InlineData("Customer.LicenseManager", true, true)]
    [InlineData("Customer.DeviceOperator", false, false)]
    [InlineData("Customer.BillingReader", false, false)]
    public async Task Role_and_tenant_boundaries_apply_to_list_pdf_answer_and_activity(string role, bool read, bool answer)
    {
        var s = await Setup();
        var other = await host.AddCustomerAsync(role, c => c.AllowedModules = ["licenses", "prices"]);
        var oid = s.Owner.Client.DefaultRequestHeaders.Authorization!.Parameter!.Split(';')[0];
        var client = host.CreateClient(oid, s.Owner.Customer.TenantId, role);
        var draft = await s.Create();
        var pdf = $"/{draft.GetProperty("id")}/pdf";
        Assert.Empty((await s.List()).GetProperty("items").EnumerateArray());
        Assert.Empty((await Ok(s.Owner.Client.GetAsync(s.Activity, Token))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await s.Owner.Client.GetAsync(s.Customer + pdf, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Click(draft, "accept")).StatusCode);
        var sent = await s.Change(draft, "send");
        foreach (var forbidden in new[] { other.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await forbidden.GetAsync(s.Customer, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await forbidden.GetAsync(s.Customer + pdf, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await s.Click(sent, "decline", client: forbidden)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await forbidden.GetAsync(s.Staff, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await s.Click(sent, "withdraw", client: forbidden)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(s.Staff, Token)).StatusCode);
        Assert.Equal(read, (await client.GetAsync(s.Customer, Token)).IsSuccessStatusCode);
        Assert.Equal(read, (await client.GetAsync(s.Customer + pdf, Token)).IsSuccessStatusCode);
        var activity = await Ok(client.GetAsync(s.Activity, Token));
        Assert.Equal(read ? 1 : 0, activity.GetProperty("items").GetArrayLength());
        if (read)
        {
            Assert.Contains("Your partner", activity.ToString());
            Assert.Equal(sent.GetProperty("label").GetString(), activity.GetProperty("items")[0].GetProperty("target").GetString());
        }
        Assert.Equal(answer ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await s.Click(sent, "accept", client: client)).StatusCode);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.DisabledModules, new[] { "prices" }), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Owner.Client.GetAsync(s.Customer + pdf, Token)).StatusCode);
        Assert.Empty((await Ok(s.Owner.Client.GetAsync(s.Activity, Token))).GetProperty("items").EnumerateArray());
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Owner.Client.GetAsync(s.Customer, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(sent, "withdraw")).StatusCode);
        // Staff are told why nothing is listed, not that there are no quotations.
        var list = await s.Admin.GetAsync(s.Staff, Token);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Contains("suspended", await list.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task A_draft_in_an_earlier_currency_is_priced_again_and_notes_refuse_hidden_characters()
    {
        var s = await Setup();
        var draft = await s.Create();
        var id = draft.GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(db => db.Quotations.Where(q => q.Id == id).ExecuteUpdateAsync(u => u.SetProperty(q => q.Currency, "CHF"), Token));
        Task<HttpResponseMessage> Edit(EstimateInput estimate) => s.Admin.PostAsJsonAsync(s.Staff + "/" + id + "/edit",
            new { updatedAt = draft.GetProperty("updatedAt"), estimate }, Token);
        Assert.Equal(HttpStatusCode.Conflict, (await Edit(Estimate with { Currency = "CHF" })).StatusCode);
        foreach (var note in new[] { "a\u0000b", "a\u001bb", "a\u0085b" })
        {
            var refused = await Edit(Estimate with { Currency = "EUR", Note = note });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("hidden characters", await refused.Content.ReadAsStringAsync(Token));
        }
        draft = await Ok(Edit(Estimate with { Currency = "EUR", Note = "One\r\n\tTwo" }));
        Assert.Equal("EUR", draft.GetProperty("currency").GetString());
        Assert.Equal("982.74", draft.GetProperty("items")[0].GetProperty("unitPrice").GetString());
        var sent = await s.Change(draft, "send");
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Click(sent, "accept", "a\u0000b")).StatusCode);
        Assert.Equal("sent", (await Ok(s.Owner.Client.GetAsync(s.Customer, Token))).GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Activity_shows_no_draft_or_deleted_version_and_requires_exact_staff_role()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        var draft = await s.Change(sent, "revise");
        var activity = $"/api/v1/admin/activity?customerId={s.Id}&area=billing";
        Assert.Equal(3, (await Ok(s.Admin.GetAsync(activity, Token))).GetProperty("items").GetArrayLength());
        foreach (var role in new[] { "Partner.DeviceOperator", "partner.admin" })
        {
            var client = await host.AddPartnerAsync(role);
            Assert.Empty((await Ok(client.GetAsync(activity, Token))).GetProperty("items").EnumerateArray());
        }
        Assert.Single((await Ok(s.Owner.Client.GetAsync(s.Activity, Token))).GetProperty("items").EnumerateArray());
        await Ok(s.Click(sent, "delete", confirm: true));
        Assert.Empty((await Ok(s.Owner.Client.GetAsync(s.Activity, Token))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await s.Click(draft, "decline")).StatusCode);
    }

    [Fact]
    public async Task Customer_paging_and_filter_counts_ignore_drafts_across_three_pages()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        await s.Change(sent, "revise");
        await host.UseDatabaseAsync(async db =>
        {
            var template = await db.Quotations.AsNoTracking().SingleAsync(q => q.CustomerId == s.Id && q.Status == "sent", Token);
            for (var i = 1; i <= 100; i++)
            {
                db.Quotations.Add(new()
                {
                    Id = Guid.NewGuid(), CustomerId = s.Id, Number = template.Number + i, Version = 1, Status = "sent",
                    Currency = template.Currency, Items = template.Items, PriceListMonth = template.PriceListMonth,
                    ValidUntil = template.ValidUntil, CreatedAt = template.CreatedAt, CreatedBy = template.CreatedBy,
                    SentAt = template.SentAt, SentBy = template.SentBy, UpdatedAt = template.UpdatedAt
                });
            }
            return await db.SaveChangesAsync(Token);
        });
        var ids = new HashSet<Guid>();
        string? cursor = null;
        foreach (var size in new[] { 50, 50, 1 })
        {
            var page = await s.List(query: "?state=sent&requests=none&search=Fictional" + (cursor == null ? "" : "&cursor=" + cursor));
            Assert.Equal(101, page.GetProperty("total").GetInt32());
            Assert.Equal(101, page.GetProperty("counts").GetProperty("all").GetInt32());
            Assert.False(page.GetProperty("counts").TryGetProperty("draft", out _));
            Assert.Equal(size, page.GetProperty("items").GetArrayLength());
            foreach (var item in page.GetProperty("items").EnumerateArray())
                Assert.True(ids.Add(item.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        Assert.Null(cursor);
        Assert.Contains(sent.GetProperty("id").GetGuid(), ids);
        Assert.Equal(0, (await s.List(query: "?state=draft")).GetProperty("total").GetInt32());
        Assert.Equal(1, (await s.List(admin: true, query: "?state=draft")).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Edit_revise_replace_and_delete_are_atomic_and_hide_the_draft()
    {
        var s = await Setup();
        var pair = await Task.WhenAll(s.Create(), s.Create());
        var draft = pair[0];
        Assert.NotEqual(draft.GetProperty("number").GetInt32(), pair[1].GetProperty("number").GetInt32());
        var edit = await Ok(s.Admin.PostAsJsonAsync($"{s.Staff}/{draft.GetProperty("id")}/edit",
            new { estimate = new EstimateInput([Annual], 30), updatedAt = draft.GetProperty("updatedAt") }, Token));
        Assert.Single(edit.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(draft, "send")).StatusCode);
        var sent = await s.Change(edit, "send");
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(sent, "edit")).StatusCode);
        var before = await s.List();
        var revise = await s.Change(sent, "revise");
        Assert.Equal(2, revise.GetProperty("version").GetInt32());
        Assert.True(JsonElement.DeepEquals(before, await s.List()));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(sent, "revise")).StatusCode);
        await s.Change(revise, "send");
        var first = (await s.List()).GetProperty("items")[1];
        Assert.Equal("superseded", first.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(sent, "accept")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Click(first, "delete")).StatusCode);
        await Ok(s.Click(first, "delete", confirm: true));
        await Ok(s.Click(pair[1], "delete", confirm: true));
        Assert.Single((await s.List(admin: true)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Customer_can_change_answer_until_replacement_and_deleted_versions_do_not_reopen_it()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Click(sent, "accept", new string('a', 501))).StatusCode);
        var accepted = await Ok(s.Click(sent, "accept", "Customer note"));
        Assert.Equal("Customer note", accepted.GetProperty("answerNote").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(accepted, "revise")).StatusCode);
        var declined = await s.Change(accepted, "decline");
        var draft = await s.Change(declined, "revise");
        var again = await s.Change(declined, "accept");
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(draft, "send")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(again, "convert")).StatusCode);
        var previous = await s.Change(again, "decline");
        var replacement = await s.Change(draft, "send");
        Assert.Equal("declined", (await s.List()).GetProperty("items")[1].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(previous, "accept")).StatusCode);
        await Ok(s.Click(replacement, "delete", confirm: true));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(previous, "accept")).StatusCode);
    }

    [Fact]
    public async Task Acceptance_and_sending_a_revision_have_one_winner()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        var draft = await s.Change(sent, "revise");
        var race = await Task.WhenAll(s.Click(sent, "accept"), s.Click(draft, "send"));
        Assert.Single(race, r => r.IsSuccessStatusCode);
        Assert.Single(race, r => r.StatusCode == HttpStatusCode.Conflict);
        var rows = (await s.List()).GetProperty("items");
        if (race[0].IsSuccessStatusCode) Assert.Equal("accepted", Assert.Single(rows.EnumerateArray()).GetProperty("status").GetString());
        else Assert.Equal("superseded", rows[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Sending_replaces_even_an_expired_sent_version()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        await host.UseDatabaseAsync(db => db.Quotations.Where(q => q.CustomerId == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(q => q.ValidUntil, SubscriptionDates.LocalDate(DateTimeOffset.UtcNow).AddDays(-1)), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(sent, "accept")).StatusCode);
        await s.Change(await s.Change(sent, "revise"), "send");
        Assert.Equal("superseded", (await s.List()).GetProperty("items")[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task No_answers_when_license_requests_are_disabled_and_no_conversion_of_a_missing_offer()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.DisabledModules, new[] { "licenses" }), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Click(sent, "accept")).StatusCode);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.DisabledModules, Array.Empty<string>()), Token));
        var accepted = await s.Change(sent, "accept");
        await host.UseDatabaseAsync(db => db.PriceListUploads.ExecuteUpdateAsync(u => u.SetProperty(x => x.Active, false), Token));
        await BillingDatabaseTests.Import(s.Admin, Prices.Replace("FICT-2", "FICT-3"));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(accepted, "convert")).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == s.Id, Token)));
    }

    [Fact]
    public async Task Withdraw_prior_acceptance_and_send_revision()
    {
        var s = await Setup();
        var sent = await s.Change(await s.Create(), "send");
        var draft = await s.Change(sent, "revise");
        var withdrawn = await s.Change(await s.Change(sent, "accept"), "withdraw");
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(withdrawn, "accept")).StatusCode);
        var next = await s.Change(draft, "send");
        Assert.Equal("withdrawn", (await s.List()).GetProperty("items")[1].GetProperty("status").GetString());
        await s.Change(next, "withdraw");
    }

    [Theory]
    [InlineData("approval_required", "pending_approval")]
    [InlineData("self_service", "approved")]
    public async Task Repeated_parallel_conversion_creates_one_local_request_per_line(string mode, string expected)
    {
        var s = await Setup(mode);
        var accepted = await s.Change(await s.Change(await s.Create(), "send"), "accept");
        var race = await Task.WhenAll(s.Click(accepted, "convert"), s.Click(accepted, "convert"));
        var result = await Ok(Task.FromResult(Assert.Single(race, r => r.IsSuccessStatusCode)));
        Assert.Single(race, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(accepted, "convert")).StatusCode);
        foreach (var action in new[] { "convert", "decline", "withdraw", "delete" })
            Assert.Equal(HttpStatusCode.Conflict, (await s.Click(result, action, confirm: true)).StatusCode);
        var actions = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.CustomerId == s.Id).ToArrayAsync(Token));
        Assert.Equal(2, actions.Length);
        for (var i = 0; i < 2; i++)
        {
            var action = Assert.Single(actions, a => a.Id == result.GetProperty("items")[i].GetProperty("requestId").GetGuid());
            Assert.Equal(expected, action.Status);
            Assert.False(action.ProviderWriteAttempted);
            Assert.Equal($"{result.GetProperty("label")}, line {i + 1}", action.ConfirmationNote);
            Assert.DoesNotContain("982.74", action.Metadata);
            Assert.True(JsonSerializer.Deserialize<JsonElement>(action.Metadata!).GetProperty("partnerCreated").GetBoolean());
        }
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Failure_on_second_line_rolls_back_first_line_and_its_audit()
    {
        var s = await Setup();
        var accepted = await s.Change(await s.Change(await s.Create(), "send"), "accept");
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE license_commerce_actions ADD CONSTRAINT quotation_second CHECK (target_offer_id <> 'FICT-2') NOT VALID", Token));
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await s.Click(accepted, "convert")).StatusCode);
            Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == s.Id, Token)));
            Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == s.Id &&
                e.Action == "licenses.commerce_action.created", Token)));
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE license_commerce_actions DROP CONSTRAINT quotation_second", Token));
        }
        await s.Change(accepted, "convert");
    }

    [Fact]
    public async Task Disabled_requests_unavailable_catalogue_and_expiry_prevent_conversion()
    {
        var s = await Setup();
        var accepted = await s.Change(await s.Change(await s.Create(), "send"), "accept");
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.LicensesCommerceMode, "view_only"), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Click(accepted, "convert")).StatusCode);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(c => c.LicensesCommerceMode, "approval_required"), Token));
        await host.UseDatabaseAsync(db => db.PriceListUploads.ExecuteUpdateAsync(u => u.SetProperty(x => x.Active, false), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(accepted, "convert")).StatusCode);
        await host.UseDatabaseAsync(db => db.Quotations.Where(q => q.CustomerId == s.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(q => q.ValidUntil, SubscriptionDates.LocalDate(DateTimeOffset.UtcNow).AddDays(-1)), Token));
        Assert.Equal(1, (await s.List(query: "?state=expired")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await s.Click(accepted, "decline")).StatusCode);
        Assert.Contains("expired", await (await s.Click(accepted, "convert")).Content.ReadAsStringAsync(Token));
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == s.Id, Token)));
    }
}
