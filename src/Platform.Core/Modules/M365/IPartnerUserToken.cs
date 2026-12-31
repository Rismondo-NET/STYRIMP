namespace Platform.Core.Modules.M365;

/// <summary>
/// The Partner Center token of the staff member who makes the current request. Scoped to one request. Microsoft
/// applies that person's own partner access (GDAP) to every call, so STYRIMP never uses the app's own token here.
/// </summary>
/// <remarks>
/// Throws <see cref="M365ProviderException"/> with <see cref="M365FaultKind.SessionEnded"/> when the person has not signed
/// in to Partner Center or the token has expired. Never log the token, store it in the database or send it to the browser.
/// </remarks>
public interface IPartnerUserToken
{
    Task<string> GetAsync(CancellationToken cancellationToken);
}
