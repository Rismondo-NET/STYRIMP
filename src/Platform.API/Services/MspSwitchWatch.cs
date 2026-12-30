using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed class MspSwitchWatch(IServiceScopeFactory scopes, UpdateExchange exchange, ILogger<MspSwitchWatch> logger)
    : BackgroundService
{
    public override async Task StartAsync(CancellationToken token)
    {
        await CheckAsync(token);
        await base.StartAsync(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken)) await CheckAsync(stoppingToken);
    }

    private async Task CheckAsync(CancellationToken token)
    {
        try
        {
            using var scope = scopes.CreateScope();
            if (!scope.ServiceProvider.GetRequiredService<EncryptedClientSecretStore>().Enabled) return;
            using var lease = exchange.Lease("work");
            await scope.ServiceProvider.GetRequiredService<ClientSecretRotationService>().RecoverMspAsync(token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Could not check the MSP app. Check the credential volume and audit database. Recovery will retry.");
        }
    }
}
