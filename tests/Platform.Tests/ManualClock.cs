namespace Platform.Tests;

/// <summary>Timers that fire only when a test moves the time on.</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly List<Timer> timers = [];
    private TimeSpan elapsed;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + elapsed;

    public void Advance(TimeSpan time)
    {
        elapsed += time;
        foreach (var timer in timers.ToArray()) timer.FireIfDue();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan? due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.elapsed + dueTime;
            return true;
        }

        public void FireIfDue()
        {
            if (due is not { } at || at > clock.elapsed) return;
            due = null;
            callback(state);
        }

        public void Dispose() => clock.timers.Remove(this);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
