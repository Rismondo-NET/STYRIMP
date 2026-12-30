using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Services;

namespace Platform.Tests;

[CollectionDefinition("Credential CLI console", DisableParallelization = true)]
public sealed class CredentialCliConsoleCollection;

[Collection("Credential CLI console")]
public sealed class ClientSecretCommandTests
{
    [Fact]
    public async Task Staff_binding_reports_only_the_settled_active_id_and_generation()
    {
        using var fixture = new RotationFixture();
        var token = TestContext.Current.CancellationToken;
        var initial = Guid.NewGuid();
        var next = Guid.NewGuid();
        var user = Guid.NewGuid();
        var actor = Guid.NewGuid();
        fixture.Configuration["AzureAd:ClientId"] = initial.ToString();
        fixture.Configuration["AzureAd:TenantId"] = Guid.NewGuid().ToString();
        using var services = Services(fixture.Configuration, fixture.Validator, fixture.Audit);
        var service = new ClientSecretRotationService(fixture.Store, fixture.Validator, fixture.Audit, new MspChecks());
        async Task Binding(int code, string expected)
        {
            var original = Console.Out;
            using var output = new StringWriter();
            Console.SetOut(output);
            try
            {
                Assert.Equal(code, await ClientSecretCommand.RunAsync(["--client-secrets", "staff-binding"], services));
                Assert.Equal(expected, output.ToString().Trim());
                output.GetStringBuilder().Clear();
                Assert.Equal(code, await ClientSecretCommand.RunAsync(["--client-secrets", "staff-binding", "--activated-at"], services));
                if (code == 0 && expected != "installation") expected += $"/{fixture.Store.Msp().ActivatedAt!.Value.UtcDateTime:O}";
                Assert.Equal(expected, output.ToString().Trim());
                output.GetStringBuilder().Clear();
                var replaced = code == 0 && expected.StartsWith(next.ToString(), StringComparison.Ordinal);
                Assert.Equal(replaced ? 0 : 1, await ClientSecretCommand.RunAsync(
                    ["--client-secrets", "active-replacement", ClientSecretKeys.AzureAd], services));
                Assert.Equal(replaced ? "active" : "", output.ToString().Trim());
            }
            finally { Console.SetOut(original); }
        }
        await Binding(0, "installation");
        async Task<Guid> Revision() => (await service.GetMetadataAsync(token)).Credentials[0].Revision!.Value;
        await service.ChangeAppAsync(ClientSecretKeys.AzureAd, "prepare", await Revision(), user, token, next,
            "synthetic", DateTimeOffset.UtcNow.AddDays(40), objectId: actor);
        await Binding(0, "installation");
        var trial = await service.StartTrialAsync(await Revision(), user, actor, token);
        await service.CompleteTrialAsync(trial.Ticket, user, actor, (_, _) => Task.FromResult<MspTrialRefusal?>(null), token);
        await service.ChangeAppAsync(ClientSecretKeys.AzureAd, "switch", await Revision(), user, token, objectId: actor);
        await Binding(1, "");
        var active = fixture.Store.Msp();
        await service.ConfirmMspAsync(active, user, token);
        await Binding(0, $"{next:D}/{active.Generation:D}");
        await service.ChangeAppAsync(ClientSecretKeys.AzureAd, "finish", await Revision(), user, token, objectId: actor);
        await Binding(0, $"{next:D}/{active.Generation:D}");
        await service.ClearAppAsync(ClientSecretKeys.AzureAd, "Restore", token);
        await Binding(0, $"{initial:D}/{fixture.Store.Msp().Generation:D}");
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "msp-app.pending.json"), "broken", token);
        await Binding(1, "");
        Assert.True(UpdateGuard.MspBusy(services));
        await service.GetMetadataAsync(token);
        await Binding(0, $"{initial:D}/{fixture.Store.Msp().Generation:D}");
        Assert.False(UpdateGuard.MspBusy(services));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, EncryptedClientSecretStore.MspFile), "broken", token);
        await Binding(1, "");
    }

    [Fact]
    public async Task Clear_app_recovers_a_damaged_first_journal_without_a_published_replacement()
    {
        using var fixture = new RotationFixture();
        var initial = Guid.NewGuid();
        fixture.Configuration["AzureAd:ClientId"] = initial.ToString();
        fixture.Configuration["AzureAd:TenantId"] = Guid.NewGuid().ToString();
        using var services = Services(fixture.Configuration, fixture.Validator, fixture.Audit);
        Directory.CreateDirectory(fixture.Root);
        var journal = Path.Combine(fixture.Root, "msp-app.pending.json");
        await File.WriteAllTextAsync(journal, "damaged", TestContext.Current.CancellationToken);
        Assert.False(File.Exists(Path.Combine(fixture.Root, EncryptedClientSecretStore.MspFile)));
        Assert.True(UpdateGuard.MspBusy(services));
        Assert.Equal(0, await ClientSecretCommand.RunAsync(
            ["--client-secrets", "clear-app", ClientSecretKeys.AzureAd, "--reason", "Interrupted preparation"], services));
        Assert.False(File.Exists(journal));
        Assert.False(UpdateGuard.MspBusy(services));
        var active = fixture.Store.Msp();
        Assert.Equal(initial, active.ClientId);
        Assert.NotEqual(Guid.Empty, active.Generation);
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
        Assert.Contains("recovery_from_unreadable_store", fixture.Audit.Phases);
        Assert.Equal("success", fixture.Audit.Phases.Last());
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Ssh_review_and_back_can_return_an_overdue_app_to_the_previous_pair()
    {
        using var fixture = new RotationFixture();
        const string key = ClientSecretKeys.AzureAd;
        var initial = Guid.NewGuid();
        var user = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        fixture.Configuration["AzureAd:ClientId"] = initial.ToString();
        fixture.Configuration["AzureAd:TenantId"] = Guid.NewGuid().ToString();
        var clock = new Clock();
        var service = new ClientSecretRotationService(fixture.Store, fixture.Validator, fixture.Audit, new MspChecks(), clock);
        using var services = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
        async Task<Guid> Revision() => (await service.GetMetadataAsync(token)).Credentials[0].Revision!.Value;
        await service.ChangeAppAsync(key, "prepare", await Revision(), user, token, Guid.NewGuid(),
            "synthetic", clock.Now.AddDays(40), objectId: actor);
        var trial = await service.StartTrialAsync(await Revision(), user, actor, token);
        Assert.Null(await service.CompleteTrialAsync(trial.Ticket, user, actor, (_, _) => Task.FromResult<MspTrialRefusal?>(null), token));
        await service.ChangeAppAsync(key, "switch", await Revision(), user, token, objectId: actor);
        clock.Now = fixture.Store.Msp().ConfirmBy!.Value.AddSeconds(1);
        Assert.Equal(0, await ClientSecretCommand.RunAsync(["--client-secrets", "review", key, "--reason", "Restore access"], services));
        Assert.Equal(0, await ClientSecretCommand.RunAsync(
            ["--client-secrets", "back", key, "--revision", (await Revision()).ToString(), "--reason", "Restore access"], services));
        Assert.Equal(initial, fixture.Store.Msp().ClientId);
        Assert.Null(fixture.Store.Msp().ConfirmBy);
        Assert.Equal("break-glass", fixture.Audit.Operations.Last().Source);
    }

    [Fact]
    public async Task Recovery_clear_all_is_audited_with_operator_reason_without_provider_calls()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-current");
        using var services = Services(fixture.Configuration, fixture.Validator, fixture.Audit);
        var code = await ClientSecretCommand.RunAsync(
            ["--client-secrets", "clear", "all", "--reason", "Synthetic operator recovery"], services);
        Assert.Equal(0, code);
        Assert.Empty(fixture.Store.Read().Credentials);
        Assert.Equal(1, fixture.Validator.Calls);
        Assert.Equal("break-glass", fixture.Audit.Operations.Last().Source);
        Assert.Equal("Synthetic operator recovery", fixture.Audit.Operations.Last().Reason);
        Assert.Null(fixture.Audit.Operations.Last().UserId);
        Assert.Equal("bootstrap-sign-in", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
    }

    [Fact]
    public async Task Check_accepts_only_a_store_the_current_key_can_read_and_changes_nothing()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-current");
        var path = Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName);
        var good = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        async Task<int> Check(string? key = null)
        {
            var configuration = new ConfigurationBuilder().AddConfiguration(fixture.Configuration)
                .AddInMemoryCollection(key == null ? [] : [new("CLIENT_SECRETS_ENCRYPTION_KEY", key)]).Build();
            using var services = Services(configuration, fixture.Validator, fixture.Audit);
            return await ClientSecretCommand.RunAsync(["--client-secrets", "check"], services);
        }
        Assert.Equal(0, await Check());
        Assert.Equal(good, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(1, await Check(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray())));
        await File.WriteAllBytesAsync(path, good[..(good.Length / 2)], TestContext.Current.CancellationToken);
        Assert.Equal(1, await Check());
        File.Delete(path);
        Assert.Equal(0, await Check());
        await fixture.Service.ReplaceAsync(ClientSecretKeys.Customer, "synthetic-customer", DateTimeOffset.UtcNow.AddDays(10),
            fixture.Revision(true), null, "break-glass", "Test", TestContext.Current.CancellationToken, Guid.NewGuid());
        Assert.Equal(0, await Check());
        Assert.Equal(1, await Check(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray())));
        File.WriteAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.CustomerFile), "tampered");
        Assert.Equal(1, await Check());
    }

    [Fact]
    public async Task Missing_environment_configuration_returns_only_a_safe_cli_error()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var services = Services(configuration, new FakeSecretValidator(), new FakeRotationAudit());
        var original = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            var code = await ClientSecretCommand.RunAsync(
                ["--client-secrets", "clear", "all", "--reason", "Synthetic recovery"], services);
            Assert.Equal(1, code);
            Assert.Contains("not configured", error.ToString());
            Assert.DoesNotContain("Exception", error.ToString());
            Assert.DoesNotContain("at Platform", error.ToString());
        }
        finally
        {
            Console.SetError(original);
        }
    }

    [Fact]
    public async Task Invalid_encryption_configuration_does_not_print_key_or_stack_trace()
    {
        using var fixture = new RotationFixture();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = fixture.Root,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = "synthetic-invalid-key-never-print"
        }).Build();
        using var services = Services(configuration, new FakeSecretValidator(), new FakeRotationAudit());
        var original = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        try
        {
            var code = await ClientSecretCommand.RunAsync(
                ["--client-secrets", "clear", "all", "--reason", "Synthetic recovery"], services);
            Assert.Equal(1, code);
            Assert.DoesNotContain("synthetic-invalid-key-never-print", error.ToString());
            Assert.DoesNotContain("Exception", error.ToString());
            Assert.DoesNotContain("at Platform", error.ToString());
        }
        finally
        {
            Console.SetError(original);
        }
    }

    private static ServiceProvider Services(IConfiguration configuration, IClientSecretValidator validator, IClientSecretRotationAudit audit) =>
        new ServiceCollection().AddSingleton(configuration)
            .AddSingleton<EncryptedClientSecretStore>().AddSingleton<AccountingTokenStore>()
            .AddSingleton(validator).AddSingleton(audit)
            .AddSingleton<ClientSecretRotationService>().BuildServiceProvider();
}
