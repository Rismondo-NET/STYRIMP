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
        public string Create(Job job, IState state)
        {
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

    private WebApplicationFactory<Program> App(Recorder jobs, bool running = true) => host.Factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Hangfire:ServerEnabled"] = running ? "true" : "false" }));
        builder.ConfigureTestServices(services => services.AddSingleton<Hangfire.IBackgroundJobClient>(jobs));
    });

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
}
