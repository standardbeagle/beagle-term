namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// One slow read shared by everyone who asks for it. At most one runs at a time. A plain ask is answered with what is
/// held while that is fresh, else by the read that is running, else by a new one. A refresh is answered by a read that
/// STARTED after it was asked: whoever refreshes has just changed something, and a read already running may have looked
/// before that change (tests/Statewalk/models/checked/shared-read-refresh.kdl). Several refreshes during one read share
/// the one after it.
///
/// The read is told whether a refresh asked for it. A caller that leaves never ends the read: others wait for it, and what it reads is kept.
/// </summary>
internal sealed class SharedRead<T>(Func<bool, Task<T>> read, Func<T, bool> isFresh) where T : class
{
    private readonly Lock _gate = new();
    private T? _held;
    private Task<T>? _running;
    private Task<T>? _after;

    /// <summary>Whether a read is running or promised.</summary>
    public bool Busy { get { lock (_gate) return _running is not null; } }

    public Task<T> GetAsync(bool refresh, CancellationToken ct)
    {
        Task<T> answer;
        lock (_gate)
        {
            if (_running is null)
            {
                if (!refresh && _held is { } held && isFresh(held)) return Task.FromResult(held);
                answer = _running = RunAsync(refresh);
            }
            else answer = refresh ? _after ??= AfterAsync(_running) : _running;
        }
        return answer.WaitAsync(ct);
    }

    private async Task<T> AfterAsync(Task<T> running)
    {
        // Its failure is its own askers'; this read is another one.
        await ((Task)running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
        Task<T> next;
        lock (_gate)
        {
            // From here a refresh needs a read after this one.
            _after = null;
            next = _running = RunAsync(refresh: true);
        }
        return await next.ConfigureAwait(false);
    }

    private async Task<T> RunAsync(bool refresh)
    {
        // Never on the asker's thread, and never under the gate.
        await Task.Yield();
        try
        {
            var got = await read(refresh).ConfigureAwait(false);
            lock (_gate) _held = got;
            return got;
        }
        finally
        {
            // A refresh that waits takes the turn itself (AfterAsync); between the two nobody else may start one.
            lock (_gate) if (_after is null) _running = null;
        }
    }
}
