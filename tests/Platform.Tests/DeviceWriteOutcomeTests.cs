using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed class DeviceWriteOutcomeTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>, IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly MoveProvider provider = (MoveProvider)DispatchProxy.Create<IPartnerCenterAdapter, MoveProvider>();
    private readonly List<Guid> queue = [];
    private WebApplicationFactory<Program>? factory;

    private async Task<(SignedInCustomer Customer, HttpClient Partner, string Root)> StartAsync(string[] modules, string status)
    {
        var customer = await host.AddCustomerAsync(configure: c => { c.AllowedModules = modules; c.Status = status; });
        provider.Customer = customer.Customer.PartnerCenterId;
        provider.BeforeDelete = _ => Task.CompletedTask;
        factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton((IPartnerCenterAdapter)provider);
            services.AddSingleton<IObjectStorageService, Storage>();
            services.AddSingleton<DeviceOperationClock, Clock>();
            services.AddSingleton(new DeviceOperationQueue(true, id => { queue.Add(id); return "job"; }));
        }));
        factory.Services.GetRequiredService<IConfiguration>()[DeviceProviderWrites.SettingName] = "true";
        var partner = factory.CreateClient();
        partner.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        return (customer, partner, $"/api/v1/admin/customers/{customer.Customer.Id}/devices/autopilot");
    }

    private static object Group(params string[] serials) => new
    {
        deviceGroupId = "B",
        devices = serials.Select(s => new { serialNumber = s, manufacturer = "OEM", model = "Model" })
    };

    [Theory]
    [InlineData("active", "autopilot")]
    [InlineData("active", "licenses")]
    [InlineData("suspended", "autopilot")]
    public async Task An_accepted_partner_upload_is_checked_or_refused_before_the_write(string status, string module)
    {
        var (customer, partner, root) = await StartAsync([module], status);
        provider.IsUpload = true;
        var response = await partner.PostAsJsonAsync(root + "/device-groups", Group("One", "Two"), Token);
        if (status != "active" || module != "autopilot")
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("Autopilot is unavailable for this customer.", await response.Content.ReadAsStringAsync(Token));
            Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(partner, root)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await RemoveAsync(partner, root)).StatusCode);
            partner.DefaultRequestHeaders.Authorization = customer.Client.DefaultRequestHeaders.Authorization;
            var customerRoot = root.Replace("/admin/", "/");
            Assert.Equal(HttpStatusCode.Forbidden, (await partner.PostAsJsonAsync(customerRoot + "/device-groups", Group("One"), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(partner, customerRoot)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await RemoveAsync(partner, customerRoot)).StatusCode);
            Assert.Equal(0, provider.InventoryReads);
            Assert.Empty(queue);
            return;
        }
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = Assert.Single(queue);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        await using (var scope = factory!.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<DeviceOperationJob>().RunAsync(id, Token);
        var rows = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == id).OrderBy(d => d.Serial).ToArrayAsync(Token));
        Assert.True(provider.Polls > 0 && rows[0].ImportStatus == "success",
            $"status reads: {provider.Polls}, results: {string.Join(" | ", rows.Select(r => $"{r.Serial}={r.ImportStatus} ({r.UserErrorReason})"))}");
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string root, string group = "B")
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Device Serial Number,Manufacturer name,Device model\nOne,OEM,Model\n"), "file", "devices.csv" }
        };
        return await client.PostAsync($"{root}/device-groups/{group}/devices/upload", form, Token);
    }

    private static async Task<HttpResponseMessage> RemoveAsync(HttpClient client, string root)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, root + "/device-groups/A/devices")
        {
            Content = JsonContent.Create(new { deviceIds = new[] { "2", "1", "3" } })
        };
        return await client.SendAsync(request, Token);
    }

    [Theory]
    [InlineData("delete-timeout-applied", "success,unconfirmed,not_attempted", 2)]
    [InlineData("delete-408", "success,unconfirmed,not_attempted", 2)]
    [InlineData("delete-exception", "success,not_attempted,not_attempted", 1)]
    [InlineData("delete-limit", "success,success,failed", 3)]
    [InlineData("delete-refused", "failed,failed,failed", 3)]
    [InlineData("delete-slow", "success,success,not_attempted", 2)]
    [InlineData("delete-stuck", "success,unconfirmed,not_attempted", 1)]
    public async Task Removal_reports_and_audits_each_device(string failure, string statuses, int attempts)
    {
        var (customer, partner, root) = await StartAsync(["autopilot"], "active");
        provider.Failure = failure;
        if (failure == "delete-exception")
            provider.BeforeDelete = id => id == "1" ? throw new Platform.Core.Services.ClientSecretException("private", "raw-private") : Task.CompletedTask;
        if (failure == "delete-slow")
        {
            var clock = factory!.Services.GetRequiredService<DeviceOperationClock>();
            provider.BeforeDelete = id => id == "1" ? clock.DelayAsync(TimeSpan.FromMinutes(31), Token) : Task.CompletedTask;
        }
        if (failure == "delete-stuck")
        {
            // Waiting for a token can hang without any request timeout.
            ((Clock)factory!.Services.GetRequiredService<DeviceOperationClock>()).Limit = TimeSpan.FromSeconds(1);
            provider.BeforeDelete = id => id == "1" ? Task.Delay(Timeout.Infinite, provider.DeleteToken) : Task.CompletedTask;
        }
        var response = await RemoveAsync(partner, root);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var results = body.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(["2", "1", "3"], results.Select(r => r.GetProperty("deviceId").GetString()));
        Assert.Equal(statuses.Split(','), results.Select(r => r.GetProperty("status").GetString()));
        Assert.Equal(attempts, provider.Writes.Count);
        // A closed browser does not cancel a removal, only the deadline does.
        Assert.Equal(((Clock)factory!.Services.GetRequiredService<DeviceOperationClock>()).Issued, provider.DeleteToken);
        Assert.DoesNotContain("raw-private", body.GetRawText());
        if (failure == "delete-limit") Assert.Equal(245, body.GetProperty("retryAfterSeconds").GetInt32());
        var operation = body.GetProperty("operationId").GetGuid();
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == operation && e.Result == "requested", Token)));
        var detail = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == customer.Customer.Id &&
            e.Action == "autopilot.partner_center.devices.removed" && e.Result != "requested").Select(e => e.Detail).SingleAsync(Token));
        Assert.DoesNotContain("raw-private", detail);
        foreach (var status in statuses.Split(',')) Assert.Contains(status, detail);
    }

    [Theory]
    [InlineData("add-408", false)]
    [InlineData("add-timeout", false)]
    [InlineData("add-server-error", false)]
    [InlineData("add-timeout", true)]
    [InlineData("add-server-error", true)]
    [InlineData("token", false)]
    [InlineData("throttle", false)]
    public async Task Registration_distinguishes_unknown_refused_and_unsent_writes(string failure, bool existing)
    {
        var (customer, partner, root) = await StartAsync(["autopilot"], "active");
        provider.Failure = failure;
        provider.ExistingTarget = existing;
        if (failure is "token" or "throttle") provider.Unsent["add"] = 1;
        provider.TokenFailure = failure == "token";
        var response = existing ? await UploadAsync(partner, root) :
            await partner.PostAsJsonAsync(root + "/device-groups", Group("One"), Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.Equal(["add"], provider.Writes);
        Assert.Empty(queue);
        Assert.Equal(failure == "throttle" ? HttpStatusCode.TooManyRequests : HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("raw-private", body);
        var batch = await host.UseDatabaseAsync(db => db.AutopilotBatches.SingleAsync(b => b.CustomerId == customer.Customer.Id, Token));
        var row = await host.UseDatabaseAsync(db => db.AutopilotDevices.SingleAsync(d => d.BatchId == batch.Id, Token));
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == batch.Id && e.Result == "failure", Token)));
        var operations = await partner.GetFromJsonAsync<JsonElement>(root + "/operations", Token);
        Assert.Equal(batch.Id, Assert.Single(operations.GetProperty("items").EnumerateArray()).GetProperty("operationId").GetGuid());
        var detail = await partner.GetFromJsonAsync<JsonElement>(root + "/operations/" + batch.Id, Token);
        var unknown = failure is "add-408" or "add-timeout" or "add-server-error";
        Assert.Equal(unknown ? "unconfirmed" : "failed", detail.GetProperty("results")[0].GetProperty("status").GetString());
        if (unknown)
        {
            Assert.Equal(DeviceOperations.Unknown, row.UserErrorReason);
            Assert.Contains(DeviceOperations.Unknown, body);
        }
        else if (failure == "token") Assert.Contains("not sent", row.UserErrorReason);
        else Assert.Equal("245", response.Headers.RetryAfter?.ToString());
    }

    [Fact]
    public async Task A_crash_at_dispatch_leaves_a_visible_checkpoint_without_a_retry_job()
    {
        var (_, partner, root) = await StartAsync(["autopilot"], "active");
        provider.Crash = "before-add";
        var response = await partner.PostAsJsonAsync(root + "/device-groups", Group("One"), Token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var operations = await partner.GetFromJsonAsync<JsonElement>(root + "/operations", Token);
        var id = Assert.Single(operations.GetProperty("items").EnumerateArray()).GetProperty("operationId").GetGuid();
        var detail = await partner.GetFromJsonAsync<JsonElement>(root + "/operations/" + id, Token);
        Assert.Equal("unconfirmed", detail.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Empty(queue);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == id && e.Result == "requested", Token)));
    }

    [Fact]
    public async Task A_suspension_after_the_preflight_leaves_a_failed_batch()
    {
        var (customer, partner, root) = await StartAsync(["autopilot"], "active");
        provider.BeforeInventory = read => read < 2 ? Task.CompletedTask : host.UseDatabaseAsync(db => db.Customers
            .Where(c => c.Id == customer.Customer.Id).ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        var response = await UploadAsync(partner, root, "A");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(provider.Writes);
        var batch = await host.UseDatabaseAsync(db => db.AutopilotBatches.SingleAsync(b => b.CustomerId == customer.Customer.Id, Token));
        Assert.Equal("failed", batch.Status);
        var row = await host.UseDatabaseAsync(db => db.AutopilotDevices.SingleAsync(d => d.BatchId == batch.Id, Token));
        Assert.Equal("Autopilot is unavailable for this customer.", row.UserErrorReason);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.TargetId == batch.Id && e.Result == "failure", Token)));
    }

    [Theory]
    [InlineData("create", "inventory-token")]
    [InlineData("upload", "inventory-limit")]
    [InlineData("remove", "inventory-secret")]
    [InlineData("create", "inventory-limit")]
    [InlineData("upload", "inventory-limit-unnamed")]
    [InlineData("create", "inventory-limit-unnamed")]
    public async Task Inventory_failure_is_definitely_unsent(string command, string failure)
    {
        var (customer, partner, root) = await StartAsync(["autopilot"], "active");
        provider.Failure = failure;
        var response = command switch
        {
            "remove" => await RemoveAsync(partner, root),
            "upload" => await UploadAsync(partner, root),
            _ => await partner.PostAsJsonAsync(root + "/device-groups", Group("One"), Token)
        };
        Assert.Empty(provider.Writes);
        var limited = failure.StartsWith("inventory-limit", StringComparison.Ordinal);
        Assert.Equal(limited ? HttpStatusCode.TooManyRequests : HttpStatusCode.BadGateway, response.StatusCode);
        if (limited) Assert.Equal(failure == "inventory-limit" ? "245" : "60", response.Headers.RetryAfter?.ToString());
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error");
        Assert.Equal(limited ? "PARTNER_CENTER_NOT_SENT" : "PARTNER_CENTER_AUTHORIZATION_FAILED", error.GetProperty("code").GetString());
        Assert.Contains("not sent", error.GetProperty("message").GetString());
        Assert.DoesNotContain("private", error.GetRawText());
        if (command != "create") return;
        var batch = await host.UseDatabaseAsync(db => db.AutopilotBatches.SingleAsync(b => b.CustomerId == customer.Customer.Id, Token));
        Assert.Equal("failed", batch.Status);
        var row = await host.UseDatabaseAsync(db => db.AutopilotDevices.SingleAsync(d => d.BatchId == batch.Id, Token));
        Assert.Contains("not sent", row.UserErrorReason);
    }

    public async ValueTask DisposeAsync()
    {
        if (factory != null) await factory.DisposeAsync();
    }

    private sealed class Clock : DeviceOperationClock
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public TimeSpan? Limit { get; set; }
        public CancellationToken Issued { get; private set; }
        public override DateTimeOffset Now => now;
        public override CancellationTokenSource Deadline(TimeSpan time)
        {
            Assert.Equal(TimeSpan.FromMinutes(20), time);
            var source = new CancellationTokenSource(Limit ?? time);
            Issued = source.Token;
            return source;
        }
        public override Task DelayAsync(TimeSpan delay, CancellationToken token) { now += delay; return Task.CompletedTask; }
    }

    private sealed class Storage : IObjectStorageService
    {
        public Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default) => throw new FileNotFoundException();
    }
}
