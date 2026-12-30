using Platform.Core.Services;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Routes;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class ActivityRoutesTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Admin = "/api/v1/admin/activity";
    private static string Portal(Guid customer) => $"/api/v1/customers/{customer}/activity";
    private const string Sensitive = """
        {"requestId":"private","statusUrl":"https://private.example","correlationId":"private",
         "hardwareHash":"private","productKey":"private","provider_error_raw":"private",
         "credential":"AZURE_AD_CLIENT_SECRET","value":"private","stackTrace":"private","email":"private@example.test"}
        """;

    private static AuditEvent Event(Guid? customer, string action, Guid? actor = null, string result = "success") =>
        new()
        {
            Id = Guid.NewGuid(), CustomerId = customer, UserId = actor, Action = action, Result = result,
            TargetType = "private", TargetId = Guid.NewGuid(), Detail = Sensitive, CreatedAt = DateTimeOffset.UtcNow
        };

    private Task<int> Save(params AuditEvent[] events) => host.UseDatabaseAsync(db =>
    {
        db.AuditEvents.AddRange(events);
        return db.SaveChangesAsync(Token);
    });

    private static async Task<JsonElement[]> Read(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("private", body);
        Assert.DoesNotContain("AZURE_AD_CLIENT_SECRET", body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("items").EnumerateArray().ToArray();
    }

    [Theory]
    [InlineData("Customer.Viewer", "devices,licenses")]
    [InlineData("Customer.DeviceOperator", "devices")]
    [InlineData("Customer.LicenseManager", "licenses")]
    [InlineData("Customer.BillingReader", "")]
    [InlineData("Customer.Admin", "devices,licenses,users")]
    public async Task Portal_shows_only_the_areas_of_the_role_and_never_matches_a_hidden_actor(string role, string areas)
    {
        var (customer, client) = await host.AddCustomerAsync(role);
        var other = await host.AddCustomerAsync();
        var partner = new User
        {
            Id = Guid.NewGuid(), EntraOid = Guid.NewGuid().ToString(), HomeTenantId = Guid.NewGuid().ToString(),
            DisplayName = "Private Partner", Email = "partner@example.test"
        };
        var otherUser = await host.UseDatabaseAsync(async db =>
        {
            db.Users.Add(partner);
            await db.SaveChangesAsync(Token);
            return await db.Users.SingleAsync(u => u.CustomerId == other.Customer.Id, Token);
        });
        var events = ActivityActions.All.Keys.Select(key => Event(customer.Id, key, partner.Id)).ToList();
        events.Single(e => e.Action == "user.role.changed").TargetId = otherUser.Id;
        var expected = events.Where(e => ActivityActions.All[e.Action].Audience == ActivityAudience.Customer &&
                areas.Split(',').Contains(ActivityActions.All[e.Action].Area))
            .Select(e => e.Id).Order().ToArray();
        events.AddRange([
            Event(customer.Id, "private.new_action", partner.Id),
            Event(other.Customer.Id, "autopilot.batch.created", otherUser.Id),
            Event(null, "autopilot.batch.created", partner.Id),
            Event(Guid.Empty, "autopilot.batch.created", partner.Id)
        ]);
        await Save(events.ToArray());

        var path = Portal(customer.Id);
        var items = await Read(client, path);
        Assert.Equal(expected, items.Select(item => item.GetProperty("id").GetGuid()).Order());
        Assert.All(items, item => Assert.Contains(item.GetProperty("area").GetString(), areas.Split(',')));
        Assert.Empty(await Read(client, path + "?area=customers"));
        // Named here, not derived from the mapping under test: what partner staff change is not the customer's to read.
        foreach (var action in new[]
        {
            "customer.created", "customer.suspended", "customer.reactivated", "customer.allowed_modules.updated",
            "customer.autopilot_partner_center_sync.updated", "licenses.commerce_mode.updated"
        })
            Assert.DoesNotContain(events.Single(e => e.Action == action).Id, items.Select(item => item.GetProperty("id").GetGuid()));
        if (!areas.Contains("licenses")) Assert.Empty(await Read(client, path + "?area=licenses"));
        Assert.All(items, item =>
        {
            Assert.Equal("Your partner", item.GetProperty("actor").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("target").ValueKind);
            Assert.Equal(["actor", "area", "createdAt", "destination", "id", "message", "result", "target"],
                item.EnumerateObject().Select(p => p.Name).Order());
            Assert.DoesNotContain("Private Partner", item.GetRawText());
            Assert.DoesNotContain("example.test", item.GetRawText());
            Assert.DoesNotContain(partner.Id.ToString(), item.GetRawText());
        });
        Assert.Empty(await Read(client, path + "?actor=Private"));
        Assert.Equal(items.Length, (await Read(client, path + "?actor=YOUR%20partner")).Length);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Portal(other.Customer.Id), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Admin + "?customerId=bad", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path + "?customerId=" + other.Customer.Id, Token)).StatusCode);
        Assert.Contains(await Read(await host.AddPartnerAsync(), Admin + "?customerId=" + customer.Id),
            item => item.GetProperty("actor").GetString() == partner.DisplayName);
    }

    [Fact]
    public async Task Activity_distinguishes_an_unfulfilled_approval_from_an_ordinary_rejection()
    {
        var (customer, client) = await host.AddCustomerAsync("Customer.LicenseManager");
        var rejected = Event(customer.Id, "licenses.commerce_action.rejected");
        var unfulfilled = Event(customer.Id, "licenses.commerce_action.rejected");
        unfulfilled.Detail = """{"couldNotComplete":true,"note":"private"}""";
        await Save(rejected, unfulfilled);
        var rows = await Read(client, Portal(customer.Id) + "?area=licenses");
        string? Message(AuditEvent audit) => rows.Single(r => r.GetProperty("id").GetGuid() == audit.Id).GetProperty("message").GetString();
        Assert.Equal("Rejected a request.", Message(rejected));
        Assert.Contains("could not complete an approved request", Message(unfulfilled));
        rows = await Read(await host.AddPartnerAsync(), Admin + "?area=licenses&customerId=" + customer.Id);
        Assert.Equal("Rejected a request.", Message(rejected));
        Assert.Equal("Could not complete an approved request.", Message(unfulfilled));
    }

    [Fact]
    public async Task Target_labels_and_display_names_cannot_cross_customer_or_home_tenant_boundaries()
    {
        var (customer, client) = await host.AddCustomerAsync("Customer.Admin");
        var other = await host.AddCustomerAsync();
        var staleUser = new User
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, HomeTenantId = Guid.NewGuid().ToString(),
            EntraOid = Guid.NewGuid().ToString(), DisplayName = "Hidden Person", Email = "private@example.test"
        };
        var upload = Event(customer.Id, "autopilot.batch.created", staleUser.Id);
        var wrongUpload = Event(customer.Id, "autopilot.batch.created", staleUser.Id);
        var request = Event(customer.Id, "licenses.commerce_action.created", staleUser.Id);
        var role = Event(customer.Id, "user.role.changed", staleUser.Id);
        role.TargetId = staleUser.Id;
        await host.UseDatabaseAsync(db =>
        {
            db.Users.Add(staleUser);
            db.AutopilotBatches.AddRange(
                new AutopilotBatch { Id = upload.TargetId!.Value, CustomerId = customer.Id, Total = 7, Filename = "private" },
                new AutopilotBatch { Id = wrongUpload.TargetId!.Value, CustomerId = other.Customer.Id, Total = 42 });
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                Id = request.TargetId!.Value, CustomerId = customer.Id, ActionType = "change_quantity",
                ConfirmationNote = "private", ProviderResponseRaw = Sensitive
            });
            return db.SaveChangesAsync(Token);
        });
        await Save(upload, wrongUpload, request, role);

        var rows = await Read(client, Portal(customer.Id));
        Assert.All(rows, item => Assert.Equal("Your partner", item.GetProperty("actor").GetString()));
        Assert.All(rows, item => Assert.DoesNotContain("Hidden Person", item.GetRawText()));
        var targets = rows.ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("target").GetString());
        Assert.Equal("7 devices", targets[upload.Id]);
        Assert.Equal("Seat change", targets[request.Id]);
        Assert.Null(targets[role.Id]);
        Assert.Null(targets[wrongUpload.Id]);
        Assert.Empty(await Read(client, Portal(customer.Id) + "?actor=hidden"));
    }

    [Fact]
    public async Task Search_uses_only_visible_labels_before_paging_and_every_live_transition_links_to_the_same_request()
    {
        var (customer, client) = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync();
        var id = Guid.NewGuid();
        var transitions = new[] { "created", "approved", "completed", "withdrawn", "rejected" };
        var rows = transitions.Select(phase => Event(customer.Id, "licenses.commerce_action." + phase)).ToArray();
        foreach (var row in rows) row.TargetId = id;
        var wrong = Event(other.Customer.Id, "licenses.commerce_action.approved");
        wrong.TargetId = id;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                Id = id, CustomerId = customer.Id, ActionType = "buy", RequestedQuantity = 4,
                Metadata = """{"productTitle":"Example suite","note":"private"}""",
                ConfirmationNote = "private", ProviderResponseRaw = Sensitive
            });
            return db.SaveChangesAsync(Token);
        });
        await Save([..rows, wrong, Event(customer.Id, "autopilot.move.requested", result: "requested")]);
        var path = Portal(customer.Id);
        var items = await Read(client, path + "?search=SUITE");
        Assert.Equal(rows.Length, items.Length);
        Assert.All(items, item =>
        {
            Assert.Equal(id, item.GetProperty("requestId").GetGuid());
            Assert.Equal("New licenses · Example suite · 4 seats", item.GetProperty("target").GetString());
        });
        Assert.Single(await Read(client, path + "?limit=1&search=suite"));
        Assert.Empty(await Read(client, path + "?search=private"));
        Assert.Empty(await Read(other.Client, Portal(other.Customer.Id) + "?search=suite"));
        Assert.Equal("requested", Assert.Single(await Read(client, path + "?result=requested")).GetProperty("result").GetString());
    }

    [Fact]
    public async Task A_module_that_is_off_hides_its_history_and_Azure_alone_shows_only_Azure_requests()
    {
        var (customer, client) = await host.AddCustomerAsync("Customer.LicenseManager", c => c.AllowedModules = ["azure"]);
        var closed = await host.AddCustomerAsync("Customer.Viewer", c => c.AllowedModules = []);
        LicenseCommerceAction Request(string type) => new()
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, ActionType = type, Status = "approved",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        var azure = Request("azure_subscription_create");
        var license = Request("buy");
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(azure, license);
            return db.SaveChangesAsync(Token);
        });
        var shown = Event(customer.Id, "licenses.commerce_action.approved");
        shown.TargetId = azure.Id;
        var hidden = Event(customer.Id, "licenses.commerce_action.approved");
        hidden.TargetId = license.Id;
        await Save(shown, hidden, Event(customer.Id, "licenses.sync.completed"), Event(customer.Id, "autopilot.batch.created"),
            Event(closed.Customer.Id, "licenses.sync.completed"), Event(closed.Customer.Id, "autopilot.batch.created"));

        var item = Assert.Single(await Read(client, Portal(customer.Id)));
        Assert.Equal(shown.Id, item.GetProperty("id").GetGuid());
        Assert.Empty(await Read(closed.Client, Portal(closed.Customer.Id)));
    }

    [Fact]
    public async Task Licenses_without_Azure_hide_deleted_and_marked_Azure_requests()
    {
        var (customer, client) = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["licenses", "azure"];
            c.DisabledModules = ["azure"];
        });
        LicenseCommerceAction Request(string? metadata) => new()
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, ActionType = "cancel", Status = "approved", Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        var marked = Request("""{"azureSubscription":true}""");
        var license = Request(null);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(marked, license);
            return db.SaveChangesAsync(Token);
        });
        AuditEvent For(Guid target, string phase, string? detail = null)
        {
            var item = Event(customer.Id, "licenses.commerce_action." + phase);
            item.TargetId = target;
            if (detail != null) item.Detail = detail;
            return item;
        }
        var deletedPlan = Guid.NewGuid();
        var deletedChange = Guid.NewGuid();
        var shown = For(license.Id, "approved");
        await Save(shown, For(marked.Id, "approved"),
            For(deletedPlan, "created", """{"ActionType":"azure_plan_create"}"""), For(deletedPlan, "approved"),
            For(deletedChange, "deleted", """{"ActionType":"cancel","AzureSubscription":true}"""), For(deletedChange, "approved"));

        Assert.Equal(shown.Id, Assert.Single(await Read(client, Portal(customer.Id))).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Target_search_excludes_disabled_Azure_and_unstructured_audit_fields()
    {
        var (customer, client) = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses"]);
        var azure = Event(customer.Id, "licenses.commerce_action.deleted");
        azure.TargetType = "license_commerce_action";
        azure.Detail = """{"ActionType":"azure_subscription_create","TargetAzureSubscriptionName":"Hidden subscription"}""";
        var license = Event(customer.Id, "licenses.commerce_action.deleted");
        license.TargetType = "license_commerce_action";
        license.Detail = """{"ActionType":"buy","metadata":{"ProductTitle":{"raw":"private"}},"TargetSkuId":"Example SKU"}""";
        await Save(azure, license);
        var path = Portal(customer.Id);
        Assert.Empty(await Read(client, path + "?search=Hidden"));
        Assert.Empty(await Read(client, path + "?search=private"));
        var shown = Assert.Single(await Read(client, path + "?search=SKU"));
        Assert.Equal("New licenses · Example SKU", shown.GetProperty("target").GetString());
        Assert.False(shown.TryGetProperty("requestId", out _));
    }

    [Fact]
    public async Task Azure_history_stays_after_its_request_was_deleted()
    {
        var customer = await host.AddCustomerAsync("Customer.LicenseManager", c =>
        {
            c.AllowedModules = ["azure"];
            c.LicensesCommerceMode = "approval_required";
            c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow;
        });
        var admin = await host.AddPartnerAsync();
        var requests = $"/api/v1/admin/customers/{customer.Customer.Id}/licenses/actions";
        async Task<Guid> CreateAndDelete(string path, object body)
        {
            var created = await admin.PostAsJsonAsync(path, body, Token);
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(Token));
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{requests}/{id}/decision", new { decision = "reject", note = "Test" }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{requests}/{id}", Token)).StatusCode);
            return id;
        }
        await CreateAndDelete(requests, new { actionType = "buy", targetSkuId = "SKU", requestedQuantity = 1, confirmationNote = "Test" });
        var azure = await CreateAndDelete(requests.Replace("/licenses/", "/azure/"),
            new { actionType = "azure_plan_create", confirmationNote = "Test" });
        // An existing Azure subscription is marked only in the metadata, and only the deleted event may be left.
        var marked = Event(customer.Customer.Id, "licenses.commerce_action.deleted");
        marked.Detail = """{"ActionType":"cancel","metadata":{"AzureSubscription":true}}""";
        var unmarked = Event(customer.Customer.Id, "licenses.commerce_action.deleted");
        unmarked.Detail = """{"ActionType":"cancel","metadata":{"AzureSubscription":false}}""";
        await Save(marked, unmarked);

        var expected = await host.UseDatabaseAsync(db => db.AuditEvents
            .Where(e => e.TargetId == azure || e.Id == marked.Id).Select(e => e.Id).ToListAsync(Token));
        Assert.Equal(4, expected.Count);
        var shown = await Read(customer.Client, Portal(customer.Customer.Id));
        Assert.Equal(expected.Order(), shown.Select(item => item.GetProperty("id").GetGuid()).Order());
        Assert.All(shown, item => Assert.False(item.TryGetProperty("requestId", out _)));
        Assert.Equal(3, (await Read(customer.Client, Portal(customer.Customer.Id) + "?search=Azure%20plan")).Length);
        Assert.Empty(await Read(customer.Client, Portal(customer.Customer.Id) + "?search=SKU"));
    }

    [Fact]
    public async Task Suspension_applies_to_the_next_page()
    {
        var (customer, client) = await host.AddCustomerAsync();
        await Save(Event(customer.Id, "user.updated"), Event(customer.Id, "user.updated"));
        var first = await client.GetFromJsonAsync<JsonElement>(Portal(customer.Id) + "?limit=1", Token);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Portal(customer.Id) + "?cursor=" + cursor, Token)).StatusCode);
    }

    [Fact]
    public async Task Partner_activity_includes_unknown_and_unscoped_events_but_credentials_need_exact_admin()
    {
        var (customer, _) = await host.AddCustomerAsync();
        var unknown = Event(customer.Id, "private.new_action", result: "private");
        var login = Event(Guid.Empty, "user.login.rejected", Guid.Empty, "failure");
        var secret = Event(null, "client_secret.success");
        var futureSecret = Event(null, "client_secret.future");
        var device = Event(null, "autopilot.batch.created");
        await Save(unknown, login, secret, futureSecret, device);
        var admin = await host.AddPartnerAsync();
        var scoped = Assert.Single(await Read(admin, Admin + "?customerId=" + customer.Id));
        Assert.Equal("An event was recorded.", scoped.GetProperty("message").GetString());
        Assert.Equal("unknown", scoped.GetProperty("result").GetString());
        Assert.Equal(customer.Name, scoped.GetProperty("customerName").GetString());
        var all = await Read(admin, Admin + "?limit=100");
        foreach (var item in new[] { secret, login, unknown })
            Assert.Contains(all, entry => entry.GetProperty("id").GetGuid() == item.Id);

        using var wrongCase = await host.AddPartnerAsync("partner.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongCase.GetAsync(Admin, Token)).StatusCode);
        using var devices = await host.AddPartnerAsync("Partner.DeviceOperator");
        var ids = (await Read(devices, Admin + "?limit=100")).Select(item => item.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(device.Id, ids);
        foreach (var item in new[] { login, unknown, secret, futureSecret })
            Assert.DoesNotContain(item.Id, ids);
        Assert.Empty(await Read(devices, Admin + "?area=settings"));
    }

    [Fact]
    public async Task Keyset_preserves_tied_timestamps_across_pages_while_newer_events_arrive()
    {
        var (customer, client) = await host.AddCustomerAsync();
        var start = DateTimeOffset.Parse("2026-02-01T04:05:06.123456Z");
        var events = Enumerable.Range(0, 123).Select(i =>
        {
            var row = Event(customer.Id, "user.updated");
            row.CreatedAt = start.AddSeconds(i / 60);
            return row;
        }).ToArray();
        await Save(events);
        var path = Portal(customer.Id);
        var ids = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await client.GetFromJsonAsync<JsonElement>(path + (cursor == null ? "" : $"?cursor={cursor}"), Token);
            var items = page.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(Math.Min(50, events.Length - ids.Count), items.Length);
            ids.AddRange(items.Select(item => item.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
            await Save(Event(customer.Id, "user.updated"));
        } while (cursor != null);
        Assert.Equal(events.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Select(e => e.Id), ids);
        Assert.Equal(100, (await Read(client, path + "?limit=100")).Length);
    }

    [Fact]
    public async Task Filters_combine_before_paging_and_dates_use_an_exclusive_end()
    {
        var (customer, client) = await host.AddCustomerAsync("Customer.Viewer");
        var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer.Id, Token));
        var first = Event(customer.Id, "licenses.sync.failed", user.Id, "failed");
        first.CreatedAt = DateTimeOffset.Parse("2026-03-01T00:00:00Z");
        var end = Event(customer.Id, "licenses.sync.failed", user.Id, "failure");
        end.CreatedAt = first.CreatedAt.AddDays(1);
        var system = Event(customer.Id, "licenses.sync.failed", result: "failure");
        system.CreatedAt = first.CreatedAt.AddHours(1);
        var skipped = Event(customer.Id, "licenses.sync.skipped", user.Id);
        skipped.CreatedAt = system.CreatedAt;
        var unrelated = Event(customer.Id, "autopilot.partner_center_sync.failed", user.Id, "failed");
        unrelated.CreatedAt = system.CreatedAt;
        await Save(first, end, system, skipped, unrelated);
        var path = Portal(customer.Id);
        var item = Assert.Single(await Read(client, path + "?limit=1&area=licenses&actor=test&result=failure&from=2026-03-01T00:00:00.000Z&to=2026-03-02T00:00:00Z"));
        Assert.Equal(first.Id, item.GetProperty("id").GetGuid());
        Assert.Equal(user.DisplayName, item.GetProperty("actor").GetString());
        Assert.Equal("failure", item.GetProperty("result").GetString());
        Assert.Single(await Read(client, path + "?result=skipped"));
        Assert.Single(await Read(client, path + "?actor=System"));
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("limit=x")]
    [InlineData("area=made-up")]
    [InlineData("area=users&area=devices")]
    [InlineData("actor=%20")]
    [InlineData("from=2026-02-31T00:00:00Z")]
    [InlineData("from=2026-02-01T00:00:00Z&to=2026-02-01T00:00:00Z")]
    [InlineData("to=yesterday")]
    [InlineData("result=private")]
    [InlineData("cursor=private")]
    [InlineData("cursor=9999999999999999999-00000000000000000000000000000000")]
    [InlineData("customerId=unknown")]
    [InlineData("unexpected=true")]
    public async Task Bad_filters_return_plain_errors(string query)
    {
        var client = await host.AddPartnerAsync();
        var response = await client.GetAsync(Admin + "?" + query, Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("INVALID_ACTIVITY_FILTER", error.GetProperty("code").GetString());
        Assert.DoesNotContain("private", error.GetProperty("message").GetString()!);
    }
}
