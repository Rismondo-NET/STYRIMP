using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Core.Services;
using Platform.Core.Models;
using System.Security.Claims;
using System.Text.Json;

namespace Platform.API.Services;

internal delegate Guid MspAudience();
internal sealed record StaffSubject(string Value);

internal static class MspAppAuthentication
{
    private const string ObjectId = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    // The pairwise subject (NameIdentifier) can differ across app registrations.
    internal static Guid TrialActor(HttpContext? context) => DirectoryObjectId(context?.User);

    internal static Guid DirectoryObjectId(ClaimsPrincipal? user) =>
        user?.Claims.Where(c => c.Type is "oid" or ObjectId).ToArray() is [var oid] &&
        oid.Value.Length == 36 && Guid.TryParseExact(oid.Value, "D", out var actor) ? actor : Guid.Empty;

    // Mapping can collapse duplicate JSON keys, flatten arrays and map other claims to
    // NameIdentifier. Only the literal sub of this validated token can identify an old row.
    private static bool TryReadStaffIdentity(JsonWebToken jwt, out StaffSubject? subject)
    {
        subject = null;
        try
        {
            using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var claims = payload.RootElement;
            if (claims.TryGetProperty("oid", out var raw) == claims.TryGetProperty(ObjectId, out var mapped))
                return false;
            var id = raw.ValueKind == JsonValueKind.Undefined ? mapped : raw;
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 36 } value ||
                !Guid.TryParseExact(value, "D", out var oid) || oid == Guid.Empty)
                return false;
            if (!claims.TryGetProperty("sub", out var sub)) return true;
            if (sub.ValueKind != JsonValueKind.String || sub.GetString() is not { Length: > 0 } key || key.Any(char.IsControl))
                return false;
            subject = new StaffSubject(key);
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static void AddMspAuthentication(this IServiceCollection services, string clientId)
    {
        services.AddSingleton<MspAudience>(sp =>
        {
            var accessor = sp.GetRequiredService<IHttpContextAccessor>();
            return () =>
            {
                if (accessor.HttpContext is not { } http) return Guid.Empty;
                try
                {
                    if (http.Features.Get<MspActivation>() is not { } active)
                    {
                        active = http.RequestServices.GetRequiredService<EncryptedClientSecretStore>().Msp();
                        if (active.ClientId == Guid.Empty && active.Generation == Guid.Empty && Guid.TryParse(clientId, out var id))
                            active = active with { ClientId = id };
                        http.Features.Set(active);
                    }
                    // A missed confirmation closes staff access even if recovery cannot write.
                    // Only a published rollback can make the previous audience active again.
                    if (active.ConfirmBy is { } deadline &&
                        (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow() > deadline)
                        return Guid.Empty;
                    return active.ClientId;
                }
                catch (ClientSecretException) { return Guid.Empty; }
            };
        });
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .PostConfigure<MspAudience>((options, current) =>
            {
                options.IncludeErrorDetails = false;
                var validated = options.Events.OnTokenValidated;
                options.Events.OnTokenValidated = async context =>
                {
                    await validated(context);
                    if (context.Result?.Failure != null) return;
                    if (context.SecurityToken is not JsonWebToken jwt || DirectoryObjectId(context.Principal) == Guid.Empty ||
                        !TryReadStaffIdentity(jwt, out var subject))
                        context.Fail("Invalid staff identity.");
                    else if (subject != null)
                        context.HttpContext.Features.Set(subject);
                };
                options.TokenValidationParameters.AudienceValidator = (audiences, _, _) =>
                    MspAppTrial.IsAudience(audiences, current());
            });
    }

    // Never dispatch the proposed app token through an authentication scheme. Work with a
    // private copy so this validation cannot change the bearer accepted on another request.
    internal static async Task<MspTrialRefusal?> ValidateTrialAsync(IServiceProvider services, string raw,
        MspTrialTicket ticket, CancellationToken token)
    {
        var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
        var parameters = options.TokenValidationParameters.Clone();
        var tenant = Guid.Parse(services.GetRequiredService<IConfiguration>()["AzureAd:TenantId"]!);
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        if (!handler.CanReadToken(raw) || raw.Count(c => c == '.') != 2) return MspTrialRefusal.WrongApp;
        var jwt = handler.ReadJsonWebToken(raw);
        if (jwt.Issuer != $"https://login.microsoftonline.com/{tenant:D}/v2.0" &&
            jwt.Issuer != $"https://sts.windows.net/{tenant:D}/") return MspTrialRefusal.WrongTenant;
        parameters.AudienceValidator = (audiences, _, _) => MspAppTrial.IsAudience(audiences, ticket.ClientId);
        parameters.ValidateAudience = parameters.RequireSignedTokens = parameters.ValidateIssuer = parameters.ValidateLifetime = true;
        if (options.ConfigurationManager is BaseConfigurationManager manager)
            parameters.ConfigurationManager = manager;
        else
        {
            var metadata = await options.ConfigurationManager!.GetConfigurationAsync(token);
            parameters.IssuerSigningKeys = metadata.SigningKeys;
            parameters.ValidIssuers = [metadata.Issuer];
        }
        var result = await handler.ValidateTokenAsync(raw, parameters);
        if (!result.IsValid) return MspTrialRefusal.WrongApp;
        if (!TryReadStaffIdentity(jwt, out _)) return MspTrialRefusal.OtherPerson;
        string[] Values(params string[] names) => jwt.Claims.Where(c => names.Contains(c.Type, StringComparer.Ordinal))
            .Select(c => c.Value).ToArray();
        // Match the role allow-list applied by the normal provisioning route.
        if (Values("roles", System.Security.Claims.ClaimTypes.Role).Any(role => role is not ("Partner.Admin" or "Partner.DeviceOperator") &&
            !CustomerRoles.All.Contains(role, StringComparer.Ordinal))) return MspTrialRefusal.NoAdminRole;
        return MspAppTrial.Check(new(Values("aud"), Values("azp", "appid"), Values("tid", "http://schemas.microsoft.com/identity/claims/tenantid"),
            Values("oid", ObjectId),
            Values("roles"), Values("scp"), Values("idtyp"), Values("acct"),
            Values("idp", "http://schemas.microsoft.com/identity/claims/identityprovider"), Values("iat")),
            ticket, tenant, (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
    }
}
