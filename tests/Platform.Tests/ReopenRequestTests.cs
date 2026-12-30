using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ReopenRequestTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Note = "The change still needs to be scheduled.";

    private sealed record Scenario(SignedInCustomer Owner, HttpClient Admin, Guid Id, Guid Subscription)
    {
        public Guid CustomerId => Owner.Customer.Id;
        public string Actions => $"/api/v1/customers/{CustomerId}/licenses/actions";
        public string Staff => Actions.Replace("/customers/", "/admin/customers/");
        public string Url => $"{Staff}/{Id}/decision";
        public Task<HttpResponseMessage> Decide(string decision = "reopen", string? note = Note, HttpClient? client = null) =>
            (client ?? Admin).PostAsJsonAsync(Url, new { decision, note }, Token);
        public Task<HttpResponseMessage> Create(bool staff, string? spelling = null) =>
            (staff ? Admin : Owner.Client).PostAsJsonAsync(staff ? Staff : Actions,
                new { actionType = "suspend", partnerCenterSubscriptionId = spelling ?? Subscription.ToString() }, Token);
    }

    private async Task<Scenario> Seed(bool renewal = false)
    {
        var now = DateTimeOffset.UtcNow;
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var test = new Scenario(owner, await host.AddPartnerAsync(), Guid.NewGuid(), Guid.NewGuid());
        var date = SubscriptionDates.LocalDate(now).AddDays(20);
        var start = new DateTimeOffset(date.AddYears(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var completed = now.AddDays(-2);
        await host.UseDatabaseAsync(async db =>
        {
            db.LicenseSubscriptions.Add(new()
            {
                Id = Guid.NewGuid(), CustomerId = test.CustomerId, PartnerCenterSubscriptionId = test.Subscription.ToString(),
                Quantity = 10, Status = "active", LastSeenAt = now, AutoRenewEnabled = true, OfferId = "PRODUCT:0001:A",
                TermDuration = "P1Y", BillingCycle = "Monthly",
                CommitmentEndAt = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RawPayload = JsonSerializer.Serialize(new { billingType = "license", commitmentStartDate = start, commitmentEndDate = date.AddDays(-1) })
            });
            db.LicenseCommerceActions.Add(new()
            {
                Id = test.Id, CustomerId = test.CustomerId, CreatedByUserId = await db.Users.Where(u => u.CustomerId == test.CustomerId).Select(u => u.Id).SingleAsync(Token),
                Status = "executed", ActionType = "change_quantity", PartnerCenterSubscriptionId = test.Subscription.ToString(),
                RequestedQuantity = 4, CreatedAt = completed.AddDays(-1), UpdatedAt = completed, ExecutedAt = completed,
                RenewalDate = renewal ? date : null, RenewalSeats = renewal ? 10 : null, RenewalCommitmentStart = renewal ? start : null,
                ProviderResponseRaw = "private-response",
                Metadata = JsonSerializer.Serialize(new
                {
                    expectedTotal = 4, attemptedAt = now, preserved = true,
                    verification = new { state = "differs", readAt = now, observed = "10 seats", expectedTotal = 4 },
                    decisions = new[] { new { decisionType = "complete", at = completed, userId = Guid.NewGuid(), displayName = "Staff", partner = true, note = "First reference" } }
                })
            });
            return await db.SaveChangesAsync(Token);
        });
        return test;
    }

    private Task<LicenseCommerceAction> Stored(Scenario test) =>
        host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == test.Id, Token));

    private Task Verify() => host.UseDatabaseAsync(async db =>
    {
        await new LicenseVerificationJob(db, new AuditService(db), new(() => (IPartnerCenterAdapter)host.PartnerCenter),
            host.Factory.Services.GetRequiredService<InventoryRefresh>()).RunAsync(Token);
        return true;
    });

    [Fact]
    public void Thirty_days_are_elapsed_time_and_a_renewal_closes_at_Vienna_midnight()
    {
        var now = DateTimeOffset.Parse("2027-03-28T22:00:00Z");
        var action = new LicenseCommerceAction { Status = "executed", ExecutedAt = now.AddDays(-30) };
        string? Block() => LicenseRequestPolicy.ReopenBlock(action, now, false, false);
        Assert.Null(Block());
        action.ExecutedAt = now.AddDays(-30).AddTicks(-1);
        Assert.Contains("30 days", Block());
        action.ExecutedAt = now.AddMinutes(1);
        Assert.NotNull(Block());
        action.ExecutedAt = null;
        Assert.NotNull(Block());
        action.ExecutedAt = now.AddDays(-1);
        action.RenewalDate = new(2027, 3, 29);
        Assert.Contains("renewal date", Block());
        Assert.Null(LicenseRequestPolicy.ReopenBlock(action, now.AddTicks(-1), false, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_and_audit_keep_the_old_completion_but_only_a_new_completion_can_be_verified(bool renewal)
    {
        var test = await Seed(renewal);
        var before = await Stored(test);
        var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/page?status=executed", Token);
        Assert.True(page.GetProperty("hasActions").GetBoolean());
        Assert.True(page.GetProperty("items")[0].GetProperty("canReopen").GetBoolean());
        var result = await (await test.Decide()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(renewal ? "renewal_approved" : "approved", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("reopened").GetBoolean());
        Assert.True(result.GetProperty("canReportIncomplete").GetBoolean());
        Assert.False(result.TryGetProperty("verification", out _));
        Assert.False(result.TryGetProperty("alreadyVisible", out _));
        var stored = await Stored(test);
        Assert.Null(stored.ExecutedAt);
        var metadata = JsonSerializer.Deserialize<JsonElement>(stored.Metadata!);
        Assert.True(metadata.GetProperty("preserved").GetBoolean());
        Assert.Equal(4, metadata.GetProperty("expectedTotal").GetInt32());
        foreach (var key in new[] { "verification", "attemptedAt", "requestedChange" }) Assert.False(metadata.TryGetProperty(key, out _));
        var history = metadata.GetProperty("decisions");
        Assert.Equal("First reference", history[0].GetProperty("note").GetString());
        var entry = history[1];
        Assert.Equal("reopen", entry.GetProperty("decisionType").GetString());
        Assert.Equal(Note, entry.GetProperty("note").GetString());
        Assert.Equal(before.ExecutedAt, entry.GetProperty("previousExecutedAt").GetDateTimeOffset());
        Assert.Equal("differs", entry.GetProperty("previousVerification").GetProperty("state").GetString());
        Assert.Equal(stored.UpdatedAt.UtcTicks / 10, entry.GetProperty("at").GetDateTimeOffset().UtcTicks / 10);
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == test.Id, Token));
        Assert.Equal("licenses.commerce_action.reopened", audit.Action);
        Assert.Equal(audit.UserId, entry.GetProperty("userId").GetGuid());
        Assert.DoesNotContain("private-response", audit.Detail);
        var detail = JsonSerializer.Deserialize<JsonElement>(audit.Detail!);
        Assert.Equal(before.ExecutedAt, detail.GetProperty("previousExecutedAt").GetDateTimeOffset());
        Assert.Equal(history[0].GetProperty("userId").GetGuid(), detail.GetProperty("previousCompletedByUserId").GetGuid());
        Assert.Equal("differs", detail.GetProperty("previousVerificationState").GetString());
        Assert.Equal(entry.GetProperty("previousVerification").GetProperty("readAt").GetDateTimeOffset(),
            detail.GetProperty("previousVerificationReadAt").GetDateTimeOffset());
        Assert.DoesNotContain("10 seats", audit.Detail);
        Assert.DoesNotContain("First reference", audit.Detail);
        var customer = await test.Owner.Client.GetStringAsync(test.Actions, Token);
        Assert.Contains(Note, customer);
        Assert.Equal("Your partner", JsonSerializer.Deserialize<JsonElement>(customer)[0].GetProperty("decidedByDisplayName").GetString());
        foreach (var hidden in new[] { "confirmedByMicrosoft", "canReopen", "canReportIncomplete", "10 seats" }) Assert.DoesNotContain(hidden, customer);
        await Verify();
        Assert.Equal(stored.Metadata, (await Stored(test)).Metadata);
        var again = await (await test.Decide("complete", "Second reference")).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("pending", again.GetProperty("verification").GetProperty("state").GetString());
        var stale = await test.Admin.PostAsJsonAsync(test.Url, new { decision = "reopen", note = Note, expectedUpdatedAt = before.UpdatedAt }, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        if (renewal) return;
        var sync = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == test.CustomerId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncSuccessAt, sync), Token);
            return await db.LicenseSubscriptions.Where(i => i.CustomerId == test.CustomerId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.LastSeenAt, sync).SetProperty(i => i.Quantity, 4), Token);
        });
        await Verify();
        Assert.Contains("confirmedByMicrosoft", await test.Owner.Client.GetStringAsync(test.Actions, Token));
        var confirmed = await test.Decide();
        Assert.Equal(HttpStatusCode.Conflict, confirmed.StatusCode);
        Assert.Contains("already confirmed", await confirmed.Content.ReadAsStringAsync(Token));
        Assert.Contains("confirmedByMicrosoft", await test.Owner.Client.GetStringAsync(test.Actions, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_order_is_a_rejection_with_a_customer_visible_reason(bool renewal)
    {
        var test = await Seed(renewal);
        foreach (var note in new[] { null, " ", new string('x', 501) })
            Assert.Equal(HttpStatusCode.BadRequest, (await test.Decide(note: note)).StatusCode);
        (await test.Decide()).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Decide("reject", " ")).StatusCode);
        const string reason = "The product is no longer available. Choose another product.";
        var result = await (await test.Decide("reject", reason)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True(result.GetProperty("couldNotComplete").GetBoolean());
        Assert.Equal("rejected", result.GetProperty("status").GetString());
        var customer = await test.Owner.Client.GetStringAsync(test.Actions, Token);
        Assert.Contains(reason, customer);
        Assert.Contains("couldNotComplete", customer);
        Assert.Contains("couldNotComplete", await test.Admin.GetStringAsync(test.Staff, Token));
        var activity = await test.Owner.Client.GetStringAsync($"/api/v1/customers/{test.CustomerId}/activity?area=licenses", Token);
        Assert.Contains("could not complete an approved request", activity);
        Assert.DoesNotContain("Rejected a request.", activity);
        Assert.DoesNotContain(reason, activity);
        Assert.Null((await Stored(test)).FailureReason);
    }

    [Theory]
    [InlineData("change_quantity", "active", 4, false)]
    [InlineData("change_quantity", "active", 4, true)]
    [InlineData("suspend", "suspended", 10, false)]
    [InlineData("reactivate", "active", 10, false)]
    [InlineData("cancel", "deleted", 10, false)]
    public async Task Matching_inventory_blocks_a_repeat_before_the_hourly_job(string type, string status, int quantity, bool delta)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(async db =>
        {
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == test.Id, Token);
            action.ActionType = type;
            action.Metadata = type == "change_quantity" ? """{"expectedTotal":4}""" : "{}";
            if (type != "change_quantity" || delta) action.RequestedQuantity = null;
            if (delta) action.RequestedSeatDelta = -6;
            var item = await db.LicenseSubscriptions.SingleAsync(a => a.CustomerId == test.CustomerId, Token);
            item.Status = status;
            item.Quantity = quantity;
            return await db.SaveChangesAsync(Token);
        });
        var result = await test.Decide();
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Contains("Partner Center already shows", await result.Content.ReadAsStringAsync(Token));
        Assert.Equal("executed", (await Stored(test)).Status);
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == test.Id, Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_matching_earlier_sync_blocks_reopening_and_a_different_total_does_not(bool matches)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(async db =>
        {
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == test.Id, Token);
            action.RequestedQuantity = null;
            action.RequestedSeatDelta = -6;
            action.Metadata = """{"expectedTotal":4}""";
            if (matches)
            {
                var item = await db.LicenseSubscriptions.SingleAsync(a => a.CustomerId == test.CustomerId, Token);
                item.Quantity = 4;
                action.ExecutedAt = DateTimeOffset.UtcNow;
            }
            return await db.SaveChangesAsync(Token);
        });
        if (matches)
        {
            var refusal = await test.Decide();
            Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
            Assert.Contains("Partner Center already shows", await refusal.Content.ReadAsStringAsync(Token));
            return;
        }
        var result = await (await test.Decide()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(4, result.GetProperty("expectedTotal").GetInt32());
        Assert.False(result.TryGetProperty("verification", out _));
        var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/page", Token);
        Assert.Equal(4, page.GetProperty("items")[0].GetProperty("expectedTotal").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_matching_count_outside_the_last_complete_sync_is_not_evidence(bool missing)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(async db =>
        {
            if (missing)
                await db.Customers.Where(c => c.Id == test.CustomerId)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.LicensesLastSyncSuccessAt, (DateTimeOffset?)null), Token);
            return await db.LicenseSubscriptions.Where(i => i.CustomerId == test.CustomerId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Quantity, 4)
                    .SetProperty(i => i.LastSeenAt, DateTimeOffset.UtcNow.AddDays(-1)), Token);
        });
        var refusal = await test.Decide();
        Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
        Assert.Contains("missing from the latest license inventory", await refusal.Content.ReadAsStringAsync(Token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"expectedTotal":null}""")]
    public async Task Legacy_delta_without_a_target_is_not_offered_for_reopening(string? history)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == test.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.RequestedQuantity, (int?)null).SetProperty(a => a.RequestedSeatDelta, 5)
            .SetProperty(a => a.Metadata, history), Token));
        var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/page?status=executed", Token);
        Assert.False(page.GetProperty("hasActions").GetBoolean());
        Assert.False(page.GetProperty("items")[0].TryGetProperty("canReopen", out _));
        var refusal = await test.Decide();
        Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
        Assert.Contains("target total was not recorded", await refusal.Content.ReadAsStringAsync(Token));
        Assert.Equal("executed", (await Stored(test)).Status);
    }

    [Theory]
    [InlineData("azure_plan_create", true)]
    [InlineData("azure_subscription_create", false)]
    [InlineData("suspend", true)]
    [InlineData("cancel", false)]
    public async Task Unreadable_Azure_history_can_be_withdrawn_by_an_admin_even_without_licenses(string type, bool licenses)
    {
        var test = await Seed();
        var entitlement = type is "suspend" or "cancel";
        var history = entitlement ? """{"azureSubscription":true,"decisions":null}""" : "[]";
        string[] modules = licenses ? ["licenses", "azure"] : ["azure"];
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == test.CustomerId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowedModules, modules), Token);
            return await db.LicenseCommerceActions.Where(a => a.Id == test.Id).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.ActionType, type).SetProperty(a => a.Status, "approved")
                .SetProperty(a => a.ExecutedAt, (DateTimeOffset?)null).SetProperty(a => a.Metadata, history), Token);
        });
        var original = (await Stored(test)).Metadata;
        var azure = test.Staff.Replace("/licenses/", "/azure/");
        var row = (await test.Admin.GetFromJsonAsync<JsonElement>(azure, Token))[0];
        Assert.True(row.GetProperty("canCancel").GetBoolean());
        Assert.False(row.GetProperty("canComplete").GetBoolean());
        var portal = await host.AddPortalUserAsync(test.Owner.Customer, "Customer.Admin");
        var cancel = $"{test.Actions.Replace("/licenses/", "/azure/")}/{test.Id}/cancel";
        Assert.Equal(HttpStatusCode.Conflict, (await portal.PostAsync(cancel, null, Token)).StatusCode);
        var url = licenses ? test.Url : $"{azure}/{test.Id}/decision";
        var response = await test.Admin.PostAsJsonAsync(url, new { decision = "cancel" }, Token);
        var closed = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("cancelled", closed.GetProperty("status").GetString());
        Assert.Equal(entitlement, closed.GetProperty("azureSubscription").GetBoolean());
        var record = JsonSerializer.Deserialize<JsonElement>((await Stored(test)).Metadata!);
        Assert.Equal(original, record.GetProperty("originalMetadata").GetString());
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == test.Id, Token));
        Assert.Equal(original, JsonSerializer.Deserialize<JsonElement>(audit.Detail!).GetProperty("originalMetadata").GetString());
        Assert.Equal("cancelled", (await test.Admin.GetFromJsonAsync<JsonElement>(azure, Token))[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Licenses_alone_cannot_authorize_withdrawing_an_unreadable_Azure_entitlement()
    {
        var test = await Seed();
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == test.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ActionType, "cancel").SetProperty(a => a.Status, "approved")
                .SetProperty(a => a.ExecutedAt, (DateTimeOffset?)null)
                .SetProperty(a => a.Metadata, """{"azureSubscription":true,"decisions":null}"""), Token));
        var row = (await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token))[0];
        Assert.False(row.GetProperty("canCancel").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await test.Decide("cancel")).StatusCode);
        Assert.Equal("approved", (await Stored(test)).Status);
    }

    [Theory]
    [InlineData("executing", "{}")]
    [InlineData("executing", "[]")]
    [InlineData("pending_approval", """{"decisions":null}""")]
    [InlineData("approved", """{"decisions":[null]}""")]
    [InlineData("approved", """{"decisions":"legacy"}""")]
    public async Task Only_an_exact_admin_can_withdraw_a_legacy_blocker_and_preserve_its_history(string status, string history)
    {
        var test = await Seed();
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == test.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Status, status).SetProperty(a => a.ExecutedAt, (DateTimeOffset?)null)
            .SetProperty(a => a.Metadata, history), Token));
        var original = (await Stored(test)).Metadata;
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Create(false)).StatusCode);
        var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/page?status=open", Token);
        Assert.True(page.GetProperty("hasActions").GetBoolean());
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.True(row.GetProperty("canCancel").GetBoolean());
        Assert.False(row.GetProperty("canComplete").GetBoolean());
        Assert.False(row.GetProperty("canDecide").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await test.Decide("cancel", client: await host.AddPartnerAsync("partner.admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await test.Owner.Client.PostAsync($"{test.Actions}/{test.Id}/cancel", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await test.Decide("complete")).StatusCode);
        var result = await (await test.Decide("cancel")).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        Assert.False(result.TryGetProperty("originalMetadata", out _));
        if (history != "{}")
        {
            var record = JsonSerializer.Deserialize<JsonElement>((await Stored(test)).Metadata!);
            var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == test.Id, Token));
            Assert.Equal(original, record.GetProperty("originalMetadata").GetString());
            Assert.Equal(original, JsonSerializer.Deserialize<JsonElement>(audit.Detail!).GetProperty("originalMetadata").GetString());
            Assert.DoesNotContain("private-response", audit.Detail);
        }
        (await test.Create(false)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Turning_off_licenses_hides_and_refuses_both_actions(bool approved)
    {
        var test = await Seed();
        if (approved) (await test.Decide()).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == test.CustomerId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowedModules, Array.Empty<string>()), Token));
        var row = (await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff, Token))[0];
        Assert.False(row.TryGetProperty("canReopen", out _));
        Assert.False(row.TryGetProperty("canReportIncomplete", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await test.Decide(approved ? "reject" : "reopen")).StatusCode);
        Assert.Equal(approved ? "approved" : "executed", (await Stored(test)).Status);
    }

    [Fact]
    public async Task Roles_customer_scope_and_Azure_markers_apply_to_reopening()
    {
        var test = await Seed();
        foreach (var client in new[] { test.Owner.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            Assert.Equal(HttpStatusCode.Forbidden, (await test.Decide(client: client)).StatusCode);
        var other = await host.AddCustomerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await test.Admin.PostAsJsonAsync(test.Url.Replace(test.CustomerId.ToString(), other.Customer.Id.ToString()),
            new { decision = "reopen", note = Note }, Token)).StatusCode);
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == test.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.ActionType, "cancel").SetProperty(a => a.Metadata, """{"azureSubscription":true}"""), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await test.Decide()).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await test.Admin.PostAsJsonAsync(test.Url.Replace("/licenses/", "/azure/"),
            new { decision = "reopen", note = Note }, Token)).StatusCode);
        Assert.Equal("executed", (await Stored(test)).Status);
    }

    [Theory]
    [InlineData("target", "do not agree")]
    [InlineData("missing", "inventory")]
    [InlineData("offer", "offer")]
    [InlineData("old", "30 days")]
    [InlineData("open", "open request")]
    [InlineData("newer", "Another completion")]
    [InlineData("tied", "Another completion")]
    public async Task A_conflict_explains_the_block_and_preserves_history(string reason, string message)
    {
        var test = await Seed();
        var blocker = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == test.Id, Token);
            var item = await db.LicenseSubscriptions.SingleAsync(a => a.CustomerId == test.CustomerId, Token);
            switch (reason)
            {
                case "target": action.RequestedQuantity = 10; break;
                case "missing": item.Status = "not_returned"; break;
                case "offer": action.TargetOfferId = "OLD:1:A"; break;
                case "old": action.ExecutedAt = DateTimeOffset.UtcNow.AddDays(-31); break;
                default:
                    db.LicenseCommerceActions.Add(new()
                    {
                        Id = blocker, CustomerId = test.CustomerId, ActionType = "cancel",
                        Status = reason == "open" ? "pending_approval" : "executed",
                        PartnerCenterSubscriptionId = test.Subscription.ToString("N").ToUpperInvariant(),
                        ExecutedAt = reason == "open" ? null : reason == "tied" ? action.ExecutedAt : DateTimeOffset.UtcNow,
                        CreatedAt = action.CreatedAt, UpdatedAt = DateTimeOffset.UtcNow
                    });
                    break;
            }
            return await db.SaveChangesAsync(Token);
        });
        var before = await Stored(test);
        var response = await test.Decide();
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.Contains(message, body);
        if (reason is "open" or "newer" or "tied")
        {
            Assert.Contains(blocker.ToString(), body);
            var page = await test.Admin.GetFromJsonAsync<JsonElement>(test.Staff + "/page?status=all&search=" + blocker, Token);
            Assert.Equal(blocker, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        }
        Assert.Equal(before.Metadata, (await Stored(test)).Metadata);
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == test.Id, Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_suspension_or_module_change_while_waiting_blocks_reopen(bool suspend)
    {
        var test = await Seed();
        var result = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var customer = await db.Customers.SingleAsync(c => c.Id == test.CustomerId, Token);
            if (suspend) customer.Status = "suspended";
            else customer.AllowedModules = [];
            await db.SaveChangesAsync(Token);
            var pending = test.Decide();
            await GuestSuspensionTests.WaitForLock(db, pending);
            await tx.CommitAsync(Token);
            return await pending;
        });
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("executed", (await Stored(test)).Status);
    }

    [Theory]
    [InlineData("staff")]
    [InlineData("customer")]
    [InlineData("reopen")]
    [InlineData("complete")]
    public async Task Racing_writers_serialize_on_the_subscription_and_request(string competitor)
    {
        var test = await Seed();
        var admin = await host.AddPartnerAsync();
        var answers = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM license_subscriptions WHERE customer_id = {test.CustomerId} FOR UPDATE", Token);
            var first = test.Decide();
            await GuestSuspensionTests.WaitForLock(db, first);
            var second = competitor switch
            {
                "complete" => test.Decide("complete", "Stale", admin),
                "reopen" => test.Decide(client: admin),
                _ => test.Create(competitor == "staff")
            };
            await WaitForBoth(db);
            await tx.CommitAsync(Token);
            return await Task.WhenAll(first, second);
        });
        Assert.Equal(HttpStatusCode.OK, answers[0].StatusCode);
        Assert.Equal(competitor is "staff" or "customer" ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict, answers[1].StatusCode);
        Assert.Equal("approved", (await Stored(test)).Status);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a => a.CustomerId == test.CustomerId, Token)));
    }

    private static async Task WaitForBoth(PlatformDbContext db)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await db.Database.SqlQuery<int>($"""
                SELECT count(DISTINCT second.pid)::int AS "Value"
                FROM pg_locks first, pg_locks second
                WHERE NOT first.granted AND NOT second.granted
                  AND pg_backend_pid() = ANY(pg_blocking_pids(first.pid))
                  AND first.pid = ANY(pg_blocking_pids(second.pid))
                """).SingleAsync(Token) > 0) return;
            await Task.Delay(50, Token);
        }
        Assert.Fail("Expected both writers to wait for locks.");
    }

    [Fact]
    public async Task Two_stored_spellings_serialize_parallel_creations_and_explain_the_block_to_each_audience()
    {
        var test = await Seed();
        var alias = test.Subscription.ToString("N").ToUpperInvariant();
        var answers = await host.UseDatabaseAsync(async db =>
        {
            var item = await db.LicenseSubscriptions.AsNoTracking().SingleAsync(s => s.CustomerId == test.CustomerId, Token);
            item.Id = Guid.NewGuid();
            item.PartnerCenterSubscriptionId = alias;
            db.LicenseSubscriptions.Add(item);
            await db.SaveChangesAsync(Token);
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM license_subscriptions WHERE customer_id = {test.CustomerId} FOR UPDATE", Token);
            var first = test.Create(false);
            await GuestSuspensionTests.WaitForLock(db, first);
            var second = test.Create(true, alias);
            await WaitForBoth(db);
            await tx.CommitAsync(Token);
            return await Task.WhenAll(first, second);
        });
        var id = (await answers[0].EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, answers[1].StatusCode);
        Assert.Contains(id.ToString(), await answers[1].Content.ReadAsStringAsync(Token));
        var customer = await test.Create(false, alias);
        Assert.Equal(HttpStatusCode.BadRequest, customer.StatusCode);
        var refusal = await customer.Content.ReadAsStringAsync(Token);
        Assert.Contains("withdraw a waiting request", refusal);
        Assert.Contains("ask your partner to close an approved one", refusal);
        Assert.DoesNotContain(id.ToString(), refusal);
        (await test.Admin.PostAsJsonAsync($"{test.Staff}/{id}/decision", new { decision = "approve" }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await test.Owner.Client.PostAsync($"{test.Actions}/{id}/cancel", null, Token)).StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a =>
            a.CustomerId == test.CustomerId && a.Status != "executed", Token)));
    }

    [Fact]
    public async Task Creation_that_wins_the_lock_blocks_reopening_and_another_immediate_change()
    {
        var test = await Seed();
        var answers = await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM license_subscriptions WHERE customer_id = {test.CustomerId} FOR UPDATE", Token);
            var create = test.Create(false);
            await GuestSuspensionTests.WaitForLock(db, create);
            var reopen = test.Decide();
            await WaitForBoth(db);
            await tx.CommitAsync(Token);
            return await Task.WhenAll(create, reopen);
        });
        var id = (await answers[0].EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, answers[1].StatusCode);
        Assert.Contains(id.ToString(), await answers[1].Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Create(true)).StatusCode);
        Assert.Equal("executed", (await Stored(test)).Status);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(a =>
            a.CustomerId == test.CustomerId && a.Status != "executed", Token)));
    }

    [Fact]
    public async Task Audit_failure_rolls_back_reopening_and_preserves_verification()
    {
        var test = await Seed();
        var before = await Stored(test);
        await host.RejectAuditEventsAsync(test.CustomerId);
        Assert.Equal(HttpStatusCode.InternalServerError, (await test.Decide()).StatusCode);
        var after = await Stored(test);
        Assert.Equal(before.Metadata, after.Metadata);
        Assert.Equal(before.ExecutedAt, after.ExecutedAt);
        Assert.Equal("executed", after.Status);
    }

    [Fact]
    public async Task In_flight_verification_cannot_restore_an_old_check()
    {
        var test = await Seed(true);
        var queued = await Seed(true);
        var laterReads = 0;
        host.PartnerCenter.SubscriptionDetailsById[(queued.Owner.Customer.PartnerCenterId, queued.Subscription)] = () =>
        {
            Interlocked.Increment(ref laterReads);
            return new(null, new("renew"));
        };
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        host.PartnerCenter.SubscriptionDetailsById[(test.Owner.Customer.PartnerCenterId, test.Subscription)] = () =>
        {
            reading.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30), Token)) throw new TimeoutException();
            return new(null, new("renew"));
        };
        var job = Task.Run(Verify, Token);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            (await test.Decide()).EnsureSuccessStatusCode();
            (await queued.Decide()).EnsureSuccessStatusCode();
        }
        finally { release.Set(); }
        await job;
        Assert.Equal(0, laterReads);
        var stored = await Stored(test);
        Assert.Null(stored.ExecutedAt);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(stored.Metadata!).TryGetProperty("verification", out _));
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == test.Id && e.Action.EndsWith(".verified"), Token)));
    }
}
