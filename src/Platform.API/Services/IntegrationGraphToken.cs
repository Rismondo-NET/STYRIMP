using System.Net;
using System.Text.Json;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed class GraphSignInProblem(string code, TimeSpan? retry = null, HttpStatusCode? status = null)
    : Exception(code)
{
    internal TimeSpan? Retry => retry;
    internal HttpStatusCode? Status => status;
}

internal sealed class IntegrationGraphToken(HttpClient http, IConfiguration config, IRuntimeClientSecrets secrets,
    PartnerCenterTokenCache cache)
{
    internal static Guid? TenantId(IConfiguration config) =>
        Guid.TryParse(config["PartnerCenter:TenantId"], out var id) ? id : null;

    internal static TimeSpan? Retry(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;

    // HttpClient stops counting once the headers arrive. A stalled body must not hold the job lock.
    internal static async Task<JsonElement> Json(HttpResponseMessage response, TimeSpan bodyTimeout, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(bodyTimeout);
        await response.Content.LoadIntoBufferAsync(1024 * 1024, timeout.Token);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(timeout.Token),
            new JsonSerializerOptions { AllowDuplicateProperties = false });
    }

    internal async Task<string> Bearer(Func<Task> checkEnabled, TimeSpan bodyTimeout, CancellationToken token)
    {
        var secret = secrets.GetCurrent(ClientSecretKeys.PartnerCenter);
        var client = config["PartnerCenter:ClientId"] ?? throw new GraphSignInProblem("signin");
        var tenant = TenantId(config) ?? throw new GraphSignInProblem("signin");
        return await cache.GetAsync($"{tenant}:{client}:{secret.Revision}", async () =>
        {
            await checkEnabled();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = secret.Value,
                    ["scope"] = "https://graph.microsoft.com/.default"
                })
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
                throw new GraphSignInProblem((int)response.StatusCode is 400 or 401 or 403 ? "signin" : "temporary", Retry(response), response.StatusCode);
            var json = await Json(response, bodyTimeout, token);
            return (json.GetProperty("access_token").GetString()!, DateTime.UtcNow.AddSeconds(json.GetProperty("expires_in").GetInt32()));
        }, token);
    }
}
