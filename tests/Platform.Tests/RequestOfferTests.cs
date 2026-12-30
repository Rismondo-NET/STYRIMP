using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Billing;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class RequestOfferTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Path(SignedInCustomer owner, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{owner.Customer.Id}/licenses/actions";

    private static object Buy(string? offer = "FICT-1", string? sku = "FICT-1:0001", string? term = "P1Y",
        string? plan = "Monthly") => new
    {
        actionType = "buy", targetOfferId = offer, targetSkuId = sku, requestedQuantity = 12,
        termDuration = term, billingPlan = plan, productTitle = "Wrong name", market = "DE"
    };

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private async Task Publish(string market, string product = "FICT-1", int offset = 0, string price = "120.06")
    {
        var header = BillingTests.Header.Replace("Extra", "SkuTitle,Tags");
        var row = BillingTests.Row.Replace("120.06", price).Replace(",AT,", $",{market},").Replace("FICT-1", product)
            .Replace("Fictional product", "Fictional suite,");
        var csv = header + row
            + row.Replace(",1,P", ",2,P").Replace("2021-01-01,,", "2021-01-01,2021-02-01,")
            + row.Replace(",1,P", ",3,P").Replace("suite,", "trial,Trial");
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var importer = scope.ServiceProvider.GetRequiredService<PriceListImport>();
        var list = await importer.StageAsync(new MemoryStream(Encoding.UTF8.GetBytes(csv)), market,
            Regions.Month.AddMonths(offset), "fiction.csv", null, Token);
        await importer.RunAsync(list.Id, Token);
        Assert.True(await host.UseDatabaseAsync(db => db.PriceListUploads.AnyAsync(x => x.Id == list.Id && x.Active, Token)));
    }

    [Fact]
    public async Task Reopen_keeps_the_request_when_the_list_changes_but_refuses_a_replaced_offer()
    {
        await Publish("ES", offset: -2);
        var owner = await host.AddCustomerAsync(configure: c => { c.BillingMarket = "ES"; c.LicensesCommerceMode = "self_service"; });
        var admin = await host.AddPartnerAsync();
        var request = await Read(await owner.Client.PostAsJsonAsync(Path(owner), Buy(), Token));
        var url = $"{Path(owner, true)}/{request.GetProperty("id")}/decision";
        await Read(await admin.PostAsJsonAsync(url, new { decision = "complete" }, Token));
        await Publish("ES", offset: -1, price: "139.90");
        var reopen = new { decision = "reopen", note = "Check the offer again." };
        var updated = await Read(await admin.PostAsJsonAsync(url, reopen, Token));
        Assert.Equal("Fictional suite", updated.GetProperty("productTitle").GetString());
        Assert.DoesNotContain("120.06", updated.GetRawText());
        Assert.DoesNotContain("139.90", updated.GetRawText());
        await Read(await admin.PostAsJsonAsync(url, new { decision = "complete" }, Token));
        await Publish("ES", "REPLACEMENT");
        var refused = await admin.PostAsJsonAsync(url, reopen, Token);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("offer or term", await refused.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task A_market_change_while_waiting_for_the_customer_lock_invalidates_the_preloaded_list()
    {
        await Publish("PT");
        // Only the reopen should wait for this lock, not a completion-triggered inventory sync.
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarket = "PT";
            c.LicensesCommerceMode = "self_service";
            c.LicensesSyncEnabled = false;
        });
        var admin = await host.AddPartnerAsync();
        var request = await Read(await owner.Client.PostAsJsonAsync(Path(owner), Buy(), Token));
        var url = $"{Path(owner, true)}/{request.GetProperty("id")}/decision";
        await Read(await admin.PostAsJsonAsync(url, new { decision = "complete" }, Token));
        var response = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Customers.Where(c => c.Id == owner.Customer.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.BillingMarket, "FI"), Token);
            var pending = admin.PostAsJsonAsync(url, new { decision = "reopen", note = "Check again." }, Token);
            await GuestSuspensionTests.WaitForLock(db, pending);
            await tx.CommitAsync(Token);
            return await pending;
        });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("price list changed", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Verified_title_replaces_the_submitted_label_and_only_partners_see_the_check()
    {
        await Publish("AT");
        var owner = await host.AddCustomerAsync("Customer.LicenseManager", c => c.AllowedModules = ["licenses", "prices"]);
        var admin = await host.AddPartnerAsync();
        var created = await Read(await owner.Client.PostAsJsonAsync(Path(owner), Buy(), Token));
        Assert.Equal("Fictional suite", created.GetProperty("productTitle").GetString());
        var id = created.GetProperty("id").GetGuid();
        var listed = await Read(await owner.Client.GetAsync(Path(owner), Token));
        var cancelled = await Read(await owner.Client.PostAsync($"{Path(owner)}/{id}/cancel", null, Token));
        foreach (var row in new[] { created, listed[0], cancelled })
            Assert.Equal(JsonValueKind.Null, row.GetProperty("offerChecked").ValueKind);
        var partner = await Read(await admin.GetAsync(Path(owner, true), Token));
        var all = await Read(await admin.GetAsync("/api/v1/admin/requests", Token));
        Assert.True(partner[0].GetProperty("offerChecked").GetBoolean());
        Assert.True(all.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id)
            .GetProperty("offerChecked").GetBoolean());
        var metadata = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == id)
            .Select(a => a.Metadata).SingleAsync(Token));
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id &&
            e.Action == "licenses.commerce_action.created").Select(e => e.Detail).SingleAsync(Token));
        foreach (var json in new[] { metadata, audit, partner.GetRawText() })
        {
            Assert.Contains("Fictional suite", json);
            Assert.DoesNotContain("Wrong name", json);
            Assert.DoesNotContain("120.06", json);
        }
    }

    [Fact]
    public async Task Unknown_expired_conflicting_and_other_market_offers_are_refused_before_saving()
    {
        await Publish("DE", "OTHER");
        await Publish("FR");
        var owner = await host.AddCustomerAsync(configure: c => c.BillingMarket = "FR");
        var other = await host.AddCustomerAsync(configure: c => c.BillingMarket = "DE");
        var admin = await host.AddPartnerAsync();
        foreach (var request in new[] { Buy(sku: "99"), Buy(sku: "2"), Buy(term: "P3Y"), Buy(plan: "Annual"),
            Buy("OTHER", "OTHER:1"), Buy("OTHER"), Buy("FICT-1:9", "1"), Buy(null, "1") })
        {
            foreach (var partner in new[] { true, false })
            {
                var response = await (partner ? admin : owner.Client).PostAsJsonAsync(Path(owner, partner), request, Token);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains("catalogue", await response.Content.ReadAsStringAsync(Token));
            }
        }
        Assert.Empty((await Read(await owner.Client.GetAsync(Path(owner), Token))).EnumerateArray());
        var result = await Read(await other.Client.PostAsJsonAsync(Path(other), Buy("OTHER", "OTHER:1"), Token));
        Assert.Equal("Fictional suite", result.GetProperty("productTitle").GetString());
    }

    [Fact]
    public async Task Trials_and_legacy_choices_use_the_latest_earlier_catalogue_and_survive_decisions()
    {
        await Publish("IT", offset: -1);
        var owner = await host.AddCustomerAsync(configure: c => c.BillingMarket = "IT");
        var admin = await host.AddPartnerAsync();
        var path = Path(owner, true);
        foreach (var (request, title) in new[] { (Buy("FICT-1:1:availability", null, null, null), "Fictional suite"),
            (Buy(null, "FICT-1:1"), "Fictional suite"), (Buy(sku: "3"), "Fictional trial") })
        {
            var result = await Read(await admin.PostAsJsonAsync(path, request, Token));
            Assert.Equal(title, result.GetProperty("productTitle").GetString());
            Assert.True(result.GetProperty("offerChecked").GetBoolean());
            var decision = await Read(await admin.PostAsJsonAsync($"{path}/{result.GetProperty("id")}/decision",
                new { decision = "approve" }, Token));
            Assert.True(decision.GetProperty("offerChecked").GetBoolean());
        }
    }

    [Fact]
    public async Task Missing_and_unreadable_catalogues_keep_manual_requests()
    {
        var owner = await host.AddCustomerAsync(configure: c => c.BillingMarket = "BE");
        var admin = await host.AddPartnerAsync();
        foreach (var unreadable in new[] { false, true })
        {
            if (unreadable) await host.UseDatabaseAsync(db =>
            {
                db.Add(new PriceListUpload { Market = "BE", Month = Regions.Month, FileName = "missing.csv",
                    Sha256 = "", Active = true, Status = "completed" });
                return db.SaveChangesAsync(Token);
            });
            var result = await Read(await admin.PostAsJsonAsync(Path(owner, true), Buy(), Token));
            Assert.Equal("Wrong name", result.GetProperty("productTitle").GetString());
            Assert.False(result.GetProperty("offerChecked").GetBoolean());
        }
    }
}
