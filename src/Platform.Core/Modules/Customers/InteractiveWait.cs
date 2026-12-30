using System.Net;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// What one request from a person may spend on Partner Center pauses. Every read of that request shares it, whether it
/// retries, pages or runs next to another read. A pause that does not fit ends the request at once with the throttled
/// answer, so nobody waits an hour because Microsoft asked for an hour. Automatic reads and background jobs have their
/// own budgets (<see cref="InventoryRefresh"/>) and never use this one.
/// </summary>
public sealed class InteractiveWait
{
    /// <summary>
    /// All pauses of one request together. Long enough to ride out the usual 1 to 5 second throttle, short enough that
    /// a page does not look dead. A longer pause is better shown as a message with a time to try again.
    /// </summary>
    public static readonly TimeSpan PauseBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The whole request, pauses and slow answers included. The HTTP client alone allows 100 seconds for each of five
    /// attempts, which is over eight minutes for one page. The web server gives up after five minutes, so end
    /// before that with a clear answer. A large customer's sync may need most of it.
    /// </summary>
    public static readonly TimeSpan Overall = TimeSpan.FromMinutes(4);

    private static readonly AsyncLocal<InteractiveWait?> current = new();
    private readonly Lock gate = new();
    private readonly DateTimeOffset deadline;
    private TimeSpan left = PauseBudget;
    private DateTimeOffset paidUntil;
    private DateTimeOffset notBefore;

    private InteractiveWait(TimeProvider clock, TimeSpan overall)
    {
        Clock = clock;
        deadline = clock.GetUtcNow() + overall;
    }

    internal TimeProvider Clock { get; }
    internal DateTimeOffset Now => Clock.GetUtcNow();
    /// <summary>Never negative: a pause can outlast the deadline.</summary>
    internal TimeSpan Remaining => deadline > Now ? deadline - Now : TimeSpan.Zero;
    internal bool Expired => Remaining <= TimeSpan.Zero;

    /// <summary>The budget of the request being served, or null for an automatic read, a job or code outside a request.</summary>
    internal static InteractiveWait? Current => InventoryRefresh.IsAutomatic ? null : current.Value;

    /// <summary>Starts the budget of a request. Dispose it when the request ends.</summary>
    public static IDisposable Begin(TimeProvider? clock = null, TimeSpan? overall = null)
    {
        var previous = current.Value;
        current.Value = new InteractiveWait(clock ?? TimeProvider.System, overall ?? Overall);
        return new Scope(() => current.Value = previous);
    }

    /// <summary>Remembers the time before which this request must send nothing more.</summary>
    internal void Hold(DateTimeOffset until)
    {
        lock (gate) if (until > notBefore) notBefore = until;
    }

    internal DateTimeOffset HeldUntil { get { lock (gate) return notBefore; } }

    /// <summary>
    /// Pays for waiting until <paramref name="until"/>. Requests that wait side by side pay once, for the time they share.
    /// </summary>
    internal bool TryReserve(DateTimeOffset until)
    {
        if (Expired) return false;
        lock (gate)
        {
            var now = Now;
            if (until <= now) return true;
            var from = paidUntil > now ? paidUntil : now;
            var cost = until > from ? until - from : TimeSpan.Zero;
            if (cost > left) return false;
            left -= cost;
            if (until > paidUntil) paidUntil = until;
            return true;
        }
    }

    /// <summary>Never returns before the time. A timer may fire a little early.</summary>
    internal async Task WaitUntilAsync(DateTimeOffset until, CancellationToken token)
    {
        for (var delay = until - Now; delay > TimeSpan.Zero; delay = until - Now)
            await Task.Delay(delay, Clock, token);
    }

    /// <summary>The answer for a request that cannot wait for <paramref name="until"/>.</summary>
    internal PartnerCenterApiException Busy(DateTimeOffset until, string? providerErrorRaw = null) =>
        new("Partner Center is busy.", providerErrorRaw ?? "429 - not sent: a pause was already requested",
            HttpStatusCode.TooManyRequests, RetryAdvice.Seconds(until - Now));

    internal static PartnerCenterApiException TimedOut() =>
        new("Partner Center did not answer in time.", "Timeout: the overall limit for one request was reached");

    /// <summary>Waits for a pause that an earlier answer asked for, or ends the request if it does not fit.</summary>
    internal async Task BeforeRequestAsync(CancellationToken token)
    {
        if (Expired) throw TimedOut();
        var until = HeldUntil;
        if (until <= Now) return;
        if (!TryReserve(until)) throw Busy(until);
        await WaitUntilAsync(until, token);
    }

    /// <summary>For a sign-in that a throttle refused. Waiting here would hold up everything else that waits for the token.</summary>
    internal void ThrowIfHeld()
    {
        var until = HeldUntil;
        if (until > Now) throw Busy(until);
    }

    private sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}
