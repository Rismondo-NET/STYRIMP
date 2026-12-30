using Azure.Core;
using Azure.Identity;
using Platform.Core.Services;

namespace Platform.API.Services;

/// <summary>Graph token acquisition observes rotations without restarting the API or changing JWT validation.</summary>
public sealed class CurrentClientSecretCredential(string tenantId, string clientId, IRuntimeClientSecrets secrets,
    Func<string, TokenCredential>? credentialFactory = null) : TokenCredential
{
    private readonly object _gate = new();
    private Guid? _revision;
    private TokenCredential? _credential;

    private TokenCredential Current()
    {
        var secret = secrets.GetCurrent(ClientSecretKeys.AzureAd);
        lock (_gate)
        {
            if (_credential is null || _revision != secret.Revision)
            {
                _credential = credentialFactory?.Invoke(secret.Value) ?? new ClientSecretCredential(tenantId, secret.ClientId ?? clientId, secret.Value);
                _revision = secret.Revision;
            }
            return _credential;
        }
    }

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        Current().GetToken(requestContext, cancellationToken);

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        Current().GetTokenAsync(requestContext, cancellationToken);
}
