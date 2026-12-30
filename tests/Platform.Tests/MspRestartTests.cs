using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class MspRestartTests : IAsyncLifetime
{
    private const string Key = ClientSecretKeys.AzureAd;
    private const string Tenant = DatabaseFactory.Partner;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DatabaseFactory host = new();
    private readonly RotationFixture files = new();
    private readonly Guid initial = Guid.NewGuid(), next = Guid.NewGuid(), user = Guid.NewGuid(), actor = Guid.NewGuid();
    private readonly Clock clock = new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async ValueTask InitializeAsync()
    {
        files.Configuration["AzureAd:ClientId"] = initial.ToString();
        files.Configuration["AzureAd:TenantId"] = Tenant;
        await host.InitializeAsync();
        using var member = await host.AddPartnerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        files.Dispose();
        await host.DisposeAsync();
    }

    private ClientSecretRotationService Service(PlatformDbContext db, IClientSecretRotationAudit? audit = null) =>
        new(files.Store, files.Validator, audit ?? new ClientSecretRotationAudit(new AuditService(db), db), new MspChecks(), clock);

    private Task<bool> Start(string version = "0.4.20", bool restore = false, TextWriter? warnings = null) => host.UseDatabaseAsync(async db =>
    {
        if (!await StaffCutover.StartAsync(db, new AuditService(db), files.Store, Service(db), Tenant, Tenant,
            restore, restore, version, warnings)) return false;
        return await db.Access.RunAsync(restore ? "stage" : "migrate", token: Token);
    });

    private Task MarkInstallation() => host.UseDatabaseAsync(async db =>
    {
        await StaffCutover.RecordAsync(db, new AuditService(db), initial, Guid.Parse(Tenant));
        return true;
    });

    private Task ChangeApp(string step, bool ssh = false, bool? interrupt = null) => host.UseDatabaseAsync(async db =>
    {
        var service = Service(db);
        async Task<Guid> Revision() => (await service.GetMetadataAsync(Token)).Credentials[0].Revision!.Value;
        if (step is "switch" or "force-switch")
            await service.ChangeAppAsync(Key, "prepare", await Revision(), user, Token, next,
                "synthetic", clock.Now.AddDays(40), objectId: actor);
        if (!ssh)
        {
            var trial = await service.StartTrialAsync(await Revision(), user, actor, Token);
            Assert.Null(await service.CompleteTrialAsync(trial.Ticket, user, actor,
                (_, _) => Task.FromResult<MspTrialRefusal?>(null), Token));
        }
        if (interrupt.HasValue)
            service = Service(db, new Interrupted(new ClientSecretRotationAudit(new AuditService(db), db), interrupt.Value));
        await service.ChangeAppAsync(Key, step, await Revision(), ssh ? null : user, Token,
            recoveryReason: ssh ? "Emergency" : null, objectId: ssh ? null : actor);
        return true;
    });

    private sealed class Interrupted(IClientSecretRotationAudit audit, bool committed) : IClientSecretRotationAudit
    {
        public Task<bool> ExistsAsync(Guid revision, string phase, CancellationToken token) =>
            audit.ExistsAsync(revision, phase, token);

        public async Task WriteAsync(ClientSecretOperation operation, string phase, CancellationToken token)
        {
            if (phase != "success" || committed) await audit.WriteAsync(operation, phase, token);
            if (phase == "success") throw new IOException("Synthetic interruption");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_published_console_switch_is_audited_once_after_interruption(bool committed, bool readStatus)
    {
        await MarkInstallation();
        await Assert.ThrowsAsync<ClientSecretException>(() => ChangeApp("switch", interrupt: committed));
        var active = files.Store.Msp();
        Assert.Equal(next, active.ClientId);
        var journal = Path.Combine(files.Root, "msp-app.pending.json");
        Assert.True(File.Exists(journal));
        if (readStatus) await host.UseDatabaseAsync(db => Service(db).GetMetadataAsync(Token));
        else Assert.True(await Start());
        Assert.False(File.Exists(journal));
        Assert.True(await Start());
        await host.UseDatabaseAsync(async db =>
        {
            await Service(db).GetMetadataAsync(Token);
            var events = await db.AuditEvents.Where(e => e.TargetId == active.Generation).ToListAsync(Token);
            foreach (var action in new[] { "client_secret.success", "staff_membership.confirmed", "staff_membership.cutover" })
                Assert.Equal(user, Assert.Single(events, e => e.Action == action && e.Result == "success").UserId);
            return true;
        });
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("force-switch")]
    [InlineData("force-back")]
    [InlineData("clear-app")]
    [InlineData("restore-unconfirmed")]
    [InlineData("restore-then-recover")]
    public async Task Recovered_generation_restarts_without_borrowing_membership(string scenario)
    {
        Assert.False(await Start());
        if (scenario == "restore-then-recover") Assert.True(await Start(restore: true));
        else await MarkInstallation();
        if (scenario is "automatic" or "restore-unconfirmed")
        {
            if (scenario == "automatic") clock.Now = DateTimeOffset.UtcNow.AddMinutes(-31);
            await ChangeApp("switch");
            if (scenario == "automatic")
            {
                clock.Now = files.Store.Msp().ConfirmBy!.Value.AddSeconds(1);
                Assert.True(await Start());
            }
            else Assert.True(await Start(restore: true));
        }
        else
        {
            await ChangeApp("force-switch", ssh: true);
            if (scenario == "force-back") await ChangeApp("force-back", ssh: true);
            if (scenario == "clear-app") await host.UseDatabaseAsync(async db =>
            {
                await Service(db).ClearAppAsync(Key, "Emergency", Token);
                return true;
            });
        }
        var active = files.Store.Msp();
        Assert.Equal(scenario is "force-switch" or "restore-then-recover" ? next : initial, active.ClientId);
        Assert.NotEqual(Guid.Empty, active.Generation);
        Assert.Null(active.ConfirmBy);
        Assert.True(await Start());
        Assert.True(await Start());
        Assert.False(await Start("update-trial"));
        Assert.False(await Start("0.4.19"));
        Assert.Equal(active, files.Store.Msp());
        await host.UseDatabaseAsync(async db =>
        {
            Assert.False(await StaffCutover.ReadyAsync(db, active.ClientId.ToString(), Tenant, active.Generation));
            Assert.False(await db.AuditEvents.AnyAsync(e => e.TargetId == active.Generation && e.Action.StartsWith("staff_membership."), Token));
            var proof = new StaffMembershipProof(db, new AuditService(db), files.Configuration,
                NullLogger<StaffMembershipProof>.Instance, store: files.Store);
            ClaimsPrincipal Member(string role) => new(new ClaimsIdentity([
                new Claim("roles", role), new Claim("tid", Tenant), new Claim("acct", "0"),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString())
            ]));
            await proof.TryRecordAsync(Member("Partner.DeviceOperator"), user, Token);
            Assert.False(await StaffCutover.ReadyAsync(db, active.ClientId.ToString(), Tenant, active.Generation));
            await proof.TryRecordAsync(Member("Partner.Admin"), user, Token);
            await proof.TryRecordAsync(Member("Partner.Admin"), user, Token);
            Assert.True(await StaffCutover.ReadyAsync(db, active.ClientId.ToString(), Tenant, active.Generation));
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.TargetId == active.Generation && e.Action == "staff_membership.cutover", Token));
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.TargetId == active.Generation && e.Action == "staff_membership.confirmed", Token));
            return true;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_first_preparation_can_defer_recovery_only_on_a_proven_restart(bool damaged)
    {
        // Interrupt after the journal is durable but before the first app file is published.
        files.Audit.FailPhase = "prepare";
        await Assert.ThrowsAsync<ClientSecretException>(() => host.UseDatabaseAsync(async db =>
        {
            var service = Service(db, files.Audit);
            var revision = (await service.GetMetadataAsync(Token)).Credentials[0].Revision!.Value;
            return await service.ChangeAppAsync(Key, "prepare", revision, user, Token, next,
                "synthetic-secret", clock.Now.AddDays(40), objectId: actor);
        }));
        var journal = Path.Combine(files.Root, "msp-app.pending.json");
        var published = Path.Combine(files.Root, EncryptedClientSecretStore.MspFile);
        Assert.True(File.Exists(journal));
        Assert.False(File.Exists(published));
        if (damaged) await File.WriteAllTextAsync(journal, "synthetic-damaged-content", Token);
        var pending = await File.ReadAllBytesAsync(journal, Token);
        Assert.False(await Start());
        await MarkInstallation();
        using var warnings = new StringWriter();
        using (damaged ? null : File.Open(Path.Combine(files.Root, "client-secrets.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(await Start(warnings: warnings));
            Assert.False(await Start("update-trial"));
        }
        Assert.Equal("MSP app recovery is pending. Check the credential volume and audit database. The API will retry.",
            warnings.ToString().Trim());
        Assert.Equal(pending, await File.ReadAllBytesAsync(journal, Token));
        Assert.False(File.Exists(published));
        Assert.Equal(initial, files.Store.Msp().ClientId);
        Assert.Equal("bootstrap-sign-in", files.Store.GetCurrent(Key).Value);
        Assert.False(await host.UseDatabaseAsync(db => StaffCutover.ReadyAsync(db, next.ToString(), Tenant)));
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "client_secret.success", Token)));
        if (!damaged)
        {
            // The watcher retries the same operation once the lock becomes available.
            await host.UseDatabaseAsync(async db => { await Service(db).RecoverMspAsync(Token); return true; });
            Assert.False(File.Exists(journal));
            Assert.False(File.Exists(published));
            Assert.Equal(initial, files.Store.Msp().ClientId);
            Assert.True(await Start("update-trial"));
        }
    }

    [Fact]
    public async Task Damaged_credentials_require_prior_cutover_and_no_pending_migration()
    {
        await ChangeApp("force-switch", ssh: true);
        await File.WriteAllTextAsync(Path.Combine(files.Root, EncryptedClientSecretStore.MspFile), "broken", Token);
        Assert.False(await Start());
        await MarkInstallation();
        Assert.True(await Start());
        Assert.False(await Start("update-trial"));
        await host.UseDatabaseAsync(async db =>
        {
            await db.Database.MigrateAsync(db.Database.GetMigrations().SkipLast(1).Last(), Token);
            return true;
        });
        Assert.False(await Start());
        Assert.Single(await host.UseDatabaseAsync(db => db.Database.GetPendingMigrationsAsync(Token)));
    }
}
