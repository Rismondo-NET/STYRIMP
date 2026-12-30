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
    private static Task<HttpResponseMessage> Change(HttpClient admin, User guest, DateTimeOffset? at = null) =>
        admin.PostAsJsonAsync($"{Root}/{guest.CustomerId}/guests/{guest.Id}", new { expectedSuspendedAt = at, suspended = at == null }, Token);

    [Fact]
    public async Task Only_one_admin_wins_and_the_next_request_and_sign_in_are_refused_even_for_new_roles()
    {
        var customer = await host.AddCustomerAsync();
        var guest = await Guest(customer.Customer.Id);
        var other = Guid.NewGuid().ToString();
        using var peer = host.CreateClient(other, guest.HomeTenantId, "Customer.Admin");
        Assert.Equal(OK, (await peer.PostAsync(Login, null, Token)).StatusCode);
        using var admin = await host.AddPartnerAsync();
        using var second = await host.AddPartnerAsync();
        Assert.Equal(OK, (await customer.Client.GetAsync("/api/me", Token)).StatusCode);
        var before = await State();
        var results = await Task.WhenAll(Change(admin, guest), Change(second, guest));
        Assert.Single(results, r => r.StatusCode == NoContent);
        Assert.Single(results, r => r.StatusCode == Conflict);
        var after = await State();
        Assert.Equal(before.Counter + 1, after.Counter);
        Assert.False(after.PendingWrite);
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(FileName, Token));
        Assert.Equal(after.Counter, record.RootElement.GetProperty("Record").GetProperty("Counter").GetInt64());
        Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>(Root, Token)).GetProperty("customers")[0].GetProperty("suspendedGuests").GetInt32());
        Assert.Equal(OK, (await peer.GetAsync("/api/me", Token)).StatusCode);
        foreach (var client in new[] { customer.Client, host.CreateClient(guest.EntraOid, guest.HomeTenantId, "Customer.Admin+Partner.Admin") })
        {
            client.DefaultRequestHeaders.Add("Test-Email", "changed@example.test");
            Assert.Equal(Forbidden, (await client.GetAsync("/api/me", Token)).StatusCode);
            var result = await client.PostAsync(Login, null, Token);
            Assert.Equal(Forbidden, result.StatusCode);
            Assert.Contains("Your access has been suspended. Please contact your partner.", await result.Content.ReadAsStringAsync(Token));
        }
        var saved = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.Id == guest.Id, Token));
        Assert.Equal((guest.CustomerId, guest.DisplayName, guest.Email, guest.ContactEmail),
            (saved.CustomerId, saved.DisplayName, saved.Email, saved.ContactEmail));
        Assert.NotNull(saved.GuestSuspendedAt);
        Assert.Equal(Conflict, (await Change(admin, guest, saved.GuestSuspendedAt.Value.AddSeconds(-1))).StatusCode);
        Assert.Equal(NoContent, (await Change(admin, guest, saved.GuestSuspendedAt)).StatusCode);
        Assert.Equal(OK, (await customer.Client.GetAsync("/api/me", Token)).StatusCode);
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/activity?customerId={guest.CustomerId}&area=users", Token);
        Assert.Contains(activity.GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("message").GetString() == "Suspended guest access." &&
            item.GetProperty("target").GetString() == guest.DisplayName);
        var portal = await peer.GetStringAsync($"/api/v1/customers/{guest.CustomerId}/activity?area=users", Token);
        Assert.DoesNotContain("Suspended guest access.", portal);
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == guest.CustomerId).ToListAsync(Token));
        Assert.Equal(2, events.Count(e => e.Action == "user.login.rejected" && e.Detail!.Contains("guest_suspended")));
        foreach (var action in new[] { "guest.suspended", "guest.reinstated" })
        {
            var audit = Assert.Single(events, e => e.Action == action);
            Assert.NotNull(audit.UserId);
            Assert.Equal(guest.Id, audit.TargetId);
            Assert.DoesNotContain("@", audit.Detail!);
        }
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Partner_directory_login_observes_the_user_lock_but_never_suspends_staff(bool guest)
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var user = await Guest(customer.Id);
        var partner = Guid.NewGuid().ToString();
        var config = new ConfigurationManager { ["PartnerCenter:TenantId"] = partner };
        IdentityAccessService Service(PlatformDbContext db) => new(db, (IPartnerCenterAdapter)(object)host.PartnerCenter,
            new AuditService(db), config, NullLogger<IdentityAccessService>.Instance);
        var input = new Platform.Core.Models.AuthenticatedUserInput
        {
            EntraOid = user.EntraOid, TenantId = user.HomeTenantId, LoginTenantId = partner,
            TokenRoles = guest ? ["Customer.Viewer", "Partner.Admin"] : ["Partner.Admin"]
        };
        if (!guest)
        {
            // A historical flag on an unlinked staff row cannot be administered from the guest list.
            await host.UseDatabaseAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, (Guid?)null)
                .SetProperty(u => u.GuestSuspendedAt, DateTimeOffset.UtcNow), Token));
            Assert.Equal(user.Id, (await host.UseDatabaseAsync(db => Service(db).GetCurrentUserAsync(input, Token))).UserId);
            Assert.Equal(user.Id, (await host.UseDatabaseAsync(db => Service(db).ResolveRequestContextAsync(input, Token))).UserId);
            Assert.True(await Run("pause"));
            Assert.True(await Run("open"));
            Assert.DoesNotContain("SuspendedGuests", await File.ReadAllTextAsync(FileName, Token));
            Assert.False(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
            return;
        }
        var pending = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM users WHERE id = {user.Id} FOR NO KEY UPDATE", Token);
            var login = host.UseDatabaseAsync(other => Service(other).GetCurrentUserAsync(input, Token));
            await WaitForLock(db, login);
            (await db.Users.SingleAsync(Token)).GuestSuspendedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Token);
            await tx.CommitAsync(Token);
            return login;
        });
        var error = await Assert.ThrowsAsync<AccessRejectedException>(() => pending);
        Assert.Contains("Your access has been suspended", error.Message);
        Assert.Equal(user.Id, (await Guest(customer.Id)).Id);
    }

    [Fact]
    public async Task Sign_in_waiting_on_the_customer_sees_the_committed_suspension()
    {
        var customer = await host.AddCustomerAsync();
        var pending = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {customer.Customer.Id} FOR NO KEY UPDATE", Token);
            var login = customer.Client.PostAsync(Login, null, Token);
            await WaitForLock(db, login);
            (await db.Users.SingleAsync(Token)).GuestSuspendedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Token);
            await tx.CommitAsync(Token);
            return login;
        });
        Assert.Equal(Forbidden, (await pending).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspended_or_paused_customer_allows_only_restrictions(bool pause)
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var guest = await Guest(customer.Id);
        var admin = await host.AddPartnerAsync();
        if (pause) Assert.True(await Run("pause"));
        else await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        var review = await host.UseDatabaseAsync(db => db.Access.ReadAsync(Token));
        Assert.Equal(NoContent, (await Change(admin, guest)).StatusCode);
        var at = (await Guest(customer.Id)).GuestSuspendedAt;
        Assert.Equal(Conflict, (await Change(admin, guest, at)).StatusCode);
        if (pause)
        {
            var current = await host.UseDatabaseAsync(db => db.Access.ReadAsync(Token));
            Assert.NotEqual(review.Revision, current.Revision);
            Assert.NotEqual(review.Customers[0].Fingerprint, current.Customers[0].Fingerprint);
            Assert.Equal(at, current.Customers[0].Guests[0].SuspendedAt);
            Assert.True(await Run("open"));
        }
        else await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "active"), Token));
        Assert.Equal(at, (await Guest(customer.Id)).GuestSuspendedAt);
        Assert.Equal(NoContent, (await Change(admin, guest, at)).StatusCode);
    }

    [Fact]
    public async Task Pages_have_full_counts_and_stable_ties_and_cursors_are_bound_to_filters()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var guest = await Guest(customer.Id);
        var admin = await host.AddPartnerAsync();
        await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            for (var i = 0; i < 51; i++) db.Users.Add(new User { Id = Guid.NewGuid(), CustomerId = customer.Id,
                HomeTenantId = customer.TenantId, EntraOid = Guid.NewGuid().ToString(), DisplayName = "Test user" });
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal(NoContent, (await Change(admin, guest)).StatusCode);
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
        var customer = (await host.AddCustomerAsync()).Customer;
        var guest = await Guest(customer.Id);
        var admin = await host.AddPartnerAsync();
        Assert.Equal(NoContent, (await Change(admin, guest)).StatusCode);
        var at = (await Guest(customer.Id)).GuestSuspendedAt;
        if (kind == "reinstated") Assert.Equal(NoContent, (await Change(admin, guest, at)).StatusCode);
        var other = kind == "moved" ? (await host.AddCustomerAsync()).Customer.Id : Guid.Empty;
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
            Assert.Equal(Conflict, (await Change(admin, guest)).StatusCode);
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
                Assert.Equal(NoContent, (await Change(admin, guest, at)).StatusCode);
            }
            else
                Assert.Null(await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == guest.Id).Select(u => u.GuestSuspendedAt).SingleAsync(Token)));
        }
        else
        {
            Assert.True(await Run("open"));
            Assert.Equal(NoContent, (await Change(admin, guest, at)).StatusCode);
        }
    }

    [Fact]
    public async Task A_guest_who_changed_customer_cannot_be_changed_from_the_old_list()
    {
        var guest = await Guest((await host.AddCustomerAsync()).Customer.Id);
        var other = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == guest.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.CustomerId, other.Customer.Id), Token));
        Assert.Equal(Conflict, (await Change(admin, guest)).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.Users.AnyAsync(u => u.GuestSuspendedAt != null, Token)));
    }

    [Fact]
    public async Task A_valid_digest_does_not_make_an_invalid_guest_restriction_acceptable()
    {
        var guest = await Guest((await host.AddCustomerAsync()).Customer.Id);
        Assert.Equal(NoContent, (await Change(await host.AddPartnerAsync(), guest)).StatusCode);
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

    [Theory]
    [InlineData("""{"suspended":true}""")]
    [InlineData("""{"expectedSuspendedAt":null}""")]
    [InlineData("""{"expectedSuspendedAt":"2026-01-01T10:00:00+02:00","suspended":false}""")]
    [InlineData("""{"expectedSuspendedAt":null,"suspended":1}""")]
    [InlineData("{")]
    public async Task Invalid_guest_changes_return_a_plain_error(string json)
    {
        var guest = await Guest((await host.AddCustomerAsync()).Customer.Id);
        var admin = await host.AddPartnerAsync();
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var result = await admin.PostAsync($"{Root}/{guest.CustomerId}/guests/{guest.Id}", content, Token);
        Assert.Equal(BadRequest, result.StatusCode);
        var body = await result.Content.ReadAsStringAsync(Token);
        using var document = JsonDocument.Parse(body);
        Assert.Equal("Choose a change and include the previous suspension time in UTC.", document.RootElement.GetProperty("message").GetString());
        Assert.Null((await Guest(guest.CustomerId!.Value)).GuestSuspendedAt);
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
        var guest = await Guest((await host.AddCustomerAsync()).Customer.Id);
        var admin = await host.AddPartnerAsync();
        Assert.DoesNotContain("SuspendedGuests", await File.ReadAllTextAsync(FileName, Token));
        Assert.Equal(NoContent, (await Change(admin, guest)).StatusCode);
        var data = await File.ReadAllTextAsync(FileName, Token);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldEnvelope>(data, options));
        var state = await State();
        Assert.Equal(RestoreResult.Hold, RestoreCheck.Evaluate(new(false, true, state.Installation, state.Counter, true, null, null, false)));
    }

    [Fact]
    public async Task Migration_preserves_existing_guests_and_refuses_an_unsafe_downgrade()
    {
        var guest = await Guest((await host.AddCustomerAsync()).Customer.Id);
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
