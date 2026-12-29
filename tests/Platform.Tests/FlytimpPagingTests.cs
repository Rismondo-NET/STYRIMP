using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.API.Routes;

namespace Platform.Tests;

public sealed class FlytimpPagingTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/flytimp";
    private const string Page = Path + "/page?";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Customer Customer(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name, TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString(),
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Names_sort_as_people_expect()
    {
        string?[] names = ["Zeta", null, "Österreich", "Firma 10", "firma 2", "Oslo", " ", "Paris"];
        Assert.Equal(["firma 2", "Firma 10", "Oslo", "Österreich", "Paris", "Zeta", null, " "], names.OrderBy(n => n, PageCursor.Order(false)));
        Assert.Equal(["Zeta", "Paris", "Österreich", "Oslo", "Firma 10", "firma 2", null, " "], names.OrderBy(n => n, PageCursor.Order(true)));
    }

    [Fact]
    public async Task Pages_match_stored_connections_and_keep_the_drawer_independent_of_filters()
    {
        var admin = await host.AddPartnerAsync();
        var rows = Enumerable.Range(0, 110).Select(i => Customer(i == 109 ? "Zulu %_" : $"Group {i % 3}")).ToArray();
        for (var i = 0; i < 60; i++)
        {
            if (i % 5 == 0) rows[i].Status = "suspended";
            if (i % 7 == 0) rows[i].AccessHold = true;
        }
        var now = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(db =>
        {
            db.Customers.AddRange(rows);
            db.FlytimpLinks.AddRange(rows.Take(60).Select((c, i) => new FlytimpLink
            {
                CustomerId = c.Id, FlytimpCustomerId = c.Id.ToString(), FlytimpCustomerName = $"Workspace {i % 2}",
                BaseUrl = i < 40 ? "https://frequent.example" : "https://another.example",
                SummaryAt = i < 40 ? now.AddDays(-(i % 3)) : null, CredentialEncrypted = "fixture-secret",
                CredentialExpiresAt = i < 20 ? new DateOnly(2000, 1, 1) : null,
                ShowToCustomer = i % 2 == 0, CreatedAt = now, UpdatedAt = now
            }));
            return db.SaveChangesAsync(Token);
        });
        Task<JsonElement> Get(string query) => admin.GetFromJsonAsync<JsonElement>(Page + query, Token);
        var response = await admin.GetAsync(Page + "customerId=" + rows[109].Id, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("fixture-secret", body);
        var first = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal(50, first.GetProperty("items").GetArrayLength());
        Assert.Equal("Zulu %_", first.GetProperty("linked").GetProperty("name").GetString());
        Assert.Equal("https://frequent.example", first.GetProperty("addresses")[0].GetString());
        Assert.Equal(JsonValueKind.Null, (await Get("customerId=" + Guid.NewGuid())).GetProperty("linked").ValueKind);
        foreach (var (query, expected) in new[] { ("search=%25_", 1), ("search=WORKSPACE%201", 30), ("search=frequent", 40),
            ("search=" + rows[10].TenantId, 1), ("view=ready", 20), ("view=not_configured", 50),
            ("view=needs_attention", 20), ("view=unavailable", 20) })
        {
            var result = await Get(query);
            Assert.Equal(expected, result.GetProperty("total").GetInt32());
            Assert.Equal(query.StartsWith("view=") ? 110 : expected, result.GetProperty("counts").GetProperty("").GetInt32());
            if (query.StartsWith("view=")) Assert.Equal(expected, result.GetProperty("counts").GetProperty(query[5..]).GetInt32());
        }
        var original = (await admin.GetFromJsonAsync<JsonElement>(Path, Token)).EnumerateArray().ToArray();
        Assert.DoesNotContain(original, r => r.TryGetProperty("id", out _));
        foreach (var sort in new[] { "customer", "state", "workspace", "address", "expiry", "report", "visible" })
        foreach (var direction in new[] { "asc", "desc" })
        {
            var ids = new List<Guid>();
            string? cursor = null;
            do
            {
                var page = await Get($"sort={sort}&direction={direction}" + (cursor == null ? "" : "&cursor=" + cursor));
                ids.AddRange(page.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()));
                cursor = page.GetProperty("nextCursor").GetString();
            } while (cursor != null);
            string? Value(JsonElement row) => sort switch
            {
                "state" => row.GetProperty("state").GetString() switch { "ready" => "Connected", "needs_attention" => "Needs attention",
                    "not_configured" => "Not set up", _ => "Unavailable" },
                "visible" => !row.GetProperty("showToCustomer").GetBoolean() ? "Hidden" : row.GetProperty("status").GetString() != "active"
                    ? "Hidden while suspended" : row.GetProperty("portalVisible").GetBoolean() ? "Visible" : "Access paused",
                _ => row.GetProperty(sort switch { "customer" => "name", "workspace" => "flytimpCustomerName",
                    "address" => "baseUrl", "expiry" => "credentialExpiresAt", _ => "summaryAt" }).GetString()
            };
            var expected = original.OrderBy(Value, PageCursor.Order(direction == "desc"));
            Assert.Equal(expected.ThenBy(row => row.GetProperty("customerId").GetGuid())
                .Select(row => row.GetProperty("customerId").GetGuid()), ids);
        }
        var mark = first.GetProperty("nextCursor").GetString();
        foreach (var invalid in new[] { "sort=x", "direction=up", "view=no", "search=%0A", "search=" + new string('a', 257),
            "customerId=bad", "q=x", "view=&view=", "cursor=bad", "view=ready&cursor=" + mark })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Page + invalid, Token)).StatusCode);
        var removed = first.GetProperty("items")[0].GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(async db =>
        {
            await db.FlytimpLinks.Where(l => l.CustomerId == removed).ExecuteDeleteAsync(Token);
            await db.Customers.Where(c => c.Id == removed).ExecuteDeleteAsync(Token);
            db.Customers.AddRange(Customer("Before"), Customer("ZZZ"));
            return await db.SaveChangesAsync(Token);
        });
        var after = await Get("cursor=" + mark);
        Assert.Equal(111, after.GetProperty("total").GetInt32());
        var previous = first.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).ToHashSet();
        Assert.DoesNotContain(after.GetProperty("items").EnumerateArray(), row => previous.Contains(row.GetProperty("id").GetGuid()));
        foreach (var client in new[] { await host.AddPartnerAsync("Partner.DeviceOperator"), (await host.AddCustomerAsync()).Client })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Page + "customerId=" + rows[0].Id, Token)).StatusCode);
    }
}
