namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A clock that jumps to the end of every wait made on it: a one-shot timer fires at once and moves the time on by
/// what it asked for. For a loop that waits for hours between steps, run to the end in order with nothing to advance
/// by hand. Waits must be made one at a time; the clock does not order overlapping ones.
/// </summary>
internal sealed class JumpingTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _elapsedTicks;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _elapsedTicks));
    /// <summary>Time passes with nobody waiting for it.</summary>
    public void Jump(TimeSpan by) => Interlocked.Add(ref _elapsedTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => _start + Elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime > TimeSpan.Zero) Interlocked.Add(ref _elapsedTicks, dueTime.Ticks);
        return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero,
            Timeout.InfiniteTimeSpan);
    }
}
