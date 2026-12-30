using System.Text.Json;
using System.Text.Json.Serialization;
using Platform.Core.Services;
using Platform.API.Services;

namespace Platform.API.Routes;

internal static class AppReplacementRoutes
{
    private sealed record Step(Guid ExpectedRevision);
    private sealed class TrialResult
    {
        public required string Ticket { get; init; }
        public string? Token { get; init; }
        public string? Error { get; init; }
    }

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
                var trial = key == ClientSecretKeys.AzureAd && step is "trial" or "trial-result";
                if (!trial && step is not ("prepare" or "review" or "discard" or "switch" or "back" or "finish"))
                    return jsonError(400, "APP_STEP_INVALID", "Choose a step in App registrations.");
                var bytes = new byte[step == "trial-result" ? 65537 : step == "prepare" ? 32769 : 4097];
                var count = await http.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
                if (count == bytes.Length) return jsonError(413, "CREDENTIAL_BODY_TOO_LARGE", "The app change request is too large.");
                var oid = MspAppAuthentication.TrialActor(http);
                if (trial && oid == Guid.Empty) return jsonError(403, "PARTNER_ADMIN_REQUIRED", "Sign in again as an administrator.");
                if (step == "trial-result")
                {
                    using var document = JsonDocument.Parse(bytes.AsMemory(0, count),
                        new JsonDocumentOptions { AllowDuplicateProperties = false });
                    if (document.RootElement.ValueKind != JsonValueKind.Object ||
                        document.RootElement.EnumerateObject().Count() != 2) throw new JsonException();
                    var body = document.RootElement.Deserialize<TrialResult>(Strict);
                    if (body?.Ticket?.Length != 64 || (body.Token == null) == (body.Error == null) ||
                        body.Error is not (null or "Microsoft" or "Refresh") || body.Token == "") throw new JsonException();
                    var error = await service.CompleteTrialAsync(body.Ticket, actor.UserId, oid, body.Token == null ? null :
                        (ticket, ct) => MspAppAuthentication.ValidateTrialAsync(http.RequestServices, body.Token, ticket, ct), token);
                    return Results.Ok(new { passed = error == null, message = error });
                }
                var input = step == "prepare"
                    ? JsonSerializer.Deserialize<Preparation>(bytes.AsSpan(0, count), Strict) ?? throw new JsonException() : null;
                var revision = input?.ExpectedRevision ??
                    JsonSerializer.Deserialize<Step>(bytes.AsSpan(0, count), Strict)?.ExpectedRevision ?? throw new JsonException();
                if (step == "trial") return Results.Ok(await service.StartTrialAsync(revision, actor.UserId, oid, token));
                var result = await service.ChangeAppAsync(key, step, revision, actor.UserId, token,
                    input?.ClientId, input?.Value, input?.ExpiresAt, objectId: oid);
                return Results.Ok(new { settings = ClientSecretRoutes.MetadataResponse(result.Metadata, config, context: http), result.Impact });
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
