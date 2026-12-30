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
    private bool notBeforeNamed;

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

    /// <summary>
    /// For a read that several visitors share. It keeps pauses of its own, but never outlasts the request that starts it,
    /// so a visitor who already waited does not get another full <see cref="Overall"/>.
    /// </summary>
    public static IDisposable BeginShared()
    {
        var outer = Current;
        return Begin(outer?.Clock, outer?.Remaining);
    }

    /// <summary>
    /// Waits for a place in a queue that serves one visitor at a time. A person waits only for the time left to the request.
    /// </summary>
    public static Task EnterAsync(SemaphoreSlim queue, CancellationToken token) => EnterAsync(queue.WaitAsync, token);

    /// <inheritdoc cref="EnterAsync(SemaphoreSlim, CancellationToken)"/>
    internal static async Task EnterAsync(Func<CancellationToken, Task> queue, CancellationToken token)
    {
        if (Current is not { } person)
        {
            await queue(token);
            return;
        }

        if (person.Expired) throw TimedOut();
        using var limit = new CancellationTokenSource(person.Remaining, person.Clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        try { await queue(either.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested) { throw TimedOut(); }
    }

    /// <summary>Starts the budget of a request. Dispose it when the request ends.</summary>
    public static IDisposable Begin(TimeProvider? clock = null, TimeSpan? overall = null)
    {
        var previous = current.Value;
        current.Value = new InteractiveWait(clock ?? TimeProvider.System, overall ?? Overall);
        return new Scope(() => current.Value = previous);
    }

    /// <summary>
    /// Remembers the time before which this request must send nothing more. <paramref name="named"/> says that Partner
    /// Center gave the time, as opposed to our own short pause after an answer without one.
    /// </summary>
    internal void Hold(DateTimeOffset until, bool named = true)
    {
        lock (gate)
            if (until > notBefore)
            {
                notBefore = until;
                notBeforeNamed = named;
            }
    }

    internal DateTimeOffset HeldUntil { get { lock (gate) return notBefore; } }
    private bool HeldByName { get { lock (gate) return notBeforeNamed; } }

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
            // A pause that ends after the deadline would take the request past its limit.
            if (until > deadline) return false;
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
            HttpStatusCode.TooManyRequests, HeldByName ? RetryAdvice.Seconds(until - Now) : null);

    public static PartnerCenterApiException TimedOut() =>
        new("Partner Center did not answer in time.", "Timeout: the overall limit for one request was reached");

    /// <summary>
    /// Waits for a pause that an earlier answer asked for, or ends the request if it does not fit. Another read can extend
    /// the pause while this one waits, so the time is checked again after every wait.
    /// </summary>
    internal async Task BeforeRequestAsync(CancellationToken token)
    {
        while (true)
        {
            if (Expired) throw TimedOut();
            var until = HeldUntil;
            if (until <= Now) return;
            if (!TryReserve(until)) throw Busy(until);
            await WaitUntilAsync(until, token);
        }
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
