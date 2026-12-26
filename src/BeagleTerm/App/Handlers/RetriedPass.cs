namespace BeagleTerm.App.Handlers;

/// <summary>
/// Runs <paramref name="pass"/> one at a time. A kick during a pass runs it once more after, and one during a wait ends the wait.
/// A pass that returns false or throws is tried again, later each time.
/// </summary>
internal sealed class RetriedPass(Func<CancellationToken, Task<bool>> pass, TimeProvider time, CancellationToken stop, Action<Func<Task>> start, Action<string> log)
{
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private bool _running, _again;
    private TaskCompletionSource? _wait;

    public void Kick()
    {
        lock (_gate)
        {
            if (stop.IsCancellationRequested) return;
            _again = true;
            if (_running) { _wait?.TrySetResult(); return; }
            _running = true;
        }
        start(RunAsync);
    }

    private async Task RunAsync()
    {
        var wait = FirstRetry;
        while (true)
        {
            lock (_gate) _again = false;
            bool done;
            try { done = await pass(stop).ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (!stop.IsCancellationRequested) log($"a pass failed: {ex.GetType().Name}");
                done = false;
            }
            TaskCompletionSource asked;
            lock (_gate)
            {
                if (stop.IsCancellationRequested) { _running = false; return; }
                if (_again) continue;
                if (done) { _running = false; return; }
                _wait = asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            try { await asked.Task.WaitAsync(wait, time, stop).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            lock (_gate) _wait = null;
            wait = wait * 2 < LastRetry ? wait * 2 : LastRetry;
        }
    }
}
