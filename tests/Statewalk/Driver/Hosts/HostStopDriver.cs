using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-stop-race.kdl: a quiet probe that finds its host, against the user's Disconnect, Stop trying or Reconnect
/// now, in the real <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. It needs no pause point in the product:
/// each thread parks where the manager calls out. The probe: in the fake host's answer (<c>probe.answering</c>), in the
/// manager's question whether the connection it has just registered is usable (<c>probe.published</c>), and in the
/// tab's handler of Connected (<c>probe.announcing</c>), where a press waits, and in the manager's word that the bridge is
/// back (<c>probe.told</c>). Disconnect: in the cancel of the loop it ends
/// (<c>user.cancelled</c>) and in the tab's handler of Disconnected (<c>user.telling</c>). The loop Reconnect now starts
/// runs under the user's name and parks at the probe's points until <c>finish</c>.
/// </summary>
sealed class HostStopDriver : IScenarioDriver
{
    public const string Fixture = "host-away-answering";
    private const string Key = "box";
    private const string Probe = "probe";
    private const string User = "user";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private readonly object _gate = new();
    private FakeHostConnection? _checked;
    private Task _loop = Task.CompletedTask;
    private Task? _press;
    private string _pressed = "";
    private Task? _successor;
    private ConnectionStateKind _tab;
    private ConnectionStateKind _probeSaid;

    public async Task<Reply?> StartAsync()
    {
        var connection = await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        _manager.Host = c =>
        {
            if (SeamControl.Actor == Probe && c.ConnectPolicy != RemoteConnectPolicy.AttachOnly)
                throw new ConnectionFailedException(ConnectionFailureReason.HostUnreachable);
            _seams.Reach("probe.answering");
            return Task.CompletedTask;
        };
        _manager.Checking = c =>
        {
            if (SeamControl.Actor != Probe || ReferenceEquals(_checked, c) || !_manager.IsPublished(Key, c)) return;
            _checked = c;
            _seams.Reach("probe.published");
        };
        // Not captured: the callback belongs to whoever cancels.
        _manager.LoopCreated = cts => cts.Token.UnsafeRegister(_ => _seams.Reach("user.cancelled"), null);
        _manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.State == ConnectionStateKind.Connected) _seams.Reach("probe.announcing");
            if (e.State == ConnectionStateKind.Disconnected) _seams.Reach("user.telling");
            lock (_gate)
            {
                _tab = e.State;
                if (SeamControl.Actor == Probe) _probeSaid = e.State;
            }
        };
        _manager.BridgeReconnected += (_, _) => _seams.Reach("probe.told");
        _manager.BridgeReconnectFailed += (_, _) => _seams.Reach("probe.told");
        _seams.Arm(Probe, "probe.answering", "probe.published", "probe.announcing");
        await SeamControl.Start(Probe, () => { connection.Drop(); _loop = _manager.Loop(Key); return Task.CompletedTask; }).WaitAsync(Bound);
        return await _seams.UntilParkedAsync(Probe, "probe.answering") ? null : Reply.Fault("the host was never probed");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _manager.Dispose();
    }

    /// <summary>Lets the probe take one step: to <paramref name="point"/>, or to its end when there is none to reach.</summary>
    private async Task<Reply> StepProbeAsync()
    {
        if (!_seams.Go(Probe)) return Reply.Fault("the probe was not parked");
        await ParkedOrEndedAsync(Probe, _loop);
        return Reply.Done();
    }

    private async Task ParkedOrEndedAsync(string actor, Task work)
    {
        var until = DateTime.UtcNow + Bound;
        while (_seams.ParkedAt(actor) is null && !work.IsCompleted)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"{actor} neither parked nor ended");
            await Task.Delay(1);
        }
    }

    /// <summary>
    /// Lets the probe finish telling the tab Connected. A press that waited goes on then: the probe is held once more, at
    /// its first call out after that, until the press has got where the model says, so the two never race to their ends.
    /// </summary>
    private async Task<Reply> HeardAsync()
    {
        if (_press is not { IsCompleted: false }) return await StepProbeAsync();
        _seams.Arm(Probe, "probe.told");
        var step = await StepProbeAsync();
        await ParkedOrEndedAsync(User, _press);
        return _seams.ParkedAt(Probe) is null ? step : await StepProbeAsync();
    }

    /// <summary>A press while the tab is being told: it neither parks nor returns.</summary>
    private async Task<Reply> PressWaitsAsync(string name, Action act)
    {
        if (_press is not null) return Reply.Unsupported("the user presses once");
        _pressed = name;
        _press = SeamControl.Start(User, () => { act(); return Task.CompletedTask; });
        await _seams.SettleAsync(User, _press);
        return Reply.Done();
    }

    private async Task<Reply> PressAsync(string name, Action act)
    {
        if (_press is not null) return Reply.Unsupported("the user presses once");
        _pressed = name;
        _press = SeamControl.Start(User, () => { act(); return Task.CompletedTask; });
        await ParkedOrEndedAsync(User, _press);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "publish" or "withdraw" or "withdrawStopped" or "announce" or "yield":
                return await StepProbeAsync();
            case "heard":
                return await HeardAsync();
            case "disconnectWaits":
                _seams.Arm(User, "user.cancelled", "user.telling");
                return await PressWaitsAsync("Left", () => _manager.Disconnect(Key));
            case "stopWaits":
                return await PressWaitsAsync("Stopped", () => _manager.CancelReconnect(Key));
            case "disconnect":
                _seams.Arm(User, "user.cancelled", "user.telling");
                return await PressAsync("Left", () => _manager.Disconnect(Key));
            case "disconnectLater":
                return await PressAsync("Left", () => _manager.Disconnect(Key));
            case "evict" or "tell":
                if (!_seams.Go(User)) return Reply.Fault("Disconnect was not parked");
                await ParkedOrEndedAsync(User, _press!);
                return Reply.Done();
            case "stop":
                return await PressAsync("Stopped", () => _manager.CancelReconnect(Key));
            case "reconnectNow":
                _seams.Arm(User, "probe.answering", "probe.announcing");
                // The new loop starts on the press's own thread, so it may park there before the press returns.
                var pressed = await PressAsync("Asked", () => _manager.TriggerReconnect(Key));
                _successor = _manager.Loop(Key);
                return ReferenceEquals(_successor, _loop) ? Reply.Fault("Reconnect now started no loop") : pressed;
            case "finish":
                if (_successor is null) return Reply.Fault("there is no second loop");
                while (!_successor.IsCompleted)
                {
                    await ParkedOrEndedAsync(User, _successor);
                    _seams.Go(User);
                }
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        ConnectionStateKind tab, said;
        lock (_gate) (tab, said) = (_tab, _probeSaid);
        return Task.FromResult(machine switch
        {
            "Probe" => Reply.Ok(_seams.ParkedAt(Probe) switch
            {
                "probe.answering" => "Answering",
                "probe.published" => "Published",
                "probe.announcing" => "Announcing",
                _ => !_loop.IsCompleted ? "Running" : said == ConnectionStateKind.Connected ? "Announced" : "Withdrawn",
            }),
            "Press" => Reply.Ok(_press is null ? "Idle"
                : _press.IsCompleted || _successor is not null ? _pressed
                : _seams.ParkedAt(User) switch { "user.cancelled" => "Cancelled", "user.telling" => "Evicted", _ => _pressed == "Left" ? "LeaveWaits" : "StopWaits" }),
            "Successor" => Reply.Ok(_successor is null ? "None" : _successor.IsCompleted ? "Done" : "Running"),
            "Registry" => Reply.Ok(_manager.TryGetConnectedBridge(new FakeHostConfig(Key)) is null ? "Empty" : "Live"),
            "Tab" => Reply.Ok(tab switch
            {
                ConnectionStateKind.Reconnecting or ConnectionStateKind.Connecting => "Trying",
                ConnectionStateKind.Failed => "GivenUp",
                _ => tab.ToString(),
            }),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }
}
