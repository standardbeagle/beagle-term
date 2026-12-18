namespace BeagleTerm.App.Handlers;

/// <summary>
/// Runs a handler's work OFF the transport read thread, one item at a time, in arrival order —
/// the shape <c>LayoutHandler.Enqueue</c> introduced, for any handler whose messages are store I/O.
///
/// <para>
/// The read thread dispatches every later message, keystrokes included. A SQLite write there
/// (a WAL checkpoint's fsync, a busy wait on the installed app sharing <c>sessions.db</c>, a disk
/// another process saturates) froze the whole window for as long as it took. Merely yielding would
/// reorder a handler's own messages — a <c>set</c> then a <c>get</c> of one key must see the set —
/// hence one FIFO chain per handler; enqueueing is all the read thread does.
/// </para>
/// </summary>
internal sealed class SerialChain
{
    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;

    public Task Enqueue(Action work)
    {
        lock (_gate)
        {
            var next = _tail.ContinueWith(_ => work(), CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
            _tail = next;
            return next;
        }
    }
}
