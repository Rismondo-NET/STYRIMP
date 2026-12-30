using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.Tests;

// Each test changes the schema, so each gets a database of its own. The order must not matter.
public sealed class CustomerIdentityMigrationTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Previous = "20261229063653_AddAzureMarkupToCustomersAndBillingSettings";
    private const string Current = "20261229104102_AddCustomerIdentities";

    private static Task<int> PreviousInsert(PlatformDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO customers (id, tenant_id, name, partner_center_id, status, created_at, updated_at)
            VALUES ({id}, {Guid.NewGuid().ToString()}, 'Test', 'Test', 'active', now(), now())
            """, Token);

    [Fact]
    public async Task Previous_writes_and_data_survive_a_failed_update_an_upgrade_and_a_downgrade()
    {
        await host.UseDatabaseAsync(async db =>
        {
            // A downgrade refuses linked guests, and the other test leaves one in this database.
            await db.CustomerIdentities.ExecuteDeleteAsync(Token);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous, Token);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            await PreviousInsert(db, first);
            await using (var tx = await db.Database.BeginTransactionAsync(Token))
            {
                var script = migrator.GenerateScript(Previous, Current, MigrationsSqlGenerationOptions.NoTransactions);
                await db.Database.ExecuteSqlRawAsync(script, Token);
                Assert.False(await db.Customers.AnyAsync(c => c.PortalSignInEnabled, Token));
                await tx.RollbackAsync(Token);
            }
            Assert.DoesNotContain(Current, await db.Database.GetAppliedMigrationsAsync(Token));
            await migrator.MigrateAsync(Current, Token);
            await PreviousInsert(db, second);
            Assert.Equal(2, await db.Customers.CountAsync(c => (c.Id == first || c.Id == second) && !c.PortalSignInEnabled, Token));
            await migrator.MigrateAsync(Previous, Token);
            Assert.Equal(2, await db.Customers.CountAsync(c => c.Id == first || c.Id == second, Token));
            await db.Database.MigrateAsync(Token);
            return true;
        });
    }

    [Fact]
    public async Task Dump_and_restore_preserve_the_block_and_trigger()
    {
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.CustomerId == customer.Id, Token);
            var identity = new CustomerIdentity
            {
                CustomerId = customer.Id, UserId = user.Id, TenantId = Guid.Parse(customer.TenantId),
                ObjectId = Guid.Parse(user.EntraOid), GuestKey = "Original-Sub", GuestHomeTenant = customer.TenantId,
                GuestBlocked = true, Status = IdentityState.Revoked
            };
            db.CustomerIdentities.Add(identity);
            await db.SaveChangesAsync(Token);

            var connection = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
            ProcessStartInfo Command(string command, string args) => new(command, args)
            {
                UseShellExecute = false,
                Environment =
                {
                    ["PGHOST"] = connection.Host, ["PGPORT"] = connection.Port.ToString(),
                    ["PGUSER"] = connection.Username, ["PGPASSWORD"] = connection.Password,
                    ["PGDATABASE"] = connection.Database
                }
            };
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var tool in new[] { "pg_dump", "pg_restore" })
                Assert.SkipUnless(path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, tool))), $"{tool} is unavailable.");
            var dump = Command("pg_dump", "--format=custom --no-password");
            dump.RedirectStandardOutput = true;
            using var source = Process.Start(dump)!;
            using var archive = new MemoryStream();
            await source.StandardOutput.BaseStream.CopyToAsync(archive, Token);
            await source.WaitForExitAsync(Token);
            Assert.Equal(0, source.ExitCode);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER check_guest_key ON users; DELETE FROM customer_identities", Token);

            var restore = Command("pg_restore", $"--clean --if-exists --exit-on-error --no-password --no-owner --no-acl --dbname={connection.Database}");
            restore.RedirectStandardInput = true;
            using var target = Process.Start(restore)!;
            archive.Position = 0;
            await archive.CopyToAsync(target.StandardInput.BaseStream, Token);
            target.StandardInput.Close();
            await target.WaitForExitAsync(Token);
            Assert.Equal(0, target.ExitCode);
            Assert.True(await db.CustomerIdentities.AnyAsync(i => i.Id == identity.Id && i.GuestBlocked && i.Status == IdentityState.Revoked, Token));
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.ExecuteSqlAsync($"UPDATE users SET entra_oid = {identity.GuestKey} WHERE id = {user.Id}", Token));
            Assert.Equal("ck_users_guest_key", error.ConstraintName);

            // Going back would throw away the original key of this guest.
            await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(Previous, Token));
            Assert.Contains(Current, await db.Database.GetAppliedMigrationsAsync(Token));
            Assert.True(await db.CustomerIdentities.AnyAsync(i => i.Id == identity.Id && i.GuestBlocked, Token));
            return true;
        });
    }
}
