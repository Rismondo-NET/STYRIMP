using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Modules.Files;

namespace Platform.Tests;

public sealed class LicenseFavouriteTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static int _markets;

    private static string Customers(Guid id) => $"/api/v1/customers/{id}/licenses/favourites";
    private static string Admin(Guid id) => $"/api/v1/admin/customers/{id}/licenses/favourites";
    private static object Offer(string product, string sku) => new { productId = product, skuId = sku };

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object? body = null) =>
        client.SendAsync(new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) }, Token);

    private static async Task<string[]> List(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(["items"], json.EnumerateObject().Select(p => p.Name));
        return json.GetProperty("items").EnumerateArray().Select(i =>
        {
            Assert.Equal(["productId", "skuId"], i.EnumerateObject().Select(p => p.Name));
            return i.GetProperty("productId").GetString() + ":" + i.GetProperty("skuId").GetString();
        }).ToArray();
    }

    // Every test uses a market of its own, so its price list never changes another test's catalogue.
    private async Task<(string Market, Func<string[], Task<PriceListUpload>> Publish)> NewMarket()
    {
        var market = "Q" + (char)('A' + Interlocked.Increment(ref _markets));
        var storage = host.Factory.Services.GetRequiredService<IObjectStorageService>();
        async Task<PriceListUpload> Publish(string[] offers)
        {
            var csv = BillingTests.Header + string.Concat(offers.Select(offer =>
            {
                var (product, sku) = (offer.Split(':')[0], offer.Split(':')[1]);
                return BillingTests.Row.Replace("FICT-1,1,", $"{product},{sku},").Replace(",AT,", $",{market},");
            }));
            var bytes = Encoding.UTF8.GetBytes(csv);
            var upload = new PriceListUpload
            {
                Market = market, Month = Regions.Month, FileName = "fiction.csv", Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                Active = true, Status = "completed", RowCount = offers.Length
            };
            await storage.UploadAsync(PriceListImport.Key(upload.Id), new MemoryStream(bytes), "text/csv", Token);
            await host.UseDatabaseAsync(async db =>
            {
                // One list is active per market, the newest replaces the previous one.
                await db.PriceListUploads.Where(x => x.Market == market).ExecuteUpdateAsync(s => s.SetProperty(x => x.Active, false), Token);
                db.PriceListUploads.Add(upload);
                return await db.SaveChangesAsync(Token);
            });
            return upload;
        }
        return (market, Publish);
    }

    private async Task<SignedInCustomer> Shop(string market, string role = "Customer.Viewer", Action<Customer>? configure = null) =>
        await host.AddCustomerAsync(role, c => { c.AllowedModules = ["licenses"]; c.BillingMarket = market; configure?.Invoke(c); });

    // A second person of the same customer. First sign-ins of strangers wait for approval, so the row is added directly.
    private async Task<HttpClient> Colleague(Customer customer, string role = "Customer.Viewer")
    {
        var user = new User
        {
            Id = Guid.NewGuid(), EntraOid = Guid.NewGuid().ToString("D"), HomeTenantId = customer.TenantId!, CustomerId = customer.Id,
            DisplayName = "Colleague", Email = "colleague@example.test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        await host.UseDatabaseAsync(async db => { db.Users.Add(user); return await db.SaveChangesAsync(Token); });
        return host.CreateClient(user.EntraOid, customer.TenantId!, role);
    }

    private Task<string[]> Audit(Guid customer, string action) => host.UseDatabaseAsync(db =>
        db.AuditEvents.Where(e => e.CustomerId == customer && e.Action == action).Select(e => e.Detail).ToArrayAsync(Token));

    [Fact]
    public async Task One_person_sees_the_same_list_in_every_session_and_nobody_else_sees_it()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1", "P1:2", "P2:7"]);
        var first = await Shop(market);
        var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == first.Customer.Id, Token));
        var second = host.CreateClient(user.EntraOid, first.Customer.TenantId!, "Customer.Viewer");
        var colleague = await Colleague(first.Customer);
        var path = Customers(first.Customer.Id);

        Assert.Empty(await List(first.Client, path));
        Assert.Equal(HttpStatusCode.OK, (await Send(first.Client, HttpMethod.Put, path, Offer("P2", "7"))).StatusCode);
        // A padded SKU names the same offer, a lower-case product too.
        var added = await Send(first.Client, HttpMethod.Put, path, Offer("p1", "0001"));
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Equal("""{"productId":"P1","skuId":"1","favourite":true}""", await added.Content.ReadAsStringAsync(Token));
        Assert.Equal(["P2:7", "P1:1"], await List(first.Client, path));
        Assert.Equal(["P2:7", "P1:1"], await List(second, path));
        Assert.Empty(await List(colleague, path));
        // A colleague's marks stay separate, the same offer included.
        Assert.Equal(HttpStatusCode.OK, (await Send(colleague, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        Assert.Equal(["P1:1"], await List(colleague, path));
        Assert.Equal(HttpStatusCode.OK, (await Send(second, HttpMethod.Delete, path, Offer("P2", "7"))).StatusCode);
        Assert.Equal(["P1:1"], await List(first.Client, path));
        Assert.Equal(["P1:1"], await List(colleague, path));
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.CustomerId == first.Customer.Id, Token)));
    }

    [Fact]
    public async Task The_person_is_never_taken_from_the_request()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var customer = await Shop(market);
        var other = await Colleague(customer.Customer);
        Assert.Empty(await List(other, Customers(customer.Customer.Id)));
        var someone = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer.Customer.Id && u.DisplayName == "Test user", Token));
        foreach (var body in new object[] { new { productId = "P1", skuId = "1", userId = someone.Id }, new { productId = "P1", skuId = "1", customerId = Guid.NewGuid() } })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(other, HttpMethod.Put, Customers(customer.Customer.Id), body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(other, HttpMethod.Put, Customers(customer.Customer.Id), Offer("P1", "1"))).StatusCode);
        Assert.Empty(await List(customer.Client, Customers(customer.Customer.Id)));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.UserId != someone.Id && f.CustomerId == customer.Customer.Id, Token)));
        foreach (var bad in new[] { "{}", """{"productId":"P1"}""", """{"productId":"","skuId":"1"}""", "[]", "null", "{", """{"productId":"P1","skuId":"1\u0007"}""",
                     $$"""{"productId":"{{new string('X', 65)}}","skuId":"1"}""" })
        {
            var response = await customer.Client.SendAsync(new HttpRequestMessage(HttpMethod.Put, Customers(customer.Customer.Id))
            { Content = new StringContent(bad, Encoding.UTF8, "application/json") }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.SendAsync(new HttpRequestMessage(HttpMethod.Put, Customers(customer.Customer.Id))
        { Content = new StringContent("x", Encoding.UTF8, "text/plain") }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(customer.Client, HttpMethod.Put, Customers(customer.Customer.Id), Offer("P1", new string('1', 5000)))).StatusCode);
    }

    [Fact]
    public async Task A_partner_keeps_a_separate_list_for_each_customer_and_apart_from_other_partners()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1", "P1:2"]);
        var one = await Shop(market);
        var two = await Shop(market);
        using var partner = await host.AddPartnerAsync();
        using var colleague = await host.AddPartnerAsync();

        Assert.Equal(HttpStatusCode.OK, (await Send(partner, HttpMethod.Put, Admin(one.Customer.Id), Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(partner, HttpMethod.Put, Admin(two.Customer.Id), Offer("P1", "2"))).StatusCode);
        Assert.Equal(["P1:1"], await List(partner, Admin(one.Customer.Id)));
        Assert.Equal(["P1:2"], await List(partner, Admin(two.Customer.Id)));
        Assert.Empty(await List(colleague, Admin(one.Customer.Id)));
        // The customer's own people and the partner never share a list, even for the same customer.
        Assert.Empty(await List(one.Client, Customers(one.Customer.Id)));
        Assert.Equal(HttpStatusCode.NotFound, (await partner.GetAsync(Admin(Guid.NewGuid()), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(partner, HttpMethod.Put, Admin(Guid.NewGuid()), Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(partner, HttpMethod.Delete, Admin(Guid.NewGuid()), Offer("P1", "1"))).StatusCode);
    }

    [Fact]
    public async Task The_routes_refuse_exactly_who_the_catalogue_refuses()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var customer = await Shop(market);
        var other = await Shop(market);
        var noModule = await Shop(market, configure: c => c.AllowedModules = ["prices"]);
        var suspended = await Shop(market, configure: c => c.Status = "suspended");
        using var operatorClient = await host.AddPartnerAsync("Partner.DeviceOperator");
        var methods = new[] { HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete };

        async Task<HttpStatusCode> Call(HttpClient client, HttpMethod method, string path) =>
            (await Send(client, method, path, method == HttpMethod.Get ? null : Offer("P1", "1"))).StatusCode;
        foreach (var method in methods)
        {
            // Another customer's people, customer sign-ins on the partner route and a closed module.
            Assert.Equal(HttpStatusCode.Forbidden, await Call(other.Client, method, Customers(customer.Customer.Id)));
            Assert.Equal(HttpStatusCode.Forbidden, await Call(customer.Client, method, Admin(customer.Customer.Id)));
            Assert.Equal(HttpStatusCode.Forbidden, await Call(noModule.Client, method, Customers(noModule.Customer.Id)));
            Assert.Equal(HttpStatusCode.Forbidden, await Call(suspended.Client, method, Customers(suspended.Customer.Id)));
            Assert.NotEqual(HttpStatusCode.OK, await Call(operatorClient, method, Admin(customer.Customer.Id)));
            using var anonymous = host.Factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, await Call(anonymous, method, Customers(customer.Customer.Id)));
        }
        Assert.Equal(await operatorClient.GetAsync($"/api/v1/admin/customers/{customer.Customer.Id}/licenses/catalog", Token) is var catalogue ? catalogue.StatusCode : 0,
            await Call(operatorClient, HttpMethod.Get, Admin(customer.Customer.Id)));
        using var partner = await host.AddPartnerAsync();
        foreach (var method in methods)
            Assert.Equal(HttpStatusCode.Forbidden, await Call(partner, method, Admin(suspended.Customer.Id)));
        var ids = new[] { customer, other, noModule, suspended }.Select(c => c.Customer.Id).ToArray();
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => ids.Contains(f.CustomerId), Token)));
    }

    [Fact]
    public async Task Every_customer_role_that_can_see_the_catalogue_can_keep_favourites()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var seen = 0;
        foreach (var role in new[] { "Customer.Viewer", "Customer.DeviceOperator", "Customer.BillingReader", "Customer.LicenseManager", "Customer.Admin" })
        {
            var customer = await Shop(market, role);
            var visible = (await customer.Client.GetAsync($"/api/v1/customers/{customer.Customer.Id}/licenses/catalog", Token)).StatusCode;
            var saved = (await Send(customer.Client, HttpMethod.Put, Customers(customer.Customer.Id), Offer("P1", "1"))).StatusCode;
            Assert.Equal(visible, saved);
            if (visible != HttpStatusCode.OK) continue;
            seen++;
            Assert.Equal(["P1:1"], await List(customer.Client, Customers(customer.Customer.Id)));
        }
        // Reading the catalogue is all it takes: the viewer role needs no right to request.
        Assert.True(seen >= 2);
    }

    [Fact]
    public async Task A_favourite_needs_an_offer_in_the_current_catalogue_and_survives_its_absence()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1", "P1:2", "P2:3"]);
        var customer = await Shop(market);
        var path = Customers(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P2", "3"))).StatusCode);

        var refused = await Send(customer.Client, HttpMethod.Put, path, Offer("P9", "9"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("not in the current catalogue", await refused.Content.ReadAsStringAsync(Token));
        Assert.Equal(["P1:1", "P2:3"], await List(customer.Client, path));

        // P2 leaves the list: it no longer shows, no new mark can be made for it, but the saved one stays.
        await publish(["P1:1", "P1:2"]);
        Assert.Equal(["P1:1"], await List(customer.Client, path));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(customer.Client, HttpMethod.Put, path, Offer("P2", "3"))).StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.CustomerId == customer.Customer.Id && f.ProductId == "P2", Token)));
        // Back in the list, the mark returns. Removal works while it is away.
        await publish(["P1:1", "P2:3"]);
        Assert.Equal(["P1:1", "P2:3"], await List(customer.Client, path));
        await publish(["P1:1"]);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Delete, path, Offer("P2", "3"))).StatusCode);
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.CustomerId == customer.Customer.Id && f.ProductId == "P2", Token)));
        await publish(["P1:1", "P2:3"]);
        Assert.Equal(["P1:1"], await List(customer.Client, path));
    }

    [Fact]
    public async Task Offers_that_left_the_catalogue_are_listed_apart_so_they_can_be_removed()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1", "P2:3"]);
        var customer = await Shop(market);
        var path = Customers(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P2", "3"))).StatusCode);
        Assert.Empty(await List(customer.Client, path + "?view=unavailable"));

        await publish(["P1:1"]);
        // The default list is unchanged. The other view holds exactly what the default one leaves out, in the same shape.
        Assert.Equal(["P1:1"], await List(customer.Client, path));
        Assert.Equal(["P2:3"], await List(customer.Client, path + "?view=unavailable"));
        // Another person never sees it.
        var colleague = await Colleague(customer.Customer);
        Assert.Empty(await List(colleague, path + "?view=unavailable"));

        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.GetAsync(path + "?view=everything", Token)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Delete, path, Offer("P2", "3"))).StatusCode);
        Assert.Empty(await List(customer.Client, path + "?view=unavailable"));
        Assert.Equal(["P1:1"], await List(customer.Client, path));
    }

    [Fact]
    public async Task An_unreadable_catalogue_answers_like_the_catalogue_and_removal_still_works()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var customer = await Shop(market);
        var path = Customers(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        // An active list whose file is missing cannot be read.
        await host.UseDatabaseAsync(async db =>
        {
            await db.PriceListUploads.Where(x => x.Market == market).ExecuteUpdateAsync(s => s.SetProperty(x => x.Active, false), Token);
            db.PriceListUploads.Add(new PriceListUpload { Market = market, Month = Regions.Month, FileName = "gone.csv", Sha256 = "", Active = true, Status = "completed", RowCount = 1 });
            return await db.SaveChangesAsync(Token);
        });
        var catalogue = await customer.Client.GetAsync($"/api/v1/customers/{customer.Customer.Id}/licenses/catalog", Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, catalogue.StatusCode);
        var message = await catalogue.Content.ReadAsStringAsync(Token);
        var read = await customer.Client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        Assert.Equal(message, await read.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Delete, path, Offer("P1", "1"))).StatusCode);
        Assert.Empty(await host.UseDatabaseAsync(db => db.LicenseFavourites.Where(f => f.CustomerId == customer.Customer.Id).ToListAsync(Token)));
    }

    [Fact]
    public async Task Adding_and_removing_are_idempotent_and_audited_only_when_something_changed()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var customer = await Shop(market);
        var path = Customers(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Delete, path, Offer("P1", "1"))).StatusCode);
        Assert.Empty(await Audit(customer.Customer.Id, "licenses.favourite.removed"));

        // Two devices add the same offer at once.
        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.CustomerId == customer.Customer.Id, Token)));
        var detail = JsonDocument.Parse(Assert.Single(await Audit(customer.Customer.Id, "licenses.favourite.added"))).RootElement;
        Assert.Equal(["P1", "1"], [detail.GetProperty("ProductId").GetString(), detail.GetProperty("SkuId").GetString()]);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer("P1", "1"))).StatusCode);
        Assert.Single(await Audit(customer.Customer.Id, "licenses.favourite.added"));

        var removals = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Send(customer.Client, HttpMethod.Delete, path, Offer("P1", "1"))));
        Assert.All(removals, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        Assert.Empty(await List(customer.Client, path));
        Assert.Single(await Audit(customer.Customer.Id, "licenses.favourite.removed"));
        // The audit trail names no offer text and the activity feed never shows it to the customer.
        var feed = await customer.Client.GetStringAsync($"/api/v1/customers/{customer.Customer.Id}/activity", Token);
        Assert.DoesNotContain("favourite", feed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_person_keeps_at_most_two_hundred_even_when_devices_add_at_once()
    {
        var (market, publish) = await NewMarket();
        var offers = Enumerable.Range(1, 215).Select(i => $"P{i % 5}:{i}").ToArray();
        await publish(offers);
        var customer = await Shop(market);
        var other = await Colleague(customer.Customer);
        var path = Customers(customer.Customer.Id);
        var results = new System.Collections.Concurrent.ConcurrentBag<(string Offer, HttpStatusCode Status)>();
        await Parallel.ForEachAsync(offers, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Token }, async (offer, token) =>
        {
            var parts = offer.Split(':');
            results.Add((offer, (await Send(customer.Client, HttpMethod.Put, path, Offer(parts[0], parts[1]))).StatusCode));
        });
        Assert.Equal(200, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Equal(15, results.Count(r => r.Status == HttpStatusCode.Conflict));
        Assert.Equal(200, await host.UseDatabaseAsync(db => db.LicenseFavourites.CountAsync(f => f.CustomerId == customer.Customer.Id, Token)));
        Assert.Equal(200, (await List(customer.Client, path)).Length);

        var refused = results.First(r => r.Status == HttpStatusCode.Conflict).Offer.Split(':');
        var again = await Send(customer.Client, HttpMethod.Put, path, Offer(refused[0], refused[1]));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("up to 200", await again.Content.ReadAsStringAsync(Token));
        // An offer already saved stays a success at the limit and removal makes room again.
        var saved = results.First(r => r.Status == HttpStatusCode.OK).Offer.Split(':');
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer(saved[0], saved[1]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Delete, path, Offer(saved[0], saved[1]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(customer.Client, HttpMethod.Put, path, Offer(refused[0], refused[1]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(other, HttpMethod.Put, path, Offer(refused[0], refused[1]))).StatusCode);
        // The limit is per person and customer: the colleague has one, the first person is back at 200.
        var perPerson = await host.UseDatabaseAsync(db => db.LicenseFavourites.Where(f => f.CustomerId == customer.Customer.Id)
            .GroupBy(f => f.UserId).Select(g => g.Count()).ToListAsync(Token));
        Assert.Equal([1, 200], perPerson.Order());
    }

    [Fact]
    public async Task Favourites_are_removed_with_their_person_and_their_customer()
    {
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var one = await Shop(market);
        var two = await Shop(market);
        using var partner = await host.AddPartnerAsync();
        foreach (var customer in new[] { one, two })
            Assert.Equal(HttpStatusCode.OK, (await Send(partner, HttpMethod.Put, Admin(customer.Customer.Id), Offer("P1", "1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(one.Client, HttpMethod.Put, Customers(one.Customer.Id), Offer("P1", "1"))).StatusCode);
        var partnerUser = await host.UseDatabaseAsync(db => db.LicenseFavourites.Where(f => f.CustomerId == two.Customer.Id).Select(f => f.UserId).SingleAsync(Token));

        await host.UseDatabaseAsync(async db =>
        {
            Task<int> Count(Guid customer) => db.LicenseFavourites.CountAsync(f => f.CustomerId == customer, Token);
            Assert.Equal(2, await Count(one.Customer.Id));
            // The customer's own person goes: only the partner's mark remains.
            await db.Database.ExecuteSqlAsync($"DELETE FROM users WHERE customer_id = {one.Customer.Id}", Token);
            Assert.Equal(1, await Count(one.Customer.Id));
            Assert.Equal(1, await db.LicenseFavourites.CountAsync(f => f.CustomerId == one.Customer.Id && f.UserId == partnerUser, Token));
            // The customer goes: the partner's mark goes with it, the other customer's mark stays.
            await db.Database.ExecuteSqlAsync($"DELETE FROM customers WHERE id = {one.Customer.Id}", Token);
            Assert.Equal(0, await Count(one.Customer.Id));
            Assert.Equal(1, await Count(two.Customer.Id));
            // The partner goes: nothing of theirs remains.
            await db.Database.ExecuteSqlAsync($"DELETE FROM users WHERE id = {partnerUser}", Token);
            Assert.Equal(0, await Count(two.Customer.Id));
            return true;
        });
    }

    [Fact]
    public async Task The_migration_adds_and_removes_only_its_table_and_keeps_existing_data()
    {
        const string previous = "20261230084711_AddPartnerInvoices";
        var (market, publish) = await NewMarket();
        await publish(["P1:1"]);
        var customer = await Shop(market);
        await host.UseDatabaseAsync(async db =>
        {
            var users = await db.Users.CountAsync(Token);
            var customers = await db.Customers.CountAsync(Token);
            async Task<bool> Exists() => await db.Database.SqlQuery<bool>($"SELECT to_regclass('public.license_favourites') IS NOT NULL AS \"Value\"").SingleAsync(Token);
            Assert.True(await Exists());

            await db.Database.MigrateAsync(previous, Token);
            Assert.False(await Exists());
            Assert.Equal(users, await db.Users.CountAsync(Token));
            Assert.Equal(customers, await db.Customers.CountAsync(Token));

            await db.Database.MigrateAsync(Token);
            Assert.True(await Exists());
            Assert.Equal(users, await db.Users.CountAsync(Token));
            var userId = await db.Users.Where(u => u.CustomerId == customer.Customer.Id).Select(u => u.Id).SingleAsync(Token);
            db.LicenseFavourites.Add(new LicenseFavourite { UserId = userId, CustomerId = customer.Customer.Id, ProductId = "P1", SkuId = "1", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Token);
            await Assert.ThrowsAnyAsync<DbUpdateException>(async () =>
            {
                db.LicenseFavourites.Add(new LicenseFavourite { UserId = userId, CustomerId = Guid.NewGuid(), ProductId = "P1", SkuId = "1", CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Token);
            });
            db.ChangeTracker.Clear();

            await db.Database.MigrateAsync(previous, Token);
            Assert.False(await Exists());
            Assert.Equal(users, await db.Users.CountAsync(Token));
            await db.Database.MigrateAsync(Token);
            Assert.True(await Exists());
            Assert.Equal(0, await db.LicenseFavourites.CountAsync(Token));
            return true;
        });
    }
}
