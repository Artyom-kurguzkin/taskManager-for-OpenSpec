namespace TaskManager.Tests.Fakes;

/// <summary>
/// A clock moved by hand: its timers (so <c>Task.Delay(span, clock)</c> and <c>clock.CreateTimer</c>) fire when <see cref="Advance"/> passes them, and never by themselves. A test that must not depend on how long the
/// machine takes gives the code under test one of these and waits for the signal it cares about (a turn that ended), not for time.
/// </summary>
public sealed class FakeClock : TimeProvider
{
    private readonly object gate = new();
    private readonly List<Timer> timers = [];
    private DateTimeOffset now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (gate) return now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Timer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on and runs the callbacks of the timers that came due, in the order they came due.</summary>
    public void Advance(TimeSpan by)
    {
        lock (gate) now += by;
        while (true)
        {
            Timer? due;
            lock (gate)
            {
                due = timers.Where(t => t.Due is { } d && d <= now).OrderBy(t => t.Due).FirstOrDefault();
                if (due is null) return;
                due.Fire(now);
            }
            due.Callback(due.State);
        }
    }

    private sealed class Timer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public DateTimeOffset? Due { get; private set; }
        private TimeSpan period = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
        {
            lock (clock.gate)
            {
                period = newPeriod;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                if (Due is not null && !clock.timers.Contains(this)) clock.timers.Add(this);
            }
            return true;
        }

        public void Fire(DateTimeOffset at) => Due = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : at + period;

        public void Dispose() { lock (clock.gate) { Due = null; clock.timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}
