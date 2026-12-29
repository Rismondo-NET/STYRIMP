using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed record BackupValues(bool Enabled, string Time, int Keep)
{
    internal bool Valid => Keep is >= 1 and <= 90 && Time != null &&
        Regex.IsMatch(Time, @"\A(?:[01][0-9]|2[0-3]):[0-5][0-9]\z");
}

internal sealed record BackupEntry(DateTimeOffset At, long SizeBytes, bool Verified);
internal sealed record BackupResult(Guid RequestId, string State, DateTimeOffset At);
internal sealed record BackupStatus(Guid Revision, BackupValues Values, BackupResult? LastResult, BackupResult? LastRun,
    BackupResult[] Scheduled, long FreeBytes, bool LowSpace, BackupEntry[] Backups, int Total)
{
    internal BackupResult? LastScheduled => Scheduled.LastOrDefault();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 4
    };

    internal static BackupStatus? Read(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length > 65536) throw new InvalidDataException();
        var status = JsonSerializer.Deserialize<BackupStatus>(file, Options);
        if (status == null || !status.Values.Valid || status.Revision == Guid.Empty || status.FreeBytes < 0 ||
            status.Total < status.Backups.Length || status.Backups.Length > 200 || status.Scheduled.Length > 200 ||
            status.Scheduled.Any(r => r == null || r.State == "saved") ||
            status.Backups.Any(b => b == null || b.SizeBytes < 0 || b.At == default)) throw new InvalidDataException();
        foreach (var result in status.Scheduled.Cast<BackupResult?>().Append(status.LastRun).Append(status.LastResult))
            if (result != null && (result.RequestId == Guid.Empty || result.At == default ||
                result.State is not ("saved" or "verified" or "interrupted" or "failed" or "space" or "busy")))
                throw new InvalidDataException();
        return status;
    }

    internal async Task ObserveAsync(PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (LastResult == null && LastScheduled == null) return;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617484)", token);
        if (LastResult is { } result && !await db.AuditEvents.AnyAsync(
            e => e.TargetId == result.RequestId && e.Action == "backup.outcome", token))
        {
            var id = result.RequestId;
            var actor = await db.AuditEvents.Where(e => e.TargetId == id && e.Action == "backup.requested")
                .Select(e => e.UserId).FirstOrDefaultAsync(token);
            if (actor.HasValue)
                await audit.WriteAsync(null, actor, "backup.outcome", "backup", id,
                    result.State is "saved" or "verified" ? "success" : "failure", new { result.State, result.At }, token);
        }
        if (Scheduled.Length > 0)
        {
            var ids = Scheduled.Select(r => (Guid?)r.RequestId).ToArray();
            var seen = await db.AuditEvents.Where(e => e.Action == "backup.scheduled" && ids.Contains(e.TargetId))
                .Select(e => e.TargetId).ToHashSetAsync(token);
            foreach (var run in Scheduled)
                if (seen.Add(run.RequestId))
                    await audit.WriteAsync(null, null, "backup.scheduled", "backup", run.RequestId,
                        run.State == "verified" ? "success" : "failure", new { run.State, run.At }, token);
        }
        await tx.CommitAsync(token);
    }
}
