using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-drop-race.kdl: a link that drops as the user presses Disconnect, in the real
/// <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. The drop parks where the manager calls out between taking
/// the dead connection out and starting the reconnect loop (<c>drop.evicted</c>); Disconnect parks in the tab's handler
/// of Disconnected (<c>user.telling</c>). The link that drops was brought back by a loop that is parked at the very end of
/// its own <c>finally</c> (<c>loop.ending</c>). From then on the host never answers, so a loop that runs goes on running.
/// </summary>
sealed class HostDropDriver : IScenarioDriver
{
    public const string Fixture = "host-link-dropping";
    private const string Key = "box";
    private const string Drop = "drop";
    private const string User = "user";
    private const string Earlier = "earlier";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private Task _drop = Task.CompletedTask;
    private Task _earlier = Task.CompletedTask;
    private Task? _press;
    private int _tab = (int)ConnectionStateKind.Connected;

    public async Task<Reply?> StartAsync()
    {
        var first = await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        FakeHostConnection? connection = null;
        _manager.Host = c => { connection = c; return Task.CompletedTask; };
        _manager.LoopEnding = _ => _seams.Reach("loop.ending");
        _seams.Arm(Earlier, "loop.ending");
        var dropping = SeamControl.Start(Earlier, () => { first.Drop(); return Task.CompletedTask; });
        if (!await _seams.UntilParkedAsync(Earlier, "loop.ending")) return Reply.Fault("the first loop never came to its end");
        _earlier = _manager.Loop(Key);
        _ = dropping;
        _manager.Host = _ => new TaskCompletionSource().Task;
        _manager.Evicted = () => _seams.Reach("drop.evicted");
        _manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.State == ConnectionStateKind.Disconnected) _seams.Reach("user.telling");
            Volatile.Write(ref _tab, (int)e.State);
        };
        _seams.Arm(Drop, "drop.evicted");
        _seams.Arm(User, "user.telling");
        _drop = SeamControl.Start(Drop, () => { connection!.Drop(); return Task.CompletedTask; });
        return await _seams.UntilParkedAsync(Drop, "drop.evicted") ? null : Reply.Fault("the drop never took the connection out");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _manager.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "startLoop" or "giveWay":
                if (!_seams.Go(Drop)) return Reply.Fault("the drop was not parked");
                await _drop.WaitAsync(Bound);
                return Reply.Done();
            case "earlierEnds":
                if (!_seams.Go(Earlier)) return Reply.Fault("the first loop was not parked");
                await _earlier.WaitAsync(Bound);
                return Reply.Done();
            case "disconnect" or "disconnectLoop":
                if (_press is not null) return Reply.Unsupported("the user presses once");
                var loop = _manager.Loop(Key);
                _press = SeamControl.Start(User, () => { _manager.Disconnect(Key); return Task.CompletedTask; });
                await _seams.SettleAsync(User, _press);
                if (r.Action == "disconnectLoop") await loop.WaitAsync(Bound);
                return Reply.Done();
            case "tell":
                if (!_seams.Go(User)) return Reply.Fault("Disconnect was not parked");
                await _press!.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private bool Runs(Task loop) => !loop.IsCompleted && !ReferenceEquals(loop, _earlier);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Drop" => Reply.Ok(_seams.ParkedAt(Drop) is not null ? "Evicted" : Runs(_manager.Loop(Key)) ? "Looping" : "Ended"),
        "Earlier" => Reply.Ok(_earlier.IsCompleted ? "Gone" : "Ending"),
        "Press" => Reply.Ok(_press is null ? "Idle" : _press.IsCompleted ? "Left" : "Held"),
        "Tab" => Reply.Ok((ConnectionStateKind)Volatile.Read(ref _tab) switch
        {
            ConnectionStateKind.Reconnecting => "Trying",
            var state => state.ToString(),
        }),
        "Waiter" => Reply.Ok(Volatile.Read(ref _manager.GaveUp) > 0 ? "Released" : "Waiting"),
        _ => Reply.Fault($"no machine {machine}"),
    });
}
