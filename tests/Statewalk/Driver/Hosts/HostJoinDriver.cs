using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-join-replaced.kdl: a terminal's connect that waits on an away host's probe, against somebody asking for
/// the host and then Stop trying, in the real <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. The terminal
/// parks where it wakes after the away loop is replaced (<c>terminal.woken</c>, the manager's
/// <c>JoinerWokeForTests</c>), so the new loop can be stopped or connect before it looks. The away probe never
/// answers; the new loop's attempt answers on <c>answer</c>; a connect of the terminal's own after Stop trying fails
/// with an error no loop raises, which is what the model calls connecting alone.
/// </summary>
sealed class HostJoinDriver : IScenarioDriver
{
    public const string Fixture = "host-away-joined";
    private const string Key = "box";
    private const string Terminal = "terminal";
    private const string User = "user";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private readonly TaskCompletionSource _probing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _dialled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopped;
    private int _woken;
    private Task<FakeHostConnection>? _terminal;
    private Task? _successor;

    public async Task<Reply?> StartAsync()
    {
        var connection = await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        _manager.Host = c =>
        {
            if (_stopped) throw new InvalidOperationException("a connect after Stop trying");
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) { _probing.TrySetResult(); return new TaskCompletionSource().Task; }
            if (!_probing.Task.IsCompleted) throw new ConnectionFailedException(ConnectionFailureReason.HostUnreachable, "no route");
            _dialled.TrySetResult();
            return _answer.Task;
        };
        // The first wake only: once it follows the new loop, waking again is how it hears that loop's outcome.
        _manager.JoinerWokeForTests = _ => { if (Interlocked.Exchange(ref _woken, 1) == 0) _seams.Reach("terminal.woken"); };
        _seams.Arm(Terminal, "terminal.woken");
        connection.Drop();
        await _probing.Task.WaitAsync(Bound);
        // Joined before this returns: the connect runs on this task up to its wait on the probe.
        await SeamControl.Start(Terminal, () => { _terminal = _manager.GetOrCreateAsync(new FakeHostConfig(Key)); return Task.CompletedTask; })
            .WaitAsync(Bound);
        return _terminal!.IsCompleted ? Reply.Fault("the terminal did not wait on the probe") : null;
    }

    public void Dispose()
    {
        _seams.Dispose();
        _manager.Dispose();
    }

    private async Task UntilTerminalSettledAsync()
    {
        try { await _terminal!.WaitAsync(Bound); }
        catch (Exception) when (_terminal!.IsCompleted) { /* observed by ObserveAsync */ }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "ask":
                await SeamControl.Start(User, () => { _manager.AskedFor(Key); return Task.CompletedTask; }).WaitAsync(Bound);
                _successor = _manager.Loop(Key);
                if (!await _seams.UntilParkedAsync(Terminal, "terminal.woken")) return Reply.Fault("the terminal never woke");
                await _dialled.Task.WaitAsync(Bound);
                return Reply.Done();
            case "stop":
                _stopped = true;
                _manager.CancelReconnect(Key);
                await _successor!.WaitAsync(Bound);
                if (_seams.ParkedAt(Terminal) is null) await UntilTerminalSettledAsync();
                return Reply.Done();
            case "answer":
                _answer.TrySetResult();
                await _successor!.WaitAsync(Bound);
                if (_seams.ParkedAt(Terminal) is null) await UntilTerminalSettledAsync();
                return Reply.Done();
            case "lookFollow":
                if (!_seams.Go(Terminal)) return Reply.Fault("the terminal was not parked");
                await _seams.SettleAsync(Terminal, _terminal!);
                return Reply.Done();
            case "lookStopped" or "lookUp":
                if (!_seams.Go(Terminal)) return Reply.Fault("the terminal was not parked");
                await UntilTerminalSettledAsync();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Terminal" => Reply.Ok(_seams.ParkedAt(Terminal) is not null ? "Woken"
            : _terminal is not { IsCompleted: true } t ? (Volatile.Read(ref _woken) == 0 ? "Waiting" : "Following")
            : t.IsCompletedSuccessfully ? "Connected"
            : t.Exception?.InnerException is IOException ? "Told"
            : "Alone"),
        "Press" => Reply.Ok(_stopped ? "Stopped" : _successor is not null ? "Asked" : "Idle"),
        "Successor" => Reply.Ok(_successor is null ? "None" : !_successor.IsCompleted ? "Trying"
            : _manager.TryGetConnectedBridge(new FakeHostConfig(Key)) is not null ? "Up" : "Stopped"),
        _ => Reply.Fault($"no machine {machine}"),
    });
}
