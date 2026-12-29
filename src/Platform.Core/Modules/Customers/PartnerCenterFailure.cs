using System.Text.Json;

namespace Platform.Core.Modules.Customers;

/// <summary>Tells a failed or unreadable Partner Center answer from a fault of our own and from a cancelled request.</summary>
public static class PartnerCenterFailure
{
    public static bool Is(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        PartnerCenterAuthorizationException or PartnerCenterApiException or HttpRequestException or JsonException => true,
        // The adapter reports its last timeout as a cancellation.
        TaskCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false
    };
}
