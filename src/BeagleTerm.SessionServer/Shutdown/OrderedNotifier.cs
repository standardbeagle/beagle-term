namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Sends one notification after another, in the order they were asked for, without making the caller wait.
///
/// <para>
/// A plan's notices are a sequence the window reads as state: <c>server.shutdownPending</c> then
/// <c>server.shutdownProceeding</c>, 5ms apart when a replace finds every terminal idle. Each used to be its own
/// unawaited write to every client, so the two raced for each client's write lock and arrived either way round. A window
/// that read "proceeding" then "pending" showed a plan that had already proceeded as still waiting, with its choice
/// buttons, for as long as the window lived: the daemon was replaced and never said anything about that plan again.
/// </para>
/// <para>
/// Each send is still bounded by its own caller (<see cref="SessionServer.NotifyAllBoundedAsync"/>), so a wedged client
/// delays the next notice by at most that bound, never forever. A send that throws does not stop the ones after it.
/// </para>
/// </summary>
internal sealed class OrderedNotifier
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    /// <summary>Queues <paramref name="send"/> behind every send queued before it. The task ends when it has run.</summary>
    public Task Enqueue(Func<Task> send)
    {
        lock (_gate)
        {
            _tail = _tail.ContinueWith(async _ =>
            {
                try { await send().ConfigureAwait(false); }
                catch (Exception) { /* this notice is lost; the next one is still sent */ }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            return _tail;
        }
    }
}
