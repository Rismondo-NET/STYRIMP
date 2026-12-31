using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Modules.M365;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class M365PreviewRouteTests(DatabaseFactory db) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Path(Guid customerId, Guid id) => $"/api/v1/admin/customers/{customerId}/change-requests/{id}/preview";

    private Task<ChangeRequest> Request(Customer customer, string kind, string status = "pending") => db.UseDatabaseAsync(async d =>
    {
        var row = new ChangeRequest
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, ClientKey = Guid.NewGuid(), Kind = kind, Status = status,
            CreatedByUserId = await d.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token),
            SubjectAddress = $"{kind}@example.test", SubjectName = kind == "create_user" ? "New user" : null,
            ProductId = kind.EndsWith("_license") ? "P:1" : null, ProductTitle = kind.EndsWith("_license") ? "Test product" : null,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        d.ChangeRequests.Add(row);
        await d.SaveChangesAsync(Token);
        return row;
    });

    private static async Task<JsonElement> Preview(HttpClient client, ChangeRequest row)
    {
        var response = await client.GetAsync(Path(row.CustomerId, row.Id), Token);
        Assert.Equal(OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(new[] { "checks", "impact", "manualStep", "syncedAt" }, body.EnumerateObject().Select(x => x.Name).Order());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("impact").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("manualStep").GetString()));
        return body;
    }

    private static string Check(JsonElement preview, string code, string expected)
    {
        var check = Assert.Single(preview.GetProperty("checks").EnumerateArray(), c => c.GetProperty("code").GetString() == code);
        Assert.Equal(expected, check.GetProperty("status").GetString());
        return check.GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task Admin_only_and_scoped_before_reading_any_directory_data()
    {
        var person = await db.AddCustomerAsync(configure: c => c.AllowedModules = ["change-requests"]);
        var customer = person.Customer;
        var other = (await db.AddCustomerAsync()).Customer;
        var row = await Request(customer, "create_user");
        var path = Path(customer.Id, row.Id);
        var provider = new FakeM365Provider();
        using var app = db.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IM365Provider>(provider)));
        using var client = app.CreateClient();
        foreach (var role in new[] { "Partner.DeviceOperator", "Partner.admin", "Partner.Other" })
        {
            using var refused = await db.AddPartnerAsync(role);
            client.DefaultRequestHeaders.Authorization = refused.DefaultRequestHeaders.Authorization;
            Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        }
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.MayRequestChanges, true), Token));
        Assert.Equal(Forbidden, (await person.Client.GetAsync(path, Token)).StatusCode);
        var portal = $"/api/v1/customers/{customer.Id}/change-requests";
        var list = await person.Client.GetFromJsonAsync<JsonElement>(portal, Token);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.False(item.TryGetProperty("impact", out _));
        Assert.False(item.TryGetProperty("checks", out _));
        Assert.False((await person.Client.GetAsync($"{portal}/{row.Id}/preview", Token)).IsSuccessStatusCode);

        using var staff = await db.AddPartnerAsync();
        client.DefaultRequestHeaders.Authorization = staff.DefaultRequestHeaders.Authorization;
        Assert.Equal(NotFound, (await client.GetAsync(Path(other.Id, row.Id), Token)).StatusCode);
        Assert.Equal(BadRequest, (await client.GetAsync(Path(customer.Id, (await Request(customer, "enable_user")).Id), Token)).StatusCode);
        Assert.Equal(Conflict, (await client.GetAsync(Path(customer.Id, (await Request(customer, "disable_user", "cancelled")).Id), Token)).StatusCode);
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task No_provider_uses_only_recent_matching_purchases_and_never_treats_them_as_free()
    {
        using var staff = await db.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var customer = (await db.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncStatus = "success";
            c.LicensesLastSyncAttemptAt = c.LicensesLastSyncSuccessAt = now;
        })).Customer;
        var other = (await db.AddCustomerAsync()).Customer;
        var assign = await Request(customer, "assign_license");
        var remove = await Request(customer, "remove_license");
        var decision = $"/api/v1/admin/customers/{customer.Id}/change-requests/{remove.Id}/decision";
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync(decision, new { action = "approve", expectedStatus = "pending" }, Token)).StatusCode);
        Task<int> Add(Guid id, int? seats, string currency) => db.UseDatabaseAsync(async d =>
        {
            d.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(),
                OfferId = "P:01", FriendlyName = "Test product", Quantity = seats, Status = "active",
                RawPayload = JsonSerializer.Serialize(new { currency }), LastSeenAt = now
            });
            return await d.SaveChangesAsync(Token);
        });
        await Add(other.Id, 999, "USD");
        var missing = await Preview(staff, assign);
        Check(missing, "subscription", "unknown");
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("syncedAt").ValueKind);
        await Add(customer.Id, 12, "EUR");
        await Add(customer.Id, 5, "USD");
        var current = await Preview(staff, assign);
        Assert.Contains("17", Check(current, "subscription", "passed"));
        Assert.DoesNotContain("USD", current.ToString());
        Assert.DoesNotContain("EUR", current.ToString());
        Check(current, "free_seat", "unknown");
        Check(current, "assignment", "unknown");
        Check(current, "account", "unknown");
        var removal = await Preview(staff, remove);
        Check(removal, "subscription", "passed");
        Check(removal, "assignment", "unknown");
        Assert.Contains("lose access", removal.GetProperty("impact").GetString());
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncStatus, "failed"), Token));
        Assert.Contains("sync failed", Check(await Preview(staff, remove), "subscription", "unknown"));
        var old = now.AddDays(-3);
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncStatus, "success")
                .SetProperty(c => c.LicensesLastSyncSuccessAt, old), Token));
        await db.UseDatabaseAsync(d => d.LicenseSubscriptions.Where(s => s.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, old), Token));
        var stale = await Preview(staff, assign);
        Assert.DoesNotContain("17", Check(stale, "subscription", "unknown"));
        Assert.Equal(old.ToUnixTimeSeconds(), stale.GetProperty("syncedAt").GetDateTimeOffset().ToUnixTimeSeconds());
        await Add(customer.Id, null, "EUR");
        Assert.Equal(JsonValueKind.Null, (await Preview(staff, assign)).GetProperty("syncedAt").ValueKind);

        var creation = await Preview(staff, await Request(customer, "create_user"));
        Check(creation, "reserved", "passed");
        Check(creation, "address", "unknown");
        Check(creation, "domain", "unknown");
        var block = await Preview(staff, await Request(customer, "disable_user"));
        Assert.All(block.GetProperty("checks").EnumerateArray(), c => Assert.Equal("unknown", c.GetProperty("status").GetString()));
        Assert.Equal(1, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(e => e.CustomerId == customer.Id && e.Action == "change_request.changed", Token)));
    }

    [Fact]
    public async Task Directory_rules_are_scoped_and_never_return_raw_facts_or_infer_a_sku()
    {
        var customer = (await db.AddCustomerAsync()).Customer;
        var tenant = customer.TenantId;
        var author = await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id)
            .Select(i => i.ObjectId).SingleAsync(Token));
        var create = await Request(customer, "create_user");
        var disable = await Request(customer, "disable_user");
        var assign = await Request(customer, "assign_license");
        var provider = new FakeM365Provider().AddTenant(tenant, "example.test")
            .ScriptDuplicateAddress(tenant, create.SubjectAddress)
            .AddUser(tenant, new(author, disable.SubjectAddress) { Roles = ["private-role-name"], Synced = null })
            .AddUser(tenant, new(Guid.NewGuid(), assign.SubjectAddress) { Type = M365UserType.Guest })
            .AddSku(tenant, new(Guid.NewGuid(), "P:1", "Test product", M365SkuStatus.Enabled, 5, 0, 0, 1));
        using var app = db.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IM365Provider>(provider)));
        using var client = app.CreateClient();
        using var staff = await db.AddPartnerAsync();
        client.DefaultRequestHeaders.Authorization = staff.DefaultRequestHeaders.Authorization;
        var creation = await Preview(client, create);
        Check(creation, "address", "failed");
        Check(creation, "domain", "passed");
        var block = await Preview(client, disable);
        Check(block, "author", "failed");
        Check(block, "administrator", "failed");
        Check(block, "roles", "failed");
        Check(block, "cloud", "unknown");
        Check(block, "account", "passed");
        Assert.DoesNotContain("private-role-name", block.ToString());
        Assert.DoesNotContain(author.ToString(), block.ToString());
        Assert.DoesNotContain(tenant, block.ToString());
        var license = await Preview(client, assign);
        Check(license, "member", "failed");
        Check(license, "location", "passed");
        Check(license, "free_seat", "unknown");
        provider.ScriptTimeout(tenant);
        var timeout = await Preview(client, create);
        Check(timeout, "domain", "unknown");
        Check(timeout, "directory", "unknown");
        provider.ScriptAnswersFrom(tenant, Guid.NewGuid().ToString(), FakeOperation.Address);
        var mixed = await Preview(client, create);
        Check(mixed, "address", "unknown");
        Check(mixed, "domain", "unknown");
        Assert.All(provider.Calls, call => Assert.Equal(tenant, call.TenantId));
        Assert.DoesNotContain(db.Logs, line => line.Contains("private-role-name") || line.Contains(disable.SubjectAddress));
    }
}
