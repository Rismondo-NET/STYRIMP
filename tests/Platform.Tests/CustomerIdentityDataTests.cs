using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;
using static Platform.Core.Modules.CustomerIdentity.IdentityState;
using static Platform.Core.Modules.CustomerIdentity.IdentityChange;

namespace Platform.Tests;

public sealed class CustomerIdentityDataTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed class Hold(bool held) : ICustomerAccessHold
    {
        public Task<bool> IsHeldAsync(CancellationToken token) => Task.FromResult(held);
    }

    private static CustomerIdentityService Service(PlatformDbContext db, bool held = false) =>
        new(db, new AuditService(db), new Hold(held));

    private sealed record Scenario(Customer Customer, User Guest, Guid Actor, CustomerPerson Person);

    private async Task<Scenario> Setup()
    {
        var customer = (await host.AddCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        return await host.UseDatabaseAsync(async db =>
        {
            var guest = await db.Users.SingleAsync(u => u.CustomerId == customer.Id, Token);
            guest.EntraOid = "Sub-Case_" + Guid.NewGuid().ToString("N");
            var actor = new User { Id = Guid.NewGuid(), EntraOid = Guid.NewGuid().ToString(), HomeTenantId = Guid.NewGuid().ToString() };
            db.Users.Add(actor);
            await db.SaveChangesAsync(Token);
            return new Scenario(customer, guest, actor.Id, new(Guid.Parse(customer.TenantId), Guid.NewGuid(), "Test", "test@example.test"));
        });
    }

    private Task<CustomerIdentity?> Request(CustomerPerson person, bool held = false) =>
        host.UseDatabaseAsync(db => Service(db, held).RequestAsync(person, Token));

    private Task<bool> Change(Scenario s, Guid id, IdentityState expected, IdentityChange change,
        Guid? guest = null, bool held = false, string? role = null) =>
        host.UseDatabaseAsync(db => Service(db, held).ChangeAsync(s.Customer.Id, id, s.Actor, expected, change,
            role ?? (change is Approve or ChangeRole ? CustomerRoles.Viewer : null), guest, Token));

    private Task<CustomerIdentity> Get(Guid id) =>
        host.UseDatabaseAsync(db => db.CustomerIdentities.SingleAsync(i => i.Id == id, Token));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guest_suspension_is_independent_of_customer_sign_in(bool alreadyLinked)
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        if (alreadyLinked) Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == s.Guest.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.GuestSuspendedAt, DateTimeOffset.UtcNow), Token));
        if (!alreadyLinked)
        {
            Assert.False(await Change(s, id, Pending, Approve, s.Guest.Id));
            Assert.True(await Change(s, id, Pending, Approve));
            Assert.NotEqual(s.Guest.Id, (await Get(id)).UserId);
        }
        Assert.Equal(CustomerRoles.Viewer, IdentityStates.RoleOf((await host.UseDatabaseAsync(db => Service(db).ReadAsync(s.Person, Token)))!));
        if (alreadyLinked) Assert.True(await Change(s, id, Approved, ReturnToGuest));
        using var client = host.CreateClient(s.Guest.EntraOid, s.Guest.HomeTenantId, CustomerRoles.Viewer);
        var response = await client.PostAsync("/api/auth/sync-login", null, Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Your access has been suspended", await response.Content.ReadAsStringAsync(Token));
    }

    private async Task<HttpStatusCode> GuestLogin(User guest)
    {
        using var client = host.CreateClient(guest.EntraOid, guest.HomeTenantId, CustomerRoles.Viewer);
        using var response = await client.PostAsync("/api/auth/sync-login", null, Token);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            Assert.Contains("Guest sign-in is disabled", await response.Content.ReadAsStringAsync(Token));
        return response.StatusCode;
    }

    [Fact]
    public async Task All_transitions_obey_the_rules_and_keep_the_same_history()
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        Assert.False(await Change(s, id, Approved, Suspend));
        Assert.False(await Change(s, id, Pending, Approve, role: "Partner.Admin"));
        var state = Pending;
        foreach (var change in new[] { Reject, AllowRequest, Approve, ChangeRole, Suspend, Reactivate,
                     Revoke, AllowRequest, Reject, AllowRequest, Approve, Suspend, Revoke, AllowRequest, Approve, ReturnToGuest })
        {
            foreach (var invalid in Enum.GetValues<IdentityChange>().Where(c => IdentityStates.After(state, c) == null))
                Assert.False(await Change(s, id, state, invalid));

            Assert.Equal(id, (await Request(s.Person))!.Id);
            var before = await Get(id);
            Assert.Equal(state, before.Status);
            if (change is Approve or ChangeRole or Reactivate or ReturnToGuest)
                Assert.False(await Change(s, id, state, change, held: true));
            Assert.True(await Change(s, id, state, change, change == Approve ? s.Guest.Id : null,
                held: change is Suspend or Reject or Revoke, role: change == ChangeRole ? CustomerRoles.Admin : null));
            state = IdentityStates.After(state, change)!.Value;
            var saved = await Get(id);
            Assert.Equal(state, saved.Status);
            Assert.Equal(s.Actor, saved.DecidedBy);
            Assert.Equal(before.LastSignInAt, saved.LastSignInAt);
            if (before.UserId != null || change == Approve) Assert.Equal(s.Guest.Id, saved.UserId);
            Assert.Equal(saved.GuestBlocked ? HttpStatusCode.Forbidden : HttpStatusCode.OK, await GuestLogin(s.Guest));
        }
        var returned = await Get(id);
        Assert.False(returned.GuestBlocked);
        Assert.Equal(s.Guest.EntraOid, returned.GuestKey);
        Assert.True(await Change(s, id, Revoked, AllowRequest));
        Assert.True(await Change(s, id, Pending, Approve));
        Assert.Equal(HttpStatusCode.Forbidden, await GuestLogin(s.Guest));
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e =>
            e.TargetId == id && e.Action == "customer_identity.returned" && e.UserId == s.Actor, Token)));
    }

    [Fact]
    public async Task Parallel_requests_share_one_row_and_cannot_exceed_the_limit()
    {
        var s = await Setup();
        var requests = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Request(s.Person)));
        Assert.Single(requests.Select(i => i!.Id).Distinct());
        var id = requests[0]!.Id;
        Assert.True(await Change(s, id, Pending, Reject));
        await host.UseDatabaseAsync(async db =>
        {
            Assert.Equal(1, await db.Users.CountAsync(u => u.CustomerId == s.Customer.Id, Token));
            for (var n = 0; n < IdentityStates.MaxPending - 1; n++)
                db.CustomerIdentities.Add(new() { CustomerId = s.Customer.Id, TenantId = s.Person.TenantId, ObjectId = Guid.NewGuid() });
            return await db.SaveChangesAsync(Token);
        });
        var last = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Request(s.Person with { ObjectId = Guid.NewGuid() })));
        Assert.Single(last, i => i != null);
        Assert.False(await Change(s, id, Rejected, AllowRequest));
        Assert.Equal(IdentityStates.MaxPending, await host.UseDatabaseAsync(db =>
            db.CustomerIdentities.CountAsync(i => i.CustomerId == s.Customer.Id && i.Status == Pending, Token)));
    }

    [Fact]
    public async Task Approval_refuses_cross_customer_partner_and_duplicate_links_and_never_merges_histories()
    {
        var s = await Setup();
        var other = await Setup();
        var first = (await Request(s.Person))!.Id;
        var second = (await Request(s.Person with { ObjectId = Guid.NewGuid() }))!.Id;
        Assert.False(await Change(s, first, Pending, Approve, other.Guest.Id));
        Assert.False(await Change(other, first, Pending, Approve));
        Assert.True(await Change(s, first, Pending, Approve, s.Guest.Id));
        Assert.False(await Change(s, second, Pending, Approve, s.Guest.Id));
        Assert.True(await Change(s, second, Pending, Approve));
        Assert.False(await Change(s, second, Approved, ReturnToGuest));
        Assert.True(await Change(s, second, Approved, Revoke));
        Assert.True(await Change(s, second, Revoked, AllowRequest));
        Assert.False(await Change(s, second, Pending, Approve, s.Guest.Id));

        // The guest became partner staff. Their next sign-in takes the row out of the customer.
        var home = Guid.NewGuid().ToString();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("PartnerCenter:TenantId", home)]).Build();
        await host.UseDatabaseAsync(db => new IdentityAccessService(db, null!, new AuditService(db), configuration, NullLogger<IdentityAccessService>.Instance)
            .GetCurrentUserAsync(new() { EntraOid = other.Guest.EntraOid, TenantId = other.Guest.HomeTenantId, LoginTenantId = home, TokenRoles = ["Partner.DeviceOperator"] }, Token));
        Assert.False(await Change(other, (await Request(other.Person))!.Id, Pending, Approve, other.Guest.Id));
    }

    [Fact]
    public async Task Lookup_rechecks_access_and_a_stale_approval_cannot_override_a_suspension()
    {
        var s = await Setup();
        Assert.Null(await Request(s.Person, held: true));
        var id = (await Request(s.Person))!.Id;
        Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        await host.UseDatabaseAsync(async db =>
        {
            var service = Service(db);
            await db.CustomerIdentities.SingleAsync(i => i.Id == id, Token);
            Assert.Equal(CustomerRoles.Viewer, IdentityStates.RoleOf((await service.ReadAsync(s.Person, Token))!));
            Assert.Null(IdentityStates.RoleOf((await Service(db, true).ReadAsync(s.Person, Token))!));
            Assert.True(await Change(s, id, Approved, ChangeRole, role: CustomerRoles.Admin));
            Assert.Equal(CustomerRoles.Admin, IdentityStates.RoleOf((await service.ReadAsync(s.Person, Token))!));
            await db.Customers.Where(c => c.Id == s.Customer.Id).ExecuteUpdateAsync(b =>
                b.SetProperty(c => c.PortalSignInEnabled, false).SetProperty(c => c.Status, "suspended"), Token);
            Assert.Null(IdentityStates.RoleOf((await service.ReadAsync(s.Person, Token))!));
            Assert.False(await Change(s, id, Approved, ReturnToGuest));
            Assert.True(await Change(s, id, Approved, Suspend));
            Assert.False(await service.ChangeAsync(s.Customer.Id, id, s.Actor, Approved, Revoke, token: Token));
            Assert.False(await Change(s, id, Suspended, Reactivate));
            await db.Customers.Where(c => c.Id == s.Customer.Id).ExecuteUpdateAsync(b => b.SetProperty(c => c.Status, "active"), Token);
            Assert.Null(await Request(s.Person));
            Assert.True(await Change(s, id, Suspended, Reactivate));
            Assert.Null(IdentityStates.RoleOf((await service.ReadAsync(s.Person, Token))!));
            Assert.Equal(HttpStatusCode.Forbidden, await GuestLogin(s.Guest));
            return true;
        });
    }

    [Fact]
    public async Task Restrictions_work_even_when_the_linked_user_left_the_customer()
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        await host.UseDatabaseAsync(db => db.Users.Where(u => u.Id == s.Guest.Id)
            .ExecuteUpdateAsync(b => b.SetProperty(u => u.CustomerId, (Guid?)null), Token));
        Assert.False(await Change(s, id, Approved, ChangeRole));
        Assert.True(await Change(s, id, Approved, Suspend));
        Assert.False(await Change(s, id, Suspended, Reactivate));
        Assert.True(await Change(s, id, Suspended, Revoke));
        Assert.True((await Get(id)).GuestBlocked);
    }

    [Fact]
    public async Task Failed_audit_rolls_back_the_unblock_and_both_user_keys()
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        await host.RejectAuditEventsAsync(s.Customer.Id);
        await Assert.ThrowsAsync<DbUpdateException>(() => Change(s, id, Approved, ReturnToGuest));
        Assert.True((await Get(id)).GuestBlocked);
        Assert.Equal(HttpStatusCode.Forbidden, await GuestLogin(s.Guest));
        Assert.Equal(s.Person.ObjectId.ToString(), await host.UseDatabaseAsync(db =>
            db.Users.Where(u => u.Id == s.Guest.Id).Select(u => u.EntraOid).SingleAsync(Token)));
    }

    [Fact]
    public async Task Database_checks_roles_states_and_both_user_references()
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        async Task Refused(FormattableString sql, string code)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                host.UseDatabaseAsync(db => db.Database.ExecuteSqlAsync(sql, Token)));
            Assert.Equal(code, error.SqlState);
        }
        await Refused($"UPDATE customer_identities SET status = 'unknown' WHERE id = {id}", PostgresErrorCodes.CheckViolation);
        await Refused($"UPDATE customer_identities SET status = 'revoked' WHERE id = {id}", PostgresErrorCodes.CheckViolation);
        await Refused($"UPDATE customer_identities SET role = 'Customer.Admin' WHERE id = {id}", PostgresErrorCodes.CheckViolation);
        Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        await Refused($"UPDATE customer_identities SET role = NULL WHERE id = {id}", PostgresErrorCodes.CheckViolation);
        await Refused($"UPDATE customer_identities SET role = 'Partner.Admin' WHERE id = {id}", PostgresErrorCodes.CheckViolation);
        await Refused($"DELETE FROM users WHERE id = {s.Actor}", PostgresErrorCodes.RestrictViolation);
        await Refused($"DELETE FROM users WHERE id = {s.Guest.Id}", PostgresErrorCodes.RestrictViolation);
    }

    private static Task<int> InsertGuest(PlatformDbContext db, User guest) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO users (id, customer_id, entra_oid, home_tenant_id, display_name, email, created_at, updated_at)
            VALUES ({Guid.NewGuid()}, {guest.CustomerId}, {guest.EntraOid}, {guest.HomeTenantId}, '', '', now(), now())
            """, Token);

    private sealed class DuringAudit(PlatformDbContext db, Func<Task> afterSave) : IAuditService
    {
        public async Task WriteAsync(Guid? customerId, Guid? userId, string action, string targetType,
            Guid? targetId, string result, object detail, CancellationToken cancellationToken = default)
        {
            await new AuditService(db).WriteAsync(customerId, userId, action, targetType, targetId, result, detail, cancellationToken);
            await afterSave();
        }
    }

    [Fact]
    public async Task Old_guest_insert_waits_for_link_then_fails_even_without_the_application_check()
    {
        var s = await Setup();
        var id = (await Request(s.Person))!.Id;
        Task<int>? oldInsert = null, staffInsert = null;
        Task<HttpStatusCode>? login = null;
        await host.UseDatabaseAsync(async db =>
        {
            var audit = new DuringAudit(db, async () =>
            {
                oldInsert = host.UseDatabaseAsync(other => InsertGuest(other, s.Guest));
                staffInsert = host.UseDatabaseAsync(other => InsertGuest(other, new User
                    { EntraOid = s.Guest.EntraOid, HomeTenantId = s.Guest.HomeTenantId, CustomerId = null }));
                login = GuestLogin(s.Guest);
                // Both earlier INSERTs and today's lookup must be waiting on this transaction.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                while (await db.Database.SqlQueryRaw<int>("""
                    SELECT count(DISTINCT pid)::int AS "Value" FROM pg_locks WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid))
                    """).SingleAsync(timeout.Token) < 3)
                    await Task.Delay(20, timeout.Token);
            });
            var service = new CustomerIdentityService(db, audit, new Hold(false));
            Assert.True(await service.ChangeAsync(s.Customer.Id, id, s.Actor, Pending, Approve, CustomerRoles.Viewer, s.Guest.Id, Token));
            return true;
        });
        foreach (var insert in new[] { oldInsert!, staffInsert! })
            Assert.Equal("ck_users_guest_key", (await Assert.ThrowsAsync<PostgresException>(() => insert)).ConstraintName);
        Assert.Equal(HttpStatusCode.Forbidden, await login!);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Users.CountAsync(u => u.CustomerId == s.Customer.Id, Token)));

        var update = await Assert.ThrowsAsync<PostgresException>(() => host.UseDatabaseAsync(db =>
            db.Database.ExecuteSqlAsync($"UPDATE users SET entra_oid = {s.Guest.EntraOid} WHERE id = {s.Guest.Id}", Token)));
        Assert.Equal("ck_users_guest_key", update.ConstraintName);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == s.Customer.Id).ExecuteDeleteAsync(Token);
            Assert.False(await db.CustomerIdentities.AnyAsync(i => i.Id == id, Token));
            Assert.True(await db.Users.AnyAsync(u => u.Id == s.Guest.Id, Token));
            s.Guest.CustomerId = null;
            return await InsertGuest(db, s.Guest);
        });
    }

    [Fact]
    public async Task Guest_keys_are_text_but_customer_tenants_compare_by_value()
    {
        var s = await Setup();
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == s.Customer.Id)
            .ExecuteUpdateAsync(b => b.SetProperty(c => c.TenantId, s.Person.TenantId.ToString("B").ToUpper()), Token));
        var id = (await Request(s.Person))!.Id;
        Assert.True(await Change(s, id, Pending, Approve, s.Guest.Id));
        Assert.Equal(CustomerRoles.Viewer, IdentityStates.RoleOf((await host.UseDatabaseAsync(db => Service(db).ReadAsync(s.Person, Token)))!));
        var key = s.Guest.EntraOid;
        s.Guest.EntraOid = key.ToLowerInvariant();
        Assert.Equal(1, await host.UseDatabaseAsync(db => InsertGuest(db, s.Guest)));
        s.Guest.EntraOid = key;
        s.Guest.HomeTenantId = Guid.NewGuid().ToString();
        Assert.Equal(1, await host.UseDatabaseAsync(db => InsertGuest(db, s.Guest)));
        await host.AddCustomerAsync(configure: c => { c.PortalSignInEnabled = true; c.TenantId = s.Customer.TenantId; });
        Assert.Null(await Request(s.Person));
        Assert.Null(IdentityStates.RoleOf((await host.UseDatabaseAsync(db => Service(db).ReadAsync(s.Person, Token)))!));
    }
}
