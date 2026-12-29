using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Routes;

public static class GeneralSettingsRoutes
{
    private sealed record Change(Guid Revision, GeneralValues Values, bool ConfirmDeviceChanges);
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 3
    };

    public static void MapGeneralSettingsRoutes(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/general").RequireAuthorization();
        group.MapGet("", ReadAsync);
        group.MapPost("", SubmitAsync);
    }

    private static bool IsAdmin(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        return context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
    }

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult Forbidden() => Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage general settings.");
    private static IResult Busy() => Error(409, "PLATFORM_BUSY", "Wait for maintenance, device operations and background work to finish, then try again.");
    private static IResult Invalid() => Error(400, "SETTINGS_INVALID", "Check the host names and confirm any change to device permissions.");
    private static IResult Unavailable() => Error(503, "SETTINGS_UNAVAILABLE", "Could not confirm settings. Check the host service and try again.");

    private static GeneralValues Current(string external, string customer, IConfiguration configuration, DeviceOperationQueue jobs) =>
        new(external, DeviceProviderWrites.AreEnabled(configuration), jobs.Enabled, customer);

    private static async Task<IResult> ReadAsync(HttpContext context, GeneralSettingsExchange exchange,
        CertificateExchange certificates, IConfiguration configuration, DeviceOperationQueue jobs,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        try
        {
            var status = exchange.Read();
            await GeneralSettingsExchange.ObserveAsync(status?.LastResult, db, audit, token);
            string[]? dnsNames = null;
            var host = certificates.Enabled ? certificates.Host() : null;
            if (host != null)
            {
                try { dnsNames = (await certificates.ServedAsync(host, token)).DnsNames; }
                catch (CertificateRefusal) { }
            }
            return Results.Ok(new
            {
                values = Current(status?.ExternalHostname ?? host?.ExternalHostname ?? "",
                    status?.CustomerHostname ?? host?.CustomerHostname ?? "", configuration, jobs),
                consoleAddress = configuration["STYRIMP_PUBLIC_URL"], version = configuration["STYRIMP_VERSION"],
                dnsNames, automatic = host != null && host.SavedFingerprint == null, revision = status?.Revision, lastResult = status?.LastResult,
                pending = exchange.Pending, recovering = exchange.Recovering
            });
        }
        catch { return Unavailable(); }
    }

    private static async Task<IResult> SubmitAsync(HttpContext context, GeneralSettingsExchange exchange,
        UpdateExchange updates, CertificateExchange certificates, IConfiguration configuration, DeviceOperationQueue jobs,
        PlatformDbContext db, DeviceOperationReader operations, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        if (!context.Request.HasJsonContentType()) return Error(415, "JSON_REQUIRED", "Send settings as JSON.");
        var buffer = new byte[4097];
        var n = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (n == buffer.Length) return Error(413, "SETTINGS_SIZE", "Send up to 4 KiB of settings.");
        Change? change;
        try { change = JsonSerializer.Deserialize<Change>(buffer.AsSpan(0, n), Strict); }
        catch (JsonException) { return Invalid(); }
        static bool InvalidHost(string name) => name.Length > 253 || (name.Length > 0 &&
            (IPAddress.TryParse(name, out _) || name.All(c => c == '.' || char.IsAsciiDigit(c)) ||
             !Regex.IsMatch(name, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")));
        if (change?.Values?.ExternalHostname is not { } name || InvalidHost(name) ||
            InvalidHost(change.Values.CustomerHostname ?? "")) return Invalid();

        if (!await updates.Writer.WaitAsync(0, token)) return Busy();
        try
        {
            if (!exchange.Enabled) return Unavailable();
            using var lease = exchange.Lease();
            if (exchange.Pending || exchange.BackingUp || certificates.Pending || updates.Queued ||
                updates.Read().State is "checking" or "preparing" or "installing" or "recovery" ||
                await db.CertificateDeployments.AnyAsync(d => d.State == "installing", token) ||
                await UpdateGuard.IsBusyAsync(db, operations, token)) return Busy();
            var status = exchange.Read();
            if (status == null) return Unavailable();
            await GeneralSettingsExchange.ObserveAsync(status.LastResult, db, audit, token);
            if (status.Revision != change.Revision)
                return Error(409, "SETTINGS_CHANGED", "Settings changed. Reload the page and review the current values.");
            var current = Current(status.ExternalHostname, status.CustomerHostname, configuration, jobs);
            // Older clients omit the customer name. Only an explicit empty string removes it.
            var customer = change.Values.CustomerHostname ?? status.CustomerHostname;
            change = change with { Values = change.Values with { CustomerHostname = customer } };
            if (current == change.Values || change.ConfirmDeviceChanges != (!current.DeviceChanges && change.Values.DeviceChanges))
                return Invalid();
            if ((customer.Length > 0 && customer == name) ||
                Uri.TryCreate(configuration["STYRIMP_PUBLIC_URL"], UriKind.Absolute, out var address) &&
                (name.Equals(address.Host, StringComparison.OrdinalIgnoreCase) ||
                 customer.Equals(address.Host, StringComparison.OrdinalIgnoreCase)))
                return Error(400, "HOSTNAME_DUPLICATE", "Use different names for the console, external address and customer portal.");

            var actor = context.GetRequiredResolvedRequestContext().UserId;
            var id = Guid.NewGuid();
            await audit.WriteAsync(null, actor, "settings.requested", "general_settings", id, "requested",
                new { previous = current, change.Values }, token);
            try { exchange.Publish(id, status.Revision, current, change.Values, change.ConfirmDeviceChanges); }
            catch
            {
                await audit.WriteAsync(null, actor, "settings.outcome", "general_settings", id, "failure",
                    new { state = "publication" }, CancellationToken.None);
                return Unavailable();
            }
            return Results.Accepted(value: new { requestId = id });
        }
        catch (IOException) { return Busy(); }
        catch { return Unavailable(); }
        finally { updates.Writer.Release(); }
    }
}
