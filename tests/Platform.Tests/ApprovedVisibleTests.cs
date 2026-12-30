using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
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
    public async Task A_visible_delta_cannot_be_reopened_when_completion_skips_the_recent_inventory()
    {
        var test = await Start();
        var key = await test.Request(seats: null, delta: 5);
        await Sync(test, Item(13));
        var seen = (await test.Read(key)).GetProperty("alreadyVisible").GetProperty("readAt").GetDateTimeOffset();
        var complete = await test.Admin.PostAsJsonAsync(test.Decision(key), new { decision = "complete", hintReadAt = seen }, Token);
        var row = await complete.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True(seen < row.GetProperty("executedAt").GetDateTimeOffset());
        // Join the completion read or repeat its freshness check if it already finished.
        var refresh = host.Factory.Services.GetRequiredService<InventoryRefresh>();
        var result = await refresh.RunAsync(test.Id, false, RefreshReason.Completion, Token);
        Assert.Equal("current", result.Outcome);
        Assert.Equal(seen, result.LastSyncedAt);
        lock (host.PartnerCenter.Calls)
            Assert.Equal(2, host.PartnerCenter.Calls.Count(c => c.CustomerId == test.Owner.Customer.PartnerCenterId &&
                c.Method == nameof(IPartnerCenterAdapter.GetSubscriptionsAsync)));
        var reopen = await test.Admin.PostAsJsonAsync(test.Decision(key), new { decision = "reopen", note = "Check seats." }, Token);
        Assert.Equal(HttpStatusCode.Conflict, reopen.StatusCode);
        Assert.Contains("Partner Center already shows", await reopen.Content.ReadAsStringAsync(Token));
        Assert.Equal("executed", (await test.Read(key)).GetProperty("status").GetString());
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
        // Earlier versions allowed two immediate requests. Keep testing that inventory.
        var other = await host.UseDatabaseAsync(async db =>
        {
            var copy = await db.LicenseCommerceActions.AsNoTracking().SingleAsync(a => a.Id == key, Token);
            copy.Id = Guid.NewGuid();
            db.LicenseCommerceActions.Add(copy);
            await db.SaveChangesAsync(Token);
            return copy.Id;
        });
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
    [InlineData("active then deleted", false)]
    public async Task Only_the_requested_renewal_outcome_counts(string scenario, bool visible)
    {
        var cancel = scenario.Contains("delet");
        var target = Today.AddDays(scenario == "early" ? 5 : -3);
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
        if (scenario == "active then deleted") await Sync(test, Item(end: end));
        await Sync(test, scenario switch
        {
            "early" => Item(4, end: end),
            "renewed" => Item(4, start: target),
            "later" => Item(4, start: target.AddDays(1)),
            "deleted" or "active then deleted" => Item(status: "deleted", end: end),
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

    private sealed class FailAfterHint(IAuditService inner, bool cancelled) : IAuditService
    {
        public bool Injected { get; private set; }
        public async Task WriteAsync(Guid? customerId, Guid? userId, string action, string type, Guid? id,
            string result, object detail, CancellationToken token = default)
        {
            await inner.WriteAsync(customerId, userId, action, type, id, result, detail, token);
            if (action != "licenses.commerce_action.observed") return;
            Injected = true;
            throw cancelled ? new OperationCanceledException() : new InvalidOperationException("private test detail");
        }
    }

    [Fact]
    public async Task Unchanged_syncs_write_no_activity_and_a_match_writes_one_entry()
    {
        var test = await Start();
        var key = await test.Request();
        Task<int> Entries() => host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.TargetId == key &&
            e.Action == "licenses.commerce_action.observed", Token));
        for (var i = 0; i < 3; i++) await Sync(test, Item());
        Assert.Equal(0, await Entries());
        for (var i = 0; i < 3; i++) await Sync(test, Item(4));
        Assert.Equal(1, await Entries());
        Assert.True(await test.Visible(key));
        for (var i = 0; i < 3; i++) await Sync(test, Item());
        Assert.Equal(2, await Entries());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_hint_save_keeps_the_inventory_and_breaks_the_chain(bool cancelled)
    {
        var test = await Start();
        var key = await test.Request();
        host.PartnerCenter.Subscriptions[test.Owner.Customer.PartnerCenterId] = [Item(4)];
        var read = DateTimeOffset.UtcNow;
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var audit = new FailAfterHint(scope.ServiceProvider.GetRequiredService<IAuditService>(), cancelled);
        var service = ActivatorUtilities.CreateInstance<LicenseCommerceService>(scope.ServiceProvider, audit);
        await service.SyncSubscriptionsAsync(test.Id, null, Token);
        Assert.True(audit.Injected);
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        Assert.Empty(db.ChangeTracker.Entries<LicenseCommerceAction>());
        Assert.Empty(db.ChangeTracker.Entries<AuditEvent>());
        Assert.True(await db.Customers.AsNoTracking().AnyAsync(c => c.Id == test.Id &&
            c.LicensesLastSyncStatus == "success" && c.LicensesLastSyncSuccessAt > read, Token));
        Assert.False(await test.Visible(key));
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rollback_that_skips_sync_or_approval_never_recreates_evidence(bool skippedSync)
    {
        var test = await Start();
        var key = await test.Request();
        if (skippedSync) await Sync(test, Item(4));
        await host.UseDatabaseAsync(async db =>
        {
            if (skippedSync)
            {
                var old = await db.Customers.SingleAsync(c => c.Id == test.Id, Token);
                var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == test.Id, Token);
                old.LicensesLastSyncAttemptAt = old.LicensesLastSyncSuccessAt = item.LastSeenAt = DateTimeOffset.UtcNow;
                item.Quantity = 8;
            }
            else
            {
                var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
                var data = JsonNode.Parse(action.Metadata!)!;
                data["requestedChange"]!.AsObject().Remove("approvedAt");
                action.Metadata = data.ToJsonString();
            }
            return await db.SaveChangesAsync(Token);
        });
        await Sync(test, Item(4));
        Assert.False(await test.Visible(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unsettled_reduction_can_explain_the_next_match(bool scheduled)
    {
        var date = Today.AddDays(10);
        var test = await Start(Item(end: date.AddDays(-1)));
        var response = await test.Owner.Client.PostAsJsonAsync(test.Customer, new
        {
            partnerCenterSubscriptionId = "sub", actionType = "change_quantity", requestedQuantity = 4,
            atRenewal = scheduled, renewalDate = scheduled ? date : (DateOnly?)null
        }, Token);
        var first = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await test.Approve(first);
        (await test.Admin.PostAsJsonAsync(test.Decision(first), new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        await Sync(test, Item(8, end: date.AddDays(-1)));
        var second = await test.Request(seats: null, delta: -4);
        await Sync(test, Item(4, end: date.AddDays(-1)));
        Assert.False(await test.Visible(second));
    }

    [Theory]
    [InlineData("pending", 0, false)]
    [InlineData("differs", 0, false)]
    [InlineData("confirmed", -1, false)]
    [InlineData("confirmed", 0, true)]
    [InlineData("confirmed", 1, true)]
    [InlineData("uncheckable", 1, false)]
    [InlineData("uncheckable", 1, true, 8)]
    [InlineData("differs", 1, false, 8)]
    [InlineData("confirmed", -1, false, 8)]
    [InlineData("uncheckable", 1, false, 8, true)]
    public async Task Only_a_settled_completion_leaves_room_for_the_next_hint(string state, int hoursEarlier, bool visible, int daysAgo = 0, bool checksAgain = false)
    {
        var guid = Guid.NewGuid();
        var test = await Start(Item(id: guid.ToString()));
        var response = await test.Owner.Client.PostAsJsonAsync(test.Customer, new
        {
            partnerCenterSubscriptionId = guid.ToString(), actionType = "change_quantity", requestedQuantity = 4
        }, Token);
        var key = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(async db =>
        {
            var sync = (await db.Customers.SingleAsync(c => c.Id == test.Id, Token)).LicensesLastSyncSuccessAt!.Value;
            var completed = sync.AddDays(-daysAgo).AddHours(-2);
            db.LicenseCommerceActions.Add(new()
            {
                CustomerId = test.Id, PartnerCenterSubscriptionId = guid.ToString("N"), ActionType = "change_quantity",
                Status = "executed", RequestedQuantity = 8, ExecutedAt = completed, UpdatedAt = completed, CreatedAt = completed,
                Metadata = JsonSerializer.Serialize(new { expectedTotal = 8, verification = new
                    { state, readAt = sync.AddHours(-hoursEarlier), observed = "8 seats", expectedTotal = 8, checksAgain } })
            });
            return await db.SaveChangesAsync(Token);
        });
        await test.Approve(key);
        await Sync(test, Item(4, id: guid.ToString("B")));
        Assert.Equal(visible, await test.Visible(key));
    }

    [Theory]
    [InlineData("left", HttpStatusCode.Conflict)]
    [InlineData("disabled", HttpStatusCode.Conflict)]
    [InlineData("same", HttpStatusCode.OK)]
    public async Task Completion_rechecks_the_hint_under_lock(string scenario, HttpStatusCode expected)
    {
        var test = await Start();
        var key = await test.Request();
        await Sync(test, Item(4));
        var hintReadAt = (await test.Read(key)).GetProperty("alreadyVisible").GetProperty("readAt").GetDateTimeOffset();
        if (scenario == "disabled")
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == test.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false), Token));
        else await Sync(test, Item(scenario == "same" ? 4 : 5));
        var response = await test.Admin.PostAsJsonAsync(test.Decision(key), new { decision = "complete", hintReadAt }, Token);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Conflict)
        {
            Assert.Equal("approved", (await test.Read(key)).GetProperty("status").GetString());
            (await test.Admin.PostAsJsonAsync(test.Decision(key), new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Export_says_mark_completed_for_visible_changes()
    {
        var test = await Start();
        await test.Request();
        await Sync(test, Item(4));
        Assert.Contains("Mark completed", await test.Admin.GetStringAsync(test.Staff + "/actions/export?columns=actions", Token));
    }

    [Fact]
    public async Task Sync_and_read_300_open_requests_with_10000_historical_requests()
    {
        var test = await Start();
        var key = await test.Request();
        var inventory = Enumerable.Range(1, 299).Select(i => Item(4, id: $"sub-{i}")).Append(Item(4)).ToArray();
        await host.UseDatabaseAsync(async db =>
        {
            var original = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
            var prior = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == test.Id, Token);
            foreach (var remote in inventory.Take(299))
            {
                var item = new LicenseSubscription
                {
                    Id = Guid.NewGuid(), CustomerId = test.Id, PartnerCenterSubscriptionId = remote.Id, Status = "active",
                    Quantity = 8, LastSeenAt = prior.LastSeenAt, CreatedAt = prior.CreatedAt, UpdatedAt = prior.UpdatedAt
                };
                db.LicenseSubscriptions.Add(item);
                var meta = JsonNode.Parse(original.Metadata!)!;
                var id = meta["requestedChange"]!["before"]!["id"]!;
                id["subscription"] = remote.Id;
                id["row"] = item.Id;
                db.LicenseCommerceActions.Add(new()
                {
                    CustomerId = test.Id, PartnerCenterSubscriptionId = remote.Id, ActionType = "change_quantity",
                    Status = "approved", RequestedQuantity = 4, Metadata = meta.ToJsonString(),
                    CreatedAt = original.CreatedAt, UpdatedAt = original.UpdatedAt
                });
            }
            await db.SaveChangesAsync(Token);
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO license_commerce_actions (id, customer_id, partner_center_subscription_id, action_type,
                    status, provider_write_attempted, created_at, updated_at, executed_at)
                SELECT gen_random_uuid(), {test.Id}, 'old-' || i, 'change_quantity', 'executed', false,
                    now(), now(), now() FROM generate_series(1, 10000) AS i
                """, Token);
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Sync(test, inventory);
        var sync = watch.ElapsedMilliseconds;
        watch.Restart();
        var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/actions/page?status=approved", Token);
        var read = watch.ElapsedMilliseconds;
        TestContext.Current.TestOutputHelper!.WriteLine($"300 open, 10000 old. Sync {sync} ms. First page {read} ms.");
        Assert.Equal(300, page.GetProperty("total").GetInt32());
        Assert.All(page.GetProperty("items").EnumerateArray(), row => Assert.True(row.TryGetProperty("alreadyVisible", out _)));
    }
}
