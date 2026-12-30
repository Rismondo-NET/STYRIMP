using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

/// <summary>Setup queues the existing read-only syncs once after the first customer, and says what it knows.</summary>
public sealed class FirstCustomerSyncTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Recorder : Hangfire.IBackgroundJobClient
    {
        public List<string> Jobs { get; } = [];
        /// <summary>Queueing fails for this many more jobs, like a Hangfire store that is down.</summary>
        public int Failures;
        public string? Refused;
        public string Create(Job job, IState state)
        {
            if (job.Type.Name == Refused) throw new InvalidOperationException("The job store is unavailable.");
            if (Failures > 0) { Failures--; throw new InvalidOperationException("The job store is unavailable."); }
            lock (Jobs) Jobs.Add(job.Type.Name);
            return Guid.NewGuid().ToString();
        }
        public bool ChangeState(string jobId, IState state, string expectedState) => throw new InvalidOperationException();
    }

    private async Task Reset()
    {
        await host.UseDatabaseAsync(async db =>
        {
            await db.AuditEvents.ExecuteDeleteAsync(Token);
            await db.CustomerIdentities.ExecuteDeleteAsync(Token);
            await db.Users.Where(u => u.CustomerId != null).ExecuteDeleteAsync(Token);
            return await db.Customers.ExecuteDeleteAsync(Token);
        });
        host.PartnerCenter.Tenants.Clear();
    }

    private WebApplicationFactory<Program> App(Recorder jobs, bool running = true, Action<IServiceCollection>? more = null) => host.Factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Hangfire:ServerEnabled"] = running ? "true" : "false" }));
        builder.ConfigureTestServices(services => { services.AddSingleton<Hangfire.IBackgroundJobClient>(jobs); more?.Invoke(services); });
    });

    private Task Age(int minutes) => host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
        $"UPDATE audit_events SET created_at = created_at - interval '{minutes} minutes' WHERE action LIKE 'setup.first_sync.%'", Token));

    private Task<int> Events(string action) => host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.Action == action, Token));

    private async Task<HttpClient> Admin(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        return client;
    }

    private static string State(JsonElement first) => first.GetProperty("sync").GetProperty("state").GetString()!;
    private static string? Reason(JsonElement first) => first.GetProperty("sync").GetProperty("reason").GetString();

    private string Tenant()
    {
        var id = Guid.NewGuid().ToString();
        host.PartnerCenter.Tenants[id] = new PartnerCenterCustomerResult { IsCustomer = true, PartnerCenterId = "pc-" + id[..8] };
        return id;
    }

    private Task<int> Markers() => host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.Action == FirstCustomerSync.Marker, Token));

    private static async Task<JsonElement> Setup(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/setup", Token)).GetProperty("first");

    [Fact]
    public async Task The_first_customer_queues_the_device_read_once_and_later_customers_queue_nothing()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;

        var before = await Setup(client);
        Assert.True(before.GetProperty("jobsEnabled").GetBoolean());
        Assert.Equal("none", before.GetProperty("sync").GetProperty("state").GetString());

        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(["SyncScheduledAutopilotPartnerCenterDevicesJob"], jobs.Jobs);
        Assert.Equal(1, await Markers());
        var queued = (await Setup(client)).GetProperty("sync");
        Assert.Equal("queued", queued.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, queued.GetProperty("startedAt").ValueKind);

        var second = Tenant();
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "Second", tenantId = second }, Token)).EnsureSuccessStatusCode();
        // A double click on the same tenant is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/admin/customers", new { name = "Second", tenantId = second }, Token)).StatusCode);
        Assert.Single(jobs.Jobs);
        Assert.Equal(1, await Markers());
    }

    [Fact]
    public async Task Two_administrators_adding_customers_at_once_queue_the_reads_once()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var one = app.CreateClient();
        using var two = app.CreateClient();
        var admin = await host.AddPartnerAsync();
        one.DefaultRequestHeaders.Authorization = two.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;

        for (var round = 0; round < 5; round++)
        {
            await Reset();
            jobs.Jobs.Clear();
            var responses = await Task.WhenAll(
                one.PostAsJsonAsync("/api/admin/customers", new { name = "A", tenantId = Tenant() }, Token),
                two.PostAsJsonAsync("/api/admin/customers", new { name = "B", tenantId = Tenant() }, Token));
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(1, await Markers());
            Assert.Single(jobs.Jobs);
        }
    }

    [Fact]
    public async Task Licenses_are_queued_too_when_that_module_is_on_and_a_suspended_or_older_customer_is_not_the_first()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        var actor = Guid.NewGuid();
        async Task<FirstSyncStart> Start(Guid id)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<FirstCustomerSync>().StartAsync(id, actor, Token);
        }

        var older = (await host.AddCustomerAsync(configure: c => { c.CreatedAt = DateTimeOffset.UtcNow.AddYears(-1); c.AllowedModules = ["autopilot", "licenses"]; })).Customer;
        var suspended = (await host.AddCustomerAsync(configure: c => c.Status = "suspended")).Customer;
        // An installation that already had customers needs no first sync, and a suspended customer is never read by it.
        Assert.Equal(FirstSyncStart.NotFirstCustomer, await Start(suspended.Id));
        await host.UseDatabaseAsync(async db => await db.Customers.Where(c => c.Id != older.Id).ExecuteDeleteAsync(Token));
        Assert.Equal(FirstSyncStart.Started, await Start(older.Id));
        Assert.Equal(["SyncScheduledAutopilotPartnerCenterDevicesJob", "LicenseSyncJob"], jobs.Jobs);
        Assert.Equal(FirstSyncStart.AlreadyStarted, await Start(older.Id));
        Assert.Equal(2, jobs.Jobs.Count);

        await Reset();
        jobs.Jobs.Clear();
        var devicesOff = (await host.AddCustomerAsync(configure: c => { c.AutopilotPartnerCenterSyncEnabled = false; c.AllowedModules = ["autopilot"]; })).Customer;
        Assert.Equal(FirstSyncStart.NothingToSync, await Start(devicesOff.Id));
        Assert.Empty(jobs.Jobs);
        Assert.Equal(0, await Markers());
    }

    [Fact]
    public async Task Without_a_job_server_the_customer_is_added_and_nothing_is_recorded_or_queued()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs, running: false);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Empty(jobs.Jobs);
        Assert.Equal(0, await Markers());
        var first = await Setup(client);
        Assert.False(first.GetProperty("jobsEnabled").GetBoolean());
        Assert.Equal("none", first.GetProperty("sync").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Setup_reports_a_wait_a_failure_the_chosen_services_and_waiting_people_from_stored_evidence()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        var customer = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(Token));
        var first = await Setup(client);
        // Devices only, and nobody decided otherwise.
        Assert.False(first.GetProperty("modulesChosen").GetBoolean());
        Assert.Equal(0, first.GetProperty("pendingRequests").GetInt32());

        // Partner Center asked this process to wait.
        host.PartnerCenter.OnSubscriptions[customer.PartnerCenterId!] = () => throw new PartnerCenterApiException("private", "private", HttpStatusCode.TooManyRequests, "600");
        await host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(Token)).AllowedModules = ["autopilot", "licenses"];
            return await db.SaveChangesAsync(Token);
        });
        await app.Services.GetRequiredService<InventoryRefresh>().RunAsync(customer.Id, false, token: Token);
        var waiting = (await Setup(client)).GetProperty("sync");
        Assert.Equal("waiting", waiting.GetProperty("state").GetString());
        Assert.True(waiting.GetProperty("waitUntil").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.True((await Setup(client)).GetProperty("modulesChosen").GetBoolean());

        // A failed device read after the start, not followed by a successful one.
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new AuditEvent { CustomerId = customer.Id, Action = "autopilot.partner_center_sync.failed", Result = "failure", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) });
            var user = new User { Id = Guid.NewGuid(), EntraOid = Guid.NewGuid().ToString("D"), HomeTenantId = customer.TenantId, CustomerId = customer.Id, DisplayName = "Waiting person", Email = "person@example.test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Users.Add(user);
            db.CustomerIdentities.Add(new CustomerIdentity { Id = Guid.NewGuid(), CustomerId = customer.Id, UserId = user.Id, TenantId = Guid.Parse(customer.TenantId), ObjectId = Guid.Parse(user.EntraOid), Status = IdentityState.Pending });
            return db.SaveChangesAsync(Token);
        });
        // The wait is a property of this running process, so a restart shows the failure that is left.
        using var restarted = App(jobs);
        using var after = restarted.CreateClient();
        after.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
        var failed = await Setup(after);
        Assert.Equal("failed", failed.GetProperty("sync").GetProperty("state").GetString());
        Assert.Equal(1, failed.GetProperty("pendingRequests").GetInt32());
    }

    [Fact]
    public async Task Only_an_exact_partner_administrator_reads_setup()
    {
        var jobs = new Recorder();
        using var app = App(jobs);
        foreach (var role in new[] { "Partner.DeviceOperator", "Customer.Admin" })
        {
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync(role)).DefaultRequestHeaders.Authorization;
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/setup", Token)).StatusCode);
        }
    }

    [Fact]
    public async Task A_failed_enqueue_is_recorded_as_not_queued_at_once_and_is_never_repeated()
    {
        await Reset();
        var jobs = new Recorder { Failures = 1 };
        using var app = App(jobs);
        using var client = await Admin(app);
        // The customer is saved and the add succeeds although the job store refuses the job.
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(1, await host.UseDatabaseAsync(d => d.Customers.CountAsync(Token)));
        Assert.Equal(1, await Markers());
        Assert.Equal(0, await Events(FirstCustomerSync.Queued));
        Assert.Equal(1, await Events(FirstCustomerSync.NotQueued));
        Assert.Empty(jobs.Jobs);
        // The page does not wait a minute and never says "queued" for a refused job. Its text is true without any waiting.
        var failed = await Setup(client);
        Assert.Equal(["failed", "not-queued"], [State(failed), Reason(failed)]);
        // The outcome event says that it failed and carries no exception text.
        var outcome = await host.UseDatabaseAsync(d => d.AuditEvents.SingleAsync(e => e.Action == FirstCustomerSync.NotQueued, Token));
        Assert.Equal("failure", outcome.Result);
        Assert.DoesNotContain("unavailable", outcome.Detail ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", outcome.Detail ?? "");

        // Not repeated, however old the marker gets and however it is asked.
        await Age(10);
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.Equal(FirstSyncStart.AlreadyStarted, await scope.ServiceProvider.GetRequiredService<FirstCustomerSync>().StartAsync(Guid.NewGuid(), Guid.NewGuid(), Token));
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "Second", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Empty(jobs.Jobs);
        Assert.Equal(1, await Markers());
        Assert.Equal(1, await Events(FirstCustomerSync.NotQueued));
        Assert.Equal(["failed", "not-queued"], [State(await Setup(client)), Reason(await Setup(client))]);
    }

    [Theory]
    [InlineData("LicenseSyncJob", "SyncScheduledAutopilotPartnerCenterDevicesJob", true)]
    [InlineData("SyncScheduledAutopilotPartnerCenterDevicesJob", "LicenseSyncJob", false)]
    public async Task One_refused_job_does_not_stop_the_other_and_the_outcome_names_what_was_queued(string refused, string queued, bool devices)
    {
        await Reset();
        var jobs = new Recorder { Refused = refused };
        using var app = App(jobs);
        using var client = await Admin(app);
        var customer = (await host.AddCustomerAsync(configure: c => c.AllowedModules = ["autopilot", "licenses"])).Customer;
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.Equal(FirstSyncStart.Unavailable, await scope.ServiceProvider.GetRequiredService<FirstCustomerSync>().StartAsync(customer.Id, Guid.NewGuid(), Token));
        Assert.Equal([queued], jobs.Jobs);
        Assert.Equal(0, await Events(FirstCustomerSync.Queued));
        var outcome = await host.UseDatabaseAsync(d => d.AuditEvents.SingleAsync(e => e.Action == FirstCustomerSync.NotQueued, Token));
        using var detail = JsonDocument.Parse(outcome.Detail!);
        Assert.Equal(devices, detail.RootElement.GetProperty("devices").GetBoolean());
        Assert.Equal(!devices, detail.RootElement.GetProperty("licenses").GetBoolean());
        Assert.Equal(["failed", "not-queued"], [State(await Setup(client)), Reason(await Setup(client))]);
    }

    [Fact]
    public async Task Two_administrators_adding_customers_after_a_failed_enqueue_queue_and_record_nothing_twice()
    {
        await Reset();
        var jobs = new Recorder { Failures = 1 };
        using var app = App(jobs);
        using var one = await Admin(app);
        using var two = await Admin(app);
        (await one.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Empty(jobs.Jobs);
        // Long after the old grace minute, two adds at once. Neither may start a read again.
        for (var round = 0; round < 5; round++)
        {
            await Age(10);
            var responses = await Task.WhenAll(
                one.PostAsJsonAsync("/api/admin/customers", new { name = "A" + round, tenantId = Tenant() }, Token),
                two.PostAsJsonAsync("/api/admin/customers", new { name = "B" + round, tenantId = Tenant() }, Token));
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        }
        Assert.Empty(jobs.Jobs);
        Assert.Equal(1, await Markers());
        Assert.Equal(1, await Events(FirstCustomerSync.NotQueued));
        Assert.Equal(0, await Events(FirstCustomerSync.Queued));
        Assert.Equal(["failed", "not-queued"], [State(await Setup(one)), Reason(await Setup(one))]);
    }

    [Fact]
    public async Task Two_administrators_adding_the_first_customers_at_once_record_one_failure_when_the_enqueue_fails()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var one = await Admin(app);
        using var two = await Admin(app);
        for (var round = 0; round < 5; round++)
        {
            await Reset();
            jobs.Failures = 1;
            var responses = await Task.WhenAll(
                one.PostAsJsonAsync("/api/admin/customers", new { name = "A", tenantId = Tenant() }, Token),
                two.PostAsJsonAsync("/api/admin/customers", new { name = "B", tenantId = Tenant() }, Token));
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Empty(jobs.Jobs);
            Assert.Equal(1, await Markers());
            Assert.Equal(1, await Events(FirstCustomerSync.NotQueued));
            Assert.Equal(0, await Events(FirstCustomerSync.Queued));
        }
    }

    [Fact]
    public async Task A_marker_without_an_outcome_is_queued_for_a_minute_and_then_unconfirmed()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        // The process stopped between the marker and the outcome event: only the marker is left.
        await host.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.Action == FirstCustomerSync.Queued).ExecuteDeleteAsync(Token));
        Assert.Equal("queued", State(await Setup(client)));
        await Age(2);
        var unconfirmed = await Setup(client);
        Assert.Equal(["stalled", "unconfirmed"], [State(unconfirmed), Reason(unconfirmed)]);
        // Not repeated either.
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "Second", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Single(jobs.Jobs);
    }

    [Fact]
    public async Task The_late_limit_counts_from_the_queued_event_and_not_from_the_marker()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        // The marker is old, the jobs were queued just now.
        await host.UseDatabaseAsync(d => d.Database.ExecuteSqlRawAsync(
            $"UPDATE audit_events SET created_at = created_at - interval '40 minutes' WHERE action = '{FirstCustomerSync.Marker}'", Token));
        Assert.Equal("queued", State(await Setup(client)));
        // Thirty-one minutes after the queued event it is late.
        await host.UseDatabaseAsync(d => d.Database.ExecuteSqlRawAsync(
            $"UPDATE audit_events SET created_at = created_at - interval '31 minutes' WHERE action = '{FirstCustomerSync.Queued}'", Token));
        var late = await Setup(client);
        Assert.Equal(["stalled", "late"], [State(late), Reason(late)]);
    }

    [Fact]
    public async Task A_failed_marker_commit_queues_nothing_and_still_saves_the_customer()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        await host.UseDatabaseAsync(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE audit_events ADD CONSTRAINT reject_first_sync CHECK (action <> 'setup.first_sync.started') NOT VALID", Token));
        try
        {
            (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
            Assert.Equal(1, await host.UseDatabaseAsync(d => d.Customers.CountAsync(Token)));
            Assert.Equal(0, await Markers());
            // No marker, so no job exists that setup could not explain.
            Assert.Empty(jobs.Jobs);
            Assert.Equal("none", State(await Setup(client)));
        }
        finally { await host.UseDatabaseAsync(d => d.Database.ExecuteSqlRawAsync("ALTER TABLE audit_events DROP CONSTRAINT reject_first_sync", Token)); }
    }

    [Fact]
    public async Task Adding_a_customer_succeeds_even_when_the_first_sync_cannot_be_resolved()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs, more: services => services.AddScoped<FirstCustomerSync>(_ => throw new InvalidOperationException("Not available.")));
        using var client = await Admin(app);
        var response = await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(d => d.Customers.CountAsync(Token)));
        Assert.Empty(jobs.Jobs);
    }

    [Fact]
    public async Task Another_customers_success_never_makes_the_first_customers_read_look_finished()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        var first = await host.UseDatabaseAsync(d => d.Customers.SingleAsync(Token));
        await host.UseDatabaseAsync(async d =>
        {
            d.AuditEvents.Add(new AuditEvent { CustomerId = first.Id, Action = "autopilot.partner_center_sync.failed", Result = "failure", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) });
            return await d.SaveChangesAsync(Token);
        });
        var other = (await host.AddCustomerAsync(configure: c => { c.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1); c.AllowedModules = ["autopilot"]; })).Customer;
        await host.UseDatabaseAsync(async d =>
        {
            d.AuditEvents.Add(new AuditEvent { CustomerId = other.Id, Action = "autopilot.partner_center_sync.completed", Result = "success", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(2) });
            return await d.SaveChangesAsync(Token);
        });
        var all = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/setup", Token);
        // The installation-wide rule that closes the checklist is satisfied by the other customer ...
        Assert.True(all.GetProperty("synced").GetBoolean());
        // ... but the first read is judged by its own customer.
        Assert.Equal("failed", State(all.GetProperty("first")));
        Assert.Equal(first.Id, all.GetProperty("first").GetProperty("sync").GetProperty("customerId").GetGuid());
        // The answer names that customer, and counts the active ones of the whole installation, so a page that shows another one can still say both.
        Assert.Equal("First", all.GetProperty("first").GetProperty("sync").GetProperty("customerName").GetString());
        Assert.Equal(2, all.GetProperty("first").GetProperty("activeCustomers").GetInt32());
        await host.UseDatabaseAsync(d => d.Customers.Where(c => c.Id == other.Id).ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(1, (await Setup(client)).GetProperty("activeCustomers").GetInt32());
        await host.UseDatabaseAsync(async d =>
        {
            d.AuditEvents.Add(new AuditEvent { CustomerId = first.Id, Action = "autopilot.partner_center_sync.completed", Result = "success", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(3) });
            return await d.SaveChangesAsync(Token);
        });
        Assert.Equal("done", State(await Setup(client)));
    }

    [Fact]
    public async Task Queued_ends_when_jobs_go_off_nothing_is_on_or_no_result_comes()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        Assert.Equal("queued", State(await Setup(client)));

        // Jobs were switched off after it was queued: it will not run, and setup says so.
        using var off = App(jobs, running: false);
        using var offClient = off.CreateClient();
        offClient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
        var stopped = await Setup(offClient);
        Assert.Equal(["stalled", "jobs-off"], [State(stopped), Reason(stopped)]);
        Assert.False(stopped.GetProperty("jobsEnabled").GetBoolean());

        // No result 30 minutes after it was queued.
        await Age(31);
        var late = await Setup(client);
        Assert.Equal(["stalled", "late"], [State(late), Reason(late)]);

        // The only sync that was queued is switched off.
        await host.UseDatabaseAsync(async d =>
        {
            (await d.Customers.SingleAsync(Token)).AutopilotPartnerCenterSyncEnabled = false;
            return await d.SaveChangesAsync(Token);
        });
        var none = await Setup(client);
        Assert.Equal(["stalled", "nothing-on"], [State(none), Reason(none)]);

        // A suspended customer is not read. Setup names no sync for it and goes on with an active one.
        await host.UseDatabaseAsync(d => d.Customers.ExecuteUpdateAsync(c => c.SetProperty(x => x.Status, "suspended"), Token));
        Assert.Equal("none", State(await Setup(client)));
    }

    [Fact]
    public void The_audit_scans_are_skipped_only_when_every_required_step_is_known_to_be_done()
    {
        Assert.False(SetupRoutes.IsOpen(true, true, true, true, false));
        Assert.False(SetupRoutes.IsOpen(true, true, true, true, null));
        Assert.True(SetupRoutes.IsOpen(true, true, true, true, true));
        foreach (var index in Enumerable.Range(0, 4))
            foreach (bool? value in new bool?[] { false, null })
            {
                var steps = new bool?[] { true, true, true, true };
                steps[index] = value;
                Assert.True(SetupRoutes.IsOpen(steps[0], steps[1], steps[2], steps[3], false));
            }
    }

    [Fact]
    public async Task A_page_that_names_the_customer_it_added_reads_the_first_sync_of_that_installation()
    {
        await Reset();
        var jobs = new Recorder();
        using var app = App(jobs);
        using var client = await Admin(app);
        (await client.PostAsJsonAsync("/api/admin/customers", new { name = "First", tenantId = Tenant() }, Token)).EnsureSuccessStatusCode();
        var customer = await host.UseDatabaseAsync(d => d.Customers.SingleAsync(Token));
        await host.UseDatabaseAsync(async d =>
        {
            d.AuditEvents.Add(new AuditEvent { CustomerId = customer.Id, Action = "autopilot.partner_center_sync.completed", Result = "success", CreatedAt = DateTimeOffset.UtcNow });
            return await d.SaveChangesAsync(Token);
        });
        var named = await client.GetFromJsonAsync<JsonElement>($"/api/v1/admin/setup?sync={customer.Id}", Token);
        Assert.Equal("done", State(named.GetProperty("first")));
    }
}
