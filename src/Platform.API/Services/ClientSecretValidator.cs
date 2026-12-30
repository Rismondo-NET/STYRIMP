using System.Net;
using System.Text.Json;
using Platform.Core.Services;

namespace Platform.API.Services;

public sealed class ClientSecretValidator(IHttpClientFactory httpClientFactory, IConfiguration configuration) : IClientSecretValidator
{
    public async Task ValidateAsync(string key, string value, CancellationToken cancellationToken, Guid? customerId = null) =>
        await AcquireAsync(key, value, customerId, false, cancellationToken);

    internal async Task<string> AcquireAsync(string key, string value, Guid? id, bool graph, CancellationToken cancellationToken)
    {
        var isAzure = key != ClientSecretKeys.PartnerCenter;
        var tenant = configuration[isAzure ? "AzureAd:TenantId" : "PartnerCenter:TenantId"];
        var clientId = id?.ToString() ?? (key == ClientSecretKeys.Customer ? null : configuration[isAzure ? "AzureAd:ClientId" : "PartnerCenter:ClientId"]);
        if (!Guid.TryParse(tenant, out _) || !Guid.TryParse(clientId, out _))
        {
            throw new ClientSecretException("CREDENTIAL_CONFIGURATION_INVALID", "The application's fixed tenant or client ID is not configured correctly.");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var client = httpClientFactory.CreateClient("ClientSecretValidation");
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = value,
                ["scope"] = isAzure || graph ? "https://graph.microsoft.com/.default" : "https://api.partnercenter.microsoft.com/.default"
            });
            using var response = await client.SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ClientSecretException("CREDENTIAL_VALIDATION_THROTTLED",
                    "Microsoft is limiting credential validation. Wait a few minutes before trying again.", 429)
                { RetryAfter = response.Headers.RetryAfter?.ToString() };
            }
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
            {
                throw new ClientSecretException("CREDENTIAL_VALIDATION_UNAVAILABLE",
                    "Credential validation is unavailable. Try again in a few minutes.", 502);
            }
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = await ReadErrorCodeAsync(response.Content, timeout.Token);
                throw new ClientSecretException("CREDENTIAL_VALIDATION_FAILED",
                    ValidationMessage(errorCode, clientId, tenant), 400);
            }
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("access_token", out var token) ||
                token.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(token.GetString()))
            {
                throw new ClientSecretException("CREDENTIAL_VALIDATION_UNAVAILABLE",
                    "Microsoft did not confirm this client secret. Try again in a few minutes.", 502);
            }
            return token.GetString()!;
        }
        catch (ClientSecretException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClientSecretException("CREDENTIAL_VALIDATION_UNAVAILABLE", "Microsoft did not respond in time. Try again in a few minutes.", 502);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            throw new ClientSecretException("CREDENTIAL_VALIDATION_UNAVAILABLE", "Credential validation is unavailable. Try again in a few minutes.", 502);
        }
    }

    private static async Task<int?> ReadErrorCodeAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            // Inspect only structured AADSTS codes. Never retain or surface provider prose or tokens.
            using var stream = await content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error_codes", out var codes) &&
                codes.ValueKind == JsonValueKind.Array && codes.GetArrayLength() > 0 &&
                codes[0].ValueKind == JsonValueKind.Number && codes[0].TryGetInt32(out var code))
            {
                return code;
            }
        }
        catch (JsonException)
        {
            // A malformed error reply still uses the generic rejection message.
        }
        return null;
    }

    private static string ValidationMessage(int? errorCode, string clientId, string tenantId) => errorCode switch
    {
        7000215 => $"Microsoft says this is not a valid secret for application {clientId}. Copy the secret Value from Entra (Certificates & secrets), not the Secret ID.",
        7000222 => "This client secret has expired in Entra. Create a new secret and paste its Value.",
        700016 => $"Application {clientId} was not found in tenant {tenantId}. Check the configured application.",
        90002 or 900023 => $"Tenant {tenantId} was not found. Check the configured tenant.",
        _ => "Microsoft rejected this client secret. Check that it belongs to the configured application and has not expired."
    };
}
