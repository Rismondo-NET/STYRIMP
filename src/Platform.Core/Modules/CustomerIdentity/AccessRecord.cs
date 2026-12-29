using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.CustomerIdentity;

internal sealed record Restriction(Guid Id, string Tenant, bool Suspended, bool Portal, string[] Allowed, string[] Disabled, bool Held);
internal sealed record PersonRestriction(Guid Customer, Guid Tenant, Guid Object, Guid? User, IdentityState State,
    string? Role, string? Guest, string? Home, bool Blocked);
internal sealed record AccessRecord(Guid Installation, long Counter, Restriction[] Customers, PersonRestriction[] People)
{
    internal static async Task<AccessRecord> Capture(PlatformDbContext db, AccessState state, CancellationToken token) =>
        new(state.Installation, state.Counter,
            await db.Customers.AsNoTracking().OrderBy(c => c.Id).Select(c => new Restriction(c.Id, c.TenantId,
                c.Status != "active", c.PortalSignInEnabled, c.AllowedModules, c.DisabledModules, c.AccessHold)).ToArrayAsync(token),
            await db.CustomerIdentities.AsNoTracking().OrderBy(i => i.Id).Select(i => new PersonRestriction(i.CustomerId,
                i.TenantId, i.ObjectId, i.UserId, i.Status, i.Role, i.GuestKey, i.GuestHomeTenant, i.GuestBlocked)).ToArrayAsync(token));
}

// The digest catches accidental damage, including a change to a valid status. Only root may supply a copy.
public sealed class AccessRecordStore(string directory)
{
    private sealed record Envelope(AccessRecord Record, string Digest);
    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false
    };
    private readonly string path = Path.Combine(directory, "current.json");
    private (DateTime Written, DateTime Created, long Size)? stamp;
    private AccessRecord? cached;

    private static string Digest(AccessRecord value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Options)));

    internal static AccessRecord? Decode(Stream stream)
    {
        try
        {
            if (JsonSerializer.Deserialize<Envelope>(stream, Options) is not { Record: var r } envelope ||
                r.Installation == Guid.Empty || r.Counter < 0 || r.Counter == long.MaxValue || envelope.Digest != Digest(r) ||
                r.Customers.Any(c => c == null || c.Id == Guid.Empty || string.IsNullOrWhiteSpace(c.Tenant) ||
                    c.Allowed.Any(string.IsNullOrWhiteSpace) || c.Disabled.Any(string.IsNullOrWhiteSpace)) ||
                r.People.Any(p => p == null || !Enum.IsDefined(p.State) || p.Object == Guid.Empty || p.Tenant == Guid.Empty ||
                    (p.State is IdentityState.Approved or IdentityState.Suspended ? !IdentityStates.IsAssignable(p.Role) : p.Role != null) ||
                    (p.Guest == null) != (p.Home == null) || p.Blocked && p.Guest == null)) return null;
            return r;
        }
        catch (JsonException) { return null; }
    }

    internal (bool Exists, AccessRecord? Record) Read()
    {
        lock (this)
        {
            try
            {
                var info = new FileInfo(path);
                var current = (info.LastWriteTimeUtc, info.CreationTimeUtc, info.Length);
                if (stamp != current)
                {
                    using var file = File.OpenRead(path);
                    cached = Decode(file);
                    stamp = current;
                }
                return (true, cached);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stamp = null;
                return (ex is not (FileNotFoundException or DirectoryNotFoundException), null);
            }
        }
    }

    internal bool Write(AccessRecord record)
    {
        lock (this)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var temp = Path.Combine(directory, Guid.NewGuid().ToString("N"));
                try
                {
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using (var file = new FileStream(temp, options))
                    {
                        JsonSerializer.Serialize(file, new Envelope(record, Digest(record)), Options);
                        file.Flush(true);
                    }
                    File.Move(temp, path, true);
                    stamp = null;
                    if (!OperatingSystem.IsLinux()) return true;
                    var fd = open(directory, 0);
                    if (fd < 0) return false;
                    try { return fsync(fd) == 0; }
                    finally { close(fd); }
                }
                finally { File.Delete(temp); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    [DllImport("libc")] private static extern int open(string path, int flags);
    [DllImport("libc")] private static extern int fsync(int fd);
    [DllImport("libc")] private static extern int close(int fd);
}
