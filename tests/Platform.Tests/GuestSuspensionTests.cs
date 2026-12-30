using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Platform.Core.Modules.Customers;
using Platform.Core.Entities;
using Platform.Core.Modules.CustomerIdentity;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class GuestSuspensionTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Root = "/api/v1/admin/customer-sign-in";
    private const string Login = "/api/auth/sync-login";
    private string FileName => Path.Combine(host.AccessDirectory, "current.json");
    private Task<User> Guest(Guid customer) => host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer, Token));
    private Task<AccessState> State() => host.UseDatabaseAsync(db => db.AccessStates.SingleAsync(Token));
    private Task<bool> Run(string action) => host.UseDatabaseAsync(db => db.Access.RunAsync(action, token: Token));
    private Task<int> LegacySuspension(User guest, bool suspended = true) => host.UseDatabaseAsync(async db =>
    {
        (await db.Users.SingleAsync(u => u.Id == guest.Id, Token)).GuestSuspendedAt = suspended ? DateTimeOffset.UtcNow : null;
        return await db.SaveChangesAsync(Token);
    });

    internal static async Task WaitForLock(PlatformDbContext db, Task operation)
    {
        var waiting = false;
        for (var i = 0; i < 1200 && !waiting && !operation.IsCompleted; i++)
        {
            await Task.Delay(50, Token);
            waiting = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT FROM pg_locks WHERE NOT granted
                    AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                """).SingleAsync(Token);
        }
        Assert.True(waiting);
    }

    [Fact]
    public async Task Pages_have_full_counts_and_stable_ties_and_cursors_are_bound_to_filters()
    {
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        var guest = await Guest(customer.Id);
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            for (var i = 0; i < 51; i++) db.Users.Add(new User { Id = Guid.NewGuid(), CustomerId = customer.Id,
                HomeTenantId = customer.TenantId, EntraOid = Guid.NewGuid().ToString(), DisplayName = "Test user" });
            return await db.SaveChangesAsync(Token);
        });
        await LegacySuspension(guest);
        var path = $"{Root}/guests?customerId={customer.Id}&search=TEST&sort=displayName&direction=desc";
        var invalid = await admin.GetAsync(Root + "/guests?customerId=invalid", Token);
        Assert.Equal(BadRequest, invalid.StatusCode);
        Assert.Contains("Check the guest filters", await invalid.Content.ReadAsStringAsync(Token));
        var first = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(52, first.GetProperty("total").GetInt32());
        Assert.Equal(51, first.GetProperty("counts").GetProperty("active").GetInt32());
        Assert.Equal(50, first.GetProperty("items").GetArrayLength());
        var more = path + "&cursor=" + first.GetProperty("nextCursor").GetString();
        var last = await admin.GetFromJsonAsync<JsonElement>(more, Token);
        Assert.Equal(52, first.GetProperty("items").EnumerateArray().Concat(last.GetProperty("items").EnumerateArray())
            .Select(i => i.GetProperty("id").GetGuid()).Distinct().Count());
        Assert.Equal(BadRequest, (await admin.GetAsync(more + "&state=suspended", Token)).StatusCode);
        var filtered = await admin.GetFromJsonAsync<JsonElement>(path + "&state=suspended", Token);
        Assert.Equal(guest.Id, Assert.Single(filtered.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(52, filtered.GetProperty("counts").GetProperty("all").GetInt32());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("older")]
    [InlineData("conflict")]
    [InlineData("occupied")]
    [InlineData("partner")]
    [InlineData("moved")]
    [InlineData("reinstated")]
    public async Task Restore_only_adds_restrictions(string kind)
    {
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        var guest = await Guest(customer.Id);
        var admin = await host.AddPartnerAsync();
        await LegacySuspension(guest);
        var at = (await Guest(customer.Id)).GuestSuspendedAt;
        if (kind == "reinstated") await LegacySuspension(guest, false);
        var other = kind == "moved" ? (await host.AddLegacyCustomerAsync()).Customer.Id : Guid.Empty;
        await host.UseDatabaseAsync(async db =>
        {
            var rows = db.Users.Where(u => u.Id == guest.Id);
            if (kind == "missing") await rows.ExecuteDeleteAsync(Token);
            else await rows.ExecuteUpdateAsync(s => s.SetProperty(u => u.GuestSuspendedAt, kind == "reinstated" ? at : null), Token);
            if (kind == "partner") await rows.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, (Guid?)null), Token);
            if (kind == "moved") await rows.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, other), Token);
            if (kind is "conflict" or "occupied")
                await rows.ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraOid, "different"), Token);
            if (kind == "conflict")
            {
                db.Users.Add(new User { Id = Guid.NewGuid(), CustomerId = customer.Id, HomeTenantId = guest.HomeTenantId, EntraOid = guest.EntraOid });
                await db.SaveChangesAsync(Token);
            }
            return await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.Counter, a => a.Counter - 1), Token);
        });
        Assert.True(await Run("check"));
        if (kind == "partner")
        {
            Assert.Null(await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == guest.Id).Select(u => u.GuestSuspendedAt).SingleAsync(Token)));
            Assert.NotEmpty((await State()).Unmatched);
            Assert.False(await Run("open"));
            Assert.True(await host.UseDatabaseAsync(db => db.Access.RunAsync("open", Guid.Parse(customer.TenantId), token: Token)));
            Assert.False(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
            Assert.Equal(Gone, (await admin.PostAsync($"{Root}/{guest.CustomerId}/guests/{guest.Id}", null, Token)).StatusCode);
            return;
        }
        Assert.Equal(at, await host.UseDatabaseAsync(db => db.Users.Where(u => u.EntraOid == guest.EntraOid)
            .Select(u => u.GuestSuspendedAt).SingleAsync(Token)));
        if (kind is "conflict" or "occupied" or "moved")
        {
            Assert.NotEmpty((await State()).Unmatched);
            Assert.False(await Run("open"));
            if (kind == "moved")
            {
                Assert.True(await host.UseDatabaseAsync(db => db.Access.RunAsync("open", Guid.Parse(customer.TenantId), token: Token)));
                var tenant = await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == other).Select(c => c.TenantId).SingleAsync(Token));
                Assert.True(await host.UseDatabaseAsync(db => db.Access.RunAsync("open", Guid.Parse(tenant), token: Token)));
                guest.CustomerId = other;
                Assert.Equal(Gone, (await admin.PostAsync($"{Root}/{guest.CustomerId}/guests/{guest.Id}", null, Token)).StatusCode);
            }
            else
                Assert.Null(await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == guest.Id).Select(u => u.GuestSuspendedAt).SingleAsync(Token)));
        }
        else
        {
            Assert.True(await Run("open"));
            Assert.Equal(Gone, (await admin.PostAsync($"{Root}/{guest.CustomerId}/guests/{guest.Id}", null, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task A_valid_digest_does_not_make_an_invalid_guest_restriction_acceptable()
    {
        var guest = await Guest((await host.AddLegacyCustomerAsync()).Customer.Id);
        await LegacySuspension(guest);
        var file = await File.ReadAllTextAsync(FileName, Token);
        foreach (var field in new[] { "User", "Customer", "Oid", "Home", "At", "duplicate" })
        {
            var record = System.Text.Json.Nodes.JsonNode.Parse(file)!["Record"]!;
            var list = record["SuspendedGuests"]!.AsArray();
            if (field == "duplicate") list.Add(list[0]!.DeepClone());
            else list[0]![field] = field switch
            {
                "User" or "Customer" => Guid.Empty.ToString(),
                "At" => "0001-01-01T00:00:00+00:00",
                _ => ""
            };
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record)));
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { Record = record, Digest = digest }));
            await host.UseDatabaseAsync(async db =>
            {
                var recovery = db.Access;
                Assert.False(await recovery.RunAsync("use-record", copy: stream, token: Token));
                Assert.Contains("not a complete access record", recovery.Problem);
                return true;
            });
        }
    }

    private sealed record OldRecord(Guid Installation, long Counter, JsonElement[] Customers, JsonElement[] People);
    private sealed record OldEnvelope(OldRecord Record, string Digest);

    [Fact]
    public async Task Record_from_0_4_10_is_accepted_and_its_reader_rejects_a_suspension()
    {
        const string literal = """
            {"Record":{"Installation":"11111111-1111-1111-1111-111111111111","Counter":7,"Customers":[],"People":[]},"Digest":"E60394D88DB534A7C01495F15F7465AD194E25C871086D8C2B6FD27DB66431B8"}
            """;
        var options = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var old = JsonSerializer.Deserialize<OldEnvelope>(literal, options)!;
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.Installation, old.Record.Installation)
            .SetProperty(a => a.Counter, old.Record.Counter), Token));
        await File.WriteAllTextAsync(FileName, literal, Token);
        Assert.False(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
        var guest = await Guest((await host.AddLegacyCustomerAsync()).Customer.Id);
        var admin = await host.AddPartnerAsync();
        Assert.DoesNotContain("SuspendedGuests", await File.ReadAllTextAsync(FileName, Token));
        await LegacySuspension(guest);
        var data = await File.ReadAllTextAsync(FileName, Token);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldEnvelope>(data, options));
        var state = await State();
        Assert.Equal(RestoreResult.Hold, RestoreCheck.Evaluate(new(false, true, state.Installation, state.Counter, true, null, null, false)));
    }

    [Fact]
    public async Task Migration_preserves_existing_guests_and_refuses_an_unsafe_downgrade()
    {
        var guest = await Guest((await host.AddLegacyCustomerAsync()).Customer.Id);
        await host.UseDatabaseAsync(async db =>
        {
            const string previous = "20261229174943_AddNewGuests";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, Token);
            await db.Database.MigrateAsync(Token);
            Assert.Null((await db.Users.SingleAsync(Token)).GuestSuspendedAt);
            await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.GuestSuspendedAt, DateTimeOffset.UtcNow), Token);
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => migrator.MigrateAsync(previous, Token));
            Assert.Contains("Reinstate every suspended guest", ex.Message);
            return true;
        });
        Assert.NotNull((await Guest(guest.CustomerId!.Value)).GuestSuspendedAt);
    }
}
