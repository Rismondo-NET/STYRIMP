using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Platform.Core.Services;
using Platform.API.Services;

namespace Platform.API.Routes;

public static class ClientSecretRoutes
{
    private const int MaximumBodyBytes = 32768;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record Installation(Guid ExpectedRevision);
    private sealed record Correction(Guid ExpectedRevision, DateTimeOffset ExpiresAt);
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    public static IEndpointRouteBuilder MapClientSecretRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/client-secrets", async (HttpContext context,
            ClientSecretRotationService service, IConfiguration configuration, CancellationToken cancellationToken) =>
        {
            if (!IsPartnerAdmin(context))
            {
                return Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage client secrets.");
            }
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var metadata = await service.GetMetadataAsync(cancellationToken);
                var access = context.Request.Query["access"] == "true"
                    ? await ReadAccess(context, cancellationToken)
                    : null;
                return Results.Ok(MetadataResponse(metadata, configuration, access, context));
            }
            catch (ClientSecretException exception)
            {
                if (exception.RetryAfter is not null)
                {
                    context.Response.Headers.RetryAfter = exception.RetryAfter;
                }
                return Error(exception.StatusCode, exception.Code, exception.Message);
            }
            catch
            {
                return Error(503, "CREDENTIAL_STORE_UNAVAILABLE", "Client secret settings are unavailable. Check the credential volume and database.");
            }
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());

        app.MapPut("/api/v1/admin/client-secrets/{key}", async (string key, HttpContext context,
            ClientSecretRotationService service, IConfiguration configuration, CancellationToken cancellationToken) =>
        {
            if (!IsPartnerAdmin(context))
            {
                return Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage client secrets.");
            }
            context.Response.Headers.CacheControl = "no-store";
            var mediaType = context.Request.ContentType?.Split(';', 2)[0].Trim();
            if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                return Error(415, "JSON_REQUIRED", "Send the client secret replacement as JSON.");
            }
            var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
            {
                bodyLimit.MaxRequestBodySize = MaximumBodyBytes;
            }
            try
            {
                EncryptedClientSecretStore.EnsureSupported(key);
                var bytes = new byte[MaximumBodyBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await context.Request.Body.ReadAsync(bytes.AsMemory(count), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }
                    count += read;
                }
                if (count > MaximumBodyBytes)
                {
                    return Error(413, "CREDENTIAL_BODY_TOO_LARGE", "The replacement request is too large.");
                }
                var request = JsonSerializer.Deserialize<ReplaceClientSecretRequest>(bytes.AsSpan(0, count), JsonOptions);
                if (request is null || request.Value is null || request.ExpiresAt is null || request.ExpectedRevision is null)
                {
                    return Error(400, "CREDENTIAL_REQUEST_INVALID", "Enter a replacement secret, expiry date, and the current settings revision.");
                }
                var actor = context.GetRequiredResolvedRequestContext();
                var metadata = await service.ReplaceAsync(key, request.Value, request.ExpiresAt.Value,
                    request.ExpectedRevision.Value, actor.UserId, "console", null, cancellationToken, request.ClientId);
                return Results.Ok(MetadataResponse(metadata, configuration, context: context));
            }
            catch (JsonException)
            {
                return Error(400, "CREDENTIAL_REQUEST_INVALID", "Enter a valid replacement secret, expiry date, and settings revision.");
            }
            catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
            {
                return Error(413, "CREDENTIAL_BODY_TOO_LARGE", "The replacement request is too large.");
            }
            catch (ClientSecretException exception)
            {
                if (exception.RetryAfter is not null)
                {
                    context.Response.Headers.RetryAfter = exception.RetryAfter;
                }
                return Error(exception.StatusCode, exception.Code, exception.Message);
            }
            catch
            {
                return Error(503, "CREDENTIAL_ROTATION_UNAVAILABLE", "The replacement could not be confirmed. Reload the settings before trying again.");
            }
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        foreach (var action in new[] { "installation", "expiry", "check" })
        {
            app.MapPost("/api/v1/admin/client-secrets/{key}/" + action, async (string key, HttpContext context,
                ClientSecretRotationService service, IConfiguration configuration, CancellationToken token) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!IsPartnerAdmin(context))
                    return Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage client secrets.");
                if (!context.Request.HasJsonContentType()) return Error(415, "JSON_REQUIRED", "Send the change as JSON.");
                try
                {
                    var bytes = new byte[4097];
                    var n = await context.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                    if (n == bytes.Length) return Error(413, "CREDENTIAL_BODY_TOO_LARGE", "Send up to 4 KiB.");
                    var actor = context.GetRequiredResolvedRequestContext().UserId;
                    Guid revision;
                    DateTimeOffset? expiry = null;
                    if (action == "expiry")
                    {
                        var change = JsonSerializer.Deserialize<Correction>(bytes.AsSpan(0, n), Strict) ?? throw new JsonException();
                        revision = change.ExpectedRevision;
                        expiry = change.ExpiresAt;
                    }
                    else revision = JsonSerializer.Deserialize<Installation>(bytes.AsSpan(0, n), Strict)?.ExpectedRevision ?? throw new JsonException();
                    var metadata = action == "check"
                        ? await service.CheckAsync(key, revision, actor, token)
                        : await service.ChangeOverrideAsync(key, revision, actor, expiry, token);
                    return Results.Ok(MetadataResponse(metadata, configuration, context: context));
                }
                catch (JsonException)
                {
                    return Error(400, "CREDENTIAL_REQUEST_INVALID", "Check the expiry date and reload the current settings.");
                }
                catch (ClientSecretException e)
                {
                    if (e.RetryAfter != null) context.Response.Headers.RetryAfter = e.RetryAfter;
                    return Error(e.StatusCode, e.Code, e.Message);
                }
                catch { return Error(503, "CREDENTIAL_ROTATION_UNAVAILABLE", "The change could not be confirmed. Reload the settings before trying again."); }
            }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        }
        return app;
    }

    private static bool IsPartnerAdmin(HttpContext context) =>
        context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);

    internal sealed record Access(DateTimeOffset? Inventory, DateTimeOffset? Costs, DateTimeOffset? Customer,
        DateTimeOffset? StaffConfirmedAt, bool StaffConfirmationCurrent, string StaffMembership);

    private static async Task<Access> ReadAccess(HttpContext context, CancellationToken token)
    {
        var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
        var proof = context.RequestServices.GetRequiredService<StaffMembershipProof>();
        var licenses = await db.Customers.MaxAsync(c => c.LicensesLastSyncSuccessAt, token);
        var devices = await db.AutopilotPartnerCenterDevices.MaxAsync(d => (DateTimeOffset?)d.SyncedAt, token);
        var costs = await db.Set<AzureCostSync>().MaxAsync(s => s.LastSuccessAt, token);
        var customer = await db.CustomerIdentities.MaxAsync(i => i.LastSignInAt, token);
        var confirmed = await proof.ConfirmedAtAsync(token);
        return new(licenses > devices ? licenses : devices ?? licenses, costs, customer,
            confirmed, StaffMembershipProof.Current(confirmed), proof.Classify(context.User).ToString());
    }

    internal static object MetadataResponse(ClientSecretsMetadata metadata, IConfiguration configuration, Access? access = null, HttpContext? context = null) => new
    {
        access,
        metadata.Revision,
        metadata.RotationEnabled,
        Credentials = metadata.Credentials.Select(credential =>
        {
            var section = credential.Key == ClientSecretKeys.PartnerCenter ? "PartnerCenter" : "AzureAd";
            return new
            {
                credential.Key,
                TenantId = configuration[$"{section}:TenantId"],
                credential.Revision,
                credential.InstallationAvailable,
                credential.Unreadable,
                credential.ClientId,
                Replacement = credential.Replacement is { ProvenBy: { } actor } replacement &&
                    (!Guid.TryParse(context?.GetRequiredResolvedRequestContext().EntraOid, out var current) || actor != current)
                    ? replacement with { ProvenUntil = null } : credential.Replacement,
                credential.Configured,
                credential.Source,
                credential.ExpiresAt,
                credential.ChangedAt,
                credential.CheckedAt,
                credential.ExpiresSoon,
                credential.Expired
            };
        }).ToArray()
    };

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private sealed class ReplaceClientSecretRequest
    {
        public Guid? ClientId { get; init; }
        public string? Value { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public Guid? ExpectedRevision { get; init; }
    }
}
