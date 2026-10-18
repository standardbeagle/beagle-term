namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A real clock whose timers fire <c>factor</c> times sooner. For code whose WAITS are not what a
/// test is about (a reconnect loop's 1s, 2s, 4s backoff) but which must still really wait and
/// yield in order: unlike a fake clock, nothing has to be advanced by hand, and the schedule the
/// code asked for is still the one it gets, only shorter.
/// </summary>
internal sealed class CompressedTimeProvider(double factor) : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => base.CreateTimer(callback, state, Scale(dueTime), Scale(period));

    private TimeSpan Scale(TimeSpan span)
        => span == Timeout.InfiniteTimeSpan || span <= TimeSpan.Zero ? span : span / factor;
}
