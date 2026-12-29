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
            .AddSingleton<EncryptedClientSecretStore>()
            .AddSingleton(validator).AddSingleton(audit)
            .AddSingleton<ClientSecretRotationService>().BuildServiceProvider();
}
