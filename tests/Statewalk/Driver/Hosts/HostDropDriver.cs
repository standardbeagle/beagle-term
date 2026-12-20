using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-drop-race.kdl: a link that drops as the user presses Disconnect, in the real
/// <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. The drop parks where the manager calls out between taking
/// the dead connection out and starting the reconnect loop (<c>drop.evicted</c>); Disconnect parks in the tab's handler
/// of Disconnected (<c>user.telling</c>). The host never answers, so a loop that runs goes on running.
/// </summary>
sealed class HostDropDriver : IScenarioDriver
{
    public const string Fixture = "host-link-dropping";
    private const string Key = "box";
    private const string Drop = "drop";
    private const string User = "user";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private Task _drop = Task.CompletedTask;
    private Task? _press;
    private int _tab = (int)ConnectionStateKind.Connected;

    public async Task<Reply?> StartAsync()
    {
        var connection = await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        _manager.Host = _ => new TaskCompletionSource().Task;
        _manager.Evicted = () => _seams.Reach("drop.evicted");
        _manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.State == ConnectionStateKind.Disconnected) _seams.Reach("user.telling");
            Volatile.Write(ref _tab, (int)e.State);
        };
        _seams.Arm(Drop, "drop.evicted");
        _seams.Arm(User, "user.telling");
        _drop = SeamControl.Start(Drop, () => { connection.Drop(); return Task.CompletedTask; });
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

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Drop" => Reply.Ok(_seams.ParkedAt(Drop) is not null ? "Evicted" : _manager.Loop(Key).IsCompleted ? "Ended" : "Looping"),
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
