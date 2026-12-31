using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Entities;
using Platform.Core.Models;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class ChangeRequestTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    private const string Queue = "/api/v1/admin/change-requests";
    private static string Path(Guid id) => $"/api/v1/customers/{id}/change-requests";
    private static string StaffPath(Guid id) => $"/api/v1/admin/customers/{id}/change-requests";
    private static string Identities(Guid id) => $"/api/v1/admin/customers/{id}/identities";

    private async Task<(Customer Customer, WebApplicationFactory<Program> App)> Setup(ApiFactory factory)
    {
        var customer = (await db.AddLegacyCustomerAsync(configure: c =>
        {
            c.PortalSignInEnabled = true;
            c.AllowedModules = ["change-requests"];
        })).Customer;
        var connection = await db.UseDatabaseAsync(async d =>
        {
            d.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner, DisplayName = "Reviewer" });
            await d.SaveChangesAsync(Token);
            return d.Database.GetConnectionString();
        });
        return (customer, Create(factory, connection));
    }

    private HttpClient Admin(WebApplicationFactory<Program> app) => Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));

    private async Task<string> Approve(HttpClient staff, HttpClient client, Guid customerId, bool? grant)
    {
        Assert.Equal(OK, (await client.PostAsync(SignIn, null, Token)).StatusCode);
        var path = Identities(customerId);
        var person = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(path, Token))!, p => p.GetProperty("status").GetString() == "Pending");
        var url = $"{path}/{person.GetProperty("id").GetGuid()}";
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(url + "/approve", new
        {
            expectedState = "Pending", expectedRevision = "initial", role = CustomerRoles.Admin, mayRequestChanges = grant
        }, Token)).StatusCode);
        return url;
    }

    [Fact]
    public async Task Only_a_current_customer_grant_opens_the_module_even_with_claims_and_a_live_session()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId, claims => claims["roles"] = new[] { CustomerRoles.ChangeRequester }));
        var path = Path(c.Id);
        var identity = await Approve(staff, client, c.Id, null);
        async Task Set(string role, bool? grant = null)
        {
            var row = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(Identities(c.Id), Token))!);
            var input = new { expectedState = "Approved", role, mayRequestChanges = grant, expectedRevision = row.GetProperty("revision").GetString() };
            Assert.Equal(NoContent, (await staff.PostAsJsonAsync(identity + "/change-role", input, Token)).StatusCode);
        }
        foreach (var role in CustomerRoles.All)
        {
            await Set(role);
            Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        }
        await Set(CustomerRoles.Viewer, true);
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(identity + "/change-role",
            new { expectedState = "Approved", role = CustomerRoles.DeviceOperator }, Token)).StatusCode);
        var manifest = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/modules", Token);
        Assert.True(Assert.Single(manifest!, m => m.GetProperty("key").GetString() == "change-requests")
            .GetProperty("enabled").GetBoolean());
        Assert.Equal(OK, (await client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Path((await db.AddLegacyCustomerAsync()).Customer.Id), Token)).StatusCode);
        Assert.Equal(Forbidden, (await staff.GetAsync(path, Token)).StatusCode);
        hold.Held = true;
        Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        hold.Held = false;
        await db.UseDatabaseAsync(d => d.Customers.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AllowedModules, new string[0]), Token));
        Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        await db.UseDatabaseAsync(d => d.Customers.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.AllowedModules, new[] { "change-requests" }).SetProperty(x => x.Status, "suspended"), Token));
        Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        await db.UseDatabaseAsync(d => d.Customers.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "active"), Token));
        Assert.Equal(OK, (await client.GetAsync(path, Token)).StatusCode);
        await Set(CustomerRoles.Viewer, false);
        Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
    }

    [Fact]
    public async Task Recovery_invalidates_open_grant_editors_without_changing_decision_time()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        var url = await Approve(staff, client, c.Id, true);
        async Task<JsonElement> Person() => Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(Identities(c.Id), Token))!);
        var before = await Person();
        var input = new { clientKey = Guid.NewGuid(), kind = "disable_user", subjectAddress = "account@example.test" };
        Assert.Equal(OK, (await client.PostAsJsonAsync(Path(c.Id), input, Token)).StatusCode);
        foreach (var action in new[] { "stage", "startup", "open" })
            Assert.True(await db.UseDatabaseAsync(d => d.Access.RunAsync(action, token: Token)));
        var after = await Person();
        Assert.Equal(before.GetProperty("decidedAt").GetString(), after.GetProperty("decidedAt").GetString());
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync(url + "/change-role", new
        {
            expectedState = "Approved", expectedRevision = before.GetProperty("revision").GetString(),
            role = CustomerRoles.Admin, mayRequestChanges = true
        }, Token)).StatusCode);
        var page = await staff.GetFromJsonAsync<JsonElement>($"{Queue}?customerId={c.Id}", Token);
        Assert.False(Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("authorCanRequest").GetBoolean());
    }

    [Fact]
    public async Task Parallel_submissions_stop_at_one_hundred_open_requests_but_retries_work()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        await Approve(staff, client, c.Id, true);
        var user = (await client.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid();
        await db.UseDatabaseAsync(async d =>
        {
            d.ChangeRequests.AddRange(Enumerable.Range(1, 99).Select(n => new ChangeRequest
            {
                Id = Guid.NewGuid(), CustomerId = c.Id, CreatedByUserId = user, ClientKey = Guid.NewGuid(),
                Kind = "enable_user", SubjectAddress = $"test{n}@example.test", CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow, Status = n == 1 ? "approved" : "pending",
                DecidedAt = n == 1 ? DateTimeOffset.UtcNow : null, DecidedBy = n == 1 ? user : null
            }));
            return await d.SaveChangesAsync(Token);
        });
        var inputs = new[] { "one", "two" }.Select(name => new { clientKey = Guid.NewGuid(), kind = "enable_user",
            subjectAddress = $"{name}@example.test" }).ToArray();
        var replies = await Task.WhenAll(inputs.Select(input => client.PostAsJsonAsync(Path(c.Id), input, Token)));
        var success = Assert.Single(replies, reply => reply.StatusCode == OK);
        Assert.Contains("100 open requests", await Assert.Single(replies, reply => reply.StatusCode == Conflict).Content.ReadAsStringAsync(Token));
        Assert.Equal(OK, (await client.PostAsJsonAsync(Path(c.Id), inputs[Array.IndexOf(replies, success)], Token)).StatusCode);
    }

    [Fact]
    public async Task Removal_committed_while_submission_waits_prevents_creation()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        await Approve(staff, client, c.Id, true);
        await db.UseDatabaseAsync(async d =>
        {
            await using var tx = await d.Database.BeginTransactionAsync(Token);
            await d.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {c.Id} FOR NO KEY UPDATE", Token);
            var identity = await d.CustomerIdentities.SingleAsync(i => i.CustomerId == c.Id, Token);
            identity.MayRequestChanges = false;
            await d.SaveChangesAsync(Token);
            var submit = client.PostAsJsonAsync(Path(c.Id), new
            {
                clientKey = Guid.NewGuid(), kind = "enable_user", subjectAddress = "account@example.test"
            }, Token);
            await GuestSuspensionTests.WaitForLock(d, submit);
            await tx.CommitAsync(Token);
            Assert.Equal(Forbidden, (await submit).StatusCode);
            Assert.False(await d.ChangeRequests.AnyAsync(r => r.CustomerId == c.Id, Token));
            return true;
        });
    }

    [Fact]
    public async Task Guest_claims_and_non_administrator_staff_cannot_open_the_queues()
    {
        var guest = await db.AddLegacyCustomerAsync("Customer.Admin+Customer.ChangeRequester", c => c.AllowedModules = ["change-requests"]);
        Assert.Equal(Forbidden, (await guest.Client.GetAsync(Path(guest.Customer.Id), Token)).StatusCode);
        var withoutRole = await db.AddLegacyCustomerAsync(CustomerRoles.ChangeRequester);
        Assert.Equal(Forbidden, (await withoutRole.Client.GetAsync(Me, Token)).StatusCode);
        foreach (var role in new[] { "Partner.DeviceOperator", "Partner.Other", "Partner.admin" })
        {
            using var user = await db.AddPartnerAsync(role);
            Assert.Equal(Forbidden, (await user.GetAsync(Queue, Token)).StatusCode);
            var modules = await user.GetAsync("/api/v1/modules", Token);
            if (modules.IsSuccessStatusCode)
                Assert.False(Assert.Single((await modules.Content.ReadFromJsonAsync<JsonElement[]>(Token))!, m =>
                    m.GetProperty("key").GetString() == "change-requests").GetProperty("enabled").GetBoolean());
            else Assert.Equal(Forbidden, modules.StatusCode);
            Assert.Equal(Forbidden, (await user.DeleteAsync($"{StaffPath(guest.Customer.Id)}/{Guid.NewGuid()}", Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Simultaneous_duplicates_and_opposites_have_one_winner_and_only_complete_after_review()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        await Approve(staff, client, c.Id, true);
        var path = Path(c.Id);
        var inputs = new[] { "disable_user", "enable_user", "disable_user" }
            .Select((kind, index) => new { kind, clientKey = Guid.NewGuid(), subjectAddress = index == 0 ? "Test@example.test" : "test@example.test" }).ToArray();
        var replies = await Task.WhenAll(inputs.Select(input => client.PostAsJsonAsync(path, input, Token)));
        var winner = Assert.Single(replies, r => r.StatusCode == OK);
        Assert.Equal(2, replies.Count(r => r.StatusCode == Conflict));
        var id = (await winner.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var retry = await client.PostAsJsonAsync(path, inputs[Array.IndexOf(replies, winner)], Token);
        Assert.Equal(id, (await retry.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid());
        var url = $"{StaffPath(c.Id)}/{id}";
        Assert.Equal(NotFound, (await staff.DeleteAsync($"{StaffPath((await db.AddLegacyCustomerAsync()).Customer.Id)}/{id}", Token)).StatusCode);
        Assert.Equal(BadRequest, (await staff.PostAsJsonAsync(url + "/decision", new { action = "reject", expectedStatus = "pending" }, Token)).StatusCode);
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(url + "/decision", new { action = "approve", expectedStatus = "pending" }, Token)).StatusCode);
        Assert.Equal(Conflict, (await client.PostAsync($"{path}/{id}/withdraw", null, Token)).StatusCode);
        Assert.Equal(Conflict, (await staff.DeleteAsync(url, Token)).StatusCode);
        var page = await staff.GetFromJsonAsync<JsonElement>($"{Queue}?customerId={c.Id}&status=approved&search=test", Token);
        var checks = Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("checklist").EnumerateArray()
            .Select(item => item.GetProperty("code").GetString()).ToArray();
        Assert.Equal(BadRequest, (await staff.PostAsJsonAsync(url + "/complete", new { confirmed = checks.Skip(1) }, Token)).StatusCode);
        using var operatorClient = await db.AddPartnerAsync();
        Assert.Equal(NoContent, (await operatorClient.PostAsJsonAsync(url + "/complete", new { confirmed = checks }, Token)).StatusCode);
        var reviewed = await staff.GetFromJsonAsync<JsonElement>($"{Queue}?customerId={c.Id}", Token);
        var partnerItem = Assert.Single(reviewed.GetProperty("items").EnumerateArray());
        Assert.True(partnerItem.GetProperty("authorCanRequest").GetBoolean());
        Assert.Equal("Reviewer", partnerItem.GetProperty("decidedByName").GetString());
        Assert.Equal("Test user", partnerItem.GetProperty("completedByName").GetString());
        var portal = await client.GetFromJsonAsync<JsonElement>(path, Token);
        var customerItem = Assert.Single(portal.GetProperty("items").EnumerateArray());
        Assert.False(customerItem.TryGetProperty("authorCanRequest", out _));
        Assert.Null(customerItem.GetProperty("createdByName").GetString());
        Assert.Null(customerItem.GetProperty("decidedByName").GetString());
        Assert.Null(customerItem.GetProperty("completedByName").GetString());
        var detail = await db.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.CustomerId == c.Id && e.TargetId == id)
            .OrderByDescending(e => e.CreatedAt).Select(e => e.Detail).FirstAsync(Token));
        Assert.Contains("unprotected", detail);
    }

    [Fact]
    public async Task Creation_reserves_an_address_across_object_types_until_rejection()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        await Approve(staff, client, c.Id, true);
        var path = Path(c.Id);
        var input = new { clientKey = Guid.NewGuid(), kind = "create_distribution_group",
            subjectAddress = "owner@example.test", containerName = "Test group", containerAddress = "list@example.test" };
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, input with { containerAddress = "ADMIN@example.test" }, Token)).StatusCode);
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, input with { subjectAddress = input.containerAddress }, Token)).StatusCode);
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, input with { containerName = "a\U000E0001b" }, Token)).StatusCode);
        var created = await client.PostAsJsonAsync(path, input, Token);
        Assert.Equal(OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var box = new { clientKey = Guid.NewGuid(), kind = "create_shared_mailbox",
            subjectAddress = "LIST@example.test", subjectName = "Shared", note = new string('x', 500) };
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, box with { note = box.note + "x" }, Token)).StatusCode);
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, box with { note = "test\u202A" }, Token)).StatusCode);
        Assert.Equal(Conflict, (await client.PostAsJsonAsync(path, box, Token)).StatusCode);
        var decision = $"{StaffPath(c.Id)}/{id}/decision";
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(decision, new { action = "approve", expectedStatus = "pending" }, Token)).StatusCode);
        Assert.Equal(BadRequest, (await staff.PostAsJsonAsync(decision, new { action = "reject", reason = "Changed" }, Token)).StatusCode);
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync(decision, new { action = "reject", expectedStatus = "pending", reason = "Changed" }, Token)).StatusCode);
        Assert.Equal(BadRequest, (await staff.PostAsJsonAsync(decision, new { action = "reject", expectedStatus = "approved", reason = "abc\u2066" }, Token)).StatusCode);
        var rejection = new { action = "reject", expectedStatus = "approved", reason = "Use a shared mailbox." };
        await db.UseDatabaseAsync(d => d.Customers.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "suspended"), Token));
        foreach (var unavailable in new[] { c.Id, Guid.NewGuid() })
        {
            var empty = await staff.GetFromJsonAsync<JsonElement>($"{Queue}?customerId={unavailable}", Token);
            Assert.Empty(empty.GetProperty("items").EnumerateArray());
            Assert.Equal(0, empty.GetProperty("counts").GetProperty("all").GetInt32());
            Assert.Equal(Forbidden, (await staff.DeleteAsync($"{StaffPath(unavailable)}/{id}", Token)).StatusCode);
        }
        var refused = await staff.PostAsJsonAsync(decision, rejection, Token);
        Assert.Equal(Forbidden, refused.StatusCode);
        Assert.Contains("This customer is suspended. Reactivate it before changing its requests.", await refused.Content.ReadAsStringAsync(Token));
        await db.UseDatabaseAsync(d => d.Customers.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "active"), Token));
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(decision, rejection, Token)).StatusCode);
        Assert.Equal(3, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(e => e.CustomerId == c.Id &&
            e.TargetId == id && e.Action == "change_request.changed", Token)));
        Assert.Equal(OK, (await client.PostAsJsonAsync(path, box, Token)).StatusCode);
        foreach (var (reader, prefix) in new[] { (staff, $"{Queue}?customerId={c.Id}&"), (client, path + "?") })
        {
            var page = await reader.GetFromJsonAsync<JsonElement>(prefix + "status=pending", Token);
            Assert.Single(page.GetProperty("items").EnumerateArray());
            var counts = page.GetProperty("counts");
            Assert.Equal(2, counts.GetProperty("all").GetInt32());
            Assert.Equal(1, counts.GetProperty("pending").GetInt32());
            Assert.Equal(1, counts.GetProperty("rejected").GetInt32());
            foreach (var key in new[] { "completed", "approved", "cancelled" })
                Assert.Equal(0, counts.GetProperty(key).GetInt32());
            foreach (var filter in new[] { "kind=create_distribution_group", "search=owner" })
            {
                var filtered = await reader.GetFromJsonAsync<JsonElement>(prefix + filter + "&status=pending", Token);
                Assert.Empty(filtered.GetProperty("items").EnumerateArray());
                Assert.Equal(1, filtered.GetProperty("counts").GetProperty("all").GetInt32());
            }
        }
    }

    [Fact]
    public async Task A_second_requester_can_page_the_customer_queue_but_cannot_withdraw_for_the_author()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var reader = Client(app, Jwt(c.TenantId));
        await Approve(staff, reader, c.Id, true);
        using var author = Client(app, Jwt(c.TenantId, claims =>
        {
            claims["oid"] = Guid.NewGuid().ToString();
            claims["name"] = "Colleague";
        }));
        await Approve(staff, author, c.Id, true);
        var path = Path(c.Id);
        var user = (await author.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid();
        var now = DateTimeOffset.UtcNow;
        await db.UseDatabaseAsync(async d =>
        {
            d.ChangeRequests.AddRange(Enumerable.Range(1, 51).Select(n => new ChangeRequest
            {
                Id = Guid.NewGuid(), CustomerId = c.Id, CreatedByUserId = user, ClientKey = Guid.NewGuid(),
                Kind = "add_group_owner", Status = "pending", SubjectAddress = $"owner{n}@example.test",
                ContainerAddress = "group@example.test", CreatedAt = now, UpdatedAt = now
            }));
            return await d.SaveChangesAsync(Token);
        });
        var first = await reader.GetFromJsonAsync<JsonElement>(path + "?kind=add_group_owner", Token);
        var items = first.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(50, items.Length);
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.Equal(BadRequest, (await reader.GetAsync($"{path}?cursor={cursor}", Token)).StatusCode);
        var last = await reader.GetFromJsonAsync<JsonElement>($"{path}?kind=add_group_owner&cursor={cursor}", Token);
        Assert.Equal(51, last.GetProperty("counts").GetProperty("all").GetInt32());
        var lastItem = Assert.Single(last.GetProperty("items").EnumerateArray());
        Assert.Equal("Colleague", lastItem.GetProperty("createdByName").GetString());
        var id = lastItem.GetProperty("id").GetGuid();
        Assert.DoesNotContain(items, row => row.GetProperty("id").GetGuid() == id);
        Assert.Equal(Forbidden, (await reader.PostAsync($"{path}/{id}/withdraw", null, Token)).StatusCode);
        Assert.Equal(NoContent, (await author.PostAsync($"{path}/{id}/withdraw", null, Token)).StatusCode);
    }

    [Fact]
    public async Task Product_selection_uses_only_owned_active_seats_and_deleted_requests_cannot_replay()
    {
        using var factory = new ApiFactory();
        var (c, host) = await Setup(factory);
        using var app = host;
        using var staff = Admin(app);
        using var client = Client(app, Jwt(c.TenantId));
        await Approve(staff, client, c.Id, true);
        var other = (await db.AddLegacyCustomerAsync()).Customer;
        await db.UseDatabaseAsync(async d =>
        {
            foreach (var (owner, offer, status, raw) in new[]
            {
                (c.Id, "A:01", "active", "{}"), (c.Id, "A:1", "active", "{}"), (c.Id, "B:2", "inactive", "{}"),
                (c.Id, "C:1", "active", """{"billingType":"usage"}"""), (other.Id, "D:1", "active", "{}")
            })
                d.LicenseSubscriptions.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = owner,
                    PartnerCenterSubscriptionId = Guid.NewGuid().ToString(), OfferId = offer, FriendlyName = "Test product",
                    Quantity = 5, Status = status, RawPayload = raw, LastSeenAt = DateTimeOffset.UtcNow });
            return await d.SaveChangesAsync(Token);
        });
        var path = Path(c.Id);
        var product = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>(path + "/products", Token))!);
        Assert.Equal(10, product.GetProperty("ownedSeats").GetInt32());
        var input = new { kind = "assign_license", clientKey = Guid.NewGuid(), subjectAddress = "user@example.test", productId = "A:1" };
        Assert.Equal(BadRequest, (await client.PostAsJsonAsync(path, input with { productId = "D:1" }, Token)).StatusCode);
        var result = await client.PostAsJsonAsync(path, input, Token);
        Assert.Equal(OK, result.StatusCode);
        var id = (await result.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await client.PostAsync($"{path}/{id}/withdraw", null, Token)).StatusCode);
        Assert.Equal(NoContent, (await staff.DeleteAsync($"{StaffPath(c.Id)}/{id}", Token)).StatusCode);
        Assert.Equal(Conflict, (await client.PostAsJsonAsync(path, input, Token)).StatusCode);
    }
}

// Each test changes the schema, so each gets a database of its own. The order must not matter.
public sealed class ChangeRequestMigrationTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Legacy_revoke_clears_the_grant_before_reapproval()
    {
        var customer = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async d =>
        {
            var actor = await d.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(d, new Platform.Core.Services.AuditService(d), d.Access);
            var person = await service.RequestAsync(new(Guid.Parse(customer.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(customer.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            await d.Database.ExecuteSqlAsync($"""
                UPDATE customer_identities SET status = 'revoked', role = NULL, decided_at = now(), updated_at = now()
                WHERE id = {person.Id}
                """, Token);
            await d.Entry(person).ReloadAsync(Token);
            Assert.False(person.MayRequestChanges);
            Assert.NotEqual(CustomerIdentityService.DecisionRevision(person.DecidedAt, true),
                CustomerIdentityService.DecisionRevision(person.DecidedAt, person.MayRequestChanges));
            Assert.True(await service.ChangeAsync(customer.Id, person.Id, actor, IdentityState.Revoked, IdentityChange.AllowRequest, token: Token));
            Assert.True(await service.ChangeAsync(customer.Id, person.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Admin", token: Token));
            await d.Entry(person).ReloadAsync(Token);
            Assert.False(person.MayRequestChanges);
            return true;
        });
    }

    [Fact]
    public async Task Downgrade_refuses_each_grant_and_each_open_request()
    {
        var customer = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var migrations = db.Database.GetMigrations().ToArray();
            var index = Array.FindIndex(migrations, m => m.EndsWith("_AddChangeRequests", StringComparison.Ordinal));
            var actor = await db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new Platform.Core.Services.AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(customer.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(customer.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            async Task Refused()
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(migrations[index - 1], Token));
                Assert.Contains("Close all open change requests", error.MessageText);
            }
            await Refused();
            // The refused downgrade already removed the later migrations. The model below needs them.
            await db.Database.MigrateAsync(Token);
            person.MayRequestChanges = false;
            var row = new ChangeRequest
            {
                Id = Guid.NewGuid(), CustomerId = customer.Id, CreatedByUserId = actor, ClientKey = Guid.NewGuid(),
                Status = "pending", Kind = "enable_user", SubjectAddress = "account@example.test",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Add(row);
            await db.SaveChangesAsync(Token);
            await Refused();
            var conflict = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO change_requests (id, customer_id, created_by_user_id, client_key, kind, status, subject_address,
                    confirmed, created_at, updated_at)
                VALUES (gen_random_uuid(), {customer.Id}, {actor}, gen_random_uuid(), 'disable_user', 'pending',
                    'ACCOUNT@example.test', ARRAY[]::text[], now(), now())
                """, Token));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, conflict.SqlState);
            return true;
        });
    }
}
