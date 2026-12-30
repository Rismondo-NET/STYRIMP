using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class RequestWorkflowTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly object Buy = new { actionType = "buy", targetSkuId = "SKU", requestedQuantity = 4,
        productTitle = "Office", termDuration = "P1Y", billingPlan = "Monthly", confirmationNote = "Training" };

    private static string Path(SignedInCustomer customer, bool partner = false, string module = "licenses") =>
        $"/api/v1/{(partner ? "admin/" : "")}customers/{customer.Customer.Id}/{module}/actions";

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static Task<HttpResponseMessage> Decide(HttpClient admin, string path, string decision, string? note = null) =>
        admin.PostAsJsonAsync(path + "/decision", new { decision, note }, Token);

    [Theory]
    [InlineData("draft", "approve reject cancel delete")]
    [InlineData("pending_confirmation", "approve reject cancel delete")]
    [InlineData("blocked_provider_writes_disabled", "approve reject cancel delete")]
    [InlineData("pending_approval", "approve reject cancel delete")]
    [InlineData("approved", "complete reject cancel")]
    [InlineData("rejected", "delete")]
    [InlineData("cancelled", "delete")]
    [InlineData("executing", "cancel")]
    [InlineData("executed", "")]
    [InlineData("failed", "")]
    public async Task Admin_transitions_are_local_audited_and_preserve_metadata_even_in_view_only(string state, string permitted)
    {
        var customer = await host.AddCustomerAsync(configure: c => { c.LicensesCommerceMode = "view_only"; c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow; });
        var admin = await host.AddPartnerAsync();
        var changes = new Dictionary<string, string>
        {
            ["approve"] = "approved", ["reject"] = "rejected", ["cancel"] = "cancelled",
            ["complete"] = "executed", ["delete"] = "deleted"
        };
        foreach (var (decision, expected) in changes)
        {
            var id = Guid.NewGuid();
            await host.UseDatabaseAsync(db =>
            {
                db.LicenseCommerceActions.Add(new LicenseCommerceAction
                {
                    Id = id, CustomerId = customer.Customer.Id, Status = state, CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow, TargetSkuId = "SKU", RequestedQuantity = 9,
                    ConfirmationNote = "For testing", Metadata = """{"existing":{"preserve":true}}""",
                    ProviderResponseRaw = "private-response"
                });
                return db.SaveChangesAsync(Token);
            });
            var path = $"{Path(customer, true)}/{id}";
            var response = decision == "delete" ? await admin.DeleteAsync(path, Token) : await Decide(admin, path, decision, "Reference");
            var saved = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleOrDefaultAsync(a => a.Id == id, Token));
            var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).ToListAsync(Token));
            if (!permitted.Split(' ').Contains(decision))
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal(state, (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("status").GetString());
                Assert.Equal(state, saved?.Status);
                Assert.Empty(events);
                continue;
            }

            var result = await ReadAsync(response);
            var audit = Assert.Single(events);
            Assert.Equal(customer.Customer.Id, audit.CustomerId);
            Assert.DoesNotContain("private-response", audit.Detail);
            Assert.DoesNotContain("private-response", result.GetRawText());
            if (decision == "delete")
            {
                Assert.Null(saved);
                Assert.Equal("licenses.commerce_action.deleted", audit.Action);
                Assert.Contains("For testing", audit.Detail);
                Assert.Contains("SKU", audit.Detail);
                Assert.Contains("preserve", audit.Detail);
            }
            else
            {
                Assert.NotNull(saved);
                Assert.Equal(expected, saved.Status);
                Assert.False(saved.ProviderWriteAttempted);
                Assert.Equal(decision == "complete", saved.ExecutedAt.HasValue);
                Assert.Null(saved.FailureReason);
                Assert.Contains("preserve", saved.Metadata);
                Assert.Equal(JsonValueKind.Null, result.GetProperty("offerChecked").ValueKind);
                Assert.Equal(expected, result.GetProperty("status").GetString());
                Assert.Equal("Reference", result.GetProperty("decisionNote").GetString());
                Assert.Equal("Test user", result.GetProperty("decidedByDisplayName").GetString());
                Assert.Equal(JsonValueKind.String, result.GetProperty("decidedAt").ValueKind);
            }
        }
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == customer.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task Authority_is_tied_to_the_actor_and_customer_and_partner_identity_is_private()
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        var other = await host.AddCustomerAsync();
        var partner = await host.AddPartnerAsync();
        var op = await host.AddPartnerAsync("Partner.DeviceOperator");
        var request = await ReadAsync(await owner.Client.PostAsJsonAsync(Path(owner), Buy, Token));
        Assert.True(request.GetProperty("canCancel").GetBoolean());
        Assert.False(request.GetProperty("canDecide").GetBoolean());
        var id = request.GetProperty("id").GetGuid();
        var path = $"{Path(owner, true)}/{id}";
        foreach (var client in new[] { owner.Client, op, await host.AddPartnerAsync("partner.admin") })
        {
            foreach (var decision in new[] { "approve", "reject", "complete", "cancel", "reopen" })
                Assert.Equal(HttpStatusCode.Forbidden, (await Decide(client, path, decision, "Reason")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(path, Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync(Path(owner, true), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"{Path(owner)}/{id}/cancel", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Decide(partner, $"{Path(other, true)}/{id}", "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await partner.DeleteAsync($"{Path(other, true)}/{id}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"{Path(other)}/{id}/cancel", null, Token)).StatusCode);
        foreach (var reason in new[] { null, " ", new string('x', 501) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Decide(partner, path, "reject", reason)).StatusCode);
        foreach (var invalid in new[] { "delete", "execute", "approved" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Decide(partner, path, invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.PostAsJsonAsync($"{path}/decision", new { }, Token)).StatusCode);
        // After a downgrade the same person reads the request, but no longer withdraws it.
        async Task SetRole(string role) => await host.UseDatabaseAsync(db => db.CustomerIdentities
            .Where(i => i.CustomerId == owner.Customer.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Role, role), Token));
        await SetRole("Customer.Viewer");
        var viewer = owner.Client;
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"{Path(owner)}/{id}/cancel", null, Token)).StatusCode);
        var read = (await viewer.GetFromJsonAsync<JsonElement>(Path(owner), Token)).EnumerateArray().Single();
        Assert.False(read.GetProperty("canCancel").GetBoolean());
        await SetRole("Customer.LicenseManager");
        await ReadAsync(await owner.Client.PostAsync($"{Path(owner)}/{id}/cancel", null, Token));

        var another = await ReadAsync(await partner.PostAsJsonAsync(Path(owner, true), Buy, Token));
        var secondId = another.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.PostAsync($"{Path(owner)}/{secondId}/cancel", null, Token)).StatusCode);
        await ReadAsync(await Decide(partner, $"{Path(owner, true)}/{secondId}", "reject", "Please update the quantity."));
        var list = await owner.Client.GetFromJsonAsync<JsonElement>(Path(owner), Token);
        var rejected = list.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == secondId);
        Assert.Equal("Your partner", rejected.GetProperty("createdByDisplayName").GetString());
        Assert.Equal("Your partner", rejected.GetProperty("decidedByDisplayName").GetString());
        Assert.Equal("Please update the quantity.", rejected.GetProperty("decisionNote").GetString());
        Assert.DoesNotContain("Test user", rejected.GetRawText());
        Assert.DoesNotContain("example.test", rejected.GetRawText());
        var byPartner = await ReadAsync(await partner.PostAsJsonAsync(Path(other, true), Buy, Token));
        await ReadAsync(await other.Client.PostAsync($"{Path(other)}/{byPartner.GetProperty("id").GetGuid()}/cancel", null, Token));
    }

    [Fact]
    public async Task Completing_an_Azure_request_in_the_combined_inbox_does_not_read_licenses()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddSeconds(-60));
        var admin = await host.AddPartnerAsync();
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new()
            {
                Id = id, CustomerId = customer.Customer.Id, Status = "approved", ActionType = "azure_plan_create",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            return db.SaveChangesAsync(Token);
        });
        await ReadAsync(await Decide(admin, $"{Path(customer, true)}/{id}", "complete"));
        await host.Factory.Services.GetRequiredService<InventoryRefresh>().RunAsync(customer.Customer.Id, false, token: Token);
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == customer.Customer.PartnerCenterId);
    }

    [Theory]
    [InlineData(5, 0)]
    [InlineData(60, 1)]
    public async Task Self_service_records_the_setting_and_requires_manual_completion(int age, int reads)
    {
        var customer = await host.AddCustomerAsync(configure: c => { c.LicensesCommerceMode = "self_service"; c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddSeconds(-age); });
        var admin = await host.AddPartnerAsync();
        var request = await ReadAsync(await customer.Client.PostAsJsonAsync(Path(customer), Buy, Token));
        Assert.Equal("approved", request.GetProperty("status").GetString());
        Assert.Equal("Customer self-service setting", request.GetProperty("decidedByDisplayName").GetString());
        Assert.Equal("Monthly", request.GetProperty("billingPlan").GetString());
        Assert.Equal("P1Y", request.GetProperty("termDuration").GetString());
        Assert.Equal("Office", request.GetProperty("productTitle").GetString());
        Assert.False(request.GetProperty("canCancel").GetBoolean());
        var id = request.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await customer.Client.PostAsync($"{Path(customer)}/{id}/cancel", null, Token)).StatusCode);
        var result = await ReadAsync(await Decide(admin, $"{Path(customer, true)}/{id}", "complete"));
        Assert.Equal("executed", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("providerWriteAttempted").GetBoolean());
        var metadata = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == id).Select(a => a.Metadata).SingleAsync(Token));
        Assert.Contains("Customer self-service setting", metadata);
        // The decision answers before the read ends. A view joins it, and starts none itself because the data is young enough.
        await host.Factory.Services.GetRequiredService<InventoryRefresh>().RunAsync(customer.Customer.Id, false, token: Token);
        int Reads() { lock (host.PartnerCenter.Calls) return host.PartnerCenter.Calls.Count(c => c.CustomerId == customer.Customer.PartnerCenterId && c.Method == nameof(IPartnerCenterAdapter.GetSubscriptionsAsync)); }
        Assert.Equal(reads, Reads());
    }

    [Fact]
    public async Task Two_concurrent_decisions_have_one_winner_and_failed_audit_rolls_back()
    {
        var customer = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var request = await ReadAsync(await customer.Client.PostAsJsonAsync(Path(customer), Buy, Token));
        var id = request.GetProperty("id").GetGuid();
        var path = $"{Path(customer, true)}/{id}";
        var expectedUpdatedAt = request.GetProperty("updatedAt").GetDateTimeOffset();
        var answers = await Task.WhenAll(Decide(admin, path, "approve"),
            admin.PostAsJsonAsync(path + "/decision", new { decision = "reject", note = "Duplicate", expectedUpdatedAt }, Token));
        var winner = await ReadAsync(Assert.Single(answers, r => r.IsSuccessStatusCode));
        var loser = Assert.Single(answers, r => r.StatusCode == HttpStatusCode.Conflict);
        var conflict = await loser.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(winner.GetProperty("status").GetString(), conflict.GetProperty("status").GetString());
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a => a.TargetId == id, Token)));

        var next = await ReadAsync(await customer.Client.PostAsJsonAsync(Path(customer), Buy, Token));
        var nextId = next.GetProperty("id").GetGuid();
        await host.RejectAuditEventsAsync(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.InternalServerError, (await Decide(admin, $"{Path(customer, true)}/{nextId}", "approve")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await admin.DeleteAsync($"{Path(customer, true)}/{nextId}", Token)).StatusCode);
        Assert.Equal("pending_approval", await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == nextId).Select(a => a.Status).SingleAsync(Token)));
    }
}
