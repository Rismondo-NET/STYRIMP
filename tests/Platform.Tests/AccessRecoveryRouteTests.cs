using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class AccessRecoveryRouteTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private const string Path = "/api/v1/admin/access-recovery";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private Task<bool> Run(string action) => host.UseDatabaseAsync(db => db.Access.RunAsync(action, token: Token));
    private static async Task<AccessReview> Read(HttpClient client)
    {
        var response = await client.GetAsync(Path, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AccessReview>(Token))!;
    }
    private static Task<HttpResponseMessage> Post(HttpClient client, AccessReview review, string action = "open-all",
        params string[] fingerprints) => client.PostAsJsonAsync($"{Path}/{action}",
            new RecoveryConfirmation(review.Revision, fingerprints.Length == 0 && action == "open-all"
                ? review.Customers.Select(c => c.Fingerprint).ToArray() : fingerprints), Token);

    private static async Task Conflict(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.Contains(code, body);
        Assert.DoesNotContain("--customer", body);
    }

    [Fact]
    public async Task General_pause_on_empty_database_can_be_lifted_once_with_applied_record()
    {
        var admin = await host.AddPartnerAsync();
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        Assert.True(review.RecordApplied);
        Assert.True((await admin.GetFromJsonAsync<Dictionary<string, bool>>(Path + "/status", Token))!["accessPaused"]);
        Assert.Empty(review.Customers);
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, review)).StatusCode);
        await Conflict(await Post(admin, review), "NOT_PAUSED");
        Assert.False((await admin.GetFromJsonAsync<Dictionary<string, bool>>(Path + "/status", Token))!["accessPaused"]);
        Assert.Equal("none", (await Read(admin)).State);
    }

    [Fact]
    public async Task Confirmation_is_bound_to_customer_action_and_revision()
    {
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        await host.AddLegacyCustomerAsync();
        Assert.True(await Run("stage"));
        var staged = await Read(admin);
        await Conflict(await Post(admin, staged, "check", staged.Customers[0].Fingerprint), "REVIEW_CHANGED");
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, staged, "check")).StatusCode);
        var review = await Read(admin);
        var a = review.Customers[0];
        var b = review.Customers[1];
        await Conflict(await Post(admin, review, $"open/{b.TenantId}", a.Fingerprint), "REVIEW_CHANGED");
        await Conflict(await Post(admin, review, "open-all", a.Fingerprint, a.Fingerprint), "REVIEW_CHANGED");
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, review, $"open/{a.TenantId}", a.Fingerprint)).StatusCode);
        await Conflict(await Post(admin, review, $"open/{a.TenantId}", a.Fingerprint), "REVIEW_CHANGED");
        Assert.Equal(b.Id, Assert.Single((await Read(admin)).Customers).Id);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e =>
            e.Action == "access.opened" && e.CustomerId == a.Id && e.UserId != null, Token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Foreign_or_newer_record_requires_a_check_before_opening(bool foreign)
    {
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        await host.UseDatabaseAsync(db => foreign
            ? db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Installation, Guid.NewGuid()), Token)
            : db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Counter, x => x.Counter - 1), Token));
        var review = await Read(admin);
        Assert.True(review.NeedsCheck);
        await Conflict(await Post(admin, review), "REVIEW_CHANGED");
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, review, "check")).StatusCode);
        var current = await Read(admin);
        Assert.Equal(!foreign, current.RecordApplied);
        if (foreign) await Conflict(await Post(admin, current), "RECORD_NOT_APPLIED");
        else Assert.Equal(HttpStatusCode.OK, (await Post(admin, current)).StatusCode);
    }

    [Fact]
    public async Task Staff_suspension_invalidates_a_review()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddLegacyCustomerAsync()).Customer;
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        (await admin.PostAsync($"/api/admin/customers/{customer.Id}/suspend", null, Token)).EnsureSuccessStatusCode();
        await Conflict(await Post(admin, review), "REVIEW_CHANGED");
        Assert.Equal("suspended", Assert.Single((await Read(admin)).Customers).Status);
    }

    [Fact]
    public async Task Only_exact_administrators_see_or_change_recovery()
    {
        var admin = await host.AddPartnerAsync();
        var clients = new List<HttpClient>();
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.BillingReader", "Customer.LicenseManager" })
            clients.Add((await host.AddLegacyCustomerAsync(role)).Client);
        clients.Add(await host.AddPartnerAsync("partner.admin"));
        var devices = await host.AddPartnerAsync("Partner.DeviceOperator");
        clients.Add(devices);
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        foreach (var client in clients)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path + "/status", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, review)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, review, "check")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, review, $"open/{review.Customers[0].TenantId}", review.Customers[0].Fingerprint)).StatusCode);
        }
        Assert.DoesNotContain("accessPaused", await devices.GetStringAsync("/api/v1/admin/attention", Token));
        Assert.Contains("accessPaused", await admin.GetStringAsync("/api/v1/admin/attention", Token));
    }

    [Fact]
    public async Task Explicit_check_then_complete_review_preserves_restrictions_and_records_actor()
    {
        var admin = await host.AddPartnerAsync();
        var a = (await host.AddLegacyCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        await host.AddLegacyCustomerAsync(configure: c => c.Status = "suspended");
        var actor = await host.UseDatabaseAsync(async db =>
        {
            var id = await db.Users.Where(u => u.CustomerId == null).Select(u => u.Id).SingleAsync(Token);
            var service = new CustomerIdentityService(db, new AuditService(db), db.Access);
            var person = await service.RequestAsync(new(Guid.Parse(a.TenantId), Guid.NewGuid(), null, null), Token);
            Assert.True(await service.ChangeAsync(a.Id, person!.Id, id, IdentityState.Pending, IdentityChange.Approve, "Customer.Admin", token: Token));
            Assert.True(await service.ChangeAsync(a.Id, person.Id, id, IdentityState.Approved, IdentityChange.Revoke, token: Token));
            return id;
        });
        Assert.True(await Run("stage"));
        var staged = await Read(admin);
        Assert.True(staged.NeedsCheck);
        Assert.False(staged.RecordApplied);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, staged)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, staged, "check")).StatusCode);
        var review = await Read(admin);
        Assert.True(review.RecordApplied);
        Assert.Single(review.Customers.Single(c => c.Id == a.Id).People);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, review, "open-all", review.Customers[0].Fingerprint)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, review)).StatusCode);
        Assert.Equal("none", (await Read(admin)).State);
        Assert.DoesNotContain("accessPaused", await admin.GetStringAsync("/api/v1/admin/attention", Token));
        await host.UseDatabaseAsync(async db =>
        {
            Assert.True(await db.Customers.AnyAsync(c => c.Status == "suspended" && !c.PortalSignInEnabled, Token));
            Assert.True(await db.CustomerIdentities.AnyAsync(i => i.Status == IdentityState.Revoked, Token));
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "access.opened" && e.UserId == actor, Token));
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "access.checked" && e.UserId == actor, Token));
            return true;
        });
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unmatched")]
    public async Task Only_individual_recovery_when_evidence_is_incomplete(string problem)
    {
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        await host.AddLegacyCustomerAsync();
        if (problem == "missing") File.Delete(System.IO.Path.Combine(host.AccessDirectory, "current.json"));
        Assert.True(await Run("pause"));
        if (problem == "unmatched") await host.UseDatabaseAsync(db => db.AccessStates.ExecuteUpdateAsync(
            s => s.SetProperty(x => x.Unmatched, new[] { "Unresolved person" }), Token));
        var review = await Read(admin);
        await Conflict(await Post(admin, review), problem == "missing" ? "RECORD_NOT_APPLIED" : "UNMATCHED_ENTRIES");
        var first = review.Customers.First();
        var response = await Post(admin, review, $"open/{first.TenantId}", first.Fingerprint);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(first.Id, Assert.Single((await Read(admin)).Customers).Id);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("counter")]
    [InlineData("guest")]
    [InlineData("restriction")]
    [InlineData("added")]
    [InlineData("record")]
    public async Task Changed_evidence_invalidates_the_whole_review(string change)
    {
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        if (change == "added") await host.AddLegacyCustomerAsync();
        if (change == "record") File.Delete(System.IO.Path.Combine(host.AccessDirectory, "current.json"));
        await host.UseDatabaseAsync(async db =>
        {
            if (change == "name") await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, "Changed"), Token);
            if (change == "counter") await db.AccessStates.ExecuteUpdateAsync(s => s.SetProperty(c => c.Counter, c => c.Counter + 1), Token);
            if (change == "guest") await db.Users.Where(u => u.CustomerId != null).ExecuteUpdateAsync(s => s.SetProperty(u => u.EntraOid, Guid.NewGuid().ToString()), Token);
            if (change == "restriction") await db.Customers.ExecuteUpdateAsync(s => s.SetProperty(c => c.DisabledModules, new[] { "licenses" }), Token);
            return true;
        });
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, review)).StatusCode);
        Assert.Equal(change == "added" ? 2 : 1, (await Read(admin)).Customers.Length);
    }

    [Fact]
    public async Task Concurrent_confirmations_open_once()
    {
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        var responses = await Task.WhenAll(Post(admin, review), Post(admin, review));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Unwritable_record_reports_saved_but_waiting()
    {
        if (OperatingSystem.IsWindows()) return;
        var admin = await host.AddPartnerAsync();
        await host.AddLegacyCustomerAsync();
        Assert.True(await Run("pause"));
        var review = await Read(admin);
        var mode = File.GetUnixFileMode(host.AccessDirectory);
        File.SetUnixFileMode(host.AccessDirectory, UnixFileMode.UserExecute | UnixFileMode.UserRead);
        try
        {
            var response = await Post(admin, review);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("ACCESS_WRITE_FAILED", await response.Content.ReadAsStringAsync(Token));
            Assert.Equal("waiting", (await Read(admin)).State);
        }
        finally { File.SetUnixFileMode(host.AccessDirectory, mode); }
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, await Read(admin), "check")).StatusCode);
        Assert.Equal("none", (await Read(admin)).State);
    }
}
