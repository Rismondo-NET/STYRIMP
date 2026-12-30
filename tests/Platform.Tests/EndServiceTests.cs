using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed class EndServiceTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Path(Guid id) => $"/api/v1/admin/customers/{id}/end-service";
    private static async Task<JsonElement> Read(HttpClient client, Guid id)
    {
        using var response = await client.GetAsync(Path(id), Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Fact]
    public async Task Only_exact_administrators_can_read_confirm_or_undo_and_concurrent_changes_conflict()
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        using var admin = await host.AddPartnerAsync();
        using var second = await host.AddPartnerAsync();
        Task<HttpResponseMessage> Save(HttpClient client, bool confirmed, Guid? revision = null, string step = "consent") =>
            client.PostAsJsonAsync(Path(id) + "/confirmation", new { step, confirmed, revision }, Token);
        foreach (var other in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Path(id), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Save(other, true)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Path(Guid.NewGuid()), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(admin, true, step: "delete")).StatusCode);
        var results = await Task.WhenAll(Save(admin, true), Save(second, true));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var item = Assert.Single((await Read(admin, id)).GetProperty("confirmations").EnumerateArray());
        Assert.True(item.GetProperty("confirmed").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("by").GetString()));
        Assert.Equal("consent", item.GetProperty("step").GetString());
        var revision = item.GetProperty("revision").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Save(admin, false, revision)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Save(second, true)).StatusCode);
        var undone = Assert.Single((await Read(admin, id)).GetProperty("confirmations").EnumerateArray());
        Assert.False(undone.GetProperty("confirmed").GetBoolean());
        Assert.NotEqual(revision, undone.GetProperty("revision").GetGuid());
        Assert.Empty((await Read(admin, (await host.AddCustomerAsync()).Customer.Id)).GetProperty("confirmations").EnumerateArray());
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/activity?customerId={id}&search=consent", Token);
        var reviews = activity.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, reviews.Length);
        Assert.All(reviews, row => Assert.Equal("Customer Portal app and consent", row.GetProperty("target").GetString()));
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == id &&
            e.Action.StartsWith("customer.end_service.") && e.UserId != null, Token)));
        await host.RejectAuditEventsAsync(id);
        var rejected = await Save(admin, true, undone.GetProperty("revision").GetGuid());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.DoesNotContain("audit_events", await rejected.Content.ReadAsStringAsync(Token));
        Assert.False(Assert.Single((await Read(admin, id)).GetProperty("confirmations").EnumerateArray()).GetProperty("confirmed").GetBoolean());
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Reactivation_starts_a_new_review_without_erasing_the_audit_history()
    {
        using var admin = await host.AddPartnerAsync();
        var id = (await host.AddCustomerAsync()).Customer.Id;
        var other = (await host.AddCustomerAsync()).Customer.Id;
        Task<HttpResponseMessage> Save(Guid? revision) => admin.PostAsJsonAsync(Path(id) + "/confirmation",
            new { step = "azure", confirmed = revision == null, revision }, Token);
        (await Save(null)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new() { CustomerId = other, Action = "customer.reactivated", Result = "success", CreatedAt = DateTimeOffset.UtcNow });
            db.AuditEvents.Add(new() { CustomerId = id, Action = "customer.reactivated", Result = "failure", CreatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync(Token);
        });
        (await admin.PostAsync($"/api/admin/customers/{id}/suspend", null, Token)).EnsureSuccessStatusCode();
        var old = Assert.Single((await Read(admin, id)).GetProperty("confirmations").EnumerateArray());
        (await admin.PostAsync($"/api/v1/admin/customers/{id}/reactivate", null, Token)).EnsureSuccessStatusCode();
        Assert.Empty((await Read(admin, id)).GetProperty("confirmations").EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, (await Save(old.GetProperty("revision").GetGuid())).StatusCode);
        (await Save(null)).EnsureSuccessStatusCode();
        var latest = Assert.Single((await Read(admin, id)).GetProperty("confirmations").EnumerateArray());
        Assert.NotEqual(old.GetProperty("revision").GetGuid(), latest.GetProperty("revision").GetGuid());
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == id &&
            e.Action == "customer.end_service.confirmed", Token)));
    }

    [Fact]
    public async Task Counts_only_this_customer_and_keeps_open_work_visible_after_suspension()
    {
        var now = DateTimeOffset.UtcNow;
        using var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => { c.LicensesLastSyncSuccessAt = now; c.AccountingNumber = "123"; });
        var id = customer.Customer.Id;
        var other = (await host.AddCustomerAsync()).Customer.Id;
        await host.UseDatabaseAsync(async db =>
        {
            var owner = await db.Users.SingleAsync(u => u.CustomerId == id, Token);
            foreach (var state in new[] { "pending_approval", "approved", "failed", "executed" })
                db.LicenseCommerceActions.Add(new() { CustomerId = id, Status = state, FailureReason = "private" });
            db.LicenseCommerceActions.Add(new() { CustomerId = other, Status = "approved", TargetSkuId = "private" });
            db.CustomerIdentities.Add(new() { Id = Guid.NewGuid(), CustomerId = id, TenantId = Guid.NewGuid(),
                ObjectId = Guid.NewGuid(), Status = IdentityState.Pending });
            db.ChangeRequests.Add(new() { CustomerId = id, CreatedByUserId = owner.Id, Kind = "disable_user",
                Status = "pending", SubjectAddress = "person@example.test" });
            db.Quotations.Add(new() { CustomerId = id, Items = "[{}]", Status = "draft" });
            db.Quotations.Add(new() { CustomerId = id, Items = "[{}]", Number = 1, Status = "sent", ValidUntil = new(2020, 1, 1) });
            db.LicenseSubscriptions.Add(new() { CustomerId = id, Status = "Active", LastSeenAt = now, FriendlyName = "Test plan",
                CommitmentEndAt = now.AddDays(40), RawPayload = """{"private":true}""" });
            db.LicenseSubscriptions.Add(new() { CustomerId = other, Status = "active", FriendlyName = "private" });
            db.AutopilotBatches.Add(new() { CustomerId = id, Status = "importing", StoragePath = "moves/test" });
            db.AutopilotBatches.Add(new() { CustomerId = other, Status = "importing", StoragePath = "moves/other" });
            db.AuditEvents.Add(new() { CustomerId = other, Action = "autopilot.partner_center.devices.removed",
                TargetId = Guid.NewGuid(), Result = "requested", CreatedAt = now });
            var month = new AzureCostSnapshot { Month = new(2026, 6, 1), Currency = "EUR" };
            db.AzureCostSnapshots.Add(month);
            foreach (var service in new[] { "Storage", "Compute" })
                db.AzureCosts.Add(new() { SnapshotId = month.Id, CustomerId = id, Service = service, SubscriptionName = "private" });
            db.FlytimpLinks.Add(new() { CustomerId = id, CredentialEncrypted = "private" });
            foreach (var scope in new Guid?[] { null, id, other })
            {
                db.Webhooks.Add(new() { CustomerId = scope, Enabled = true, Areas = ["devices"], UrlEncrypted = "private" });
                db.CertificateCredentials.Add(new() { Name = "private", TokenHash = [.. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray()],
                    Actions = ["requests:read"], ExpiresAt = now.AddDays(4), CustomerIds = scope == null ? null : [scope.Value] });
            }
            await db.SaveChangesAsync(Token);
            Assert.True((await DeviceOperationReader.CountForSwitchAsync(db, Token)).Running >= 3);
            return 0;
        });
        var data = await Read(admin, id);
        Assert.DoesNotContain("private", data.GetRawText());
        Assert.True(data.GetProperty("customer").GetProperty("accountingLinked").GetBoolean());
        Assert.True(data.GetProperty("flytimp").GetBoolean());
        Assert.Equal(1, data.GetProperty("azureCostMonths").GetInt32());
        Assert.Equal(0, (await Read(admin, other)).GetProperty("azureCostMonths").GetInt32());
        foreach (var key in new[] { "waiting", "approved", "other" })
            Assert.Equal(1, data.GetProperty("requests").GetProperty(key).GetInt32());
        foreach (var key in new[] { "changes", "quotations" }) Assert.Equal(1, data.GetProperty(key).GetInt32());
        foreach (var key in new[] { "credentials", "webhooks" })
            foreach (var field in new[] { "dedicated", "shared" }) Assert.Equal(1, data.GetProperty(key).GetProperty(field).GetInt32());
        Assert.Equal(1, data.GetProperty("operations").GetProperty("running").GetInt32());
        Assert.Equal(1, data.GetProperty("people").GetProperty("approved").GetInt32());
        Assert.Equal(0, data.GetProperty("people").GetProperty("pending").GetInt32());
        var csv = await admin.GetStringAsync($"/api/v1/admin/customers/{id}/licenses/actions/export?status=all&columns=request,status,quantity,creator,created,updated,renewalDate", Token);
        Assert.Contains("approved", csv);
        Assert.DoesNotContain("private", csv);
        var licenses = await admin.GetStringAsync($"/api/v1/admin/licenses/export?customerId={id}&status=all", Token);
        Assert.Contains("Test plan", licenses);
        Assert.DoesNotContain("private", licenses);
        var inventory = data.GetProperty("subscriptions");
        Assert.True(inventory.GetProperty("current").GetBoolean());
        Assert.Equal("Test plan", Assert.Single(inventory.GetProperty("active").EnumerateArray()).GetProperty("name").GetString());
        (await admin.PostAsync($"/api/admin/customers/{id}/suspend", null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(1, (await Read(admin, id)).GetProperty("requests").GetProperty("waiting").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/api/v1/admin/customers/{id}/licenses/actions/export?columns=status", Token)).StatusCode);
        await host.UseDatabaseAsync(async db =>
        {
            var person = await db.CustomerIdentities.SingleAsync(i => i.CustomerId == id && i.Status == IdentityState.Approved, Token);
            person.Status = IdentityState.Revoked;
            person.Role = null;
            return await db.SaveChangesAsync(Token);
        });
        (await admin.PostAsync($"/api/v1/admin/customers/{id}/reactivate", null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await Read(admin, id)).GetProperty("people").GetProperty("approved").GetInt32());
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Never_synced_stale_failed_and_missing_subscriptions_cannot_certify_an_empty_inventory()
    {
        using var admin = await host.AddPartnerAsync();
        foreach (var state in new[] { "never", "stale", "failed", "not_returned", "deleted", "active", "success" })
        {
            var now = DateTimeOffset.UtcNow;
            var id = (await host.AddCustomerAsync(configure: c =>
            {
                c.LicensesLastSyncSuccessAt = state == "never" ? null : state == "stale" ? now.AddHours(-49) : now;
                c.LicensesLastSyncStatus = state == "failed" ? state : "success";
            })).Customer.Id;
            if (state is "not_returned" or "deleted" or "active")
                await host.UseDatabaseAsync(db =>
                {
                    db.LicenseSubscriptions.Add(new() { CustomerId = id, Status = state, LastSeenAt = state == "not_returned" ? now : now.AddDays(-7) });
                    return db.SaveChangesAsync(Token);
                });
            Assert.Equal(state is "success" or "deleted", (await Read(admin, id)).GetProperty("subscriptions").GetProperty("current").GetBoolean());
        }
    }

    private sealed class Fault : DbCommandInterceptor
    {
        public string? Table;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Table != null && command.CommandText.Contains("FROM " + Table + " ") &&
                (Table != "customer_identities" || command.CommandText.Contains("End service"))) throw new IOException("private");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Failed_checks_are_unknown_and_other_checks_still_load()
    {
        using var admin = await host.AddPartnerAsync();
        var id = (await host.AddCustomerAsync()).Customer.Id;
        var fault = new Fault();
        using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s =>
            s.ConfigureDbContext<PlatformDbContext>(o => o.AddInterceptors(fault))));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        foreach (var (table, field) in new[] { ("license_commerce_actions", "requests"), ("change_requests", "changes"),
            ("quotations", "quotations"), ("autopilot_batches", "operations"), ("license_subscriptions", "subscriptions"),
            ("customer_identities", "people"), ("webhooks", "webhooks"), ("certificate_credentials", "credentials"),
            ("flytimp_links", "flytimp"), ("azure_costs", "azureCostMonths"), ("partner_invoice_lines", "invoices"), ("audit_events", "confirmations"),
            ("autopilot_partner_center_devices", "devices") })
        {
            fault.Table = table;
            var result = await Read(client, id);
            Assert.True(result.GetProperty(field).ValueKind == JsonValueKind.Null, field);
            Assert.NotEqual(JsonValueKind.Null, result.GetProperty(field == "requests" ? "people" : "requests").ValueKind);
            Assert.DoesNotContain("private", result.GetRawText());
            Assert.Contains(host.Logs, line => line.Trim() == $"End service check {field} failed (IOException).");
        }
    }
}
