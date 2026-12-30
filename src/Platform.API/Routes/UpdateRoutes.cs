using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Routes;

public static class UpdateRoutes
{
    private sealed record Selection(string? Version, long? ReleaseId);
    private sealed record Schedule(bool? Enabled);
    private sealed record Source(string? Token);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static IEndpointRouteBuilder MapUpdateRoutes(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/v1/admin/updates").RequireAuthorization();
        routes.MapGet("", async (HttpContext context, UpdateExchange exchange, PlatformDbContext db,
            IAuditService audit, CancellationToken token) =>
        {
            if (!IsAdmin(context)) return Forbidden();
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var status = exchange.Read();
                await UpdateExchange.ObserveAsync(status.LastResult, db, audit, token);
                return Results.Ok(status);
            }
            catch { return Unavailable(); }
        });

        foreach (var action in new[] { "check", "prepare", "install", "cancel", "source", "schedule" })
        {
            routes.MapPost("/" + action, async (HttpContext context, UpdateExchange exchange, GeneralSettingsExchange settings, PlatformDbContext db,
                DeviceOperationReader operations, IAuditService audit, CancellationToken token) =>
            {
                if (!IsAdmin(context)) return Forbidden();
                context.Response.Headers.CacheControl = "no-store";
                if (!context.Request.HasJsonContentType())
                    return Error(415, "JSON_REQUIRED", "Send the update request as JSON.");
                if (!await exchange.Writer.WaitAsync(0, token)) return Busy();
                try
                {
                    var bytes = new byte[4097];
                    var size = await context.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                    if (size == bytes.Length) return Error(413, "UPDATE_SIZE", "The update request is too large.");
                    var source = action == "source" ? JsonSerializer.Deserialize<Source>(bytes.AsSpan(0, size), JsonOptions) : null;
                    var schedule = action == "schedule" ? JsonSerializer.Deserialize<Schedule>(bytes.AsSpan(0, size), JsonOptions) : null;
                    if (action == "schedule" && schedule?.Enabled == null)
                        return Error(400, "UPDATE_SCHEDULE_INVALID", "Choose whether to check for updates daily.");
                    var selection = action is "source" or "schedule" ? new Selection(null, null)
                        : JsonSerializer.Deserialize<Selection>(bytes.AsSpan(0, size), JsonOptions);
                    Array.Clear(bytes);
                    // An empty token removes the stored credential.
                    if (action == "source" && !(source?.Token is { } value && Regex.IsMatch(value, @"\A[A-Za-z0-9_]{0,512}\z")))
                        return Error(400, "UPDATE_SOURCE_INVALID", "Paste the complete GitHub token.");
                    if (selection is null || action is not ("source" or "schedule") && (action == "check"
                        ? selection.Version != null || selection.ReleaseId != null
                        : selection.Version is null || selection.ReleaseId is null or <= 0))
                        return Invalid();

                    // Host maintenance can change the same settings. Do not queue a token behind it.
                    using var maintenance = exchange.Lease("maintenance");
                    using var lease = exchange.Lease("queue");
                    var status = exchange.Read();
                    await UpdateExchange.ObserveAsync(status.LastResult, db, audit, token);
                    if (status.State == "unavailable" || status.State == "unconfigured" && action is not ("source" or "schedule"))
                        return Error(503, "UPDATE_UNAVAILABLE", status.Message!);
                    if (exchange.Queued || settings.Pending || settings.BackingUp || status.State is "checking" or "preparing" or "installing" or "recovery")
                        return Busy();
                    if (action == "source" && status.State == "prepared")
                        return Error(409, "UPDATE_PREPARED", "Install or discard the downloaded release before changing the update source.");
                    if (action == "schedule" && status.AutomaticChecks == null) return Unavailable();
                    if (action != "schedule" && ((status.State == "prepared") != (action is "install" or "cancel")
                        || action is not ("check" or "source") && (status.Release?.Version != selection.Version
                            || status.Release?.ReleaseId != selection.ReleaseId)))
                        return Error(409, "UPDATE_CHANGED", UpdateStatus.Explain("changed")!);
                    if ((action is "check" or "prepare" || source is { Token.Length: > 0 }) && status.RetryAt > DateTimeOffset.UtcNow)
                        return Error(429, "UPDATE_LIMITED", UpdateStatus.Explain("limited")!);
                    if (action == "install" && UpdateGuard.MspBusy(context.RequestServices))
                        return Error(409, "UPDATE_MSP_BUSY", "Confirm the new staff app or recover it over SSH before installing.");
                    if (action == "install" && await UpdateGuard.IsBusyAsync(db, operations, token))
                        return Error(409, "UPDATE_DEVICE_WORK", UpdateStatus.Explain("drain")!);

                    var actor = context.GetRequiredResolvedRequestContext().UserId;
                    var id = Guid.NewGuid();
                    await audit.WriteAsync(null, actor, "platform.update.requested", "platform_update", id, "requested",
                        new { action, selection.Version, selection.ReleaseId, enabled = schedule?.Enabled,
                            disconnect = source is null ? (bool?)null : source.Token == "" }, token);
                    try { exchange.Publish(id, action, status.Release, source?.Token, schedule?.Enabled); }
                    catch
                    {
                        await audit.WriteAsync(null, actor, "platform.update.outcome", "platform_update", id, "failure",
                            new { action, cause = "publication" }, CancellationToken.None);
                        return Unavailable();
                    }
                    return Results.Accepted(value: new { requestId = id.ToString("N") });
                }
                catch (JsonException) { return Invalid(); }
                catch (IOException) { return Busy(); }
                catch { return Unavailable(); }
                finally { exchange.Writer.Release(); }
            });
        }
        return app;
    }

    private static bool IsAdmin(HttpContext context) =>
        context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult Forbidden() => Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage platform updates.");
    private static IResult Invalid() => Error(400, "UPDATE_INVALID", "Select the release shown on the Platform updates page.");
    private static IResult Busy() => Error(409, "UPDATE_BUSY", "Another update request is in progress. Wait for it to finish.");
    private static IResult Unavailable() => Error(503, "UPDATE_UNAVAILABLE", "Update status could not be confirmed. Check the updater and database before trying again.");
}
