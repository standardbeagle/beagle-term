namespace BeagleTerm.SessionServer;

/// <summary>Waits for a cancelled read loop to end, before a live upgrade takes the terminal's screen.</summary>
internal static class ReadLoopStop
{
    internal const int Looks = 10;

    /// <summary>
    /// Whether <paramref name="loop"/> ended within <paramref name="bound"/>, waited for in <see cref="Looks"/> parts. A machine that
    /// stood still for longer than the bound uses up one part, not all of it: with a single timer the time was over before the loop had
    /// run at all, and the upgrade was refused over a terminal that was fine.
    /// </summary>
    internal static async Task<bool> WithinAsync(Task loop, TimeSpan bound, Func<TimeSpan, Task>? delay = null)
    {
        delay ??= PartAsync;
        for (var look = 0; look < Looks && !loop.IsCompleted; look++)
            await Task.WhenAny(loop, delay(bound / Looks)).ConfigureAwait(false);
        return loop.IsCompleted;
    }

    /// <summary>
    /// One part of the wait. Timers run ahead of the thread pool's queue, so on a starved pool every part could end while the loop still
    /// stood in that queue. The yield puts the part's end behind the work that was queued before it.
    /// </summary>
    private static async Task PartAsync(TimeSpan part)
    {
        await Task.Delay(part).ConfigureAwait(false);
        await Task.Yield();
    }
}
