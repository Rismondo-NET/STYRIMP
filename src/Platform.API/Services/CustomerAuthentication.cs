using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Validators;
using Platform.API.Services.Certificates;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed class OpenToCustomersMetadata;
internal sealed class CustomerAppRequired;

internal static class CustomerAuthentication
{
    internal const string Scheme = "CustomerPortal";
    internal const string Selector = "SelectBearer";
    private const string Staff = JwtBearerDefaults.AuthenticationScheme;

    private sealed record CurrentApp(Guid? Id);

    private static Guid? AppId(HttpContext http)
    {
        if (http.Features.Get<CurrentApp>() is not { } current)
        {
            Guid? id = null;
            try { id = http.RequestServices.GetRequiredService<EncryptedClientSecretStore>().CustomerId(); }
            catch (ClientSecretException)
            {
                // Invalid storage settings turn customer sign-in off. Staff requests must keep working.
            }
            current = new CurrentApp(id);
            http.Features.Set(current);
        }
        return current.Id;
    }

    internal static bool CustomerConfigured(this HttpContext http) => AppId(http).HasValue;

    internal static void AddCustomerAuthentication(this IServiceCollection services, string tenant)
    {
        Guid.TryParse(tenant, out var partner);
        services.AddHttpContextAccessor();
        services.AddOptions<JwtBearerOptions>(Scheme).Configure<IHttpContextAccessor>((options, accessor) =>
        {
            options.TokenValidationParameters.AudienceValidator = (audiences, _, _) =>
                accessor.HttpContext is { } http && AppId(http) is Guid id &&
                audiences.SequenceEqual([id.ToString()], StringComparer.Ordinal);
        });

        services.AddAuthentication(Selector)
            .AddPolicyScheme(Selector, null, options => options.ForwardDefaultSelector = http =>
            {
                var header = http.Request.Headers.Authorization.ToString();
                if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || CertificateAuthentication.IsMachineBearer(header))
                    return Staff;
                var token = header[7..].Trim();
                var handler = new JsonWebTokenHandler();
                try
                {
                    if (AppId(http) is Guid portal && handler.CanReadToken(token) && handler.ReadJsonWebToken(token).Audiences.Any(a => Guid.TryParse(a, out var id) && id == portal))
                        return Scheme;
                }
                catch (Exception ex) when (ex is ArgumentException or SecurityTokenException or System.Text.Json.JsonException)
                {
                    // The staff handler rejects unreadable tokens. Never retry a failed authentication.
                }
                return Staff;
            })
            .AddJwtBearer(Scheme, options =>
            {
                options.Authority = "https://login.microsoftonline.com/organizations/v2.0";
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                var validation = options.TokenValidationParameters;
                validation.IgnoreTrailingSlashWhenValidatingAudience = false;
                validation.ValidateIssuerSigningKey = true;
                validation.EnableAadSigningKeyIssuerValidation();
                // The library permits keys without an issuer. Require scoped metadata as well.
                var validateKey = validation.IssuerSigningKeyValidatorUsingConfiguration;
                validation.IssuerSigningKeyValidatorUsingConfiguration = (key, token, parameters, configuration) =>
                    configuration is OpenIdConnectConfiguration metadata && !string.IsNullOrEmpty(key.KeyId) &&
                    metadata.JsonWebKeySet?.Keys.FirstOrDefault(k => k.Kid == key.KeyId)?.AdditionalData
                        .TryGetValue("issuer", out var issuer) == true && !string.IsNullOrWhiteSpace(issuer?.ToString()) &&
                    validateKey(key, token, parameters, configuration);
                validation.IssuerValidator = (issuer, token, _) =>
                    token is JsonWebToken jwt && jwt.TryGetPayloadValue<string>("tid", out var tid) &&
                    Guid.TryParseExact(tid, "D", out var id) && issuer == $"https://login.microsoftonline.com/{id:D}/v2.0"
                        ? issuer : throw new SecurityTokenInvalidIssuerException("The sign-in issuer is invalid.");
                options.Events.OnTokenValidated = context =>
                {
                    var portal = AppId(context.HttpContext) ?? Guid.Empty;
                    var (person, refusal) = CustomerToken.Read(context.Principal!.Claims.ToArray(), portal, partner);
                    if (person == null)
                    {
                        context.HttpContext.Features.Set(new Refused(refusal));
                        context.Fail("Customer sign-in was refused.");
                    }
                    else
                    {
                        context.HttpContext.Features.Set(person);
                        // No downstream role check can see the token's roles.
                        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(Scheme));
                    }
                    return Task.CompletedTask;
                };
                options.Events.OnChallenge = async context =>
                {
                    if (context.HttpContext.Features.Get<Refused>()?.Reason != TokenRefusal.NoMfa) return;
                    context.HandleResponse();
                    context.Response.StatusCode = 401;
                    await context.Response.WriteAsJsonAsync(new { code = "mfa_required", message = "Sign in again with multifactor authentication." });
                };
            });
    }

    private sealed record Refused(TokenRefusal? Reason);

    internal static T OpenToCustomers<T>(this T builder) where T : IEndpointConventionBuilder =>
        builder.WithMetadata(new OpenToCustomersMetadata());

    internal static bool Allows(PathString path, Endpoint? endpoint) =>
        !path.StartsWithSegments("/api/admin") && !path.StartsWithSegments("/api/v1/admin") &&
        endpoint?.Metadata.GetMetadata<OpenToCustomersMetadata>() != null;

    internal static async Task Guard(HttpContext http, RequestDelegate next)
    {
        if (http.Features.Get<CustomerPerson>() != null && !Allows(http.Request.Path, http.GetEndpoint()))
        {
            http.Response.StatusCode = 403;
            await http.Response.WriteAsJsonAsync(new { message = "Access was refused. Contact your partner." });
            return;
        }
        await next(http);
    }

    internal static CustomerIdentityService Identities(this HttpContext http) =>
        http.RequestServices.GetRequiredService<CustomerIdentityService>();

    internal static async Task<ResolvedRequestContext> ResolveAsync(HttpContext http, CustomerPerson person)
    {
        var facts = await http.Identities().ReadAsync(person, http.RequestAborted);
        if (facts == null || IdentityStates.RoleOf(facts) is not { } role || facts.UserId is not { } user)
            throw new AccessRejectedException("Access was refused. Contact your partner.");
        return new()
        {
            UserId = user, CustomerId = facts.CustomerId, Roles = [role], AllowedModules = facts.Modules,
            MayRequestChanges = facts.MayRequestChanges,
            EntraOid = person.ObjectId.ToString(), HomeTenantId = person.TenantId.ToString(),
            DisplayName = facts.DisplayName, Email = facts.Email, IsPartnerUser = false
        };
    }
}
