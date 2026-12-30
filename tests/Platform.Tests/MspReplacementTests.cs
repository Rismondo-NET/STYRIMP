using Platform.Core.Services;

namespace Platform.Tests;

internal sealed class MspChecks : IAppReplacementChecks
{
    public Task<AppImpact> ImpactAsync(string key, CancellationToken token) => Task.FromResult(new AppImpact(0, Staff: 2));
    public Task CheckAsync(string key, Guid clientId, string value, AppImpact impact, CancellationToken token) => Task.CompletedTask;
    public Task<IAsyncDisposable> GuardDevicesAsync(CancellationToken token) => throw new InvalidOperationException();
}

public sealed class MspReplacementTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock clock = new();
    private const string Key = ClientSecretKeys.AzureAd;
    private readonly RotationFixture f = new();
    private readonly Guid initial = Guid.NewGuid(), next = Guid.NewGuid(), actor = Guid.NewGuid(), user = Guid.NewGuid();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private ClientSecretRotationService Service => new(f.Store, f.Validator, f.Audit, new MspChecks(), clock);
    private async Task<Guid> Revision() => (await Service.GetMetadataAsync(Token)).Credentials[0].Revision!.Value;
    private Task Change(string step, Guid revision, bool ssh = false) => Service.ChangeAppAsync(Key, step, revision,
        ssh ? null : user, Token, recoveryReason: ssh ? "Emergency" : null, objectId: ssh ? null : actor);
    private Task Prepare(Guid id, Guid revision) => Service.ChangeAppAsync(Key, "prepare", revision, user, Token, id,
        "proposed-value", clock.Now.AddDays(40), objectId: actor);
    private static Task<MspTrialRefusal?> Pass(MspTrialTicket ticket, CancellationToken token) =>
        Task.FromResult<MspTrialRefusal?>(null);

    public MspReplacementTests()
    {
        f.Configuration["AzureAd:ClientId"] = initial.ToString();
        f.Configuration["AzureAd:TenantId"] = Guid.NewGuid().ToString();
        f.Configuration["PartnerCenter:ClientId"] = Guid.NewGuid().ToString();
    }

    public void Dispose() => f.Dispose();

    private async Task<string> Prove()
    {
        var trial = await Service.StartTrialAsync(await Revision(), user, actor, Token);
        Assert.Null(await Service.CompleteTrialAsync(trial.Ticket, user, actor, Pass, Token));
        return trial.Ticket;
    }

    [Fact]
    public async Task Single_use_actor_bound_trial_and_repeated_checks_before_switch_and_back()
    {
        var start = await Revision();
        await Prepare(next, start);
        await Assert.ThrowsAsync<ClientSecretException>(() => Prepare(Guid.NewGuid(), start));
        var prepared = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("switch", prepared));
        var first = await Service.StartTrialAsync(prepared, user, actor, Token);
        await Assert.ThrowsAsync<ClientSecretException>(() => Service.CompleteTrialAsync(first.Ticket, user, Guid.NewGuid(), Pass, Token));
        var ticket = await Prove();
        foreach (var old in new[] { first.Ticket, ticket })
            await Assert.ThrowsAsync<ClientSecretException>(() => Service.CompleteTrialAsync(old, user, actor, Pass, Token));
        var proven = await Revision();
        var other = await Assert.ThrowsAsync<ClientSecretException>(() =>
            Service.ChangeAppAsync(Key, "switch", proven, Guid.NewGuid(), Token, objectId: Guid.NewGuid()));
        Assert.Equal(MspAppTrial.TrialOtherPerson, other.Code);
        clock.Now = clock.Now.AddMinutes(16);
        Assert.Equal(MspAppTrial.TrialExpired, (await Assert.ThrowsAsync<ClientSecretException>(() => Change("switch", proven))).Code);
        await Prove();
        await Change("switch", await Revision());
        var active = f.Store.Msp();
        Assert.Equal(next, active.ClientId);
        Assert.Equal(clock.Now.AddMinutes(30), active.ConfirmBy);
        var revision = await Revision();
        foreach (var step in new[] { "finish", "back", "prepare" })
            await Assert.ThrowsAsync<ClientSecretException>(() => Change(step, revision));
        await Service.ConfirmMspAsync(active with { Generation = Guid.NewGuid() }, user, Token);
        Assert.NotNull(f.Store.Msp().ConfirmBy);
        await Service.ConfirmMspAsync(active, user, Token);
        Assert.Null(f.Store.Msp().ConfirmBy);
        var confirmed = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("back", confirmed));
        await Prove();
        await Change("back", await Revision());
        Assert.Equal(initial, f.Store.Msp().ClientId);
        Assert.NotEqual(active.Generation, f.Store.Msp().Generation);
        Assert.Null(f.Store.Msp().ConfirmBy);
        Assert.Contains("confirmed", f.Audit.Phases);
        var disk = await File.ReadAllTextAsync(Path.Combine(f.Root, EncryptedClientSecretStore.MspFile), Token);
        Assert.DoesNotContain("proposed-value", disk);
        Assert.DoesNotContain(ticket, disk);
        Assert.DoesNotContain(ticket, System.Text.Json.JsonSerializer.Serialize(f.Audit.Operations));
    }

    [Fact]
    public async Task Replaced_preparation_cancellation_expiry_and_concurrent_writers_cannot_keep_a_proof()
    {
        var revision = await Revision();
        var writes = new[] { Prepare(next, revision), Prepare(Guid.NewGuid(), revision) };
        await Assert.ThrowsAsync<ClientSecretException>(() => Task.WhenAll(writes));
        await Assert.Single(writes, write => write.IsCompletedSuccessfully);
        var old = await Service.StartTrialAsync(await Revision(), user, actor, Token);
        await Change("discard", await Revision());
        await Prepare(Guid.NewGuid(), await Revision());
        await Assert.ThrowsAsync<ClientSecretException>(() => Service.CompleteTrialAsync(old.Ticket, user, actor, Pass, Token));
        var cancel = await Service.StartTrialAsync(await Revision(), user, actor, Token);
        Assert.NotNull(await Service.CompleteTrialAsync(cancel.Ticket, user, actor, null, Token));
        var cancelled = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("switch", cancelled));
        var late = await Service.StartTrialAsync(cancelled, user, actor, Token);
        clock.Now = clock.Now.AddMinutes(16);
        Assert.Equal(MspAppTrial.Message(MspTrialRefusal.Expired),
            await Service.CompleteTrialAsync(late.Ticket, user, actor, Pass, Token));
        clock.Now = clock.Now.AddDays(41);
        var expired = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("force-switch", expired, true));
        Assert.Equal(initial, f.Store.Msp().ClientId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_reverts_only_after_deadline_or_when_restoring_an_unconfirmed_backup(bool restore)
    {
        await Prepare(next, await Revision());
        await Prove();
        await Change("switch", await Revision());
        var active = f.Store.Msp();
        if (!restore)
        {
            clock.Now = active.ConfirmBy!.Value;
            await Service.RecoverMspAsync(Token);
            Assert.Equal(next, f.Store.Msp().ClientId);
            clock.Now = clock.Now.AddSeconds(1);
            await Service.ConfirmMspAsync(active, user, Token);
        }
        await Service.RecoverMspAsync(Token, restore);
        await Service.RecoverMspAsync(Token);
        Assert.Equal(initial, f.Store.Msp().ClientId);
        Assert.Equal("bootstrap-sign-in", f.Store.GetCurrent(Key).Value);
        Assert.NotEqual(active.Generation, f.Store.Msp().Generation);
        Assert.Single(f.Audit.Phases, phase => phase == "reverted_unconfirmed");
    }

    [Theory]
    [InlineData("prepare", false)]
    [InlineData("success", true)]
    public async Task Interrupted_force_switch_reconciles_without_replaying_the_change(string phase, bool published)
    {
        await Prepare(next, await Revision());
        var revision = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("switch", revision, true));
        f.Audit.FailPhase = phase;
        await Assert.ThrowsAsync<ClientSecretException>(() => Change("force-switch", revision, true));
        f.Audit.FailPhase = null;
        await Service.RecoverMspAsync(Token);
        Assert.Equal(published ? next : initial, f.Store.Msp().ClientId);
        Assert.Null(f.Store.Msp().ConfirmBy);
        Assert.Equal(published ? "success" : "interrupted", f.Audit.Phases.Last());
        if (published) await Change("force-back", await Revision(), true);
        else await Change("discard", await Revision());
        Assert.Equal(initial, f.Store.Msp().ClientId);
    }

    [Fact]
    public async Task Cross_file_collision_damage_and_emergency_reset_do_not_change_other_apps()
    {
        var partner = ClientSecretKeys.PartnerCenter;
        var id = Guid.NewGuid();
        await Service.ChangeAppAsync(partner, "prepare", f.Revision(), user, Token, id, "partner-value", clock.Now.AddDays(20));
        var revision = await Revision();
        await Assert.ThrowsAsync<ClientSecretException>(() => Prepare(id, revision));
        await Prepare(next, revision);
        var apps = Path.Combine(f.Root, EncryptedClientSecretStore.AppFile);
        var bytes = await File.ReadAllBytesAsync(apps, Token);
        await File.WriteAllTextAsync(Path.Combine(f.Root, EncryptedClientSecretStore.MspFile), "broken", Token);
        Assert.Throws<ClientSecretException>(() => f.Store.GetCurrent(Key));
        Assert.Throws<ClientSecretException>(() => f.Store.Msp());
        Assert.Equal("bootstrap-partner", f.Store.GetCurrent(partner).Value);
        await Service.ClearAppAsync(Key, "Recovery", Token);
        Assert.Equal(initial, f.Store.Msp().ClientId);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(apps, Token));
    }
}
