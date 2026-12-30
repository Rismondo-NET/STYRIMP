using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class StaffMembershipTests
{
    private const string Partner = "00000000-0000-0000-0000-000000000001";
    private const string Home = "https://sts.windows.net/" + Partner + "/";
    private const string Foreign = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000003/v2.0";

    [Fact]
    public async Task Older_restore_script_cannot_start_an_ordinary_migration()
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Program).Assembly.Location, "--migrate", "--stage-restore" },
            RedirectStandardError = true
        };
        start.Environment.Remove("STYRIMP_STAGED_RESTORE");
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, process.ExitCode);
        Assert.Contains("Use restore.sh from the installed version", error);
    }

    [Theory]
    [InlineData("", "", StaffMembershipClass.Unknown)]
    [InlineData("0", "", StaffMembershipClass.Member)]
    [InlineData("0", Home, StaffMembershipClass.Member)]
    [InlineData("0", Home + "," + Home, StaffMembershipClass.Unknown)]
    [InlineData("1", Home, StaffMembershipClass.Guest)]
    [InlineData("0,0", Home, StaffMembershipClass.Unknown)]
    [InlineData("0,1", "", StaffMembershipClass.Guest)]
    [InlineData("00", "", StaffMembershipClass.Unknown)]
    [InlineData("2", "", StaffMembershipClass.Unknown)]
    [InlineData("0", "google.com", StaffMembershipClass.Guest)]
    [InlineData("0", "live.com", StaffMembershipClass.Guest)]
    [InlineData("", "mail", StaffMembershipClass.Guest)]
    [InlineData("1", Foreign, StaffMembershipClass.Guest)]
    [InlineData("", Foreign, StaffMembershipClass.Guest)]
    [InlineData("0", Home + "," + Foreign, StaffMembershipClass.Guest)]
    [InlineData("0", "https://example.test/common", StaffMembershipClass.Member)]
    [InlineData("", "https://example.test/common", StaffMembershipClass.Unknown)]
    public void Guest_evidence_overrides_member_claim(string acct, string idp, StaffMembershipClass expected)
    {
        Assert.Equal(expected, StaffMembership.Classify(acct == "" ? [] : acct.Split(','), idp == "" ? [] : idp.Split(','), Partner));
    }
}

public sealed class StaffMembershipProofTests(DatabaseFactory database) : LocalCustomerAuthentication(database), IClassFixture<DatabaseFactory>
{
    private const string Login = "/api/auth/sync-login";
    private const string Metadata = "/api/v1/admin/client-secrets?access=true";
    private const string Attention = "/api/v1/admin/attention";
    private const string Action = "staff_membership.confirmed";

    private sealed class FailedAudit : IAuditService
    {
        public int Attempts { get; private set; }

        public Task WriteAsync(Guid? customerId, Guid? userId, string action, string targetType, Guid? targetId,
            string result, object detail, CancellationToken cancellationToken)
        {
            Attempts++;
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task Future_confirmation_neither_counts_nor_prevents_a_new_check()
    {
        await using var isolated = new DatabaseFactory();
        await isolated.InitializeAsync();
        using var admin = await isolated.AddPartnerAsync();
        var user = await isolated.UseDatabaseAsync(d => d.Users.Select(u => u.Id).SingleAsync(Token));
        var future = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.False(StaffMembershipProof.Current(future));
        await isolated.UseDatabaseAsync(async context =>
        {
            var audit = new AuditService(context);
            var config = new ConfigurationManager { ["AzureAd:ClientId"] = portal, ["AzureAd:TenantId"] = Partner };
            var proof = new StaffMembershipProof(context, audit, config, NullLogger<StaffMembershipProof>.Instance);
            await audit.WriteAsync(null, null, Action, "application", null, "success", new { clientId = portal, tenantId = Partner }, Token);
            await context.AuditEvents.Where(e => e.Action == Action && e.UserId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, future), Token);
            Assert.Null(await proof.ConfirmedAtAsync(Token));
            await proof.TryRecordAsync(new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("roles", "Partner.Admin"), new Claim("tid", Partner), new Claim("acct", "0"),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())
            ])), user, Token);
            Assert.True(StaffMembershipProof.Current(await proof.ConfirmedAtAsync(Token)));
            return true;
        });
    }

    [Fact]
    public async Task Recording_failure_is_nonfatal_and_a_different_login_tenant_never_attempts_it()
    {
        await db.UseDatabaseAsync(async context =>
        {
            var audit = new FailedAudit();
            var config = new ConfigurationManager { ["AzureAd:ClientId"] = portal, ["AzureAd:TenantId"] = Partner };
            var proof = new StaffMembershipProof(context, audit, config, NullLogger<StaffMembershipProof>.Instance);
            ClaimsPrincipal Admin(string tenant) => new(new ClaimsIdentity([
                new Claim("roles", "Partner.Admin"), new Claim("tid", tenant), new Claim("acct", "0"),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())
            ]));
            await proof.TryRecordAsync(Admin(Guid.NewGuid().ToString()), Guid.NewGuid(), Token);
            Assert.Equal(0, audit.Attempts);
            await proof.TryRecordAsync(Admin(Partner), Guid.NewGuid(), Token);
            Assert.Equal(1, audit.Attempts);
            Assert.Null(await proof.ConfirmedAtAsync(Token));
            return true;
        });
    }

    [Fact]
    public async Task Only_fresh_member_admin_provisioning_records_proof_once_per_day()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory, await db.UseDatabaseAsync(d => Task.FromResult(d.Database.GetConnectionString())));
        HttpClient StaffClient(Action<Dictionary<string, object>> edit) => Client(app, Jwt(Partner, c =>
        {
            c["azp"] = c["aud"] = Staff;
            edit(c);
        }));
        async Task<JsonElement> Access(HttpClient client) =>
            (await client.GetFromJsonAsync<JsonElement>(Metadata, Token)).GetProperty("access");

        using var member = StaffClient(_ => { });
        using var guest = StaffClient(c => c["acct"] = "1");
        using var unknown = StaffClient(c => c.Remove("acct"));
        using var foreign = StaffClient(c => c["idp"] = "live.com");
        using var old = StaffClient(c => c["iat"] = DateTimeOffset.UtcNow.AddMinutes(-11).ToUnixTimeSeconds());
        using var future = StaffClient(c => c["iat"] = DateTimeOffset.UtcNow.AddMinutes(6).ToUnixTimeSeconds());
        using var device = StaffClient(c => c["roles"] = new[] { "Partner.DeviceOperator" });
        foreach (var client in new[] { guest, unknown, foreign })
        {
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.PostAsync(Login, null, Token)).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await client.GetAsync(Metadata, Token)).StatusCode);
        }
        foreach (var client in new[] { old, future, device })
            (await client.PostAsync(Login, null, Token)).EnsureSuccessStatusCode();

        Assert.Equal("Member", (await Access(member)).GetProperty("staffMembership").GetString());
        Assert.Equal(JsonValueKind.Null, (await Access(member)).GetProperty("staffConfirmedAt").ValueKind);
        Assert.Contains("staffCheckRequired", await member.GetStringAsync(Attention, Token));
        Assert.DoesNotContain("staffCheckRequired", await device.GetStringAsync(Attention, Token));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await device.GetAsync(Metadata, Token)).StatusCode);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => member.PostAsync(Login, null, Token)));
        foreach (var response in responses) response.EnsureSuccessStatusCode();
        var proof = Assert.Single(await db.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.Action == Action).ToListAsync(Token)));
        Assert.Equal("success", proof.Result);
        var detail = JsonSerializer.Deserialize<Dictionary<string, string>>(proof.Detail!);
        Assert.Equal(new Dictionary<string, string> { ["clientId"] = Staff, ["tenantId"] = Partner }, detail);
        Assert.True((await Access(member)).GetProperty("staffConfirmationCurrent").GetBoolean());
        Assert.Equal(proof.CreatedAt, (await Access(member)).GetProperty("staffConfirmedAt").GetDateTimeOffset());
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await guest.GetAsync(Metadata, Token)).StatusCode);
        Assert.DoesNotContain("staffCheckRequired", await member.GetStringAsync(Attention, Token));
        await db.UseDatabaseAsync(async context =>
        {
            foreach (var (client, tenant) in new[] { (portal, Partner), (Staff, portal) })
            {
                var config = new ConfigurationManager { ["AzureAd:ClientId"] = client, ["AzureAd:TenantId"] = tenant };
                var other = new StaffMembershipProof(context, new FailedAudit(), config, NullLogger<StaffMembershipProof>.Instance);
                Assert.Null(await other.ConfirmedAtAsync(Token));
            }
            return true;
        });

        await db.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.Action == Action)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddDays(-1)), Token));
        // An old confirmation needs attention only while an update is ready.
        var root = Directory.CreateTempSubdirectory("staff-update-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "status.json"), JsonSerializer.Serialize(new
            {
                state = "available", installedVersion = "1.0.0", release = new { version = "1.2.3", releaseId = 123, notes = "" }
            }));
            using var updating = app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
                services.AddSingleton(new UpdateExchange(root.FullName, "1.0.0"))));
            using var admin = updating.CreateClient();
            admin.DefaultRequestHeaders.Authorization = member.DefaultRequestHeaders.Authorization;
            Assert.DoesNotContain("staffCheckRequired", await admin.GetStringAsync(Attention, Token));
            await db.UseDatabaseAsync(d => d.AuditEvents.Where(e => e.Action == Action)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddDays(-8)), Token));
            Assert.Contains("staffCheckRequired", await admin.GetStringAsync(Attention, Token));
            Assert.False((await Access(member)).GetProperty("staffConfirmationCurrent").GetBoolean());
            Assert.DoesNotContain("staffCheckRequired", await member.GetStringAsync(Attention, Token));
        }
        finally { root.Delete(true); }
        (await member.PostAsync(Login, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(2, await db.UseDatabaseAsync(d => d.AuditEvents.CountAsync(e => e.Action == Action, Token)));
    }
}
