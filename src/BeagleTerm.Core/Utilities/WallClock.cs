namespace BeagleTerm.Utilities;

/// <summary>
/// How far the wall clock is known to have been set back, so that times taken before and after can be compared. Two things
/// show it: the clock that is never set, since this process started, and a process whose start is still to come. The most
/// ever seen counts: a clock that has caught up again says nothing about the times taken in between. The price: by as much
/// as it was set back, a process that got the id of an ended one is not told apart from it until this process ends. Its
/// user is still checked.
/// </summary>
/// <param name="now">The wall clock.</param>
/// <param name="running">A clock that is never set.</param>
internal sealed class WallClock(Func<DateTime> now, Func<TimeSpan> running)
{
    public static WallClock System { get; } = new(() => DateTime.UtcNow, () => TimeSpan.FromMilliseconds(Environment.TickCount64));

    private readonly Lock _gate = new();
    private readonly DateTime _firstWall = now();
    private readonly TimeSpan _firstRunning = running();
    private TimeSpan _most;

    /// <summary>Called first thing in <c>Main</c>, so that a change before anybody asks is seen.</summary>
    public static void Note() => System.WentBack(DateTime.MinValue);

    /// <summary>The most the clock is known to have been set back.</summary>
    /// <param name="started">When some process started, by the wall clock of that moment.</param>
    public TimeSpan WentBack(DateTime started)
    {
        lock (_gate)
        {
            var wall = now();
            var missing = running() - _firstRunning - (wall - _firstWall);
            if (missing > _most) _most = missing;
            if (started - wall > _most) _most = started - wall;
            return _most;
        }
    }
}
