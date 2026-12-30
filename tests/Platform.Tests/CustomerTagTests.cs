using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class CustomerTagRuleTests
{
    [Theory]
    [InlineData("  VIP  ", "VIP")]
    [InlineData("Key \t account", null)]
    [InlineData("Key    account", "Key account")]
    [InlineData("Key\u00a0\u2003account", "Key account")]
    [InlineData("a", "a")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("bad\u0000tag", null)]
    [InlineData("bad\ntag", null)]
    [InlineData("bad\u007ftag", null)]
    [InlineData("bad\u200btag", null)]
    [InlineData("bad\u2028tag", null)]
    [InlineData("\ud800", null)]
    [InlineData("Cafe\u0301", "Caf\u00e9")]
    public void One_tag_is_trimmed_collapsed_and_free_of_control_characters(string input, string? expected)
    {
        var problem = CustomerTags.Normalize(input, out var tag);
        if (expected == null) Assert.NotNull(problem);
        else
        {
            Assert.Null(problem);
            Assert.Equal(expected, tag);
        }
    }

    [Fact]
    public void A_tag_has_one_to_thirty_two_characters_after_trimming()
    {
        Assert.Null(CustomerTags.Normalize("  " + new string('a', 32) + "  ", out _));
        Assert.NotNull(CustomerTags.Normalize(new string('a', 33), out _));
        // Characters are counted as people see them, not as UTF-16 units.
        Assert.Null(CustomerTags.Normalize(string.Concat(Enumerable.Repeat("😀", 32)), out _));
        Assert.NotNull(CustomerTags.Normalize(string.Concat(Enumerable.Repeat("😀", 33)), out _));
        Assert.NotNull(CustomerTags.Normalize(null, out _));
    }

    [Fact]
    public void A_list_has_at_most_ten_tags_without_duplicates_and_uses_the_spelling_in_use()
    {
        Assert.Null(CustomerTags.Prepare(Enumerable.Range(1, 10).Select(n => "tag " + n), [], out var ten));
        Assert.Equal(10, ten.Length);
        Assert.NotNull(CustomerTags.Prepare(Enumerable.Range(1, 11).Select(n => "tag " + n), [], out _));
        Assert.NotNull(CustomerTags.Prepare(Enumerable.Range(1, 41).Select(n => "tag " + n), [], out _));
        // Duplicates are removed first, whatever their case or spacing, so 11 spellings of 10 tags still fit.
        Assert.Null(CustomerTags.Prepare([.. Enumerable.Range(1, 10).Select(n => "tag " + n), "TAG  1"], [], out var same));
        Assert.Equal(10, same.Length);

        Assert.Null(CustomerTags.Prepare(["vip", "VIP", " Vip "], [], out var first));
        Assert.Equal(["vip"], first);
        Assert.Null(CustomerTags.Prepare(["vip", "Zebra", "alpha"], ["VIP", "ZEBRA"], out var spelled));
        Assert.Equal(["alpha", "VIP", "ZEBRA"], spelled);
        Assert.NotNull(CustomerTags.Prepare(["fine", null], [], out _));
        Assert.NotNull(CustomerTags.Prepare(null, [], out _));
        Assert.Null(CustomerTags.Prepare([], [], out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void The_customer_entity_never_serialises_its_tags()
    {
        var json = JsonSerializer.Serialize(new Customer { Tags = ["secret-label"] });
        Assert.DoesNotContain("secret-label", json);
        Assert.DoesNotContain("\"tags\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tags", JsonSerializer.Serialize(new CustomerSummary(), JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tags", JsonSerializer.Serialize(new CustomerListItem(), JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class CustomerTagTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Unique(string name = "tag") => name + "-" + Guid.NewGuid().ToString("N")[..10];
    private static string Path(Guid id) => $"/api/v1/admin/customers/{id}/tags";
    private static string Filter(params string[] tags) => "tags=" + Uri.EscapeDataString(JsonSerializer.Serialize(tags));

    private static Task<HttpResponseMessage> Put(HttpClient client, Guid id, string[] tags, string[]? original = null) =>
        client.PutAsJsonAsync(Path(id), new { tags, original = original ?? [] }, Token);

    private async Task<string[]> Stored(Guid id) => await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id).Select(c => c.Tags).SingleAsync(Token));
    private static async Task<string[]> Names(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?" + query, Token)).GetProperty("items")
            .EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task Only_exact_partner_administrators_read_or_change_tags()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var tag = Unique();
        var admin = await host.AddPartnerAsync();
        var clients = new List<HttpClient> { await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") };
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader" })
            clients.Add((await host.AddCustomerAsync(role)).Client);
        foreach (var client in clients)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Put(client, customer.Id, [tag])).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/customers/tags", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/customers/export?columns=customer,tags", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/customers/page?" + Filter(tag), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/admin/customers/{customer.Id}", Token)).StatusCode);
        }
        Assert.Empty(await Stored(customer.Id));
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, customer.Id, [tag])).StatusCode);
        Assert.Equal([tag], await Stored(customer.Id));
    }

    [Fact]
    public async Task A_change_is_saved_audited_and_visible_in_the_list_the_detail_and_the_suggestions()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var a = Unique("Alpha");
        var b = Unique("Beta");
        var saved = await (await Put(admin, customer.Id, [b, "  " + a.ToUpperInvariant() + "  ", a])).Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal([a.ToUpperInvariant(), b], saved.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var row = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?" + Filter(b), Token)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == customer.Id);
        Assert.Equal([a.ToUpperInvariant(), b], row.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal([a.ToUpperInvariant(), b], (await admin.GetFromJsonAsync<CustomerDetail>($"/api/admin/customers/{customer.Id}", Token))!.Tags);
        var suggestions = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/tags", Token)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToArray();
        Assert.Contains(b, suggestions);

        // Removing one tag is the undo. A tag that no customer has any longer is no longer suggested.
        (await Put(admin, customer.Id, [a.ToUpperInvariant()], [a, b])).EnsureSuccessStatusCode();
        suggestions = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/tags", Token)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToArray();
        Assert.DoesNotContain(b, suggestions);
        Assert.Contains(a.ToUpperInvariant(), suggestions);

        // Saving the same set again, in another order or case, writes nothing.
        (await Put(admin, customer.Id, [a], [a.ToUpperInvariant()])).EnsureSuccessStatusCode();
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == customer.Id && e.Action == "customer.tags.changed").OrderBy(e => e.CreatedAt).ToListAsync(Token));
        Assert.Equal(2, events.Count);
        Assert.All(events, e => { Assert.Equal("success", e.Result); Assert.NotNull(e.UserId); Assert.Equal(customer.Id, e.TargetId); });
        using var first = JsonDocument.Parse(events[0].Detail!);
        Assert.Equal([a.ToUpperInvariant(), b], first.RootElement.GetProperty("added").EnumerateArray().Select(t => t.GetString()));
        using var second = JsonDocument.Parse(events[1].Detail!);
        Assert.Equal([b], second.RootElement.GetProperty("removed").EnumerateArray().Select(t => t.GetString()));
        Assert.Empty(second.RootElement.GetProperty("added").EnumerateArray());
    }

    [Fact]
    public async Task Rejected_input_changes_nothing_and_names_the_problem()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var keep = Unique();
        (await Put(admin, customer.Id, [keep])).EnsureSuccessStatusCode();
        foreach (var bad in new[] { new[] { "" }, ["a\u0000b"], ["tab\there"], [new string('x', 33)], Enumerable.Range(1, 11).Select(n => "t" + n).ToArray() })
        {
            var response = await Put(admin, customer.Id, bad, [keep]);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace((await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString()));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Path(customer.Id), new { tags = new[] { "x" } }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Path(customer.Id), new { original = new[] { keep } }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Path(customer.Id), new { tags = new string?[] { null }, original = new[] { keep } }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(admin, Guid.NewGuid(), ["x"])).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(admin, customer.Id, ["x"], ["other"])).StatusCode);
        Assert.Equal(await Stored(customer.Id), (await (await Put(admin, customer.Id, ["x"], ["other"])).Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("tags").Deserialize<string[]>());
        Assert.Equal([keep], await Stored(customer.Id));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == customer.Id && e.Action == "customer.tags.changed", Token)));
    }

    [Fact]
    public async Task One_spelling_is_used_across_customers()
    {
        var admin = await host.AddPartnerAsync();
        var one = (await host.AddCustomerAsync()).Customer;
        var two = (await host.AddCustomerAsync()).Customer;
        var tag = "Mixed-" + Guid.NewGuid().ToString("N")[..8];
        (await Put(admin, one.Id, [tag])).EnsureSuccessStatusCode();
        (await Put(admin, two.Id, [tag.ToLowerInvariant().Replace("  ", " ") + "  "])).EnsureSuccessStatusCode();
        Assert.Equal([tag], await Stored(two.Id));
        var spellings = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/tags", Token)).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString()!).Where(n => n.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal([tag], spellings);
    }

    [Fact]
    public async Task Two_people_saving_at_once_never_lose_a_change_or_create_two_spellings()
    {
        var admin = await host.AddPartnerAsync();
        for (var round = 0; round < 5; round++)
        {
            var customer = (await host.AddCustomerAsync()).Customer;
            var tags = new[] { Unique("left"), Unique("right") };
            var results = await Task.WhenAll(tags.Select(tag => Put(admin, customer.Id, [tag])));
            var codes = results.Select(r => r.StatusCode).Order().ToArray();
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], codes);
            var winner = tags[Array.FindIndex(results, r => r.StatusCode == HttpStatusCode.OK)];
            Assert.Equal([winner], await Stored(customer.Id));
            Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == customer.Id && e.Action == "customer.tags.changed", Token)));
        }

        var first = (await host.AddCustomerAsync()).Customer;
        var second = (await host.AddCustomerAsync()).Customer;
        var name = "Race-" + Guid.NewGuid().ToString("N")[..8];
        var answers = await Task.WhenAll(Put(admin, first.Id, [name]), Put(admin, second.Id, [name.ToUpperInvariant()]));
        Assert.All(answers, r => r.EnsureSuccessStatusCode());
        var stored = (await Stored(first.Id)).Concat(await Stored(second.Id)).Distinct().ToArray();
        Assert.Single(stored);
    }

    [Fact]
    public async Task The_list_searches_and_filters_by_tag_and_keeps_its_counts_and_pages_honest()
    {
        var admin = await host.AddPartnerAsync();
        var red = Unique("Red");
        var blue = Unique("Blue");
        var a = (await host.AddCustomerAsync(configure: c => { c.Name = "Tagged A " + red; c.Tags = [red]; })).Customer;
        var b = (await host.AddCustomerAsync(configure: c => { c.Name = "Tagged B " + red; c.Tags = [blue, red]; c.Status = "suspended"; })).Customer;
        var c = (await host.AddCustomerAsync(configure: x => { x.Name = "Tagged C " + red; x.Tags = [Unique("Other")]; })).Customer;
        var plain = (await host.AddCustomerAsync(configure: x => x.Name = "Tagged D " + red)).Customer;

        // The search finds a tag by part of its name, ignoring case.
        var found = await Names(admin, "search=" + Uri.EscapeDataString(blue.ToUpperInvariant()[..8]));
        Assert.Equal([b.Name], found.Where(n => n.StartsWith("Tagged")).ToArray());
        Assert.Equal(4, (await Names(admin, "search=" + Uri.EscapeDataString(red))).Length);

        // Several tags match any of them. The status counts follow the filter.
        var any = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?search=" + Uri.EscapeDataString("Tagged") + "&" + Filter(blue.ToLowerInvariant(), red), Token);
        Assert.Equal(new[] { a.Name, b.Name }.Order(), any.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Where(n => n.StartsWith("Tagged")).Order());
        Assert.Equal(1, any.GetProperty("counts").GetProperty("suspended").GetInt32());
        // "No tags" alone lists customers without tags. Together with a tag it adds them to that tag's customers.
        var none = await Names(admin, "search=" + Uri.EscapeDataString("Tagged") + "&untagged=true");
        Assert.Equal([plain.Name], none.Where(n => n.StartsWith("Tagged")).ToArray());
        var both = (await Names(admin, "search=" + Uri.EscapeDataString("Tagged") + "&untagged=true&" + Filter(blue))).Where(n => n.StartsWith("Tagged")).Order().ToArray();
        Assert.Equal(new[] { b.Name, plain.Name }.Order(), both);
        Assert.Equal([a.Name], (await Names(admin, "status=active&" + Filter(red))).Where(n => n.StartsWith("Tagged A")).ToArray());

        // The filter and the editor agree on what one tag is, also where PostgreSQL would lower a letter differently.
        var greek = Unique("ΟΔΟσ");
        var unicode = (await host.AddCustomerAsync(configure: x => { x.Name = "Unicode " + greek; x.Tags = [greek]; })).Customer;
        Assert.Equal([unicode.Name], await Names(admin, Filter(greek.Replace('σ', 'ς'))));
        Assert.Equal([unicode.Name], await Names(admin, Filter(greek.Replace('σ', 'Σ'))));
        Assert.Equal([unicode.Name], await Names(admin, "search=" + Uri.EscapeDataString(greek.Replace('σ', 'ς'))));
        Assert.Empty(await Names(admin, Filter(greek.Replace('Ο', 'O'))));
        // The browser follows the same rule: letters outside ASCII never equal an ASCII letter.
        Assert.False(Platform.Core.Modules.Customers.CustomerTags.SameSet(["ı"], ["I"]));
        Assert.False(Platform.Core.Modules.Customers.CustomerTags.SameSet(["ſ"], ["S"]));
        // A chosen tag that nobody has any longer matches nobody. It does not switch the filter off.
        Assert.Empty(await Names(admin, Filter(Unique("Gone"))));

        // Paging keeps the tag filter in the cursor.
        var page = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?" + Filter(red), Token);
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        foreach (var bad in new[] { "tags=notjson", "tags=" + Uri.EscapeDataString("{}"), "tags=" + Uri.EscapeDataString("[]"), "tags=" + Uri.EscapeDataString("[\"\"]"),
            "tags=" + Uri.EscapeDataString("[\"a\\u0000\"]"), "tags=" + Uri.EscapeDataString("[1]"), "untagged=yes", "untagged=false&untagged=true",
            Filter(Enumerable.Range(1, 11).Select(n => "t" + n).ToArray()), "tags=" + Uri.EscapeDataString("[\"" + new string('a', 40) + "\"]") })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/admin/customers/page?" + bad, Token)).StatusCode);
        var many = Enumerable.Range(0, 60).Select(n => new Customer
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString(), PartnerCenterId = "p", Name = "Paged " + n.ToString("D2"),
            Tags = [blue + "-paged"], CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        }).ToArray();
        await host.UseDatabaseAsync(db => { db.Customers.AddRange(many); return db.SaveChangesAsync(Token); });
        var one = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?" + Filter(blue + "-paged"), Token);
        Assert.Equal(50, one.GetProperty("items").GetArrayLength());
        var cursor = Uri.EscapeDataString(one.GetProperty("nextCursor").GetString()!);
        var two = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customers/page?cursor=" + cursor + "&" + Filter(blue + "-paged"), Token);
        Assert.Equal(10, two.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/admin/customers/page?cursor=" + cursor + "&" + Filter(red), Token)).StatusCode);
    }

    [Fact]
    public async Task The_export_follows_the_chosen_columns_guards_formulas_and_is_audited()
    {
        var admin = await host.AddPartnerAsync();
        var marker = Unique("Exp");
        var customer = (await host.AddCustomerAsync(configure: c => { c.Name = "Export " + marker; c.Tags = ["=1+1", marker, "@cmd, x"]; })).Customer;
        await host.AddCustomerAsync(configure: c => { c.Name = "Export other " + marker; });
        var response = await admin.GetAsync("/api/v1/admin/customers/export?columns=customer,tags,status&search=" + Uri.EscapeDataString(marker), Token);
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("text/csv", response.Content.Headers.ContentType!.ToString());
        var lines = (await response.Content.ReadAsStringAsync(Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("Customer,Tags,Status", lines[0]);
        Assert.Equal(3, lines.Length);
        var tagged = Assert.Single(lines, l => l.StartsWith("Export " + marker));
        Assert.Contains($",\"'=1+1; {marker}; @cmd, x\",", tagged);
        Assert.EndsWith(",active", tagged);

        // Without the column there are no tags, and the filter narrows the file like the list.
        var without = await (await admin.GetAsync("/api/v1/admin/customers/export?columns=customer,tenant&" + Filter(marker), Token)).Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("=1+1", without);
        Assert.Equal(["Customer,Tenant ID", $"Export {marker},{customer.TenantId}"], without.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')));
        foreach (var bad in new[] { "columns=tags", "columns=customer,customer", "columns=customer,open", "columns=", "", "columns=customer&status=x", "columns=customer&sort=name" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/admin/customers/export?" + bad, Token)).StatusCode);
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.Action == "customers.exported").ToListAsync(Token));
        Assert.True(events.Count >= 2);
        Assert.DoesNotContain(events, e => e.Detail!.Contains(marker));
    }

    [Fact]
    public async Task Customers_and_partner_staff_without_the_tag_right_never_see_the_change_in_activity()
    {
        var admin = await host.AddPartnerAsync();
        var operatorClient = await host.AddPartnerAsync("Partner.DeviceOperator");
        var tag = Unique("Quiet");
        var viewers = new List<(SignedInCustomer Customer, string Role)>();
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader" })
            viewers.Add((await host.AddCustomerAsync(role, c => c.AllowedModules = ["autopilot", "licenses", "azure"]), role));
        var main = viewers[0].Customer.Customer;
        (await Put(admin, main.Id, [tag])).EnsureSuccessStatusCode();
        foreach (var (customer, _) in viewers)
        {
            Assert.DoesNotContain(tag, await (await customer.Client.GetAsync($"/api/v1/customers/{customer.Customer.Id}/activity?limit=100", Token)).Content.ReadAsStringAsync(Token));
            Assert.DoesNotContain("tags", await (await customer.Client.GetAsync($"/api/v1/customers/{customer.Customer.Id}/activity?limit=100", Token)).Content.ReadAsStringAsync(Token), StringComparison.OrdinalIgnoreCase);
        }
        // Staff reading the customer's activity in the portal view are shown customer actions only.
        Assert.DoesNotContain(tag, await (await admin.GetAsync($"/api/v1/customers/{main.Id}/activity?limit=100", Token)).Content.ReadAsStringAsync(Token));
        var forOperator = await (await operatorClient.GetAsync("/api/v1/admin/activity?limit=100", Token)).Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain(tag, forOperator);
        Assert.DoesNotContain("tags", forOperator, StringComparison.OrdinalIgnoreCase);
        var staff = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/activity?customerId={main.Id}&limit=100", Token);
        var entry = Assert.Single(staff.GetProperty("items").EnumerateArray(), i => i.GetProperty("message").GetString() == "Changed the customer’s tags.");
        Assert.Equal("Added: " + tag, entry.GetProperty("target").GetString());
        Assert.Equal("customers", entry.GetProperty("area").GetString());

        // The search finds the change by the text it shows, but only for partner administrators.
        async Task<int> Found(HttpClient client, string url) => (await client.GetFromJsonAsync<JsonElement>(url, Token)).GetProperty("items").GetArrayLength();
        (await Put(admin, main.Id, [], [tag])).EnsureSuccessStatusCode();
        Assert.Equal(2, await Found(admin, "/api/v1/admin/activity?search=" + tag.ToUpperInvariant()));
        Assert.Equal(1, await Found(admin, "/api/v1/admin/activity?limit=1&search=" + Uri.EscapeDataString("Removed: " + tag)));
        Assert.Equal(0, await Found(operatorClient, "/api/v1/admin/activity?search=" + tag));
        Assert.Equal(0, await Found(viewers[0].Customer.Client, $"/api/v1/customers/{main.Id}/activity?search=" + tag));
    }

    [Fact]
    public async Task An_api_credential_does_not_learn_that_tags_changed()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        (await Put(admin, customer.Id, [Unique("Quiet")], customer.Tags)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new Platform.Core.Entities.AuditEvent { Id = Guid.NewGuid(), CustomerId = customer.Id, Action = "licenses.commerce_action.created", CreatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync(Token);
        });
        var issued = await admin.PostAsJsonAsync("/api/v1/admin/certificate/credentials", new { name = "Activity", actions = new[] { "activity:read", "customers:read" }, customerIds = new[] { customer.Id }, canRead = false }, Token);
        issued.EnsureSuccessStatusCode();
        using var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await issued.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("token").GetString());
        // The page size counts only what the credential may read, so nothing hints at a hidden entry.
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/v1/integration/customers/{customer.Id}/activity?limit=1", Token);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        Assert.Equal("licenses", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("area").GetString());
        Assert.DoesNotContain("tags", await client.GetStringAsync("/api/v1/integration/customers", Token), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Other_staff_answers_about_a_customer_do_not_carry_tags()
    {
        var admin = await host.AddPartnerAsync();
        var tag = Unique("Hidden");
        var customer = (await host.AddCustomerAsync(configure: c => c.Tags = [tag])).Customer;
        var answers = new List<string>();
        async Task Read(Task<HttpResponseMessage> request) => answers.Add(await (await request).Content.ReadAsStringAsync(Token));
        await Read(admin.GetAsync("/api/admin/customers", Token));
        await Read(admin.GetAsync("/api/v1/admin/customers/directory", Token));
        await Read(admin.GetAsync("/api/v1/admin/customers/picker?search=" + customer.Name, Token));
        await Read(admin.GetAsync($"/api/v1/admin/customers/selection?customerId={customer.Id}", Token));
        await Read(admin.GetAsync("/api/v1/admin/customers/overview", Token));
        await Read(admin.PatchAsJsonAsync($"/api/admin/customers/{customer.Id}/autopilot-partner-center-sync", new { enabled = true }, Token));
        await Read(admin.PatchAsJsonAsync($"/api/v1/admin/customers/{customer.Id}/licenses", new { syncEnabled = true, commerceMode = "view_only" }, Token));
        await Read(admin.PostAsync($"/api/admin/customers/{customer.Id}/suspend", null, Token));
        await Read(admin.PostAsync($"/api/v1/admin/customers/{customer.Id}/reactivate", null, Token));
        await Read(admin.PatchAsJsonAsync($"/api/admin/customers/{customer.Id}/modules", new { allowedModules = new[] { "autopilot" }, originalAllowedModules = customer.AllowedModules }, Token));
        Assert.Equal(10, answers.Count);
        Assert.All(answers, text => Assert.DoesNotContain(tag, text));
        var operatorClient = await host.AddPartnerAsync("Partner.DeviceOperator");
        Assert.DoesNotContain(tag, await (await operatorClient.GetAsync("/api/admin/customers", Token)).Content.ReadAsStringAsync(Token));
        Assert.DoesNotContain(tag, await (await operatorClient.GetAsync($"/api/v1/admin/customers/selection?customerId={customer.Id}", Token)).Content.ReadAsStringAsync(Token));
    }
}

// The column is added by a migration that the previous release does not know. Keep it in its own database.
public sealed class CustomerTagMigrationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Previous = "20261230110017_AddAccountingConnection";
    private const string Current = "20261230111502_AddCustomerTags";

    // The insert of the previous release: it lists the columns it knows and nothing else.
    private static Task<int> PreviousInsert(Platform.Core.Infrastructure.PlatformDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO customers (id, tenant_id, name, partner_center_id, status, created_at, updated_at)
            VALUES ({id}, {Guid.NewGuid().ToString()}, 'Test', 'Test', 'active', now(), now())
            """, Token);

    private static Task<string> TagsOf(Platform.Core.Infrastructure.PlatformDbContext db, Guid id) =>
        db.Database.SqlQuery<string>($"SELECT coalesce(tags::text, 'NULL') AS \"Value\" FROM customers WHERE id = {id}").SingleAsync(Token);

    [Fact]
    public async Task The_column_is_added_empty_accepts_the_previous_release_and_can_be_removed_again()
    {
        await host.UseDatabaseAsync(async db =>
        {
            Assert.False(db.Database.HasPendingModelChanges());
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous, Token);
            var existing = Guid.NewGuid();
            await PreviousInsert(db, existing);
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'customers' AND column_name = 'tags'").SingleAsync(Token));

            await migrator.MigrateAsync(Current, Token);
            Assert.Equal("{}", await TagsOf(db, existing));
            var column = await db.Database.SqlQuery<string>($"""
                SELECT is_nullable || '/' || udt_name || '/' || (column_default IS NOT NULL)::text AS "Value"
                FROM information_schema.columns WHERE table_name = 'customers' AND column_name = 'tags'
                """).SingleAsync(Token);
            Assert.Equal("NO/_text/true", column);

            // The previous release can still add customers once the column exists.
            var added = Guid.NewGuid();
            await PreviousInsert(db, added);
            Assert.Equal("{}", await TagsOf(db, added));

            await db.Database.ExecuteSqlAsync($"UPDATE customers SET tags = ARRAY['kept'] WHERE id = {added}", Token);
            await migrator.MigrateAsync(Previous, Token);
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'customers' AND column_name = 'tags'").SingleAsync(Token));
            Assert.Equal(2, await db.Customers.CountAsync(c => c.Id == existing || c.Id == added, Token));
            await db.Database.MigrateAsync(Token);
            Assert.Equal("{}", await TagsOf(db, added));
            Assert.Contains(Current, await db.Database.GetAppliedMigrationsAsync(Token));
            return true;
        });
    }
}
