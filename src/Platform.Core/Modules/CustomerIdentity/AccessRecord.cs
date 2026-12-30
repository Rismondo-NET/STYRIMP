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
    string? Role, string? Guest, string? Home, bool Blocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MayRequestChanges = false);
internal sealed record GuestRestriction(Guid User, Guid Customer, string Oid, string Home, DateTimeOffset At);
internal sealed record AccessRecord(Guid Installation, long Counter, Restriction[] Customers, PersonRestriction[] People,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GuestRestriction[]? SuspendedGuests = null)
{
    internal static async Task<AccessRecord> Capture(PlatformDbContext db, AccessState state, CancellationToken token)
    {
        // Keep the original guest key even when a restored user is already linked to customer sign-in.
        var guests = await (from u in db.Users.AsNoTracking()
                            where u.GuestSuspendedAt != null && u.CustomerId != null && db.Customers.Any(c => c.Id == u.CustomerId)
                            join i in db.CustomerIdentities.Where(i => i.GuestBlocked) on u.Id equals i.UserId into links
                            from link in links.DefaultIfEmpty()
                            orderby u.Id
                            select new GuestRestriction(u.Id, u.CustomerId!.Value, link.GuestKey ?? u.EntraOid,
                                link.GuestHomeTenant ?? u.HomeTenantId, u.GuestSuspendedAt!.Value)).ToArrayAsync(token);
        return new(state.Installation, state.Counter,
            await db.Customers.AsNoTracking().OrderBy(c => c.Id).Select(c => new Restriction(c.Id, c.TenantId,
                c.Status != "active", c.PortalSignInEnabled, c.AllowedModules, c.DisabledModules, c.AccessHold)).ToArrayAsync(token),
            await db.CustomerIdentities.AsNoTracking().OrderBy(i => i.Id).Select(i => new PersonRestriction(i.CustomerId,
                i.TenantId, i.ObjectId, i.UserId, i.Status, i.Role, i.GuestKey, i.GuestHomeTenant, i.GuestBlocked, i.MayRequestChanges)).ToArrayAsync(token),
            guests.Length == 0 ? null : guests);
    }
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
                    p.MayRequestChanges && (p.Role == null || p.User == null) ||
                    (p.Guest == null) != (p.Home == null) || p.Blocked && p.Guest == null)) return null;
            if (r.SuspendedGuests is { } guests &&
                (guests.Length == 0 || guests.Any(g => g == null || g.User == Guid.Empty || g.Customer == Guid.Empty ||
                    !r.Customers.Any(c => c.Id == g.Customer) || string.IsNullOrWhiteSpace(g.Oid) ||
                    string.IsNullOrWhiteSpace(g.Home) || g.Oid.Any(char.IsControl) || g.Home.Any(char.IsControl) ||
                    g.At == default || g.At.Offset != TimeSpan.Zero) ||
                guests.DistinctBy(g => g.User).Count() != guests.Length ||
                guests.DistinctBy(g => (g.Oid, g.Home)).Count() != guests.Length)) return null;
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
