using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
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
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Fact]
    public async Task Only_exact_partner_admin_can_read_the_active_customers_own_details()
    {
        var person = await db.AddCustomerAsync(configure: c => c.AllowedModules = ["change-requests"]);
        var customer = person.Customer;
        var other = (await db.AddCustomerAsync()).Customer;
        var row = await Request(customer, "disable_user");
        var path = Path(customer.Id, row.Id);
        foreach (var role in new[] { "Partner.DeviceOperator", "Partner.admin", "Partner.Other" })
        {
            using var refused = await db.AddPartnerAsync(role);
            Assert.Equal(Forbidden, (await refused.GetAsync(path, Token)).StatusCode);
        }
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.MayRequestChanges, true), Token));
        Assert.Equal(Forbidden, (await person.Client.GetAsync(path, Token)).StatusCode);
        var portal = $"/api/v1/customers/{customer.Id}/change-requests";
        await Request(customer, "assign_license");
        var list = await person.Client.GetFromJsonAsync<JsonElement>(portal, Token);
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        foreach (var item in list.GetProperty("items").EnumerateArray())
            foreach (var field in new[] { "matchesAuthor", "administrator", "authorAddressMissing", "administratorAddressMissing",
                "inventory", "purchasedSeats", "syncedAt", "preview" })
                Assert.False(item.TryGetProperty(field, out _));
        Assert.False((await person.Client.GetAsync($"{portal}/{row.Id}/preview", Token)).IsSuccessStatusCode);

        using var staff = await db.AddPartnerAsync();
        Assert.Equal(NotFound, (await staff.GetAsync(Path(other.Id, row.Id), Token)).StatusCode);
        foreach (var kind in new[] { "enable_user", "remove_license", "create_user" })
            Assert.Equal(BadRequest, (await staff.GetAsync(Path(customer.Id, (await Request(customer, kind)).Id), Token)).StatusCode);
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        var suspended = await staff.GetAsync(path, Token);
        Assert.Equal(Forbidden, suspended.StatusCode);
        Assert.Contains("Reactivate", await suspended.Content.ReadAsStringAsync(Token));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("rejected")]
    [InlineData("cancelled")]
    public async Task Closed_requests_have_no_current_details(string status)
    {
        using var staff = await db.AddPartnerAsync();
        var customer = (await db.AddCustomerAsync()).Customer;
        var row = await Request(customer, "disable_user", status == "cancelled" ? status : "pending");
        var root = $"/api/v1/admin/customers/{customer.Id}/change-requests/{row.Id}";
        if (status == "rejected")
            Assert.Equal(NoContent, (await staff.PostAsJsonAsync(root + "/decision",
                new { action = "reject", expectedStatus = "pending", reason = "Duplicate" }, Token)).StatusCode);
        if (status == "completed")
        {
            Assert.Equal(NoContent, (await staff.PostAsJsonAsync(root + "/decision",
                new { action = "approve", expectedStatus = "pending" }, Token)).StatusCode);
            await Preview(staff, row);
            Assert.Equal(NoContent, (await staff.PostAsJsonAsync(root + "/complete",
                new { confirmed = AccountRequestPolicy.Checklist(row.Kind).Select(c => c.Code) }, Token)).StatusCode);
        }
        Assert.Equal(Conflict, (await staff.GetAsync(root + "/preview", Token)).StatusCode);
    }

    [Fact]
    public async Task Block_matches_only_the_author_and_approved_administrators_of_this_customer()
    {
        using var staff = await db.AddPartnerAsync();
        var customer = (await db.AddCustomerAsync("Customer.Viewer")).Customer;
        var row = await Request(customer, "disable_user");
        var other = (await db.AddCustomerAsync()).Customer;
        await db.UseDatabaseAsync(d => d.Users.Where(u => u.CustomerId == other.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, row.SubjectAddress), Token));

        async Task Expect(bool author, string? admin)
        {
            var facts = await Preview(staff, row);
            Assert.Equal(new[] { "administrator", "matchesAuthor" }, facts.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal(author, facts.GetProperty("matchesAuthor").GetBoolean());
            Assert.Equal(admin, facts.GetProperty("administrator").GetString());
        }

        await Expect(false, null);
        await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == row.CreatedByUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, row.SubjectAddress.ToUpperInvariant()), Token));
        await Expect(true, null);
        using var admin = await db.AddPortalUserAsync(customer, "Customer.Admin");
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id && i.UserId != row.CreatedByUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Email, row.SubjectAddress), Token));
        await Expect(true, "last");
        using var second = await db.AddPortalUserAsync(customer, "Customer.Admin");
        await Expect(true, "oneOfMany");
        await db.UseDatabaseAsync(d => d.Users.Where(u => u.CustomerId == customer.Id && u.Id != row.CreatedByUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, " "), Token));
        var partial = await Preview(staff, row);
        Assert.Equal("oneOfMany", partial.GetProperty("administrator").GetString());
        Assert.True(partial.GetProperty("administratorAddressMissing").GetBoolean());
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id && i.Email == null && i.Role == "Customer.Admin")
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, IdentityState.Pending).SetProperty(i => i.Role, (string?)null), Token));
        await Expect(true, "last");
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id && i.Email == row.SubjectAddress)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, IdentityState.Suspended), Token));
        await Expect(true, null);
        Assert.DoesNotContain(db.Logs, line => line.Contains(row.SubjectAddress));
    }

    [Fact]
    public async Task A_contact_address_alone_can_match_the_author_and_last_administrator()
    {
        using var staff = await db.AddPartnerAsync();
        var customer = (await db.AddCustomerAsync()).Customer;
        var row = await Request(customer, "disable_user");
        await db.UseDatabaseAsync(d => d.Users.Where(u => u.Id == row.CreatedByUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, "")
                .SetProperty(u => u.ContactEmail, $" {row.SubjectAddress.ToUpperInvariant()} "), Token));

        var facts = await Preview(staff, row);
        Assert.True(facts.GetProperty("matchesAuthor").GetBoolean());
        Assert.Equal("last", facts.GetProperty("administrator").GetString());
        Assert.Equal(new[] { "administrator", "matchesAuthor" }, facts.EnumerateObject().Select(x => x.Name).Order());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Missing_addresses_are_reported_by_role_without_hiding_matches(bool authorMissing, bool adminMissing)
    {
        using var staff = await db.AddPartnerAsync();
        var customer = (await db.AddCustomerAsync("Customer.Viewer")).Customer;
        var row = await Request(customer, "disable_user");
        using var admin = await db.AddPortalUserAsync(customer, "Customer.Admin");
        await db.UseDatabaseAsync(d => d.Users.Where(u => u.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, u => u.Id == row.CreatedByUserId
                ? (authorMissing ? "" : row.SubjectAddress) : (adminMissing ? " \t" : row.SubjectAddress))
                .SetProperty(u => u.ContactEmail, " "), Token));
        await db.UseDatabaseAsync(d => d.CustomerIdentities.Where(i => i.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Email, "  "), Token));

        var facts = await Preview(staff, row);
        Assert.Equal(authorMissing, facts.TryGetProperty("authorAddressMissing", out var author) && author.GetBoolean());
        Assert.Equal(adminMissing, facts.TryGetProperty("administratorAddressMissing", out var administrator) && administrator.GetBoolean());
        Assert.Equal(!authorMissing, facts.GetProperty("matchesAuthor").GetBoolean());
        Assert.Equal(adminMissing ? null : "last", facts.GetProperty("administrator").GetString());
        Assert.Equal(2 + (authorMissing ? 1 : 0) + (adminMissing ? 1 : 0), facts.EnumerateObject().Count());
    }

    [Fact]
    public async Task Assignment_requires_all_matching_purchases_from_the_last_successful_sync()
    {
        using var staff = await db.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var customer = (await db.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncStatus = "success";
            c.LicensesLastSyncAttemptAt = c.LicensesLastSyncSuccessAt = now;
            c.AllowedModules = ["change-requests"];
        })).Customer;
        var other = (await db.AddCustomerAsync()).Customer;
        var assign = await Request(customer, "assign_license");
        Task<int> Add(Guid id, int? seats, string currency, DateTimeOffset seen) => db.UseDatabaseAsync(async d =>
        {
            d.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(),
                OfferId = "P:01", FriendlyName = "Test product", Quantity = seats, Status = "active",
                RawPayload = JsonSerializer.Serialize(new { currency }), LastSeenAt = seen
            });
            return await d.SaveChangesAsync(Token);
        });
        async Task Expect(string inventory, int? seats = null)
        {
            var facts = await Preview(staff, assign);
            Assert.Equal(new[] { "inventory", "purchasedSeats", "syncedAt" }, facts.EnumerateObject().Select(x => x.Name).Order());
            Assert.Equal(inventory, facts.GetProperty("inventory").GetString());
            Assert.Equal(seats, facts.GetProperty("purchasedSeats").Deserialize<int?>());
            Assert.Equal(seats == null ? null : (long?)now.ToUnixTimeSeconds(),
                facts.GetProperty("syncedAt").Deserialize<DateTimeOffset?>()?.ToUnixTimeSeconds());
        }
        await Add(other.Id, 999, "USD", now);
        await Expect("missing");
        await Add(customer.Id, 12, "EUR", now.AddMinutes(-1));
        await Expect("stale");
        await db.UseDatabaseAsync(d => d.LicenseSubscriptions.Where(s => s.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, now), Token));
        await Add(customer.Id, 5, "USD", now);
        await Expect("current", 17);
        await Add(customer.Id, 1, "EUR", now.AddMinutes(1));
        await Expect("stale");
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncStatus, "failed"), Token));
        await Expect("failed");
        var old = now.AddDays(-3);
        await db.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncStatus, "success")
                .SetProperty(c => c.LicensesLastSyncSuccessAt, old), Token));
        await db.UseDatabaseAsync(d => d.LicenseSubscriptions.Where(s => s.CustomerId == customer.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, old), Token));
        await Expect("stale");
        Assert.False(await db.UseDatabaseAsync(d => d.AuditEvents.AnyAsync(e => e.CustomerId == customer.Id && e.Action == "change_request.changed", Token)));
    }
}
