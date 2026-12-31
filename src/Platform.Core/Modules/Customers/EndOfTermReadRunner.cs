using System.Net;

namespace Platform.Core.Modules.Customers;

/// <summary>Reads one subscription. Null means it may no longer be read, for example after a suspension.</summary>
public delegate Task<SubscriptionDetails?> EndOfTermReader(EndOfTermRead read, CancellationToken token);

public enum EndOfTermResult { Read, Unknown, RenewalInProgress }

/// <summary>The result of one attempted read. Only <see cref="EndOfTermResult.Read"/> carries a value.</summary>
public sealed record EndOfTermOutcome(EndOfTermRead Read, EndOfTermResult Result, DateTimeOffset AttemptedAt,
    EndOfTermReading? Reading = null)
{
    public string? Message => Result switch
    {
        EndOfTermResult.RenewalInProgress => "Renewal is in progress. Check again tomorrow.",
        EndOfTermResult.Unknown => "The end of term could not be read. Check Partner Center.",
        _ => null
    };
}

/// <param name="Results">Finished reads, also when the run stopped early.</param>
/// <param name="RetryAt">Set when Partner Center asked to wait. No further read may start before this time.</param>
public sealed record EndOfTermRun(IReadOnlyList<EndOfTermOutcome> Results, DateTimeOffset? RetryAt = null, bool Cancelled = false);

/// <summary>Makes the reads of one plan, one at a time. It stores nothing itself.</summary>
public static class EndOfTermReadRunner
{
    /// <summary>At most 240 reads a minute, below Partner Center's 500 per tenant.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(250);

    /// <param name="finished">Called after each result, so the caller can keep it even if the run ends early.</param>
    public static async Task<EndOfTermRun> RunAsync(IReadOnlyList<EndOfTermRead> plan, EndOfTermReader reader,
        TimeProvider clock, CancellationToken token, Func<EndOfTermOutcome, Task>? finished = null)
    {
        var results = new List<EndOfTermOutcome>();
        try
        {
            for (var i = 0; i < Math.Min(plan.Count, EndOfTermReadPlan.Limit); i++)
            {
                token.ThrowIfCancellationRequested();
                if (i > 0) await Task.Delay(Spacing, clock, token);
                var read = plan[i];
                var at = clock.GetUtcNow();
                EndOfTermOutcome outcome;
                try
                {
                    if (await reader(read, token) is not { } details) continue;
                    outcome = EndOfTermReading.From(details, read.LastDay, at) is { } value
                        ? new(read, EndOfTermResult.Read, at, value)
                        : new(read, EndOfTermResult.Unknown, at);
                }
                // The throttled read is not an attempt, so it keeps its place in the next run.
                catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return Stopped(ex.RetryAfter);
                }
                // A throttled sign-in concerns every customer.
                catch (PartnerCenterAuthorizationException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests || ex.RetryAfter != null)
                {
                    return Stopped(ex.RetryAfter);
                }
                catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
                {
                    outcome = new(read, EndOfTermResult.RenewalInProgress, at);
                }
                catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, token))
                {
                    outcome = new(read, EndOfTermResult.Unknown, at);
                }
                results.Add(outcome);
                if (finished != null) await finished(outcome);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(results, Cancelled: true);
        }
        return new(results);

        EndOfTermRun Stopped(string? retryAfter)
        {
            var now = clock.GetUtcNow();
            return new(results, now + RetryAdvice.From(retryAfter, now));
        }
    }
}
