using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class ApprovedVisibleTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
    private sealed record Case(SignedInCustomer Owner, HttpClient Admin)
    {
        public Guid Id => Owner.Customer.Id;
        public string Customer => $"/api/v1/customers/{Id}/licenses/actions";
        public string Staff => $"/api/v1/admin/customers/{Id}/licenses";
        public string Decision(Guid key) => $"{Staff}/actions/{key}/decision";
        public Task<HttpResponseMessage> Create(string type = "change_quantity", int? seats = 4, int? delta = null) =>
            Owner.Client.PostAsJsonAsync(Customer, new { actionType = type, partnerCenterSubscriptionId = "sub",
                requestedQuantity = seats, requestedSeatDelta = delta }, Token);
        public async Task<Guid> Request(string type = "change_quantity", int? seats = 4, int? delta = null, bool approve = true)
        {
            var response = (await Create(type, seats, delta)).EnsureSuccessStatusCode();
            var key = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            if (approve) await Approve(key);
            return key;
        }
        public async Task Approve(Guid key) =>
            (await Admin.PostAsJsonAsync(Decision(key), new { decision = "approve" }, Token)).EnsureSuccessStatusCode();
        public async Task<JsonElement> Read(Guid key) =>
            (await Admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/requests/page?requestId={key}&status=executed", Token)).GetProperty("linked");
        public async Task<bool> Visible(Guid key) => (await Read(key)).TryGetProperty("alreadyVisible", out _);
    }

    private static PartnerCenterSubscriptionResult Item(int? seats = 8, string status = "active", string product = "KIT",
        string sku = "2", string term = "P1Y", string cycle = "Monthly", DateOnly? start = null, DateOnly? end = null,
        string id = "sub", string? customer = null) => new()
    {
        Id = id, OfferId = $"{product}:{sku}:A", SkuId = sku, Quantity = seats, Status = status, TermDuration = term,
        BillingCycle = cycle, AutoRenewEnabled = true, RawPayload = JsonSerializer.Serialize(new
        {
            id, productId = product, billingType = "license", customerId = customer,
            commitmentStartDate = start ?? Today.AddMonths(-6), commitmentEndDate = end ?? Today.AddMonths(6)
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })
    };

    private async Task Sync(Case test, params PartnerCenterSubscriptionResult[] items)
    {
        host.PartnerCenter.Subscriptions[test.Owner.Customer.PartnerCenterId] = items;
        (await test.Admin.PostAsync(test.Staff + "/sync/run", null, Token)).EnsureSuccessStatusCode();
    }

    private async Task<Case> Start(PartnerCenterSubscriptionResult? initial = null)
    {
        var test = new Case(await host.AddCustomerAsync(), await host.AddPartnerAsync());
        await Sync(test, initial ?? Item());
        return test;
    }

    [Theory]
    [InlineData("change_quantity", "active", 4, "4 seats")]
    [InlineData("cancel", "deleted", 8, "Deleted")]
    [InlineData("suspend", "suspended", 8, "Suspended")]
    [InlineData("reactivate", "active", 8, "Active")]
    public async Task Only_a_later_match_is_visible_and_never_completes(string type, string state, int seats, string observed)
    {
        var test = await Start(Item(status: type == "reactivate" ? "suspended" : "active"));
        var key = await test.Request(type, type == "change_quantity" ? 4 : null);
        Assert.False(await test.Visible(key));
        await Sync(test, Item(seats, state));
        var row = await test.Read(key);
        Assert.Equal("approved", row.GetProperty("status").GetString());
        Assert.True(row.GetProperty("canComplete").GetBoolean());
        var hint = row.GetProperty("alreadyVisible");
        Assert.Equal(observed, hint.GetProperty("observed").GetString());
        Assert.True(hint.GetProperty("readAt").GetDateTimeOffset() > row.GetProperty("decidedAt").GetDateTimeOffset());
        Assert.False(row.GetProperty("providerWriteAttempted").GetBoolean());
    }

    [Fact]
    public async Task Same_subscription_id_in_another_tenant_and_customer_or_device_roles_get_no_hint()
    {
        var test = await Start();
        var key = await test.Request(seats: null, delta: -4);
        var other = await Start();
        var second = await other.Request();
        await Sync(test, Item(4));
        Assert.False(await other.Visible(second));
        Assert.Contains("alreadyVisible", await test.Admin.GetStringAsync(test.Staff + "/actions", Token));
        Assert.Contains("alreadyVisible", await test.Admin.GetStringAsync("/api/v1/admin/requests", Token));
        Assert.DoesNotContain("alreadyVisible", await test.Owner.Client.GetStringAsync(test.Customer, Token));
        Assert.DoesNotContain("alreadyVisible", await test.Owner.Client.GetStringAsync(test.Customer + "/page", Token));
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        foreach (var client in new[] { device, test.Owner.Client })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(test.Staff + "/actions", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(test.Decision(key), new { decision = "complete" }, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Target_at_creation_is_rejected_and_target_before_approval_cannot_qualify_later()
    {
        var test = await Start();
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Create(seats: 8)).StatusCode);
        var key = await test.Request(approve: false);
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
        await test.Approve(key);
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Fact]
    public async Task Leaving_the_target_is_permanent_even_without_reading_orders_between_syncs()
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        await Sync(test, Item(8));
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Fact]
    public async Task Competing_requests_are_ambiguous_even_after_one_is_completed()
    {
        var test = await Start();
        var key = await test.Request();
        var other = await test.Request();
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
        Assert.False(await test.Visible(other));
        (await test.Admin.PostAsJsonAsync(test.Decision(other), new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Fact]
    public async Task Earlier_completion_since_the_starting_sync_could_explain_the_change()
    {
        var test = await Start();
        var previous = await test.Request();
        (await test.Admin.PostAsJsonAsync(test.Decision(previous), new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        var key = await test.Request();
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Theory]
    [InlineData("product")]
    [InlineData("sku")]
    [InlineData("duration")]
    [InlineData("cycle")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("customer")]
    [InlineData("subscription")]
    [InlineData("missing")]
    [InlineData("unknown")]
    public async Task A_different_or_incomplete_subscription_is_not_evidence(string reason)
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, reason switch
        {
            "product" => Item(4, product: "OTHER"),
            "sku" => Item(4, sku: "5"),
            "duration" => Item(4, term: "P1M"),
            "cycle" => Item(4, cycle: "Annual"),
            "start" => Item(4, start: Today.AddDays(-1)),
            "end" => Item(4, end: Today.AddDays(1)),
            "customer" => Item(4, customer: "other"),
            "subscription" => Item(4, id: "another"),
            "missing" => Item(null),
            _ => Item(4, "unknown")
        });
        Assert.False(await test.Visible(key));
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("failed")]
    [InlineData("partial")]
    [InlineData("disabled")]
    [InlineData("module")]
    [InlineData("tenant")]
    [InlineData("duplicate")]
    [InlineData("old")]
    [InlineData("expected")]
    [InlineData("requested offer")]
    [InlineData("requested sku")]
    [InlineData("purchase")]
    [InlineData("azure")]
    public async Task Recheck_evidence_and_scope_on_each_read(string reason)
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        Assert.True(await test.Visible(key));
        await host.UseDatabaseAsync(async db =>
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == test.Id, Token);
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == test.Id, Token);
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
            switch (reason)
            {
                case "attempt": customer.LicensesLastSyncAttemptAt = item.LastSeenAt.AddHours(1); break;
                case "failed": customer.LicensesLastSyncStatus = "failed"; break;
                case "partial": item.LastSeenAt = item.LastSeenAt.AddHours(-1); break;
                case "disabled": customer.LicensesSyncEnabled = false; break;
                case "module": customer.AllowedModules = ["autopilot"]; break;
                case "tenant": customer.TenantId = Guid.NewGuid().ToString(); break;
                case "duplicate": db.Entry(item).State = EntityState.Detached; item.Id = Guid.NewGuid();
                    item.PartnerCenterSubscriptionId = "SUB"; db.LicenseSubscriptions.Add(item); break;
                case "old": action.Metadata = """{"expectedTotal":4}"""; break;
                case "expected": action.Metadata = action.Metadata!.Replace("\"expectedTotal\"", "\"lost\""); break;
                case "requested offer": action.TargetOfferId = "OTHER:2:A"; break;
                case "requested sku": action.TargetSkuId = "other"; break;
                case "purchase": action.ActionType = "buy"; break;
                case "azure": action.Metadata = action.Metadata!.Replace("\"azureSubscription\": false", "\"azureSubscription\": true"); break;
            }
            return await db.SaveChangesAsync(Token);
        });
        Assert.False(await test.Visible(key));
    }

    [Fact]
    public async Task A_duplicate_provider_response_invalidates_the_prior_success()
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        Assert.True(await test.Visible(key));
        host.PartnerCenter.Subscriptions[test.Owner.Customer.PartnerCenterId] = [Item(4), Item(4, id: "SUB")];
        Assert.False((await test.Admin.PostAsync(test.Staff + "/sync/run", null, Token)).IsSuccessStatusCode);
        Assert.False(await test.Visible(key));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task An_unchanged_match_expires_after_48_hours_without_another_sync()
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        var sync = (await test.Read(key)).GetProperty("alreadyVisible").GetProperty("readAt").GetDateTimeOffset();
        var actor = new AuthenticatedUserContext { IsPartnerUser = true, Roles = ["Partner.Admin"] };
        async Task<bool> At(DateTimeOffset now)
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var service = ActivatorUtilities.CreateInstance<LicenseCommerceService>(scope.ServiceProvider, new Clock(now));
            return Assert.Single(await service.ListActionsAsync(test.Id, actor, false, Token)).AlreadyVisible != null;
        }
        Assert.True(await At(sync.AddHours(48)));
        Assert.False(await At(sync.AddHours(48).AddSeconds(1)));
    }

    [Fact]
    public async Task Suspended_customer_is_absent_even_from_a_direct_link()
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        Assert.True(await test.Visible(key));
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == test.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(JsonValueKind.Null, (await test.Read(key)).ValueKind);
    }

    [Theory]
    [InlineData("early", false)]
    [InlineData("renewed", true)]
    [InlineData("later", false)]
    [InlineData("deleted", true)]
    [InlineData("later deletion", false)]
    public async Task Only_the_requested_renewal_outcome_counts(string scenario, bool visible)
    {
        var cancel = scenario.Contains("delet");
        var target = Today.AddDays(scenario == "early" ? 5 : -2);
        var end = target.AddDays(-1);
        var test = await Start(Item(end: end));
        // Recreate the inventory the applicant saw a week before renewal.
        var then = DateTimeOffset.UtcNow.AddDays(-9);
        var user = await host.UseDatabaseAsync(async db =>
        {
            var c = await db.Customers.SingleAsync(c => c.Id == test.Id, Token);
            c.LicensesCommerceMode = "self_service";
            c.LicensesLastSyncSuccessAt = c.LicensesLastSyncAttemptAt = then;
            (await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == test.Id, Token)).LastSeenAt = then;
            await db.SaveChangesAsync(Token);
            return await db.Users.Where(u => u.CustomerId == test.Id).Select(u => u.Id).SingleAsync(Token);
        });
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<LicenseCommerceService>(scope.ServiceProvider, new Clock(then.AddMinutes(1)));
        var action = await service.CreateActionAsync(test.Id, new CreateLicenseCommerceActionInput
        {
            ActionType = cancel ? "cancel" : "change_quantity", RequestedQuantity = cancel ? null : 4,
            PartnerCenterSubscriptionId = "sub", AtRenewal = true, RenewalDate = target
        }, new AuthenticatedUserContext { UserId = user, Roles = ["Customer.Admin"] }, false, Token);
        await Sync(test, scenario switch
        {
            "early" => Item(4, end: end),
            "renewed" => Item(4, start: target),
            "later" => Item(4, start: target.AddDays(1)),
            "deleted" => Item(status: "deleted", end: end),
            _ => Item(status: "deleted", start: target)
        });
        Assert.Equal(visible, await test.Visible(action.Id));
    }

    [Fact]
    public async Task No_estimate_for_an_unknown_starting_quantity()
    {
        var test = await Start(Item(null));
        var key = await test.Request(seats: null, delta: 4);
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Fact]
    public async Task Two_staff_completing_a_visible_request_have_one_winner_and_one_audit()
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        Assert.True(await test.Visible(key));
        var second = await host.AddPartnerAsync();
        var responses = await Task.WhenAll(new[] { test.Admin, second }.Select(c =>
            c.PostAsJsonAsync(test.Decision(key), new { decision = "complete" }, Token)));
        Assert.Single(responses, r => r.IsSuccessStatusCode);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.False(await test.Visible(key));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.TargetId == key && a.Action == "licenses.commerce_action.completed", Token)));
    }
}
