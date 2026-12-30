using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed record UpdateRelease(string Version, long ReleaseId, string Notes, bool? NotesTruncated = null);
internal sealed record UpdateProgress(long Done, long Total);
internal sealed record UpdateResult(string Id, string Action, string? Version, string State, string? Cause,
    DateTimeOffset At, bool RolledBack)
{
    public string? Message => UpdateStatus.Explain(Cause);
}

internal sealed record UpdateStatus(string State, string? InstalledVersion, UpdateRelease? Release = null,
    string? RequestId = null, string? Step = null, string? Cause = null, DateTimeOffset? LastCheck = null,
    DateTimeOffset? RetryAt = null, UpdateResult? LastResult = null, string? Repository = null, bool Connected = false, bool? AutomaticChecks = null,
    bool? TokenStored = null, UpdateProgress? Progress = null, UpdateRelease? InstalledRelease = null,
    string? FromVersion = null)
{
    public DateTimeOffset? NextCheck
    {
        get
        {
            if (AutomaticChecks != true || !Connected || State is "prepared" or "installing" or "recovery") return null;
            var now = DateTimeOffset.UtcNow;
            var earliest = RetryAt > now ? RetryAt.Value.ToUniversalTime() : now;
            var daily = new DateTimeOffset(earliest.UtcDateTime.Date.AddHours(3), TimeSpan.Zero);
            return daily <= earliest ? daily.AddDays(1) : daily;
        }
    }

    public string? Message => Explain(Cause ?? (State is "unavailable" or "unconfigured" ? State : null));
    internal static string? Explain(string? cause) => cause switch
    {
        "schedule" => "The host could not confirm the update schedule. Check the timer and try again.",
        "unavailable" => "Ask the host administrator to check Python 3 and the systemd updater units.",
        "unconfigured" => "Connect GitHub with a read token to receive new versions.",
        "source" => "GitHub could not be reached or sent an unexpected answer. Check the internet connection of the host and try again.",
        "repository" => "GitHub could not find the repository or it is private. Check the repository name. Private forks need a GitHub read token.",
        "access" => "GitHub refused access. Check that the token is valid and may read the contents of the repository.",
        "limited" => "GitHub has limited requests. Wait until the next retry time before checking again.",
        "digest" => "The download did not match the published size or SHA-256 checksum. Check the release before trying again.",
        "archive" => "The package contents failed validation. Ask the publisher to check the release.",
        "changed" => "The selected release has changed. Check for updates again.",
        "version" => "The installed version could not be compared. Ask the host administrator to check the release.",
        "staff_membership" => "The staff check did not pass. Nothing was changed. Open Settings > App registrations and look at Staff check. " +
            "If the date is missing or older than seven days, add acct to access tokens in STYRIMP - MSP, sign out and sign in again as a Partner.Admin who is a directory member. " +
            "If the date is recent, ask the host administrator to run the update over SSH. It names the cause: a changed app that is not loaded yet, different directories for STYRIMP - MSP and Partner Center, or an unreadable database.",
        "interrupted" => "The request was interrupted. Check the update status before trying again.",
        "build" => "The new images could not be built. Check disk space and network access on the host.",
        "drain" => "Device work or background jobs may still be running. Wait for them to finish and try again.",
        "stop" => "The platform could not stop safely. Check the running services before trying again.",
        "backup" => "The backup failed. Check free disk space and database access on the host.",
        "migrate" => "The database migration failed. Ask the host administrator to review the migration before retrying.",
        "trial" or "ready" => "The new version did not become ready. Ask the host administrator to check the release before retrying.",
        "forward" => "The update was committed. Ask the host administrator to resume startup without restoring a backup.",
        "recovery" => "Automatic recovery could not finish. Ask the host administrator to resume the update over SSH.",
        _ => null
    };
}

internal sealed class UpdateExchange(string directory, string? installedVersion)
{
    private readonly string _request = Path.Combine(directory, "inbox", "request.json");
    private readonly string _status = Path.Combine(directory, "status.json");
    public SemaphoreSlim Writer { get; } = new(1, 1);
    public bool Queued => File.Exists(_request);

    public FileStream? Lease(string name) =>
        installedVersion is null && !Directory.Exists(directory) ? null :
            new FileStream(Path.Combine(directory, name + ".lock"), FileMode.Open, FileAccess.Read, FileShare.Read);

    public UpdateStatus Read()
    {
        if (!File.Exists(_status)) return new("unavailable", installedVersion);
        using var stream = File.OpenRead(_status);
        if (stream.Length > 256 * 1024) throw new InvalidDataException();
        var status = JsonSerializer.Deserialize<UpdateStatus>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();
        if (status.State != "preparing" || status.Progress is not { Done: >= 0, Total: > 0 and <= 536870912 } bytes
            || bytes.Done > bytes.Total)
            status = status with { Progress = null };
        if (status.InstalledVersion is null || status.InstalledRelease?.Version != status.InstalledVersion)
            status = status with { InstalledRelease = null };
        var checks = Path.Combine(directory, "checks.json");
        if (!File.Exists(checks)) return status;
        using var schedule = File.OpenRead(checks);
        if (schedule.Length > 256) throw new InvalidDataException();
        using var data = JsonDocument.Parse(schedule);
        return status with { AutomaticChecks = data.RootElement.GetProperty("enabled").GetBoolean() };
    }

    // The version to announce to administrators. An unreadable status is reported on the updates page, not here.
    public string? AnnouncedVersion()
    {
        try { return Read() is { State: "available" or "prepared" or "failed" } status ? status.Release?.Version : null; }
        catch { return null; }
    }

    public void Publish(Guid requestId, string action, UpdateRelease? release, string? token = null, bool? enabled = null)
    {
        var id = requestId.ToString("N");
        var tmp = Path.Combine(directory, "inbox", id + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(tmp, options))
            {
                object request = action switch
                {
                    "check" => new { id, action },
                    "source" => new { id, action, token },
                    "schedule" => new { id, action, enabled },
                    _ => new { id, action, version = release!.Version, releaseId = release.ReleaseId }
                };
                JsonSerializer.Serialize(stream, request);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, _request, overwrite: false);
        }
        finally { File.Delete(tmp); }
    }

    // A crash while publishing can leave an unpublished request behind, possibly with a token.
    // Nothing on the host watches for it, so the API removes it when it starts again.
    public async Task DiscardUnpublishedAsync(CancellationToken token)
    {
        await Writer.WaitAsync(token);
        try
        {
            var inbox = Path.Combine(directory, "inbox");
            if (!Directory.Exists(inbox)) return;
            foreach (var file in Directory.EnumerateFiles(inbox, "*.tmp"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) File.Delete(file);
        }
        finally { Writer.Release(); }
    }

    // The host keeps the last console result across daily checks. Import it before
    // accepting the next request, even if nobody kept the browser open.
    internal static async Task ObserveAsync(UpdateResult? result, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (result is null || !Guid.TryParseExact(result.Id, "N", out var id)) return;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617481)", token);
        if (!await db.AuditEvents.AnyAsync(e => e.TargetId == id && e.Action == "platform.update.outcome", token))
        {
            var actor = await db.AuditEvents.Where(e => e.TargetId == id && e.Action == "platform.update.requested")
                .Select(e => e.UserId).FirstOrDefaultAsync(token);
            if (actor.HasValue)
                await audit.WriteAsync(null, actor, "platform.update.outcome", "platform_update", id,
                    result.Cause is null ? "success" : "failure",
                    new { result.Action, result.State, result.Version, result.Cause, result.RolledBack, result.At }, token);
        }
        await tx.CommitAsync(token);
    }
}

internal sealed class UpdateObserver(UpdateExchange exchange, IServiceScopeFactory services) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await exchange.DiscardUnpublishedAsync(stoppingToken); }
        catch when (!stoppingToken.IsCancellationRequested) { /* The host also removes it on its next run. */ }
        string? recorded = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var result = exchange.Read().LastResult;
                if (result is null || result.Id == recorded) continue;
                await using var scope = services.CreateAsyncScope();
                await UpdateExchange.ObserveAsync(result, scope.ServiceProvider.GetRequiredService<PlatformDbContext>(),
                    scope.ServiceProvider.GetRequiredService<IAuditService>(), stoppingToken);
                recorded = result.Id;
            }
            catch when (!stoppingToken.IsCancellationRequested)
            {
                // Retry on the next tick, without logging filesystem or database details.
            }
        }
    }
}
