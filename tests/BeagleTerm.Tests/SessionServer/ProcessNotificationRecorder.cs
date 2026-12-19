using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Records every <c>process.output</c> and <c>process.exited</c> notification a bridge delivers,
/// keyed by processId, from the moment it is constructed.
///
/// Why this exists: <c>process.spawn</c> writes its reply and THEN starts reading the child, so a
/// child like <c>true</c> or <c>printenv</c> exits milliseconds after the reply. A test that awaits
/// the spawn reply and only then subscribes for <c>process.exited</c> can miss it entirely and time
/// out on a notification that was already delivered. Subscribe first (construct this before the
/// spawn), then look the entry up once the processId is known — same shape as "subscribe before
/// create" for <c>session.create</c>. Every wait here is bounded.
/// </summary>
internal sealed class ProcessNotificationRecorder : IDisposable
{
    private readonly ISessionBridge _bridge;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<int?>> _exits = new();
    private readonly ConcurrentDictionary<string, StringBuilder> _output = new();
    private readonly ConcurrentDictionary<string, System.Text.Json.JsonElement> _outcomes = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _outputSignals = new();

    public ProcessNotificationRecorder(ISessionBridge bridge)
    {
        _bridge = bridge;
        _bridge.NotificationReceived += OnNotification;
    }

    public void Dispose() => _bridge.NotificationReceived -= OnNotification;

    private TaskCompletionSource<int?> ExitEntry(string processId) =>
        _exits.GetOrAdd(processId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;
        if (!p.TryGetProperty("processId", out var idEl) || idEl.GetString() is not { } processId) return;

        if (e.Method == "process.output" && p.TryGetProperty("data", out var dataEl) &&
            dataEl.GetString() is { } b64)
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            var sb = _output.GetOrAdd(processId, _ => new StringBuilder());
            lock (sb) sb.Append(text);
            // Wake anyone waiting on this process's output; they re-check their predicate.
            if (_outputSignals.TryRemove(processId, out var signal)) signal.TrySetResult();
        }
        else if (e.Method == "process.exited")
        {
            int? code = p.TryGetProperty("exitCode", out var codeEl) &&
                        codeEl.ValueKind == System.Text.Json.JsonValueKind.Number
                ? codeEl.GetInt32()
                : null;
            if (p.TryGetProperty("outcome", out var outcomeEl) && outcomeEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                _outcomes[processId] = outcomeEl.Clone();
            ExitEntry(processId).TrySetResult(code);
            if (_outputSignals.TryRemove(processId, out var signal)) signal.TrySetResult();
        }
    }

    /// <summary>All output recorded so far for <paramref name="processId"/>.</summary>
    public string Output(string processId)
    {
        if (!_output.TryGetValue(processId, out var sb)) return "";
        lock (sb) return sb.ToString();
    }

    /// <summary>The <c>outcome</c> object its <c>process.exited</c> carried, or null.</summary>
    public System.Text.Json.JsonElement? Outcome(string processId) =>
        _outcomes.TryGetValue(processId, out var o) ? o : null;

    public bool HasExited(string processId) =>
        _exits.TryGetValue(processId, out var tcs) && tcs.Task.IsCompleted;

    /// <summary>
    /// Waits (bounded) for <c>process.exited</c>, whether it arrived before or after this call.
    /// Returns the exit code, or null when the notification carried none.
    /// </summary>
    public async Task<int?> WaitForExitAsync(string processId, TimeSpan timeout)
    {
        var task = ExitEntry(processId).Task;
        try
        {
            return await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"process.exited for {processId} not received within {timeout.TotalSeconds:0}s; " +
                $"output so far: '{Output(processId)}'");
        }
    }

    /// <summary>Waits (bounded) until the recorded output contains <paramref name="marker"/>.</summary>
    public async Task WaitForOutputAsync(string processId, string marker, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            // Arm the signal BEFORE checking, so a chunk landing between check and wait is not lost.
            var signal = _outputSignals.GetOrAdd(processId,
                _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Output(processId).Contains(marker, StringComparison.Ordinal)) return;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException(
                    $"output of {processId} did not contain '{marker}' within {timeout.TotalSeconds:0}s; " +
                    $"got: '{Output(processId)}'");
            // Short slices so an exit (which cannot add output) does not park us for the full budget.
            await Task.WhenAny(signal.Task, Task.Delay(remaining < TimeSpan.FromMilliseconds(250)
                ? remaining
                : TimeSpan.FromMilliseconds(250)));
        }
    }
}
