using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Certificates;

internal static class CertificateServices
{
    internal static void AddCertificateServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<CertificateFailures>();
        services.AddSingleton(new CredentialRateLimit(TimeProvider.System));
        services.AddScoped<CertificateOperations>();
        services.AddSingleton(new CertificateExchange("/var/lib/styrimp/update", configuration["STYRIMP_VERSION"]));
        if (configuration["STYRIMP_VERSION"] != "update-trial") services.AddHostedService<CertificateObserver>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, CertificateAuthentication>(
            CertificateAuthentication.Method, null);
        // Keep opaque values out of the default Entra handler and its diagnostics.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            var previous = options.Events.OnMessageReceived;
            options.Events.OnMessageReceived = context =>
            {
                if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<CertificateAccess>() is null &&
                    !CertificateAuthentication.IsMachineBearer(context.Request.Headers.Authorization.ToString()))
                    return previous(context);
                context.NoResult();
                return Task.CompletedTask;
            };
        });
    }
}

internal sealed record CertificateAccess(bool Write, string[]? AnyOf = null)
{
    internal bool Allows(CertificateCredential row) => AnyOf is null
        ? Write ? row.CanWrite : row.CanRead
        : !Write && AnyOf.Any(action => row.Actions.Contains(action));
}

// Reserve before running the handler so parallel requests cannot exceed the limit.
// Refusals release their slot. Both API groups share one bucket per credential.
internal sealed class CredentialRateLimit(TimeProvider clock)
{
    private readonly Dictionary<Guid, int> _counts = [];
    private long _minute;

    internal bool TryReserve(Guid id, HttpResponse response)
    {
        lock (_counts)
        {
            var minute = clock.GetUtcNow().ToUnixTimeSeconds() / 60;
            if (minute != _minute)
            {
                _minute = minute;
                _counts.Clear();
            }
            var count = _counts.GetValueOrDefault(id);
            if (count >= 120) return false;
            _counts[id] = count + 1;
            response.OnStarting(() =>
            {
                if (response.StatusCode is < 200 or >= 300)
                {
                    lock (_counts)
                        if (minute == _minute) _counts[id]--;
                }
                return Task.CompletedTask;
            });
            return true;
        }
    }
}

// Caddy's peer address is limited at the web edge. Bound failed requests across
// all addresses here too, including calls from the private Compose network.
internal sealed class CertificateFailures
{
    private readonly Dictionary<string, int> _counts = [];
    private long _minute;
    private int _total;

    internal bool Limited(string address, bool failed = false)
    {
        lock (_counts)
        {
            var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            if (minute != _minute)
            {
                _minute = minute;
                _total = 0;
                _counts.Clear();
            }
            var count = _counts.GetValueOrDefault(address);
            if (_total >= 300 || count >= 120) return true;
            if (failed)
            {
                _total++;
                _counts[address] = count + 1;
            }
            return false;
        }
    }
}

internal sealed partial class CertificateAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, PlatformDbContext db, CertificateFailures failures, CredentialRateLimit rate)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string Method = "ConsoleCertificate";
    private int _status = 401;

    [GeneratedRegex(@"\ABearer (?:stycert|styapi)_([a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})\.[A-Za-z0-9_-]{43}\z")]
    private static partial Regex Bearer();

    internal static bool IsMachineBearer(string header)
    {
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var value = header.AsSpan(7).TrimStart();
        return value.StartsWith("stycert_", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("styapi_", StringComparison.OrdinalIgnoreCase);
    }

    internal static string Issue(Guid id, bool certificate) =>
        $"{(certificate ? "stycert" : "styapi")}_{id:D}.{WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))}";

    internal static byte[] Hash(string value) => SHA256.HashData(Encoding.ASCII.GetBytes(value));

    internal static CertificateCredential Current(HttpContext context) => context.Features.Get<CertificateCredential>()!;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        Response.Headers.CacheControl = "no-store";
        var access = Context.GetEndpoint()?.Metadata.GetMetadata<CertificateAccess>();
        if (access is null) return AuthenticateResult.NoResult();
        var address = Context.Connection.RemoteIpAddress?.ToString() ?? "local";
        if (failures.Limited(address))
        {
            _status = 429;
            return AuthenticateResult.NoResult();
        }

        var header = Request.Headers.Authorization.ToString();
        var match = Bearer().Match(header);
        if (match.Success)
        {
            var id = Guid.ParseExact(match.Groups[1].Value, "D");
            var ct = Context.RequestAborted;
            var row = await db.CertificateCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
            if (CryptographicOperations.FixedTimeEquals(Hash(header[7..]), row?.TokenHash ?? new byte[32]) &&
                row is { RevokedAt: null } && row.ExpiresAt > DateTimeOffset.UtcNow)
            {
                if (!access.Allows(row))
                {
                    _status = 403;
                    return AuthenticateResult.NoResult();
                }

                if (!rate.TryReserve(id, Response))
                {
                    _status = 429;
                    return AuthenticateResult.NoResult();
                }
                if (await db.CertificateCredentials.Where(c => c.Id == id && c.RevokedAt == null && c.ExpiresAt > DateTimeOffset.UtcNow)
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.LastUsedAt, DateTimeOffset.UtcNow), ct) == 1)
                {
                    Context.Features.Set(row);
                    return AuthenticateResult.Success(new AuthenticationTicket(
                        new ClaimsPrincipal(new ClaimsIdentity(Method)), Method));
                }
            }
        }
        failures.Limited(address, true);
        return AuthenticateResult.NoResult();
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = _status;
        if (_status == 429) Response.Headers.RetryAfter = "60";
        return Response.WriteAsJsonAsync(new { error = _status switch
        {
            429 => "Too many requests. Wait one minute and try again.",
            403 => "This credential does not allow this action.",
            _ => "Supply a valid, unexpired API credential."
        } });
    }
}
