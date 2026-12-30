using System.Net.Http.Json;
using System.Text.Json;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class AccessRecoveryTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string FileName => Path.Combine(host.AccessDirectory, "current.json");
    private Task<AccessState> State() => host.UseDatabaseAsync(db => db.AccessStates.SingleAsync(Token));
    private Task<bool> Run(string action, Guid? tenant = null, Stream? copy = null) =>
        host.UseDatabaseAsync(db => db.Access.RunAsync(action, tenant, copy, token: Token));
    private Task<bool> Held() => host.UseDatabaseAsync(db => db.Access.IsHeldAsync(Token));
    private Task<int> Change(Guid id, Action<Customer> change) => host.UseDatabaseAsync(async db =>
    {
        change(await db.Customers.SingleAsync(c => c.Id == id, Token));
        return await db.SaveChangesAsync(Token);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Only_a_fresh_one_time_mark_proves_a_populated_database_was_updated(bool marked, bool stale)
    {
        await host.AddLegacyCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            await db.AccessStates.ExecuteDeleteAsync(Token);
            File.Delete(FileName);
            if (marked) await db.Access.MarkUpdateAsync();
            if (stale)
                await db.Database.ExecuteSqlRawAsync("""
                    DO $stale$ BEGIN
                        EXECUTE format('ALTER DATABASE %I SET styrimp.update_mark = %L', current_database(),
                            replace(gen_random_uuid()::text, '-', '') || '.1');
                    END $stale$
                    """, Token);
            return true;
        });
        Assert.True(await Run("migrate"));
        Assert.Equal(!marked || stale, await Held());
        Assert.False(await host.UseDatabaseAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT current_setting('styrimp.update_mark', true) IS NOT NULL AS "Value"
            """).SingleAsync(Token)));
        if (marked && !stale)
        {
            await host.UseDatabaseAsync(db => db.AccessStates.ExecuteDeleteAsync(Token));
            Assert.True(await Run("migrate"));
            Assert.True(await Held());
        }
    }

    [Fact]
    public async Task A_counted_installation_at_zero_rejects_a_foreign_copy_even_after_losing_its_file()
    {
        await using var other = new DatabaseFactory();
        await other.InitializeAsync();
        await other.AddLegacyCustomerAsync();
        await host.AddPartnerAsync();
        File.Delete(FileName);
        Assert.True(await Held());
        await using var foreign = File.OpenRead(Path.Combine(other.AccessDirectory, "current.json"));
        Assert.False(await Run("use-record", copy: foreign));
        Assert.True(await Held());
        // Nothing says who was suspended, so the administrator first adds the customers and then opens them.
        Assert.False(await Run("open"));
        var added = (await host.AddLegacyCustomerAsync()).Customer;
        Assert.True(await Run("open", Guid.Parse(added.TenantId)));
        Assert.False(await Held());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Foreign_record_clears_grants_even_when_a_staff_edit_detects_it_first(bool staffFirst)
    {
        await using var other = new DatabaseFactory();
        await other.InitializeAsync();
        await other.AddLegacyCustomerAsync();
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(c.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(c.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            return true;
        });
        File.Copy(Path.Combine(other.AccessDirectory, "current.json"), FileName, true);
        if (staffFirst) await Change(c.Id, row => row.AllowedModules = ["change-requests"]);
        else Assert.True(await Held());
        Assert.True(await Run("startup"));
        await AssertClearedGrantAudit();
        Assert.True(await Run("open", Guid.Parse(c.TenantId)));
        Assert.False(await host.UseDatabaseAsync(db => db.CustomerIdentities.AnyAsync(i => i.CustomerId == c.Id && i.MayRequestChanges, Token)));
    }

    [Theory]
    [InlineData(-1, "startup")]
    [InlineData(2, "startup")]
    [InlineData(-1, "pause")]
    [InlineData(2, "pause")]
    public async Task Counter_mismatch_found_by_a_staff_edit_clears_grants_that_both_copies_hold(int change, string action)
    {
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(c.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(c.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            return await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Counter, x => x.Counter + change), Token);
        });
        Assert.Contains("MayRequestChanges", await File.ReadAllTextAsync(FileName, Token));
        await Change(c.Id, row => row.AllowedModules = ["change-requests"]);
        Assert.NotNull((await State()).HeldAt);
        Assert.True(await Run(action));
        await AssertClearedGrantAudit();
        Assert.False(await host.UseDatabaseAsync(db => db.CustomerIdentities.AnyAsync(i => i.CustomerId == c.Id && i.MayRequestChanges, Token)));
    }

    [Theory]
    [InlineData("startup", false)]
    [InlineData("pause", false)]
    [InlineData("stage", false)]
    [InlineData("use-record", false)]
    [InlineData("startup", true)]
    [InlineData("pause", true)]
    [InlineData("stage", true)]
    [InlineData("use-record", true)]
    public async Task A_paused_backup_older_than_the_record_loses_grants_that_both_copies_hold(string action, bool staffFirst)
    {
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(c.TenantId), Guid.NewGuid(), null, null), Token);
            return await service.ChangeAsync(c.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true);
        });
        var copy = await File.ReadAllBytesAsync(FileName, Token);
        Assert.True(await Run("pause"));
        // Simulate restoring a paused database from before the current record, made by a version that kept the grant.
        await host.UseDatabaseAsync(db => db.CustomerIdentities.ExecuteUpdateAsync(s => s.SetProperty(i => i.MayRequestChanges, true), Token));
        await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Counter, x => x.Counter - 1), Token));
        Assert.Contains("MayRequestChanges", System.Text.Encoding.UTF8.GetString(copy));
        // A staff edit brings both counters level again.
        if (staffFirst) await Change(c.Id, row => row.AllowedModules = ["change-requests"]);
        if (action == "use-record")
        {
            File.Delete(FileName);
            Assert.True(await Run(action, copy: new MemoryStream(copy)));
        }
        else Assert.True(await Run(action));
        await AssertClearedGrantAudit();
        Assert.False(await host.UseDatabaseAsync(db => db.CustomerIdentities.AnyAsync(i => i.CustomerId == c.Id && i.MayRequestChanges, Token)));
    }

    private async Task AssertClearedGrantAudit()
    {
        var detail = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.Action == "access.paused")
            .OrderByDescending(e => e.CreatedAt).Select(e => e.Detail).FirstAsync(Token));
        using var json = System.Text.Json.JsonDocument.Parse(detail!);
        Assert.Equal(1, json.RootElement.GetProperty("changeGrantsCleared").GetInt32());
    }

    [Fact]
    public async Task Every_pause_removes_the_grant_and_neither_the_record_nor_staff_can_return_it_before_opening()
    {
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(c.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(c.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            return true;
        });
        var copy = await File.ReadAllBytesAsync(FileName, Token);
        Task<bool> Granted() => host.UseDatabaseAsync(db => db.CustomerIdentities.AnyAsync(i => i.CustomerId == c.Id && i.MayRequestChanges, Token));
        Task<bool> Grant() => host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).FirstAsync(Token);
            var person = await db.CustomerIdentities.AsNoTracking().SingleAsync(i => i.CustomerId == c.Id, Token);
            return await new CustomerIdentityService(db, new AuditService(db), db.Access).ChangeAsync(c.Id, person.Id, actor, IdentityState.Approved,
                IdentityChange.ChangeRole, "Customer.Viewer", token: Token,
                expectedRevision: CustomerIdentityService.DecisionRevision(person.DecidedAt, person.MayRequestChanges), mayRequestChanges: true);
        });
        Assert.True(await Run("pause"));
        await AssertClearedGrantAudit();
        Assert.False(await Granted());
        Assert.False(await Grant());
        Assert.True(await Run("use-record", copy: new MemoryStream(copy)));
        Assert.False(await Granted());
        Assert.True(await Run("open"));
        Assert.False(await Granted());
        Assert.True(await Grant());
        Assert.True(await Granted());
    }

    [Fact]
    public async Task A_grant_is_refused_when_access_pauses_while_it_is_being_saved()
    {
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var (person, actor) = await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == c.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            return ((await service.RequestAsync(new(Guid.Parse(c.TenantId), Guid.NewGuid(), null, null), Token))!.Id, actor);
        });
        var waiting = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Access.LockAsync(Token);
            var grant = host.UseDatabaseAsync(other => new CustomerIdentityService(other, new AuditService(other), other.Access)
                .ChangeAsync(c.Id, person, actor, IdentityState.Pending, IdentityChange.Approve, "Customer.Viewer",
                    token: Token, expectedRevision: "initial", mayRequestChanges: true));
            // It passed the first check and waits for the lock.
            var waiters = 0;
            for (var i = 0; i < 400 && waiters == 0 && !grant.IsCompleted; i++)
            {
                await Task.Delay(50, Token);
                waiters = await db.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                        AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                    """).SingleAsync(Token);
            }
            Assert.Equal(1, waiters);
            await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(a => a.HeldAt, DateTimeOffset.UtcNow), Token);
            await tx.CommitAsync(Token);
            return grant;
        });
        Assert.False(await waiting);
        var saved = await host.UseDatabaseAsync(db => db.CustomerIdentities.AsNoTracking().SingleAsync(i => i.Id == person, Token));
        Assert.Equal(IdentityState.Pending, saved.Status);
        Assert.False(saved.MayRequestChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_backup_cannot_restore_a_removed_extra_grant(bool staged)
    {
        var customer = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var tenant = Guid.Parse(customer.TenantId);
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(tenant, Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(customer.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Admin", token: Token, expectedRevision: "initial", mayRequestChanges: true));
            Assert.Contains("MayRequestChanges", await File.ReadAllTextAsync(FileName, Token));
            await db.Entry(person).ReloadAsync(Token);
            Assert.True(await service.ChangeAsync(customer.Id, person.Id, actor, IdentityState.Approved, IdentityChange.ChangeRole,
                "Customer.Admin", token: Token, expectedRevision: CustomerIdentityService.DecisionRevision(person.DecidedAt, person.MayRequestChanges), mayRequestChanges: false));
            Assert.DoesNotContain("MayRequestChanges", await File.ReadAllTextAsync(FileName, Token));
            // Simulate restoring the older database while keeping the current external record.
            await db.CustomerIdentities.Where(i => i.Id == person.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.MayRequestChanges, true), Token);
            return await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Counter, x => x.Counter - 1), Token);
        });
        if (staged) Assert.True(await Run("stage"));
        else Assert.True(await Held());
        await AssertClearedGrantAudit();
        if (staged) Assert.True(await Run("startup"));
        Assert.True(await Run("open"));
        Assert.False(await host.UseDatabaseAsync(db => db.CustomerIdentities.AnyAsync(i => i.CustomerId == customer.Id && i.MayRequestChanges, Token)));
    }

    [Fact]
    public async Task A_role_reduction_wins_and_unrelated_roles_require_an_individual_decision()
    {
        var c = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var tenant = Guid.Parse(c.TenantId);
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(tenant, Guid.NewGuid(), null, null), Token);
            return await service.ChangeAsync(c.Id, person!.Id, actor, IdentityState.Pending, IdentityChange.Approve,
                "Customer.DeviceOperator", token: Token);
        });
        await host.UseDatabaseAsync(db => db.CustomerIdentities.ExecuteUpdateAsync(
            s => s.SetProperty(i => i.Role, "Customer.Admin"), Token));
        Assert.True(await Run("stage"));
        Assert.True(await Run("startup"));
        Assert.True(await Run("open"));
        Assert.Equal("Customer.DeviceOperator", await host.UseDatabaseAsync(db => db.CustomerIdentities.Select(i => i.Role).SingleAsync(Token)));
        await host.UseDatabaseAsync(db => db.CustomerIdentities.ExecuteUpdateAsync(
            s => s.SetProperty(i => i.Role, "Customer.BillingReader"), Token));
        Assert.True(await Run("stage"));
        Assert.True(await Run("startup"));
        Assert.Single((await State()).Unmatched);
        Assert.False(await Run("open"));
        Assert.True(await Run("open", tenant));
        Assert.Equal(IdentityState.Suspended, await host.UseDatabaseAsync(db => db.CustomerIdentities.Select(i => i.Status).SingleAsync(Token)));
    }

    [Fact]
    public async Task Parallel_changes_count_each_writer_and_repair_a_crash_between_commit_and_rename()
    {
        var a = (await host.AddLegacyCustomerAsync()).Customer.Id;
        var b = (await host.AddLegacyCustomerAsync()).Customer.Id;
        var before = (await State()).Counter;
        await Task.WhenAll(Change(a, c => c.Status = "suspended"), Change(b, c => c.DisabledModules = ["licenses"]));
        await Change(a, c => c.AllowedModules = []);
        await Change(b, c => c.PortalSignInEnabled = true);
        var previous = await File.ReadAllBytesAsync(FileName, Token);
        await Change(a, c => c.Status = "active");
        Assert.Equal(before + 5, (await State()).Counter);
        Assert.False(await Held());
        var latest = await File.ReadAllBytesAsync(FileName, Token);
        await File.WriteAllBytesAsync(FileName, previous, Token);
        Assert.False(await Held());
        Assert.Equal(latest, await File.ReadAllBytesAsync(FileName, Token));
        Assert.DoesNotContain("Test customer", await File.ReadAllTextAsync(FileName, Token));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("foreign")]
    [InlineData("behind")]
    [InlineData("ahead")]
    [InlineData("legacy")]
    [InlineData("legacy-with-record")]
    public async Task Doubt_holds_both_sign_ins_and_each_request_while_staff_keep_working(string problem)
    {
        var a = await host.AddCustomerAsync();
        var b = await host.AddLegacyCustomerAsync();
        var staff = await host.AddPartnerAsync();
        var bytes = await File.ReadAllBytesAsync(FileName, Token);
        switch (problem)
        {
            case "legacy":
            case "legacy-with-record":
                await host.UseDatabaseAsync(db => db.AccessStates.ExecuteDeleteAsync(Token));
                if (problem == "legacy") File.Delete(FileName);
                break;
            case "missing": File.Delete(FileName); break;
            case "damaged": await File.WriteAllTextAsync(FileName, "{}", Token); break;
            case "foreign": await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.Installation, Guid.NewGuid()), Token)); break;
            case "behind": await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.Counter, x => x.Counter - 1), Token)); break;
            case "ahead": await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.Counter, x => x.Counter + 2), Token)); break;
        }
        var response = await a.Client.GetAsync("/api/v1/me", Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Access was refused", await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Null(await host.UseDatabaseAsync(db => new CustomerIdentityService(db, new AuditService(db), db.Access)
            .RequestAsync(new(Guid.Parse(a.Customer.TenantId), Guid.NewGuid(), null, null), Token)));
        Assert.True(await host.UseDatabaseAsync(db => db.Customers.AllAsync(c => c.AccessHold, Token)));
        Assert.True(await Held());
        if (problem is "missing" or "damaged" or "legacy")
        {
            Assert.False(await Run("open"));
            if (problem == "legacy")
            {
                Assert.True(await Run("use-record", copy: new MemoryStream(bytes)));
                Assert.True(await Run("open"));
            }
            else
            {
                Assert.True(await Run("open", Guid.Parse(a.Customer.TenantId)));
                Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync("/api/v1/me", Token)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.GetAsync("/api/v1/me", Token)).StatusCode);
                // An unknown customer may have been suspended after the backup, so it stays out until the review is complete.
                var unknown = Guid.NewGuid().ToString();
                host.PartnerCenter.Tenants[unknown] = new() { IsCustomer = true, PartnerCenterId = "new", Name = "Unknown" };
                var first = host.CreateClient(Guid.NewGuid().ToString(), unknown, "Customer.Admin");
                Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
                Assert.False(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == unknown, Token)));
                Assert.False(await Run("open"));
                Assert.True(await Run("open", Guid.Parse(b.Customer.TenantId)));
            }
            Assert.False(await Held());
            Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "access.opened", Token)));
        }
        else if (problem == "foreign") Assert.False(await Run("open"));
        else Assert.True(await Run("open"));
    }

    [Fact]
    public async Task A_read_only_volume_keeps_the_change_and_refuses_access_until_the_record_is_written()
    {
        if (OperatingSystem.IsWindows()) return;
        var customer = await host.AddLegacyCustomerAsync();
        var mode = File.GetUnixFileMode(host.AccessDirectory);
        File.SetUnixFileMode(host.AccessDirectory, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        try
        {
            await Change(customer.Customer.Id, c => c.DisabledModules = ["azure"]);
            await Change(customer.Customer.Id, c => c.DisabledModules = ["azure", "costs"]);
            await Change(customer.Customer.Id, c => c.DisabledModules = ["licenses"]);
            Assert.True((await State()).PendingWrite);
            Assert.True(await Held());
            Assert.True(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.DisabledModules.Contains("licenses"), Token)));
        }
        finally { File.SetUnixFileMode(host.AccessDirectory, mode); }
        Assert.False(await Held());
        Assert.False((await State()).PendingWrite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_server_accepts_the_record_of_the_old_one_before_or_after_the_database(bool databaseFirst)
    {
        await using var old = new DatabaseFactory();
        await old.InitializeAsync();
        var customer = (await old.AddLegacyCustomerAsync()).Customer;
        await host.AddPartnerAsync();
        Stream Copy() => new MemoryStream(File.ReadAllBytes(Path.Combine(old.AccessDirectory, "current.json")));
        if (!databaseFirst) Assert.True(await Run("use-record", copy: Copy()));
        // A backup of 0.4.2 has customers but no counter.
        await host.UseDatabaseAsync(async db =>
        {
            await db.AccessStates.ExecuteDeleteAsync(Token);
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO customers (id, tenant_id, name, partner_center_id, status, created_at, updated_at)
                VALUES ({customer.Id}, {customer.TenantId}, 'Restored', 'Restored', 'active', now(), now())
                """, Token);
        });
        Assert.True(await Run("stage"));
        Assert.True(await Run("startup"));
        if (databaseFirst)
        {
            Assert.False(await Run("open"));
            await Change(customer.Id, c => c.DisabledModules = ["licenses"]);
            Assert.True(await Run("use-record", copy: Copy()));
        }
        Assert.True(await Held());
        Assert.True(await Run("open"));
        Assert.False(await Held());
        Assert.Equal((await old.UseDatabaseAsync(db => db.AccessStates.SingleAsync(Token))).Installation, (await State()).Installation);
    }

    [Fact]
    public async Task A_failed_commit_leaves_no_lock_on_a_pooled_connection()
    {
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        var plain = await host.UseDatabaseAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION fail_at_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'failed'; END $$;
                CREATE CONSTRAINT TRIGGER fail_at_commit AFTER UPDATE ON customers DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION fail_at_commit();
                """, Token);
            return db.Database.GetConnectionString()!;
        });
        var pooled = new NpgsqlConnectionStringBuilder(plain) { Pooling = true }.ConnectionString;
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(pooled).Options;
        foreach (var recovery in new[] { false, true })
        {
            await using (var db = new PlatformDbContext(options, new AccessRecordStore(host.AccessDirectory)))
            {
                if (recovery)
                {
                    await host.UseDatabaseAsync(h => h.Database.ExecuteSqlRawAsync("""
                        ALTER TABLE customers DISABLE TRIGGER fail_at_commit;
                        UPDATE customers SET access_hold = true;
                        ALTER TABLE customers ENABLE TRIGGER fail_at_commit;
                        """, Token));
                    await Assert.ThrowsAnyAsync<Exception>(() => db.Access.RunAsync("open", Guid.Parse(customer.TenantId), token: Token));
                }
                else
                {
                    (await db.Customers.SingleAsync(c => c.Id == customer.Id, Token)).Status = "suspended";
                    await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync(Token));
                }
            }
            Assert.Equal(0, await host.UseDatabaseAsync(db => db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND granted
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                """).SingleAsync(Token)));
        }
    }

    [Fact]
    public async Task Another_sign_in_of_the_same_person_writes_no_new_record()
    {
        var customer = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var person = new CustomerPerson(Guid.Parse(customer.TenantId), Guid.NewGuid(), null, null);
        Task<CustomerIdentity?> Request() => host.UseDatabaseAsync(db =>
            new CustomerIdentityService(db, new AuditService(db), db.Access).RequestAsync(person, Token));
        var first = await Request();
        var counted = (await State()).Counter;
        Assert.True((await Request())!.LastSignInAt > first!.LastSignInAt);
        Assert.Equal(counted, (await State()).Counter);
    }

    [Fact]
    public async Task Reconcile_keeps_the_stricter_restrictions_and_restores_missing_people_and_customers()
    {
        var customer = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var other = (await host.AddLegacyCustomerAsync()).Customer;
        var guest = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer.Id, Token));
        var tenant = Guid.Parse(customer.TenantId);
        var person = new CustomerPerson(tenant, Guid.NewGuid(), "Private", "private@example.test");
        await host.UseDatabaseAsync(async db =>
        {
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var identity = (await service.RequestAsync(person, Token))!;
            Assert.True(await service.ChangeAsync(customer.Id, identity.Id, guest.Id, IdentityState.Pending, IdentityChange.Approve,
                "Customer.Viewer", guest.Id, Token));
            Assert.True(await service.ChangeAsync(customer.Id, identity.Id, guest.Id, IdentityState.Approved, IdentityChange.Revoke, token: Token));
            var request = (await service.RequestAsync(person with { ObjectId = Guid.NewGuid() }, Token))!;
            return await service.ChangeAsync(customer.Id, request.Id, guest.Id, IdentityState.Pending, IdentityChange.Reject, token: Token);
        });
        await Change(customer.Id, c => { c.PortalSignInEnabled = false; c.AllowedModules = ["licenses"]; c.DisabledModules = ["licenses"]; });
        var latest = (await State()).Counter;
        await host.UseDatabaseAsync(async db =>
        {
            await db.CustomerIdentities.ExecuteDeleteAsync(Token);
            await db.Users.Where(u => u.CustomerId == other.Id).ExecuteDeleteAsync(Token);
            await db.Customers.Where(c => c.Id == other.Id).ExecuteDeleteAsync(Token);
            await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraOid, guest.EntraOid), Token);
            await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended").SetProperty(c => c.PortalSignInEnabled, true)
                .SetProperty(c => c.AllowedModules, new[] { "autopilot" }).SetProperty(c => c.DisabledModules, new[] { "azure" }), Token);
            return await db.AccessStates.ExecuteDeleteAsync(Token);
        });
        Assert.True(await Run("stage"));
        Assert.True(await Run("startup"));
        Assert.True(await Held());
        Assert.Equal(latest, (await State()).Counter);
        Assert.True(await Run("open"));
        await host.UseDatabaseAsync(async db =>
        {
            var c = await db.Customers.SingleAsync(c => c.Id == customer.Id, Token);
            Assert.Equal("suspended", c.Status);
            Assert.False(c.PortalSignInEnabled);
            Assert.Empty(c.AllowedModules);
            Assert.Equal(["azure", "licenses"], c.DisabledModules.Order().ToArray());
            Assert.True(await db.Customers.AnyAsync(c => c.Id == other.Id && c.Status == "suspended" && c.Name == other.TenantId, Token));
            Assert.True(await db.CustomerIdentities.AnyAsync(i => i.GuestKey == guest.EntraOid && i.GuestBlocked && i.Status == IdentityState.Revoked, Token));
            Assert.True(await db.CustomerIdentities.AnyAsync(i => i.Status == IdentityState.Rejected, Token));
            return true;
        });
        using var admin = await host.AddPartnerAsync();
        var summary = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/customer-sign-in", Token);
        var restored = summary.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == customer.Id);
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("lastRequestSeen").ValueKind);
    }
}
