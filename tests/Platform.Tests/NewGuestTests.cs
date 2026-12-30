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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_switch_never_allows_an_existing_or_new_customer_through_staff_sign_in(bool on)
    {
        var known = await host.AddLegacyCustomerAsync();
        await Set(on);
        var fresh = Guid.NewGuid().ToString();
        foreach (var client in new[] { known.Client, host.CreateClient(Guid.NewGuid().ToString(), fresh, "Customer.Admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(SignIn, null, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/me", Token)).StatusCode);
        }
        Assert.Empty(host.PartnerCenter.Calls);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Users.CountAsync(Token)));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Customers.CountAsync(Token)));
        Assert.True(await Run("migrate"));
        Assert.Equal(on, (await State()).NewGuests);
    }

    [Fact]
    public async Task Retired_commands_authorize_before_returning_gone_and_leave_the_record_unchanged()
    {
        await Set(true);
        var guest = await host.AddLegacyCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var devices = await host.AddPartnerAsync("Partner.DeviceOperator");
        var before = await State();
        var id = guest.Customer.Id;
        var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == id, Token));
        foreach (var path in new[] { Path, $"{Settings}/{id}/guests/{user.Id}", $"/api/v1/admin/customers/{id}/identities/{Guid.NewGuid()}/return-to-guest" })
        {
            foreach (var client in new[] { guest.Client, devices })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Gone, (await admin.PostAsync(path, null, Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/admin/customers/{id}/users/{user.Id}/role",
            new { role = "Customer.Admin" }, Token)).StatusCode);
        Assert.False((await admin.GetFromJsonAsync<JsonElement>(Settings, Token)).GetProperty("newGuests").GetBoolean());
        Assert.Equal((true, before.Counter), ((await State()).NewGuests, (await State()).Counter));
        Assert.False(await host.UseDatabaseAsync(db => db.UserRoles.AnyAsync(Token)));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task Settings_count_the_guests_who_do_not_use_customer_sign_in(bool moved, int guests)
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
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
    public async Task A_manual_pause_that_discovers_a_restore_turns_the_switch_off()
    {
        await host.AddLegacyCustomerAsync();
        await Set(true);
        File.Delete(System.IO.Path.Combine(host.AccessDirectory, "current.json"));
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.Counter, 5), Token));
        Assert.True(await Run("pause"));
        Assert.False((await State()).NewGuests);
    }

    [Fact]
    public async Task An_edit_that_discovers_a_restore_turns_the_switch_off()
    {
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        await Set(true);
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
    public async Task Initialisation_never_turns_on_guest_sign_in(bool used, bool marked)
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
        Assert.False(state.NewGuests);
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
        await host.AddLegacyCustomerAsync(configure: c => c.AccessHold = customerHeld);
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
