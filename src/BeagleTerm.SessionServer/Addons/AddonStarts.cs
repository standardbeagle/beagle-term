namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// One start of an add-on at a time. Waiting for a start is given up on after a while, but the start goes on: asking again
/// waits for that same one, for a second could make two copies. The supervisor asks for one add-on at a time (its gate).
/// A late copy of an entry that was changed or restarted meanwhile is the add-on too, as any running copy is: it runs what it
/// was started as until the next restart.
/// </summary>
internal sealed class AddonStarts
{
    private readonly Dictionary<string, Task<string>> _late = new(StringComparer.Ordinal);

    /// <param name="start">Starts the add-on and answers its process; only asked when no earlier start is still to be settled.</param>
    /// <param name="isLive">Whether that process still runs.</param>
    /// <param name="once">It must not run again by itself: a start that came to a process is the answer, also when that has ended.</param>
    /// <exception cref="AddonStartDeferred">No answer within <paramref name="wait"/>.</exception>
    public async Task<string> RunAsync(string tag, Func<Task<string>> start, Func<string, bool> isLive, TimeSpan wait, CancellationToken ct, bool once = false)
    {
        if (_late.TryGetValue(tag, out var late) && late.IsCompleted && !Settles(late, isLive, once))
        {
            _late.Remove(tag);
            late = null;
        }
        var running = late ?? start();
        _late[tag] = running;
        try { await running.WaitAsync(wait, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!running.IsCompleted)
        {
            _ = running.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (ex is not TimeoutException) throw;
            throw new AddonStartDeferred($"no answer in {wait.TotalSeconds:0} s", underWay: true);
        }
        catch { } // its own answer, below
        _late.Remove(tag);
        return await running.ConfigureAwait(false);
    }

    /// <summary>Whether what became of a start nobody waited for is the answer now: its copy runs, or may be running.</summary>
    private static bool Settles(Task<string> late, Func<string, bool> isLive, bool once) =>
        late.IsCompletedSuccessfully ? once || isLive(late.Result) : late.Exception?.InnerException is Shutdown.StartUnsureException;
}
