using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Tests;

/// <summary>Its own database, so every figure can be stated exactly.</summary>
public sealed class CustomerFiguresTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Root = "/api/v1/admin/customers";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Markups_devices_and_overview_follow_the_stored_data()
    {
        var admin = await host.AddPartnerAsync();
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var customers = Enumerable.Range(0, 12).Select(n => new Customer
        {
            Id = Guid.NewGuid(), Name = $"Company {n:00}", TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString(),
            Status = n == 11 ? "suspended" : "active", AllowedModules = n switch { 10 => ["licenses"], 9 => [], _ => ["autopilot"] },
            BillingMarkupPercent = n == 1 ? 0.5m : n == 2 ? 12.5m : null, AzureMarkupPercent = n == 3 ? 0 : null, CreatedAt = now, UpdatedAt = now
        }).ToArray();
        // One to eleven devices, so an order by text would differ from an order by number.
        var devices = customers.Take(9).Append(customers[11]).SelectMany((c, n) => Enumerable.Range(0, n + 2).Select(i => new AutopilotPartnerCenterDevice
        {
            Id = Guid.NewGuid(), CustomerId = c.Id, PartnerCenterDeviceId = $"{n}-{i}", DeviceGroupId = "group", DeviceGroupName = "Group",
            SyncedAt = now.AddMinutes(-n * 700)
        })).ToArray();
        AuditEvent Failed(Customer c, DateTimeOffset at) => new()
        {
            Id = Guid.NewGuid(), CustomerId = c.Id, Action = "autopilot.partner_center_sync.failed", Result = "failed", CreatedAt = at
        };
        await host.UseDatabaseAsync(async db =>
        {
            await db.BillingSettings.ExecuteUpdateAsync(s => s.SetProperty(b => b.MarkupPercent, 8m).SetProperty(b => b.AzureMarkupPercent, 3m), Token);
            db.Customers.AddRange(customers);
            db.AutopilotPartnerCenterDevices.AddRange(devices);
            // Newer, older and within the same millisecond as the last successful sync.
            db.AuditEvents.AddRange(Failed(customers[0], now.AddMinutes(1)), Failed(customers[1], now.AddDays(-9)),
                Failed(customers[2], now.AddMinutes(-1400).AddTicks(5000)), Failed(customers[11], now.AddDays(1)));
            return await db.SaveChangesAsync(Token);
        });

        var rows = (await admin.GetFromJsonAsync<JsonElement>(Root + "/page", Token)).GetProperty("items").EnumerateArray()
            .ToDictionary(r => r.GetProperty("name").GetString()!);
        (decimal?, decimal, decimal) Markups(int n)
        {
            var row = rows[$"Company {n:00}"];
            return (row.GetProperty("markupPercent").ValueKind == JsonValueKind.Null ? null : row.GetProperty("markupPercent").GetDecimal(),
                row.GetProperty("effectiveMarkup").GetDecimal(), row.GetProperty("effectiveAzureMarkup").GetDecimal());
        }
        Assert.Equal((null, 8m, 3m), Markups(0));
        Assert.Equal((0.5m, 0.5m, 3m), Markups(1));
        Assert.Equal((12.5m, 12.5m, 3m), Markups(2));
        Assert.Equal((null, 8m, 0m), Markups(3));
        var list = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/billing/customers", Token)).EnumerateArray().ToArray();
        foreach (var customer in customers.Take(4))
        {
            var one = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/billing/customers/" + customer.Id, Token);
            Assert.Equal(list.Single(r => r.GetProperty("id").GetGuid() == customer.Id).GetRawText(), one.GetRawText());
        }

        async Task<string[]> Names(string query) => (await admin.GetFromJsonAsync<JsonElement>(Root + "/page?" + query, Token))
            .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("name").GetString()!).ToArray();
        string[] Expected(IOrderedEnumerable<Customer> order) => order.ThenBy(c => c.Id).Select(c => c.Name).ToArray();
        int Devices(Customer c) => devices.Count(d => d.CustomerId == c.Id);
        DateTimeOffset? Synced(Customer c) => devices.FirstOrDefault(d => d.CustomerId == c.Id)?.SyncedAt;
        decimal Markup(Customer c) => c.BillingMarkupPercent ?? 8;
        Assert.Equal(Expected(customers.OrderBy(Devices)), await Names("sort=devices"));
        Assert.Equal(Expected(customers.OrderByDescending(Devices)), await Names("sort=devices&direction=desc"));
        Assert.Equal(Expected(customers.OrderBy(c => Synced(c) == null).ThenBy(Synced)), await Names("sort=deviceSync"));
        Assert.Equal(Expected(customers.OrderBy(c => Synced(c) == null).ThenByDescending(Synced)), await Names("sort=deviceSync&direction=desc"));
        Assert.Equal(Expected(customers.OrderBy(Markup)), await Names("sort=markup"));
        Assert.Equal(["Company 00", "Company 11"], await Names("sync=failed"));

        var figures = await admin.GetFromJsonAsync<JsonElement>(Root + "/overview", Token);
        Assert.Equal(11, figures.GetProperty("active").GetInt32());
        Assert.Equal(JsonValueKind.Null, figures.GetProperty("single").ValueKind);
        Assert.Equal(devices.Count(d => d.CustomerId != customers[11].Id), figures.GetProperty("registered").GetInt32());
        Assert.Equal(["Company 00", "Company 11"], figures.GetProperty("failures").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        var groups = figures.GetProperty("groups").EnumerateArray().ToDictionary(g => (g.GetProperty("status").GetString(),
            g.GetProperty("devices").GetBoolean(), g.GetProperty("licenses").GetBoolean()), g => g.GetProperty("ids").GetArrayLength());
        Assert.Equal(new() { [("active", true, false)] = 9, [("active", false, true)] = 1, [("active", false, false)] = 1, [("suspended", true, false)] = 1 }, groups);

        // One active customer whose devices were never read makes the total unknown.
        await host.UseDatabaseAsync(db => db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == customers[4].Id).ExecuteDeleteAsync(Token));
        Assert.Equal(JsonValueKind.Null, (await admin.GetFromJsonAsync<JsonElement>(Root + "/overview", Token)).GetProperty("registered").ValueKind);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id != customers[0].Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        var single = await admin.GetFromJsonAsync<JsonElement>(Root + "/overview", Token);
        Assert.Equal(customers[0].Id, single.GetProperty("single").GetProperty("id").GetGuid());
        Assert.Equal(2, single.GetProperty("registered").GetInt32());
    }
}
