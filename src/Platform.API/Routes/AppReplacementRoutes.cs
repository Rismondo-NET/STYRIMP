using System.Text.Json;
using System.Text.Json.Serialization;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class AppReplacementRoutes
{
    private sealed record Step(Guid ExpectedRevision);
    private sealed class Preparation
    {
        public required Guid ExpectedRevision { get; init; }
        public required Guid ClientId { get; init; }
        public required string Value { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true
    };

    internal static void MapAppReplacementRoutes(this IEndpointRouteBuilder app, Func<int, string, string, IResult> jsonError)
    {
        app.MapPost("/api/v1/admin/client-secrets/{key}/app/{step}", async (string key, string step, HttpContext http,
            ClientSecretRotationService service, IConfiguration config, CancellationToken token) =>
        {
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonError(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can replace apps.");
            http.Response.Headers.CacheControl = "no-store";
            if (!http.Request.HasJsonContentType()) return jsonError(415, "JSON_REQUIRED", "Send the change as JSON.");
            try
            {
                ClientSecretRotationService.EnsureReplaceable(key);
                if (step is not ("prepare" or "review" or "discard" or "switch" or "back" or "finish"))
                    return jsonError(400, "APP_STEP_INVALID", "Choose a step in App registrations.");
                var bytes = new byte[step == "prepare" ? 32769 : 4097];
                var count = await http.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                if (count == bytes.Length) return jsonError(413, "CREDENTIAL_BODY_TOO_LARGE", "The app change request is too large.");
                var input = step == "prepare"
                    ? JsonSerializer.Deserialize<Preparation>(bytes.AsSpan(0, count), Strict) ?? throw new JsonException() : null;
                var revision = input?.ExpectedRevision ??
                    JsonSerializer.Deserialize<Step>(bytes.AsSpan(0, count), Strict)?.ExpectedRevision ?? throw new JsonException();
                var result = await service.ChangeAppAsync(key, step, revision, actor.UserId, token,
                    input?.ClientId, input?.Value, input?.ExpiresAt);
                return Results.Ok(new { settings = ClientSecretRoutes.MetadataResponse(result.Metadata, config), result.Impact });
            }
            catch (JsonException) { return jsonError(400, "APP_DETAILS_INVALID", "Check the app details and reload the current settings."); }
            catch (ClientSecretException ex)
            {
                if (ex.RetryAfter != null) http.Response.Headers.RetryAfter = ex.RetryAfter;
                return jsonError(ex.StatusCode, ex.Code, ex.Message);
            }
            catch { return jsonError(503, "APP_CHANGE_UNAVAILABLE", "Could not confirm the change. Reload App registrations and check the database and storage."); }
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }
}
