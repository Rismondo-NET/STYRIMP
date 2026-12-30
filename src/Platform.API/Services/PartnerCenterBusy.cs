using System.Net;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

/// <summary>
/// The one answer for a request that Partner Center asked to wait: 429, a <c>Retry-After</c> of whole seconds and a message
/// that says when to try again. The provider's own header text is never passed on, because it can be a date in the past or
/// a value of years.
/// </summary>
internal static class PartnerCenterBusy
{
    public const string Code = "PARTNER_CENTER_THROTTLED";

    /// <summary>A throttled read, a throttled sign-in or a customer check that was refused for the same reason.</summary>
    public static bool Is(Exception exception) => TryGet(exception, out _);

    public static bool TryGet(Exception exception, out string? retryAfter)
    {
        retryAfter = exception switch
        {
            PartnerCenterApiException { StatusCode: HttpStatusCode.TooManyRequests } api => api.RetryAfter,
            PartnerCenterAuthorizationException { StatusCode: HttpStatusCode.TooManyRequests } auth => auth.RetryAfter,
            CustomerVerificationUnavailableException { RetryAfter: not null } check => check.RetryAfter,
            _ => null
        };
        return exception is PartnerCenterApiException { StatusCode: HttpStatusCode.TooManyRequests }
            or PartnerCenterAuthorizationException { StatusCode: HttpStatusCode.TooManyRequests }
            or CustomerVerificationUnavailableException { RetryAfter: not null };
    }

    /// <summary>Sets <c>Retry-After</c> and returns the plain-language message.</summary>
    public static string Answer(HttpContext context, Exception exception)
    {
        TryGet(exception, out var raw);
        return Answer(context, raw, exception is CustomerVerificationUnavailableException check ? check.Message : null);
    }

    public static string Answer(HttpContext context, string? retryAfter, string? message = null)
    {
        var wait = RetryAdvice.From(retryAfter);
        context.Response.Headers.RetryAfter = RetryAdvice.Seconds(wait);
        return message ?? RetryAdvice.BusyMessage(wait);
    }
}
