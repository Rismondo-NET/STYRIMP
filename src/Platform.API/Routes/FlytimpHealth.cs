using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal sealed record FlytimpHealth(string State, bool Ready, string? ReadyReason)
{
    // These messages are also persisted by earlier releases.
    internal const string Rejected = "The FLYTIMP credential has expired or was revoked. Replace it.";
    internal const string Mismatch = "FLYTIMP must have exactly one matching customer. Check the directory and credential scope.";
    internal const string Encryption = "The FLYTIMP credential could not be secured. Check the encryption key and replace the credential.";

    internal static FlytimpHealth Check(bool linked, DateTimeOffset? report, DateOnly? expiry, string? error)
    {
        if (!linked) return new("not_configured", false, "Set up FLYTIMP for this customer in Settings > Integrations > FLYTIMP first.");
        if (error is Rejected or Mismatch or Encryption) return new("needs_attention", false, error);
        if (expiry < SubscriptionDates.LocalDate(DateTimeOffset.UtcNow))
            return new("needs_attention", false, "The FLYTIMP credential has expired. Replace it in Settings.");
        if (report == null) return new("unavailable", false, "Read a FLYTIMP report in Settings before enabling software deployment.");
        return new(error == null ? "ready" : "unavailable", true, null);
    }
}
