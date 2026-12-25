using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-left-and-back.kdl: a Disconnect that a Reconnect overtakes, in the real
/// <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. Disconnect parks once it holds the host (<c>user.held</c>, the
/// manager's <c>HeldForTests</c>) and where the manager calls out before it tells the tab (<c>user.telling</c>). Reconnect is what a
/// WSL tab's does: lift the disconnect, then connect. That connect parks in the tab's handler as it says Connected
/// (<c>back.said</c>), which is before its connection is in place.
/// </summary>
sealed class HostLeftAndBackDriver : IScenarioDriver
{
    public const string Fixture = "host-connected-leaving";
    private const string Key = "box";
    private const string User = "user", Back = "back";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private Task? _press, _connect;
    private int _said;
    private bool _back;
    private int _tab;

    public async Task<Reply?> StartAsync()
    {
        _manager.ConnectionStateChanged += (_, e) =>
        {
            Volatile.Write(ref _tab, (int)e.State);
            // Only the connect's first word: the second is said under the manager's gate, where nothing may wait.
            if (SeamControl.Actor == Back && e.State == ConnectionStateKind.Connected && Interlocked.Exchange(ref _said, 1) == 0)
                _seams.Reach("back.said");
        };
        _manager.HeldForTests = () => _seams.Reach("user.held");
        _manager.Leaving = () => _seams.Reach("user.telling");
        await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        _seams.Arm(User, "user.held", "user.telling");
        _seams.Arm(Back, "back.said");
        return null;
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
            case "disconnect":
                _press = SeamControl.Start(User, () => { _manager.Disconnect(Key); return Task.CompletedTask; });
                return await _seams.UntilParkedAsync(User, "user.held") ? Reply.Done() : Reply.Fault("Disconnect never held the host");
            case "take":
                if (!_seams.Go(User)) return Reply.Fault("Disconnect was not parked");
                return await _seams.UntilParkedAsync(User, "user.telling") ? Reply.Done() : Reply.Fault("Disconnect never came to its last step");
            case "tell" or "tellLate":
                if (!_seams.Go(User)) return Reply.Fault("Disconnect was not parked");
                await _press!.WaitAsync(Bound);
                return Reply.Done();
            case "reconnect":
                _manager.TriggerReconnect(Key);
                await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
                _back = true;
                return Reply.Done();
            case "ask":
                _connect = SeamControl.Start(Back, async () =>
                {
                    _manager.TriggerReconnect(Key);
                    await _manager.GetOrCreateAsync(new FakeHostConfig(Key));
                });
                return await _seams.UntilParkedAsync(Back, "back.said") ? Reply.Done() : Reply.Fault("the connect never said Connected");
            case "publish":
                if (!_seams.Go(Back)) return Reply.Fault("the connect was not parked");
                await _connect!.WaitAsync(Bound);
                _back = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Leave" => Reply.Ok(_press is null ? "Idle" : _press.IsCompleted ? "Done" : _seams.ParkedAt(User) == "user.held" ? "Held" : "Leaving"),
        "Host" => Reply.Ok(_manager.TryGetConnectedBridge(new FakeHostConfig(Key)) is null ? "Down" : "Up"),
        "Return" => Reply.Ok(_back ? "Back" : _connect is null ? "Idle" : "Connecting"),
        "Tab" => Reply.Ok(((ConnectionStateKind)Volatile.Read(ref _tab)).ToString()),
        _ => Reply.Fault($"no machine {machine}"),
    });
}
