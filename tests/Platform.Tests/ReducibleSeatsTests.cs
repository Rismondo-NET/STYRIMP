using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class ReducibleSeatsTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer customer, Guid id, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{customer.Id}/licenses/subscriptions/{id}/reducible-seats";

    private async Task<LicenseSubscription> AddAsync(Customer customer, bool azure = false, string status = "active")
    {
        var row = new LicenseSubscription
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(),
            Status = status, IsAzurePlan = azure, Quantity = 10, RawPayload = "{}",
            CreatedAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(row);
            return db.SaveChangesAsync(Token);
        });
        return row;
    }

    [Fact]
    public async Task Only_active_own_licenses_are_read_and_the_partner_route_requires_admin()
    {
        var a = await host.AddCustomerAsync("Customer.Viewer");
        var b = await host.AddCustomerAsync();
        var off = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure"]);
        var row = await AddAsync(a.Customer);
        var partner = await host.AddPartnerAsync();
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        var admin = PathFor(a.Customer, row.Id, true);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.GetAsync(PathFor(a.Customer, row.Id), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync(PathFor(b.Customer, row.Id), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await off.Client.GetAsync(PathFor(off.Customer, (await AddAsync(off.Customer)).Id), Token)).StatusCode);
        var plan = await AddAsync(a.Customer, true);
        Assert.Equal(HttpStatusCode.NotFound, (await a.Client.GetAsync(PathFor(a.Customer, plan.Id), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.GetAsync(PathFor(a.Customer, plan.Id, true), Token)).StatusCode);
        var suspended = await AddAsync(a.Customer, status: "suspended");
        Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.GetAsync(PathFor(a.Customer, suspended.Id), Token)).StatusCode);

        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == a.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await partner.GetAsync(admin, Token)).StatusCode);
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == a.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task Only_the_admin_route_projects_term_details_even_when_seat_data_is_missing_and_cached()
    {
        var a = await host.AddCustomerAsync("Customer.Admin");
        var b = await host.AddCustomerAsync("Customer.LicenseManager");
        var staff = await host.AddPartnerAsync();
        var row = await AddAsync(a.Customer);
        var calls = 0;
        host.PartnerCenter.SubscriptionDetailsById[(a.Customer.PartnerCenterId, Guid.Parse(row.PartnerCenterSubscriptionId))] = () =>
        {
            calls++;
            return new(null, new("extended"));
        };
        var admin = PathFor(a.Customer, row.Id, true);
        var own = PathFor(a.Customer, row.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync(PathFor(b.Customer, row.Id, true), Token)).StatusCode);
        Assert.DoesNotContain("endOfTerm", await a.Client.GetStringAsync(own, Token));
        var result = await staff.GetFromJsonAsync<ReducibleSeats>(admin, Token);
        Assert.Equal("extended", result!.EndOfTerm!.State);
        Assert.False(result.Reported);
        Assert.DoesNotContain("endOfTerm", await a.Client.GetStringAsync(own, Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Windows_are_sorted_expired_seats_removed_and_cache_invalidated_by_sync()
    {
        var a = await host.AddCustomerAsync("Customer.Viewer");
        var row = await AddAsync(a.Customer);
        var key = (a.Customer.PartnerCenterId, Guid.Parse(row.PartnerCenterSubscriptionId));
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        host.PartnerCenter.SeatReports[key] = () =>
        {
            calls++;
            return new(9, [new(2, now.AddDays(2)), new(4, now.AddDays(-1)), new(1, now.AddDays(1))]);
        };
        var path = PathFor(a.Customer, row.Id);
        var response = await a.Client.GetAsync(path, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await response.Content.ReadFromJsonAsync<ReducibleSeats>(Token);
        Assert.Equal(row.Id, result!.SubscriptionId);
        Assert.True(result.Reported);
        Assert.Equal(3, result.Total);
        Assert.Equal([1, 2], result.Windows.Select(w => w.Quantity));
        var partner = await host.AddPartnerAsync();
        var cached = await partner.GetFromJsonAsync<ReducibleSeats>(PathFor(a.Customer, row.Id, true), Token);
        Assert.Equal(result.ReadAt, cached!.ReadAt);
        Assert.Equal(1, calls);
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.Id == row.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSeenAt, now.AddHours(1)), Token));
        host.PartnerCenter.SeatReports[key] = () => new(4, [new(4, now.AddDays(-1))]);
        Assert.Equal(0, (await a.Client.GetFromJsonAsync<ReducibleSeats>(path, Token))!.Total);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Conflict, HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    public async Task Errors_are_safe_and_not_cached(HttpStatusCode status, HttpStatusCode expected)
    {
        var a = await host.AddCustomerAsync();
        var row = await AddAsync(a.Customer);
        var key = (a.Customer.PartnerCenterId, Guid.Parse(row.PartnerCenterSubscriptionId));
        host.PartnerCenter.SeatReports[key] = () => throw new PartnerCenterApiException("private-error", "private-body", status, "30");
        var path = PathFor(a.Customer, row.Id);
        var failure = await a.Client.GetAsync(path, Token);
        Assert.Equal(expected, failure.StatusCode);
        if (status == HttpStatusCode.TooManyRequests) Assert.Equal(TimeSpan.FromSeconds(30), failure.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain("private-", await failure.Content.ReadAsStringAsync(Token));
        Assert.DoesNotContain(host.Logs, s => s.Contains("private-"));
        host.PartnerCenter.SeatReports[key] = () => null;
        var result = await a.Client.GetFromJsonAsync<ReducibleSeats>(path, Token);
        Assert.False(result!.Reported);
        Assert.Null(result.Total);
        Assert.Empty(result.Windows);
    }
}
