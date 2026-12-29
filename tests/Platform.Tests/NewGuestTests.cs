using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class NewGuestTests : IAsyncLifetime
{
    private const string SignIn = "/api/auth/sync-login";
    private const string Settings = "/api/v1/admin/customer-sign-in";
    private const string Path = Settings + "/new-guests";
    private const string Previous = "20261229123350_AddAccessState";
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private Task<AccessState> State() => host.UseDatabaseAsync(db => db.AccessStates.AsNoTracking().SingleAsync(Token));
    private Task<bool> Run(string action) => host.UseDatabaseAsync(db => db.Access.RunAsync(action, token: Token));
    private Task<int> Set(bool on) => host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.NewGuests, on), Token));
    private static Task<HttpResponseMessage> Switch(HttpClient client, bool from, bool to) =>
        client.PostAsJsonAsync(Path, new { expectedEnabled = from, enabled = to }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_entra_role_sets_up_a_new_guest_only_while_the_switch_is_on(bool on)
    {
        var known = await host.AddCustomerAsync();
        var fresh = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[fresh] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-fresh", Name = "Fresh" };
        await Set(on);
        foreach (var tenant in new[] { known.Customer.TenantId, fresh })
        {
            var oid = Guid.NewGuid().ToString("D");
            var client = host.CreateClient(oid, tenant, "Customer.Admin");
            var answer = await client.PostAsync(SignIn, null, Token);
            Assert.Equal(on ? HttpStatusCode.OK : HttpStatusCode.Forbidden, answer.StatusCode);
            if (!on) Assert.Contains("not set up in this portal", await answer.Content.ReadAsStringAsync(Token));
            Assert.Equal(on ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/me", Token)).StatusCode);
            Assert.Equal(on, await host.UseDatabaseAsync(db => db.Users.AnyAsync(u => u.EntraOid == oid, Token)));
        }
        Assert.Equal(on, await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == fresh, Token)));
        // Refused before Microsoft is asked about the organisation.
        Assert.Equal(on, host.PartnerCenter.Calls.Contains((nameof(IPartnerCenterAdapter.GetCustomerByTenantAsync), fresh)));
        Assert.Equal(on ? 0 : 2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.Action == "user.login.rejected", Token)));

        // A guest whom STYRIMP knows keeps access in both states.
        Assert.Equal(HttpStatusCode.OK, (await known.Client.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await known.Client.GetAsync("/api/v1/me", Token)).StatusCode);
    }

    [Fact]
    public async Task Restrictions_still_apply_and_a_guest_without_a_customer_counts_as_new()
    {
        var known = await host.AddCustomerAsync();
        await Set(false);
        await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await known.Client.PostAsync(SignIn, null, Token)).StatusCode);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "active"), Token);
            return await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, (Guid?)null), Token);
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await known.Client.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.True(await host.UseDatabaseAsync(db => db.Users.AllAsync(u => u.CustomerId == null, Token)));
        // A link to a customer that no longer exists must not bring the customer back.
        host.PartnerCenter.Tenants[known.Customer.TenantId] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-again" };
        await host.UseDatabaseAsync(async db =>
        {
            await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, known.Customer.Id), Token);
            return await db.Customers.ExecuteDeleteAsync(Token);
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await known.Client.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(Token)));
        await Set(true);
        Assert.Equal(HttpStatusCode.OK, (await known.Client.PostAsync(SignIn, null, Token)).StatusCode);
    }

    [Fact]
    public async Task A_guest_moved_to_customer_sign_in_is_sent_there_and_not_called_new()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var oid = Guid.NewGuid().ToString("D");
        await Set(false);
        await host.UseDatabaseAsync(async db =>
        {
            db.CustomerIdentities.Add(new CustomerIdentity
            {
                CustomerId = customer.Id, UserId = await db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token), TenantId = Guid.Parse(customer.TenantId), ObjectId = Guid.NewGuid(),
                GuestKey = oid, GuestHomeTenant = customer.TenantId, GuestBlocked = true, Status = IdentityState.Revoked
            });
            return await db.SaveChangesAsync(Token);
        });
        var answer = await host.CreateClient(oid, customer.TenantId, "Customer.Viewer").PostAsync(SignIn, null, Token);
        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Contains("Sign in through your organisation", await answer.Content.ReadAsStringAsync(Token));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Settings_count_the_guests_who_do_not_use_customer_sign_in(bool moved, int guests)
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        async Task<int> Count() => (await admin.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("customers")[0].GetProperty("guests").GetInt32();
        Assert.Equal(1, await Count());
        await host.UseDatabaseAsync(async db =>
        {
            db.CustomerIdentities.Add(new CustomerIdentity
            {
                CustomerId = customer.Id, UserId = await db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token),
                TenantId = Guid.Parse(customer.TenantId), ObjectId = Guid.NewGuid(), GuestKey = Guid.NewGuid().ToString("D"),
                GuestHomeTenant = customer.TenantId, GuestBlocked = moved, Status = IdentityState.Revoked
            });
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal(guests, await Count());
    }

    [Fact]
    public async Task Only_an_administrator_changes_the_switch_and_every_change_is_counted_and_recorded()
    {
        var admin = await host.AddPartnerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Switch(await host.AddPartnerAsync("Partner.DeviceOperator"), true, false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Switch((await host.AddCustomerAsync()).Client, true, false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Switch(admin, true, true)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Switch(admin, false, true)).StatusCode);
        var before = await State();
        Assert.True(before.NewGuests);

        Assert.Equal(HttpStatusCode.NoContent, (await Switch(admin, true, false)).StatusCode);
        Assert.False((await admin.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("newGuests").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Switch(admin, true, false)).StatusCode);
        var after = await State();
        Assert.Equal((false, before.Counter + 1, false), (after.NewGuests, after.Counter, after.PendingWrite));
        Assert.False(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.Action == "new_guests.changed" && e.UserId != null, Token)));

        // A manual pause keeps the setting. During any pause it can only be turned off.
        await Set(true);
        Assert.True(await Run("pause"));
        Assert.True(await Run("pause"));
        Assert.True((await State()).NewGuests);
        // Without any customer the page still has to know about the pause.
        await host.UseDatabaseAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.CustomerId, (Guid?)null), Token));
        await host.UseDatabaseAsync(db => db.Customers.ExecuteDeleteAsync(Token));
        Assert.True((await admin.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("paused").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await Switch(admin, true, false)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Switch(admin, false, true)).StatusCode);
    }

    [Fact]
    public async Task The_switch_stays_off_until_every_customer_is_reviewed()
    {
        var admin = await host.AddPartnerAsync();
        await Set(false);
        await host.AddCustomerAsync(configure: c => c.AccessHold = true);
        Assert.Equal(HttpStatusCode.Conflict, (await Switch(admin, false, true)).StatusCode);
        await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.AccessHold, false), Token));
        Assert.Equal(HttpStatusCode.NoContent, (await Switch(admin, false, true)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_first_sign_in_already_on_its_way_adds_nobody_once_the_switch_is_off(bool newCustomer)
    {
        var tenant = Guid.NewGuid().ToString("D");
        if (newCustomer) host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-late" };
        else tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var oid = Guid.NewGuid().ToString("D");
        var waiting = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Access.LockAsync(Token);
            var signIn = host.CreateClient(oid, tenant, "Customer.Viewer").PostAsync(SignIn, null, Token);
            // It passed the first check and waits for the lock.
            var waiters = 0;
            for (var i = 0; i < 400 && waiters == 0 && !signIn.IsCompleted; i++)
            {
                await Task.Delay(50, Token);
                waiters = await db.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                    """).SingleAsync(Token);
            }
            Assert.Equal(1, waiters);
            await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.NewGuests, false), Token);
            await tx.CommitAsync(Token);
            return signIn;
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await waiting).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.Users.AnyAsync(u => u.EntraOid == oid, Token)));
        var refusal = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.Action == "user.login.rejected", Token));
        Assert.Contains("new_guest", JsonSerializer.Serialize(refusal));
        Assert.Equal(!newCustomer, await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == tenant, Token)));
    }

    [Fact]
    public async Task Parallel_changes_of_the_switch_and_of_customers_do_not_block_each_other()
    {
        var admin = await host.AddPartnerAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++) ids.Add((await host.AddCustomerAsync()).Customer.Id);
        var changes = ids.Select(id => host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(c => c.Id == id, Token)).Status = "suspended";
            return await db.SaveChangesAsync(Token);
        }));
        var switches = Enumerable.Range(0, 4).Select(_ => Switch(admin, true, false)).ToArray();
        await Task.WhenAll([.. changes, .. switches]);
        Assert.Single(switches, s => s.Result.StatusCode == HttpStatusCode.NoContent);
        Assert.Equal(3, switches.Count(s => s.Result.StatusCode == HttpStatusCode.Conflict));
        Assert.False(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
    }

    [Fact]
    public async Task An_older_backup_does_not_turn_the_switch_on_again()
    {
        var admin = await host.AddPartnerAsync();
        await host.AddCustomerAsync();
        var backup = await State();
        Assert.Equal(HttpStatusCode.NoContent, (await Switch(admin, true, false)).StatusCode);
        // What the database looks like after the older dump was loaded.
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s =>
            s.SetProperty(a => a.NewGuests, true).SetProperty(a => a.Counter, backup.Counter), Token));
        Assert.True(await host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token)));
        Assert.False((await State()).NewGuests);
        Assert.True(await Run("open"));
        var opened = await State();
        Assert.Equal((null, false), (opened.HeldAt, opened.NewGuests));
    }

    [Fact]
    public async Task A_manual_pause_that_discovers_a_restore_turns_the_switch_off()
    {
        await host.AddCustomerAsync();
        File.Delete(System.IO.Path.Combine(host.AccessDirectory, "current.json"));
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.Counter, 5), Token));
        Assert.True(await Run("pause"));
        Assert.False((await State()).NewGuests);
    }

    [Fact]
    public async Task An_edit_that_discovers_a_restore_turns_the_switch_off()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.Counter, a => a.Counter + 5), Token));
        await host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(c => c.Id == customer.Id, Token)).Status = "suspended";
            return await db.SaveChangesAsync(Token);
        });
        var state = await State();
        Assert.NotNull(state.HeldAt);
        Assert.False(state.NewGuests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_new_installation_starts_off_and_an_update_from_before_the_access_record_stays_on(bool used, bool marked)
    {
        if (used) await host.AddPartnerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            await db.AccessStates.ExecuteDeleteAsync(Token);
            File.Delete(System.IO.Path.Combine(host.AccessDirectory, "current.json"));
            if (marked) await db.Access.MarkUpdateAsync();
            return true;
        });
        Assert.True(await Run("migrate"));
        var state = await State();
        Assert.Equal(marked, state.NewGuests);
        // Data without the proof of an update is a restored backup.
        Assert.Equal(used && !marked, state.HeldAt != null);
    }

    [Theory]
    [InlineData("Paused by administrator", false, true)]
    [InlineData("Restored backup", false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public async Task The_migration_leaves_the_switch_off_during_a_restore_review(string? reason, bool customerHeld, bool on)
    {
        await host.AddCustomerAsync(configure: c => c.AccessHold = customerHeld);
        await host.UseDatabaseAsync(async db =>
        {
            await db.GetService<IMigrator>().MigrateAsync(Previous, Token);
            await db.Database.ExecuteSqlAsync($"UPDATE access_state SET reason = {reason}, held_at = CASE WHEN {reason}::text IS NULL THEN NULL ELSE now() END", Token);
            await db.Database.MigrateAsync(Token);
            Assert.Equal(on, await db.AccessStates.Select(s => s.NewGuests).SingleAsync(Token));
            return true;
        });
    }

    [Fact]
    public async Task The_migration_keeps_used_installations_on_and_older_versions_can_still_write()
    {
        await host.UseDatabaseAsync(async db =>
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous, Token);
            await db.Database.MigrateAsync(Token);
            Assert.True(await db.AccessStates.Select(s => s.NewGuests).SingleAsync(Token));

            await db.AccessStates.ExecuteDeleteAsync(Token);
            await migrator.MigrateAsync(Previous, Token);
            await db.Database.MigrateAsync(Token);
            Assert.False(await db.AccessStates.AnyAsync(Token));
            // An older version after a rollback does not know the column.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO access_state (id, installation, counter, record_applied, unmatched, pending_write, written)
                VALUES (1, {Guid.NewGuid()}, 0, false, ARRAY[]::text[], false, 0)
                """, Token);
            Assert.False(await db.AccessStates.Select(s => s.NewGuests).SingleAsync(Token));
            return true;
        });
    }
}
