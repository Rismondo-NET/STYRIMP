using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class RequestAccessTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Partner.Admin+Partner.Unknown")]
    [InlineData("Customer.Admin+customer.admin")]
    [InlineData("Customer.Unknown")]
    [InlineData("Customer.Admin+Customer.Unknown")]
    public async Task A_sign_in_with_an_unknown_role_is_refused_and_stores_nothing(string role)
    {
        var tenant = Guid.NewGuid().ToString("D");
        var oid = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = Guid.NewGuid().ToString("D"), Name = "Fictional" };
        var response = await host.CreateClient(oid, tenant, role).PostAsync("/api/auth/sync-login", null, Token);
        var stored = await host.UseDatabaseAsync(db => db.Customers.CountAsync(c => c.TenantId == tenant, Token));
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden && stored == 0,
            $"HTTP {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Token)}; customers stored: {stored}");
        Assert.False(await host.UseDatabaseAsync(db => db.Users.AnyAsync(u => u.EntraOid == oid, Token)));
    }

    [Fact]
    public async Task Alerts_do_not_ask_for_decisions_the_console_refuses()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var partner = await host.AddPartnerAsync();
        var id = customer.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            foreach (var state in new[] { "pending_approval", "approved" })
                db.LicenseCommerceActions.Add(new LicenseCommerceAction { CustomerId = id, Status = state, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync(Token);
        });
        var list = await partner.GetAsync($"/api/v1/admin/customers/{id}/licenses/actions", Token);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode); // the page the alert links to
        var all = await partner.GetFromJsonAsync<JsonElement>("/api/v1/admin/requests", Token);
        Assert.DoesNotContain(all.GetProperty("items").EnumerateArray(), i => i.GetProperty("customerId").GetGuid() == id);
        var alerts = await partner.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{id}/attention", Token);
        var row = alerts.GetProperty("customers")[0].GetProperty("licenses");
        Assert.Equal((0, 0), (row.GetProperty("waiting").GetInt32(), row.GetProperty("toOrder").GetInt32()));
        Assert.Equal(0, row.GetProperty("approved").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("newestWaitingAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("newestApprovedAt").ValueKind);
    }

    [Theory]
    [InlineData("approve", "approved", false)]
    [InlineData("reject", "rejected", false)]
    [InlineData("cancel", "cancelled", false)]
    [InlineData("complete", "executed", false)]
    [InlineData("delete", null, false)]
    [InlineData("approve", "approved", true)]
    [InlineData("reject", "rejected", true)]
    [InlineData("cancel", "cancelled", true)]
    [InlineData("complete", "executed", true)]
    [InlineData("delete", null, true)]
    public async Task Decisions_and_suspension_respect_the_first_customer_lock(string change, string? expected, bool suspensionFirst)
    {
        var customer = await host.AddCustomerAsync();
        var partner = await host.AddPartnerAsync();
        var id = customer.Customer.Id;
        var initial = change == "complete" ? "approved" : "pending_approval";
        var action = new LicenseCommerceAction { CustomerId = id, Status = initial, ActionType = "buy", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        await host.UseDatabaseAsync(async db =>
        {
            action.CreatedByUserId = await db.Users.Where(u => u.CustomerId == id).Select(u => u.Id).SingleAsync(Token);
            db.LicenseCommerceActions.Add(action);
            return await db.SaveChangesAsync(Token);
        });
        Task<HttpResponseMessage> decision = null!;
        Task<HttpResponseMessage> suspension = null!;
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            if (suspensionFirst)
                await db.Database.ExecuteSqlAsync($"SELECT 1 FROM license_commerce_actions WHERE id = {action.Id} FOR UPDATE", Token);
            else
                await db.Database.ExecuteSqlRawAsync("LOCK TABLE audit_events IN SHARE MODE", Token);
            var path = $"/api/v1/admin/customers/{id}/licenses/actions/{action.Id}";
            decision = change == "delete" ? partner.DeleteAsync(path, Token) :
                partner.PostAsJsonAsync(path + "/decision", new { decision = change, note = "Reason" }, Token);
            await WaitForLockAsync(suspensionFirst ? "license_commerce_actions" : "audit_events");
            suspension = partner.PostAsync($"/api/admin/customers/{id}/suspend", null, Token);
            if (suspensionFirst) await suspension.WaitAsync(TimeSpan.FromSeconds(60), Token);
            else await WaitForLockAsync("customers");
            await tx.CommitAsync(Token);
            return 0;
        });
        Assert.Equal(HttpStatusCode.OK, (await suspension).StatusCode);
        Assert.Equal(suspensionFirst ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await decision).StatusCode);
        Assert.Equal(suspensionFirst ? initial : expected, await host.UseDatabaseAsync(db => db.LicenseCommerceActions
            .Where(a => a.Id == action.Id).Select(a => a.Status).SingleOrDefaultAsync(Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creation_and_suspension_respect_the_first_customer_lock(bool suspensionFirst)
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        var partner = await host.AddPartnerAsync();
        Task<HttpResponseMessage> creation = null!;
        Task<HttpResponseMessage>? suspension = null;
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            if (suspensionFirst)
                await db.Database.ExecuteSqlAsync($"UPDATE customers SET status = 'suspended' WHERE id = {id}", Token);
            else
                await db.Database.ExecuteSqlRawAsync("LOCK TABLE audit_events IN SHARE MODE", Token);

            creation = partner.PostAsJsonAsync($"/api/v1/admin/customers/{id}/licenses/actions",
                new { actionType = "buy", targetSkuId = "SKU", requestedQuantity = 4 }, Token);
            if (!suspensionFirst)
            {
                // Hold creation at its audit insert. Suspension must wait on the customer,
                // before it reaches its own audit insert.
                await WaitForLockAsync("audit_events");
                suspension = partner.PostAsync($"/api/admin/customers/{id}/suspend", null, Token);
            }
            await WaitForLockAsync("customers");
            await tx.CommitAsync(Token);
            return 0;
        });
        Assert.Equal(suspensionFirst ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await creation).StatusCode);
        if (suspension != null) Assert.Equal(HttpStatusCode.OK, (await suspension).StatusCode);
        Assert.Equal(!suspensionFirst, await host.UseDatabaseAsync(db =>
            db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == id, Token)));
    }

    [Fact]
    public async Task Suspension_while_saving_portal_modules_refuses_the_change()
    {
        var (customer, client) = await host.AddCustomerAsync();
        var path = $"/api/v1/customers/{customer.Id}/modules";
        var original = await client.GetFromJsonAsync<JsonElement>(path, Token);
        var response = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"UPDATE customers SET status = 'suspended' WHERE id = {customer.Id}", Token);
            var save = client.PutAsJsonAsync(path, new { original, enabledModules = Array.Empty<string>() }, Token);
            await WaitForLockAsync("customers");
            await tx.CommitAsync(Token);
            return await save;
        });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id).Select(c => c.DisabledModules).SingleAsync(Token)));
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == customer.Id, Token)));
    }

    private async Task WaitForLockAsync(string table)
    {
        // The first request of a new host can take long on a busy machine.
        for (var i = 0; i < 1200; i++)
        {
            var waiting = await host.UseDatabaseAsync(db => db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query ILIKE {"%" + table + "%"}
                """).SingleAsync(Token));
            if (waiting > 0) return;
            await Task.Delay(50, Token);
        }
        Assert.Fail($"No lock wait on {table}.");
    }
}
