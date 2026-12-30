using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.API.Routes;
using Platform.Core.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Tests;

public sealed class SetupTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Route = "/api/v1/admin/setup";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Missing_expiry_prioritises_known_gaps_then_unknown_stores()
    {
        var known = new ClientSecretMetadata(ClientSecretKeys.AzureAd, true, "environment",
            DateTimeOffset.UtcNow, null, false, false);
        var optional = known with { Key = ClientSecretKeys.Customer, Configured = false, ExpiresAt = null };
        var unavailable = optional with { Unreadable = true };
        Assert.False(SetupRoutes.MissingExpiry([known, optional]));
        Assert.Null(SetupRoutes.MissingExpiry([known, unavailable]));
        Assert.True(SetupRoutes.MissingExpiry([known with { ExpiresAt = null }, unavailable]));
    }

    private sealed class Fault : DbCommandInterceptor
    {
        public bool Enabled;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("Partner setup")) throw new IOException("Unavailable");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Setup_uses_only_stored_evidence_and_requires_an_exact_administrator()
    {
        using var admin = await host.AddPartnerAsync();
        var fault = new Fault();
        using var app = host.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CustomerPortal:ClientSecret", "synthetic");
            builder.UseSetting("CustomerPortal:ClientId", Guid.NewGuid().ToString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton(new GeneralSettingsExchange(host.AccessDirectory));
                s.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(fault));
            });
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        async Task<Dictionary<string, bool?>> Read()
        {
            using var response = await client.GetAsync(Route, Token);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var all = (await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>(Token))!;
            // The optional detail has its own tests. The flat checks stay true, false or null.
            Assert.Equal(JsonValueKind.Object, all["first"].ValueKind);
            all.Remove("first");
            return all.ToDictionary(x => x.Key, x => x.Value.ValueKind == JsonValueKind.Null ? (bool?)null : x.Value.GetBoolean());
        }

        Assert.False((await admin.GetFromJsonAsync<JsonElement>(Route, Token)).GetProperty("configured").GetBoolean());
        async Task<JsonElement> Access() => (await client.GetFromJsonAsync<JsonElement>(
            "/api/v1/admin/client-secrets?access=true", Token)).GetProperty("access");
        var access = await Access();
        Assert.Equal("Member", access.GetProperty("staffMembership").GetString());
        Assert.False(access.GetProperty("staffConfirmationCurrent").GetBoolean());
        Assert.All(access.EnumerateObject().Where(f => f.Name is not ("staffMembership" or "staffConfirmationCurrent")), field => Assert.Equal(JsonValueKind.Null, field.Value.ValueKind));
        var first = await Read();
        Assert.True(first["configured"]);
        Assert.Null(first["backup"]);
        Assert.Equal(9, first.Count);
        Assert.True(first["missingExpiry"]);
        Assert.All(first.Where(x => x.Key is not ("configured" or "backup" or "missingExpiry")), x => Assert.False(x.Value));

        var customer = await host.AddCustomerAsync(configure: c => c.PcLastVerifiedAt = null);
        foreach (var other in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Route, Token)).StatusCode);

        void Backup(DateTimeOffset at, bool verified) => File.WriteAllText(Path.Combine(host.AccessDirectory, "backup-result.json"),
            JsonSerializer.Serialize(new { revision = Guid.NewGuid(), values = new { enabled = true, time = "03:00", keep = 5 },
                lastResult = (object?)null, lastRun = (object?)null, scheduled = Array.Empty<object>(), freeBytes = 100,
                lowSpace = false, backups = new[] { new { at, sizeBytes = 1, verified } }, total = 1 }));
        var now = DateTimeOffset.UtcNow;
        Backup(now, false);
        var added = await Read();
        Assert.True(added["customer"]);
        Assert.False(added["connected"]);
        Assert.False(added["backup"]);
        Backup(now.AddHours(1), true);
        var id = customer.Customer.Id;
        await host.UseDatabaseAsync(async db =>
        {
            var c = await db.Customers.SingleAsync(x => x.Id == id, Token);
            c.LicensesLastSyncSuccessAt = now.AddHours(-2);
            (await db.Set<AzureCostSync>().SingleAsync(Token)).LastSuccessAt = now.AddHours(-1);
            c.PortalSignInEnabled = true;
            db.PriceListUploads.Add(new PriceListUpload { Active = true, Status = "completed", RowCount = 1, Market = "AT", FileName = "prices.csv", Sha256 = new string('a', 64) });
            var identity = await db.CustomerIdentities.SingleAsync(i => i.CustomerId == id, Token);
            identity.LastSignInAt = now.AddHours(-3);
            return await db.SaveChangesAsync(Token);
        });
        var history = await Access();
        Assert.Equal(now.AddHours(-2), history.GetProperty("inventory").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.Equal(now.AddHours(-1), history.GetProperty("costs").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.Equal(now.AddHours(-3), history.GetProperty("customer").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        var partial = await Read();
        Assert.True(partial["connected"]);
        Assert.False(partial["synced"]);
        Assert.False(partial["backup"]);
        Backup(now.AddDays(-30), true);
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new AuditEvent { CustomerId = id, Action = "autopilot.partner_center_sync.completed", Result = "success", CreatedAt = now.AddMinutes(1) });
            db.AutopilotPartnerCenterDevices.Add(new AutopilotPartnerCenterDevice
            {
                Id = Guid.NewGuid(), CustomerId = id, PartnerCenterDeviceId = "fixture", DeviceGroupId = "group",
                DeviceGroupName = "Group", SyncedAt = now, CreatedAt = now, UpdatedAt = now
            });
            return db.SaveChangesAsync(Token);
        });
        Assert.All((await Read()).Values, x => Assert.True(x));
        Assert.Equal(now, (await Access()).GetProperty("inventory").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        await host.AddCustomerAsync(configure: c => c.CreatedAt = now.AddYears(-1));
        Assert.All((await Read()).Values, x => Assert.True(x));
        fault.Enabled = true;
        Assert.All((await Read()).Where(x => x.Key is not ("configured" or "backup" or "missingExpiry")), x => Assert.Null(x.Value));
        Assert.Empty(host.PartnerCenter.Calls);
    }
}
