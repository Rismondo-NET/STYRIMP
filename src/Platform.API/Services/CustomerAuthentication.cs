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

internal static class CustomerAuthentication
{
    internal const string Scheme = "CustomerPortal";
    internal const string Selector = "SelectBearer";
    private const string Staff = JwtBearerDefaults.AuthenticationScheme;

    internal static void AddCustomerAuthentication(this IServiceCollection services, string app, string staff, string tenant)
    {
        if (!Guid.TryParse(app, out var portal) || portal == Guid.Empty || (!Guid.TryParse(staff, out var staffId) || portal == staffId) ||
            !Guid.TryParse(tenant, out var partner) || partner == Guid.Empty)
            throw new InvalidOperationException("Set a distinct customer app ID and a valid partner tenant ID.");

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
                    if (handler.CanReadToken(token) && handler.ReadJsonWebToken(token).Audiences.Any(a => Guid.TryParse(a, out var id) && id == portal))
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
                validation.ValidAudience = portal.ToString();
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
                    await context.Response.WriteAsJsonAsync(new { message = "Sign in again with multifactor authentication." });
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
        if (http.Features.Get<CustomerPerson>() != null &&
            (!Allows(http.Request.Path, http.GetEndpoint()) || http.RequestServices.GetService<ICustomerAccessHold>() == null))
        {
            http.Response.StatusCode = 403;
            await http.Response.WriteAsJsonAsync(new { message = "Access was refused. Contact your partner." });
            return;
        }
        await next(http);
    }

    internal static CustomerIdentityService? Identities(this HttpContext http) =>
        http.RequestServices.GetService<ICustomerAccessHold>() is { } hold
            ? new(http.RequestServices.GetRequiredService<PlatformDbContext>(),
                http.RequestServices.GetRequiredService<IAuditService>(), hold) : null;

    internal static async Task<ResolvedRequestContext> ResolveAsync(HttpContext http, CustomerPerson person)
    {
        var facts = await http.Identities()!.ReadAsync(person, http.RequestAborted);
        if (facts == null || IdentityStates.RoleOf(facts) is not { } role || facts.UserId is not { } user)
            throw new AccessRejectedException("Access was refused. Contact your partner.");
        return new()
        {
            UserId = user, CustomerId = facts.CustomerId, Roles = [role], AllowedModules = facts.Modules,
            EntraOid = person.ObjectId.ToString(), HomeTenantId = person.TenantId.ToString(),
            DisplayName = facts.DisplayName, Email = facts.Email, IsPartnerUser = false
        };
    }
}
