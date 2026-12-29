using Platform.Core.Infrastructure;

namespace Platform.API.Services;

internal sealed class AccessStartup(IServiceScopeFactory scopes, ILogger<AccessStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Access.RunAsync("startup", token: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The database may still be starting. Every customer request repeats the check and is refused until it succeeds.
            logger.LogWarning("The customer access check at startup failed ({Type}). It runs again with the next customer request.", ex.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
