using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed record GeneralValues(string ExternalHostname, bool DeviceChanges, bool BackgroundJobs, string? CustomerHostname = null);
internal sealed record SettingsResult(Guid RequestId, string State);
internal sealed record SettingsStatus(Guid Revision, string ExternalHostname, SettingsResult? LastResult, string CustomerHostname = "");

internal sealed class GeneralSettingsExchange(string root)
{
    private readonly string _status = Path.Combine(root, "settings-result.json");
    internal static bool IsPending(string root) => File.Exists(Path.Combine(root, "inbox", "settings.json"))
        || File.Exists(Path.Combine(root, "settings-busy"));
    internal static bool BackupPending(string root) => File.Exists(Path.Combine(root, "inbox", "backup.json"))
        || File.Exists(Path.Combine(root, "backup-busy"));
    internal bool BackingUp => BackupPending(root);
    internal bool Enabled => File.Exists(_status);
    internal bool Draining => File.Exists(Path.Combine(root, "settings-busy"));
    internal bool Pending => IsPending(root);
    internal bool Recovering => File.Exists(Path.Combine(root, "settings-recovery"));

    // Serialize with the certificate publisher as well as root maintenance.
    internal FileStream Lease() =>
        File.Open(Path.Combine(root, "maintenance.lock"), FileMode.Open, FileAccess.Read, FileShare.None);

    internal SettingsStatus? Read()
    {
        if (!Enabled) return null;
        using var stream = File.OpenRead(_status);
        if (stream.Length > 4096) throw new InvalidDataException();
        var status = JsonSerializer.Deserialize<SettingsStatus>(stream, JsonSerializerOptions.Web);
        if (status?.ExternalHostname == null || status.Revision == Guid.Empty ||
            status.LastResult is { State: not ("applied" or "restored" or "busy" or "changed" or "customerDns" or "externalDns" or "certificate") })
            throw new InvalidDataException();
        return status;
    }

    internal void Publish(Guid requestId, Guid revision, GeneralValues expected, GeneralValues values, bool confirmDeviceChanges)
        => Publish("settings", new { requestId, revision, expected, values, confirmDeviceChanges });

    internal void PublishBackup(Guid requestId, Guid revision, BackupValues? values)
        => Publish("backup", new { requestId, revision, values });

    internal BackupStatus? ReadBackups() => BackupStatus.Read(Path.Combine(root, "backup-result.json"));

    private void Publish(string name, object request)
    {
        var tmp = Path.Combine(root, "inbox", name + ".tmp");
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(tmp, options))
            {
                JsonSerializer.Serialize(stream, request, JsonSerializerOptions.Web);
                stream.Flush(true);
            }
            File.Move(tmp, Path.Combine(root, "inbox", name + ".json"), overwrite: false);
        }
        finally { File.Delete(tmp); }
    }

    internal static async Task ObserveAsync(SettingsResult? result, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (result == null) return;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617483)", token);
        var id = result.RequestId;
        if (!await db.AuditEvents.AnyAsync(e => e.TargetId == id && e.Action == "settings.outcome", token))
        {
            var actor = await db.AuditEvents.Where(e => e.TargetId == id && e.Action == "settings.requested")
                .Select(e => e.UserId).FirstOrDefaultAsync(token);
            if (actor.HasValue)
                await audit.WriteAsync(null, actor, "settings.outcome", "general_settings", id,
                    result.State == "applied" ? "success" : "failure", new { result.State }, token);
        }
        await tx.CommitAsync(token);
    }
}

internal sealed class SettingsObserver(GeneralSettingsExchange exchange, IServiceScopeFactory services) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Guid? recorded = null;
        (Guid?, Guid?) backups = default;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var status = exchange.ReadBackups();
                if (status != null && backups != (status.LastResult?.RequestId, status.LastScheduled?.RequestId))
                {
                    await using var job = services.CreateAsyncScope();
                    await status.ObserveAsync(job.ServiceProvider.GetRequiredService<PlatformDbContext>(),
                        job.ServiceProvider.GetRequiredService<IAuditService>(), stoppingToken);
                    backups = (status.LastResult?.RequestId, status.LastScheduled?.RequestId);
                }
            }
            catch when (!stoppingToken.IsCancellationRequested) { /* Retry backup outcomes independently. */ }
            try
            {
                var result = exchange.Read()?.LastResult;
                if (result == null || recorded == result.RequestId) continue;
                await using var scope = services.CreateAsyncScope();
                await GeneralSettingsExchange.ObserveAsync(result, scope.ServiceProvider.GetRequiredService<PlatformDbContext>(),
                    scope.ServiceProvider.GetRequiredService<IAuditService>(), stoppingToken);
                recorded = result.RequestId;
            }
            catch when (!stoppingToken.IsCancellationRequested)
            {
                // Retry after database or host recovery without logging request details.
            }
        }
    }
}
