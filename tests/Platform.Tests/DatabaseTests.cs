using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class DatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Customers_cannot_reach_any_route_of_another_customer()
    {
        var own = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync();
        var routes = host.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/').StartsWith("api/v1/customers/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(routes);

        foreach (var route in routes)
        {
            var path = string.Join('/', route.RoutePattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
            {
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal => literal.Content,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternParameterPart { Name: "customerId" } => other.Customer.Id.ToString(),
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternParameterPart { ParameterPolicies.Count: > 0 } => Guid.NewGuid().ToString(),
                _ => "value"
            }))));
            foreach (var method in route.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods)
            {
                // Query values satisfy the catalogue routes; the scope check runs before any handler.
                using var request = new HttpRequestMessage(new HttpMethod(method), $"/{path}?country=AT&targetView=OnlineServices");
                if (method != "GET") request.Content = JsonContent.Create(new { });
                using var response = await own.Client.SendAsync(request, Token);
                var body = await response.Content.ReadAsStringAsync(Token);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden && body.Contains("You do not have access to this customer."), $"{method} /{path}: {(int)response.StatusCode} {body}");
            }
        }
    }

    [Theory]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Customer.Viewer")]
    public async Task Customers_cannot_reach_partner_console_routes(string role)
    {
        var customer = await host.AddCustomerAsync(role);

        foreach (var path in new[] { "/api/admin/customers", $"/api/admin/customers/{customer.Customer.Id}", "/api/v1/admin/licenses/export", $"/api/v1/admin/customers/{customer.Customer.Id}/devices/autopilot/capabilities" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(path, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Suspended_customers_and_disabled_modules_are_refused()
    {
        var suspended = await host.AddCustomerAsync(configure: customer => customer.Status = "suspended");
        var withoutLicenses = await host.AddCustomerAsync(configure: customer => customer.AllowedModules = ["autopilot"]);

        Assert.Equal(HttpStatusCode.Forbidden, (await suspended.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutLicenses.Client.GetAsync(Licenses(withoutLicenses, "subscriptions"), Token)).StatusCode);
    }

    [Fact]
    public async Task Unknown_users_are_not_let_in_without_a_user_record()
    {
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new(HeaderAuthentication.SchemeName, $"{Guid.NewGuid()};{Guid.NewGuid()};Customer.Viewer");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/me", Token)).StatusCode);
    }

    [Fact]
    public async Task A_licence_request_is_recorded_with_its_audit_event_and_without_a_provider_call()
    {
        var customer = await host.AddCustomerAsync();
        var response = await customer.Client.PostAsJsonAsync(Licenses(customer, "actions"), new { actionType = "BUY", targetOfferId = "offer", requestedQuantity = 5 }, Token);
        var action = await response.Content.ReadFromJsonAsync<JsonElement>(Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pending_approval", action.GetProperty("status").GetString());
        Assert.False(action.GetProperty("providerWriteAttempted").GetBoolean());
        var id = action.GetProperty("id").GetGuid();
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(item => item.TargetId == id && item.Action == "licenses.commerce_action.created", Token)));
        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == customer.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task View_only_is_enforced_by_the_server()
    {
        var customer = await host.AddCustomerAsync(configure: entity => entity.LicensesCommerceMode = "view_only");

        var capabilities = await customer.Client.GetFromJsonAsync<JsonElement>(Licenses(customer, "capabilities"), Token);
        var response = await customer.Client.PostAsJsonAsync(Licenses(customer, "actions"), new { actionType = "buy", targetOfferId = "offer", requestedQuantity = 5 }, Token);

        Assert.False(capabilities.GetProperty("canManageActions").GetBoolean());
        var partnerResponse = await (await host.AddPartnerAsync()).PostAsJsonAsync($"/api/v1/admin/customers/{customer.Customer.Id}/licenses/actions", new { actionType = "buy", targetOfferId = "offer", requestedQuantity = 5 }, Token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, partnerResponse.StatusCode);
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(item => item.CustomerId == customer.Customer.Id, Token)));
    }

    [Fact]
    public async Task A_request_cannot_name_another_customers_subscription()
    {
        var owner = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync();
        await AddSubscriptionAsync(owner, "owned-subscription", 10);
        var request = new { actionType = "cancel", partnerCenterSubscriptionId = "owned-subscription" };

        Assert.Equal(HttpStatusCode.BadRequest, (await other.Client.PostAsJsonAsync(Licenses(other, "actions"), request, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.Client.PostAsJsonAsync(Licenses(owner, "actions"), request, Token)).StatusCode);
    }

    [Fact]
    public async Task Creating_a_customer_needs_partner_center_confirmation()
    {
        var partner = await host.AddPartnerAsync();
        var confirmed = Guid.NewGuid();
        var unavailable = Guid.NewGuid();
        host.PartnerCenter.Tenants[confirmed.ToString("D")] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-customer" };
        host.PartnerCenter.Tenants[unavailable.ToString("D")] = new PartnerCenterCustomerResult { IsTransientError = true, ProviderErrorRaw = "raw provider text" };

        Assert.Equal(HttpStatusCode.OK, (await Create(confirmed.ToString("B").ToUpperInvariant())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(confirmed.ToString())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(Guid.NewGuid().ToString())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Create("contoso.example")).StatusCode);
        var failure = await Create(unavailable.ToString());
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.DoesNotContain("raw provider text", await failure.Content.ReadAsStringAsync(Token));

        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.TenantId == confirmed.ToString("D"), Token));
        Assert.Equal("pc-customer", stored.PartnerCenterId);
        Assert.NotNull(stored.PcLastVerifiedAt);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(item => item.TargetId == stored.Id && item.Action == "customer.created", Token)));

        Task<HttpResponseMessage> Create(string tenantId) => partner.PostAsJsonAsync("/api/admin/customers", new { name = "New customer", tenantId }, Token);
    }

    [Fact]
    public async Task Device_moves_and_group_renames_are_turned_off()
    {
        var customer = await host.AddCustomerAsync();
        var partner = await host.AddPartnerAsync();

        foreach (var (client, root) in new[] { (customer.Client, "/api/v1/customers"), (partner, "/api/v1/admin/customers") })
        {
            var autopilot = $"{root}/{customer.Customer.Id}/devices/autopilot";
            var capabilities = await client.GetFromJsonAsync<JsonElement>($"{autopilot}/capabilities", Token);
            Assert.False(capabilities.GetProperty("canMoveDevicesBetweenGroups").GetBoolean());
            Assert.False(capabilities.GetProperty("canRenameDeviceGroup").GetBoolean());

            await AssertDisabled(client.PostAsJsonAsync($"{autopilot}/devices/move", new { sourceDeviceGroupId = "A", targetDeviceGroupId = "B", deviceIds = new[] { "1" } }, Token));
            await AssertDisabled(client.PostAsJsonAsync($"{autopilot}/device-groups/A/rename", new { newDeviceGroupId = "B" }, Token));
        }

        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == customer.Customer.PartnerCenterId);

        host.PartnerCenter.Batches[customer.Customer.PartnerCenterId] = new() { Id = "A", Name = "A" };
        var preflight = await customer.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{customer.Customer.Id}/devices/autopilot/device-groups/A/rename-preflight", Token);
        Assert.False(preflight.GetProperty("canRename").GetBoolean());
        Assert.Contains("turned off", preflight.GetProperty("blockingMessage").GetString());

        static async Task AssertDisabled(Task<HttpResponseMessage> send)
        {
            using var response = await send;
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("DEVICE_TRANSFER_DISABLED", await response.Content.ReadAsStringAsync(Token));
        }
    }

    [Fact]
    public async Task Device_changes_are_refused_by_default_before_Partner_Center_is_called()
    {
        var customer = await host.AddCustomerAsync(role: "Customer.DeviceOperator");
        var partner = await host.AddPartnerAsync();

        foreach (var (client, autopilot) in new[]
        {
            (customer.Client, $"/api/v1/customers/{customer.Customer.Id}/devices/autopilot"),
            (partner, $"/api/v1/admin/customers/{customer.Customer.Id}/devices/autopilot")
        })
        {
            var capabilities = await client.GetFromJsonAsync<JsonElement>($"{autopilot}/capabilities", Token);
            foreach (var name in new[] { "canUploadToExistingDeviceGroup", "canCreateDeviceGroup", "canRemoveDevices" })
            {
                Assert.False(capabilities.GetProperty(name).GetBoolean());
            }

            Assert.True(capabilities.GetProperty("canReadDevices").GetBoolean());

            await AssertRefused(client.PostAsync($"{autopilot}/device-groups/A/devices/upload", Csv(), Token));
            await AssertRefused(client.PostAsync($"{autopilot}/device-groups", Csv(), Token));
            await AssertRefused(client.PostAsJsonAsync($"{autopilot}/device-groups", new { deviceGroupId = "A", devices = new[] { new { serialNumber = "S1", manufacturer = "Example", model = "One" } } }, Token));
            await AssertRefused(client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"{autopilot}/device-groups/A/devices") { Content = JsonContent.Create(new { deviceIds = new[] { "1" } }) }, Token));

            // Refused before the body is read: broken bodies get the same answer.
            await AssertRefused(client.PostAsync($"{autopilot}/device-groups/A/devices/upload", new StringContent(""), Token));
            await AssertRefused(client.PostAsync($"{autopilot}/device-groups", new StringContent("{", System.Text.Encoding.UTF8, "application/json"), Token));
        }

        Assert.False(await host.UseDatabaseAsync(database => database.AutopilotBatches.AnyAsync(batch => batch.CustomerId == customer.Customer.Id, Token)));
        Assert.False(Directory.Exists(Path.Combine(Environment.GetEnvironmentVariable("STORAGE_ROOT")!, "uploads", customer.Customer.Id.ToString())));

        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == customer.Customer.PartnerCenterId);

        static MultipartFormDataContent Csv() => new()
        {
            { new StringContent("A"), "deviceGroupId" },
            { new StringContent("Device Serial Number,Manufacturer name,Device model\nS1,Example,One\n"), "file", "devices.csv" }
        };

        static async Task AssertRefused(Task<HttpResponseMessage> send)
        {
            using var response = await send;
            var body = await response.Content.ReadAsStringAsync(Token);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, body);
            Assert.Contains("DEVICE_CHANGES_DISABLED", body);
        }
    }

    [Fact]
    public async Task The_scheduled_device_sync_skips_customers_without_the_autopilot_module()
    {
        var entitled = await host.AddCustomerAsync();
        var licensesOnly = await host.AddCustomerAsync(configure: customer => customer.AllowedModules = ["licenses"]);

        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAutopilotPartnerCenterSyncService>().SyncScheduledCustomersAsync(Token);

        Assert.Contains(host.PartnerCenter.Calls, call => call.CustomerId == entitled.Customer.PartnerCenterId);
        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == licensesOnly.Customer.PartnerCenterId);
    }

    [Fact]
    public async Task A_change_is_not_stored_when_its_audit_event_cannot_be_written()
    {
        var partner = await host.AddPartnerAsync();
        // The scheduled sync covers every customer, and this one stays without audit events.
        var customer = await host.AddCustomerAsync(configure: customer => customer.AutopilotPartnerCenterSyncEnabled = false);
        await AddSubscriptionAsync(customer, "kept", 10);
        host.PartnerCenter.Subscriptions[customer.Customer.PartnerCenterId] = [];
        await host.RejectAuditEventsAsync(customer.Customer.Id);
        var admin = $"/api/admin/customers/{customer.Customer.Id}";

        HttpResponseMessage[] responses =
        [
            await customer.Client.PostAsJsonAsync(Licenses(customer, "actions"), new { actionType = "buy", targetOfferId = "offer", requestedQuantity = 5 }, Token),
            await partner.PostAsync($"{admin}/suspend", null, Token),
            await partner.PatchAsJsonAsync($"{admin}/modules", new { allowedModules = new[] { "licenses" } }, Token),
            await partner.PostAsync($"/api/v1/admin/customers/{customer.Customer.Id}/licenses/sync/run", null, Token)
        ];

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode));
        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.Id == customer.Customer.Id, Token));
        Assert.Equal("active", stored.Status);
        Assert.Equal(["autopilot", "licenses"], stored.AllowedModules);
        Assert.Null(stored.LicensesLastSyncStatus);
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(item => item.CustomerId == customer.Customer.Id, Token)));
        Assert.Equal("active", (await host.UseDatabaseAsync(db => db.LicenseSubscriptions.SingleAsync(item => item.CustomerId == customer.Customer.Id, Token))).Status);
    }

    [Fact]
    public async Task Access_changes_apply_to_the_next_request()
    {
        var partner = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync();
        var admin = $"/api/admin/customers/{customer.Customer.Id}";

        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync(Licenses(customer, "subscriptions"), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await partner.PatchAsJsonAsync($"{admin}/modules", new { allowedModules = new[] { "autopilot" } }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Licenses(customer, "subscriptions"), Token)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await partner.PostAsync($"{admin}/suspend", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
    }

    [Fact]
    public async Task Reactivation_waits_for_a_running_suspension_and_audits_only_real_changes()
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        var admin = await host.AddPartnerAsync();
        var path = $"/api/v1/admin/customers/{id}/reactivate";
        (await admin.PostAsync(path, null, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Customers.Where(c => c.Id == id).ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token);
            var pending = admin.PostAsync(path, null, Token);
            await Task.Delay(500, Token);
            Assert.False(pending.IsCompleted);
            await tx.CommitAsync(Token);
            (await pending).EnsureSuccessStatusCode();
            return true;
        });
        Assert.Equal("active", await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id).Select(c => c.Status).SingleAsync(Token)));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == id && e.Action == "customer.reactivated", Token)));
    }

    [Fact]
    public async Task Customer_access_requires_exact_admin_and_an_unknown_role_is_not_viewer()
    {
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.Id;
        var path = $"/api/admin/customers/{id}";
        var activate = $"/api/v1/admin/customers/{id}/reactivate";
        var admin = await host.AddPartnerAsync();
        foreach (var other in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync(path + "/suspend", null, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync(activate, null, Token)).StatusCode);
        }
        (await admin.PostAsync(path + "/suspend", null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        var detail = await admin.GetFromJsonAsync<CustomerDetail>(path, Token);
        Assert.Equal("suspended", detail!.Customer.Status);
        Assert.Empty(Assert.Single(detail.Users).Role);
        Assert.Contains((await admin.GetFromJsonAsync<CustomerListItem[]>("/api/admin/customers", Token))!,
            c => c.Id == id && c.Status == "suspended");
        (await admin.PostAsync(activate, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == id &&
            (e.Action == "customer.suspended" || e.Action == "customer.reactivated") && e.UserId != null, Token)));
    }

    [Fact]
    public async Task Empty_device_sync_survives_a_later_failure_in_both_customer_views()
    {
        var (customer, _) = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var path = $"/api/admin/customers/{customer.Id}";
        (await admin.PostAsync(path + "/autopilot-partner-center-sync/run", null, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            await new AuditService(db).WriteAsync(customer.Id, null, "autopilot.partner_center_sync.failed", "customer",
                customer.Id, "failed", new { }, Token);
            return 0;
        });
        var detail = (await admin.GetFromJsonAsync<CustomerDetail>(path, Token))!.Customer;
        var list = (await admin.GetFromJsonAsync<CustomerListItem[]>("/api/admin/customers", Token))!.Single(c => c.Id == customer.Id);
        Assert.Equal(0, list.AutopilotPartnerCenterDeviceCount);
        Assert.NotNull(list.AutopilotPartnerCenterLastSyncedAt);
        Assert.True(list.AutopilotPartnerCenterLastFailedAt > list.AutopilotPartnerCenterLastSyncedAt);
        Assert.Equal(list.AutopilotPartnerCenterLastSyncedAt, detail.AutopilotPartnerCenterLastSyncedAt);
        Assert.Equal(list.AutopilotPartnerCenterLastFailedAt, detail.AutopilotPartnerCenterLastFailedAt);
    }

    [Fact]
    public async Task Verifying_a_tenant_returns_only_the_suggested_name_and_does_not_create_it()
    {
        var tenant = Guid.NewGuid().ToString();
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "local",
            Name = "Suggested name", Domain = "private.example", ProviderErrorRaw = "private" };
        const string verify = "/api/v1/admin/customers/verify";
        var admin = await host.AddPartnerAsync();
        var deviceOperator = await host.AddPartnerAsync("Partner.DeviceOperator");
        Assert.Equal(HttpStatusCode.Forbidden, (await deviceOperator.PostAsJsonAsync(verify, new { tenantId = tenant }, Token)).StatusCode);
        var response = await admin.PostAsJsonAsync(verify, new { tenantId = tenant }, Token);
        Assert.Equal("Suggested name", Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(Token)).EnumerateObject()).Value.GetString());
        Assert.False(await host.UseDatabaseAsync(db => db.Customers.AnyAsync(c => c.TenantId == tenant, Token)));
        var created = await admin.PostAsJsonAsync("/api/admin/customers", new { tenantId = tenant, name = "Edited name", azureBilling = true }, Token);
        var item = await created.Content.ReadFromJsonAsync<CustomerListItem>(Token);
        Assert.Equal("Edited name", item!.Name);
        Assert.Equal(["autopilot", "azure-costs"], item.AllowedModules);
    }

    [Fact]
    public async Task A_first_sign_in_creates_one_user_and_one_customer_even_in_parallel()
    {
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-new", Name = "New customer" };
        var client = host.CreateClient(Guid.NewGuid().ToString("D"), tenant, "Customer.Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/me", Token)).StatusCode);

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.PostAsync(SignIn, null, Token)));

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/me", Token)).StatusCode);
        var customer = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.TenantId == tenant, Token));
        Assert.Equal("approval_required", customer.LicensesCommerceMode);
        Assert.Equal(["autopilot"], customer.AllowedModules);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Users.CountAsync(item => item.HomeTenantId == tenant, Token)));
        Assert.Equal(["customer.created", "user.provisioned"], await host.UseDatabaseAsync(db => db.AuditEvents.Where(item => item.CustomerId == customer.Id).Select(item => item.Action).OrderBy(item => item).ToListAsync(Token)));
    }

    [Theory]
    [InlineData("suspended", "B", "suspended")]
    [InlineData("suspended", "D", "suspended")]
    [InlineData("active", "B", null)]
    public async Task A_sign_in_finds_a_customer_stored_in_an_older_notation(string status, string format, string? refusal)
    {
        var tenant = Guid.NewGuid();
        var known = await host.AddCustomerAsync(configure: customer => { customer.TenantId = tenant.ToString(format).ToUpperInvariant(); customer.Status = status; });
        host.PartnerCenter.Tenants[tenant.ToString("D")] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-other" };
        var client = host.CreateClient(Guid.NewGuid().ToString("D"), tenant.ToString("D"), "Customer.Viewer");

        var answer = await client.PostAsync(SignIn, null, Token);

        Assert.Equal(refusal is null ? HttpStatusCode.OK : HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Contains(refusal ?? known.Customer.Id.ToString("D"), await answer.Content.ReadAsStringAsync(Token));
        Assert.Equal(answer.StatusCode, (await client.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.Customers.CountAsync(item => item.TenantId == tenant.ToString("D"), Token)));
        Assert.Equal(refusal is null ? 1 : 0, await host.UseDatabaseAsync(db => db.Users.CountAsync(item => item.HomeTenantId == tenant.ToString("D"), Token)));
    }

    [Theory]
    [InlineData(false, false, HttpStatusCode.Forbidden)]
    [InlineData(false, true, HttpStatusCode.InternalServerError)]
    [InlineData(true, false, HttpStatusCode.InternalServerError)]
    public async Task An_unconfirmed_organisation_gets_no_record(bool confirmedWithoutId, bool transient, HttpStatusCode expected)
    {
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = confirmedWithoutId, IsTransientError = transient, ProviderErrorRaw = "raw provider text" };

        var answer = await host.CreateClient(Guid.NewGuid().ToString("D"), tenant, "Customer.Viewer").PostAsync(SignIn, null, Token);

        Assert.Equal(expected, answer.StatusCode);
        Assert.DoesNotContain("raw provider text", await answer.Content.ReadAsStringAsync(Token));
        Assert.DoesNotContain(host.Logs, line => line.Contains("raw provider text"));
        Assert.Contains(host.Logs, line => line.Contains(tenant));
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.Customers.CountAsync(item => item.TenantId == tenant, Token)));
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.Users.CountAsync(item => item.HomeTenantId == tenant, Token)));
    }

    [Fact]
    public async Task The_daily_check_at_sign_in_is_audited_once()
    {
        var customer = await host.AddCustomerAsync(configure: customer => customer.PcLastVerifiedAt = DateTimeOffset.UtcNow.AddDays(-2));
        host.PartnerCenter.Tenants[customer.Customer.TenantId] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = customer.Customer.PartnerCenterId, Name = "Renamed" };

        Assert.Equal(HttpStatusCode.OK, (await customer.Client.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.PostAsync(SignIn, null, Token)).StatusCode);

        Assert.Equal("Renamed", (await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.Id == customer.Customer.Id, Token))).Name);
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(item => item.CustomerId == customer.Customer.Id && item.Action == "customer.verified", Token));
        using var detail = JsonDocument.Parse(audit.Detail!);
        Assert.True(detail.RootElement.GetProperty("nameChanged").GetBoolean());
        Assert.False(detail.RootElement.GetProperty("partnerCenterIdChanged").GetBoolean());
    }

    [Fact]
    public async Task A_first_sign_in_without_its_audit_event_stores_nothing()
    {
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-audit" };
        var client = host.CreateClient(Guid.NewGuid().ToString("D"), tenant, "Customer.Viewer");

        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE audit_events ADD CONSTRAINT reject_provisioned CHECK (action <> 'user.provisioned') NOT VALID", Token));
        try
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsync(SignIn, null, Token)).StatusCode);
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE audit_events DROP CONSTRAINT reject_provisioned", Token));
        }

        Assert.Equal(0, await host.UseDatabaseAsync(db => db.Customers.CountAsync(item => item.TenantId == tenant, Token)));
        Assert.Equal(0, await host.UseDatabaseAsync(db => db.Users.CountAsync(item => item.HomeTenantId == tenant, Token)));
    }

    [Fact]
    public async Task A_new_customer_from_the_console_needs_approval_for_orders()
    {
        var tenant = Guid.NewGuid().ToString("D");
        host.PartnerCenter.Tenants[tenant] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-default" };

        Assert.True((await (await host.AddPartnerAsync()).PostAsJsonAsync("/api/admin/customers", new { name = "Default", tenantId = tenant }, Token)).IsSuccessStatusCode);

        Assert.Equal("approval_required", (await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.TenantId == tenant, Token))).LicensesCommerceMode);
    }

    [Fact]
    public async Task A_suspension_and_its_audit_event_are_stored_together_or_not_at_all()
    {
        var customer = await host.AddCustomerAsync();
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);

        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<CustomerAdminService>(scope.ServiceProvider,
            new AuditThatFailsAfterCommit(scope.ServiceProvider.GetRequiredService<IAuditService>()));
        await Assert.ThrowsAsync<TimeoutException>(() => service.SuspendCustomerAsync(customer.Customer.Id, new AuthenticatedUserContext(), Token));

        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        Task<int> Events() => host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e =>
            e.CustomerId == customer.Customer.Id && e.Action == "customer.suspended", Token));
        Assert.Equal(0, await Events());

        await scope.ServiceProvider.GetRequiredService<ICustomerAdminService>()
            .SuspendCustomerAsync(customer.Customer.Id, new AuthenticatedUserContext(), Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync("/api/v1/me", Token)).StatusCode);
        Assert.Equal(1, await Events());
    }

    [Theory]
    [InlineData("B")]
    [InlineData("D")]
    public async Task A_tenant_stored_in_an_older_notation_is_not_added_twice(string format)
    {
        var tenant = Guid.NewGuid();
        await host.AddCustomerAsync(configure: customer => customer.TenantId = tenant.ToString(format).ToUpperInvariant());
        host.PartnerCenter.Tenants[tenant.ToString("D")] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-customer" };

        var response = await (await host.AddPartnerAsync()).PostAsJsonAsync("/api/admin/customers", new { name = "Same tenant", tenantId = tenant }, Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("already exists", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task A_license_sync_marks_missing_subscriptions_and_records_failures()
    {
        var partner = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync();
        await AddSubscriptionAsync(customer, "kept", 10);
        await AddSubscriptionAsync(customer, "gone", 22);
        host.PartnerCenter.Subscriptions[customer.Customer.PartnerCenterId] = [new PartnerCenterSubscriptionResult { Id = "KEPT", Status = "active", Quantity = 12, RawPayload = "{}" }];
        var sync = $"/api/v1/admin/customers/{customer.Customer.Id}/licenses/sync/run";

        var answer = await (await partner.PostAsync(sync, null, Token)).Content.ReadFromJsonAsync<CustomerLicenseSubscriptionsSummary>(Token);
        Assert.Equal(("synced", 1), (answer!.Outcome, answer.TotalSubscriptions));
        var rows = await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(item => item.CustomerId == customer.Customer.Id).ToDictionaryAsync(item => item.PartnerCenterSubscriptionId, Token));
        Assert.Equal(("active", 12), (rows["kept"].Status, rows["kept"].Quantity));
        Assert.Equal("not_returned", rows["gone"].Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.PostAsJsonAsync(Licenses(customer, "actions"), new { actionType = "cancel", partnerCenterSubscriptionId = "gone" }, Token)).StatusCode);

        host.PartnerCenter.Subscriptions.Remove(customer.Customer.PartnerCenterId);
        Assert.Equal(HttpStatusCode.BadGateway, (await partner.PostAsync(sync, null, Token)).StatusCode);
        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.Id == customer.Customer.Id, Token));
        Assert.Equal("failed", stored.LicensesLastSyncStatus);
        Assert.DoesNotContain("raw provider text", stored.LicensesLastSyncError);
        Assert.True(stored.LicensesLastSyncAttemptAt > stored.LicensesLastSyncSuccessAt);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(item => item.CustomerId == customer.Customer.Id && item.Action == "licenses.sync.failed", Token)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_license_sync_never_replaces_a_newer_one(bool olderFails)
    {
        var partner = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync();
        var id = customer.Customer.PartnerCenterId;
        var sync = $"/api/v1/admin/customers/{customer.Customer.Id}/licenses/sync/run";
        host.PartnerCenter.Subscriptions[id] = [new PartnerCenterSubscriptionResult { Id = "new", Status = "active", Quantity = 5, RawPayload = "{}" }];
        host.PartnerCenter.OnSubscriptions[id] = async () =>
        {
            Assert.Equal(HttpStatusCode.OK, (await partner.PostAsync(sync, null, Token)).StatusCode);
            return olderFails ? throw new PartnerCenterApiException("Partner Center request failed.", null) : [];
        };

        var older = await partner.PostAsync(sync, null, Token);

        Assert.Equal(olderFails ? HttpStatusCode.BadGateway : HttpStatusCode.OK, older.StatusCode);
        Assert.Equal("active", (await host.UseDatabaseAsync(db => db.LicenseSubscriptions.SingleAsync(item => item.CustomerId == customer.Customer.Id, Token))).Status);
        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.Id == customer.Customer.Id, Token));
        Assert.Equal("success", stored.LicensesLastSyncStatus);
        Assert.Equal(stored.LicensesLastSyncSuccessAt, stored.LicensesLastSyncAttemptAt);
        if (!olderFails)
        {
            Assert.Equal("superseded", (await older.Content.ReadFromJsonAsync<CustomerLicenseSubscriptionsSummary>(Token))!.Outcome);
            Assert.Contains("new", await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == customer.Customer.Id).Select(s => s.Rows).SingleAsync(Token)));
        }
    }

    [Theory]
    [InlineData(1, "superseded")]
    [InlineData(-1, "synced")]
    public async Task Manual_sync_works_with_auto_sync_off_and_respects_newer_results(int hours, string expected)
    {
        var customer = await host.AddCustomerAsync(configure: customer =>
        {
            customer.LicensesSyncEnabled = false;
            customer.LicensesLastSyncAttemptAt = customer.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddHours(hours);
            customer.LicensesLastSyncStatus = "success";
        });

        host.PartnerCenter.Subscriptions[customer.Customer.PartnerCenterId] = [];
        var answer = await (await (await host.AddPartnerAsync()).PostAsync($"/api/v1/admin/customers/{customer.Customer.Id}/licenses/sync/run", null, Token)).Content.ReadFromJsonAsync<CustomerLicenseSubscriptionsSummary>(Token);

        Assert.Equal(expected, answer!.Outcome);
        var stored = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(item => item.Id == customer.Customer.Id, Token));
        Assert.False(stored.LicensesSyncEnabled);
        Assert.Equal("success", stored.LicensesLastSyncStatus);
    }

    [Fact]
    public async Task The_scheduled_device_sync_continues_after_a_failure_and_rechecks_access()
    {
        var prefix = Guid.NewGuid().ToString("N");
        var failing = await host.AddCustomerAsync(configure: customer => customer.Name = $"0{prefix}-1");
        var withdrawn = await host.AddCustomerAsync(configure: customer => customer.Name = $"0{prefix}-2");
        var last = await host.AddCustomerAsync(configure: customer => customer.Name = $"0{prefix}-3");
        host.PartnerCenter.OnDeviceBatches[failing.Customer.PartnerCenterId] = async () =>
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(item => item.Id == withdrawn.Customer.Id).ExecuteUpdateAsync(set => set.SetProperty(item => item.AllowedModules, new[] { "licenses" }), Token));
            throw new HttpRequestException("network");
        };

        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAutopilotPartnerCenterSyncService>().SyncScheduledCustomersAsync(Token);

        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == withdrawn.Customer.PartnerCenterId);
        Assert.Contains(host.PartnerCenter.Calls, call => call.CustomerId == last.Customer.PartnerCenterId);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(item => item.CustomerId == failing.Customer.Id && item.Action == "autopilot.partner_center_sync.failed", Token)));
    }

    private Task<int> AddSubscriptionAsync(SignedInCustomer customer, string id, int quantity) => host.UseDatabaseAsync(db =>
    {
        db.LicenseSubscriptions.Add(new LicenseSubscription
        {
            Id = Guid.NewGuid(), CustomerId = customer.Customer.Id, PartnerCenterSubscriptionId = id, Quantity = quantity, Status = "active", RawPayload = "{}",
            LastSeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        return db.SaveChangesAsync(Token);
    });

    private sealed class AuditThatFailsAfterCommit(IAuditService inner) : IAuditService
    {
        public async Task WriteAsync(Guid? customerId, Guid? userId, string action, string targetType, Guid? targetId, string result, object detail, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(customerId, userId, action, targetType, targetId, result, detail, cancellationToken);
            throw new TimeoutException();
        }
    }

    private const string SignIn = "/api/auth/sync-login";

    private static string Licenses(SignedInCustomer customer, string resource) => $"/api/v1/customers/{customer.Customer.Id}/licenses/{resource}";
}
