using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-overtaken-race.kdl: a reconnect loop whose host is absent, against the user's Disconnect, Stop trying or
/// Reconnect now, in the real <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. The loop parks where the manager
/// calls out between its look for a cancel and its word to the tab (<c>loop.speaking</c>, OnReconnectAttemptStarting). The
/// loop Reconnect now starts runs under the user's name, and parks in the fake host's answer (<c>host.answering</c>)
/// until <c>connect</c>.
/// </summary>
sealed class HostOvertakenDriver : IScenarioDriver
{
    public const string Fixture = "host-away-absent";
    private const string Key = "box";
    private const string Old = "loop";
    private const string User = "user";
    private const int AwayAttempt = 32; // past the ramp: what the tab hears is that the host is away
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeHostManager _manager = new();
    private readonly TaskCompletionSource _askedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _loop = Task.CompletedTask;
    private Task? _successor;
    private string _pressed = "Idle";
    private int _spoke;
    private int _tab;

    public async Task<Reply?> StartAsync()
    {
        var connection = await _manager.GetOrCreateAsync(new FakeHostConfig(Key)).WaitAsync(Bound);
        _manager.Host = _ =>
        {
            if (SeamControl.Actor == User)
            {
                _seams.Reach("host.answering");
                return Task.CompletedTask;
            }
            if (Volatile.Read(ref _spoke) == 0) throw new ConnectionFailedException(ConnectionFailureReason.HostUnreachable);
            _askedAgain.TrySetResult();
            return new TaskCompletionSource().Task;
        };
        _manager.AttemptStarting = n => { if (n == AwayAttempt) _seams.Reach("loop.speaking"); };
        _manager.ConnectionStateChanged += (_, e) => Volatile.Write(ref _tab, (int)e.State);
        _seams.Arm(Old, "loop.speaking");
        _seams.Arm(User, "host.answering");
        await SeamControl.Start(Old, () => { connection.Drop(); _loop = _manager.Loop(Key); return Task.CompletedTask; }).WaitAsync(Bound);
        return await _seams.UntilParkedAsync(Old, "loop.speaking") ? null : Reply.Fault("the loop never came to its next attempt");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _manager.Dispose();
    }

    private async Task<Reply> PressAsync(string name, Action act)
    {
        await SeamControl.Start(User, () => { act(); return Task.CompletedTask; }).WaitAsync(Bound);
        _pressed = name;
        return Reply.Done();
    }

    private async Task<Reply> ReconnectAsync(string name, Func<bool> act)
    {
        // The new loop starts on the press's own thread, so it may park there before the press returns.
        var press = SeamControl.Start(User, () => { act(); return Task.CompletedTask; });
        if (!await _seams.UntilParkedAsync(User, "host.answering")) return Reply.Fault("the new loop never asked the host");
        _pressed = name;
        _successor = _manager.Loop(Key);
        _ = press;
        return ReferenceEquals(_successor, _loop) ? Reply.Fault("Reconnect now started no loop") : Reply.Done();
    }

    /// <summary>A replacement of the server that is cancelled while it waits on the loop's attempt.</summary>
    private bool ReplaceAndCancel()
    {
        using var cancel = new CancellationTokenSource();
        var replacing = _manager.ReplaceBridgeAsync(new FakeHostConfig(Key), cancel.Token);
        cancel.Cancel();
        try { replacing.Wait(Bound); }
        catch (AggregateException e) when (e.InnerException is OperationCanceledException) { }
        return true;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "speak":
                Volatile.Write(ref _spoke, 1);
                if (!_seams.Go(Old)) return Reply.Fault("the loop was not parked");
                await _askedAgain.Task.WaitAsync(Bound);
                return Reply.Done();
            case "giveUp" or "hushLeft" or "hushAsked":
                if (!_seams.Go(Old)) return Reply.Fault("the loop was not parked");
                await _loop.WaitAsync(Bound);
                return Reply.Done();
            case "disconnect" or "disconnectAfterStop":
                return await PressAsync("Left", () => _manager.Disconnect(Key));
            case "stop":
                return await PressAsync("Stopped", () => _manager.CancelReconnect(Key));
            case "reconnectNow":
                return await ReconnectAsync("Asked", () => _manager.TriggerReconnect(Key));
            case "reconnectAfterStop":
                return await ReconnectAsync("AskedAfterStop", () => _manager.ReconnectNow(Key));
            case "replaceAfterStop":
                return await ReconnectAsync("ReplacedAfterStop", ReplaceAndCancel);
            case "connect":
                if (!_seams.Go(User)) return Reply.Fault("the new loop was not parked");
                await _successor!.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Loop" => Reply.Ok(_seams.ParkedAt(Old) is not null ? "AboutToSpeak" : _loop.IsCompleted ? "Ended" : "Trying"),
        "Press" => Reply.Ok(_pressed),
        "Successor" => Reply.Ok(_successor is null ? "None" : _successor.IsCompleted ? "Done" : "Running"),
        "Tab" => Reply.Ok((ConnectionStateKind)Volatile.Read(ref _tab) switch
        {
            ConnectionStateKind.Reconnecting or ConnectionStateKind.Connecting => "Trying",
            ConnectionStateKind.Failed => "GivenUp",
            var tab => tab.ToString(),
        }),
        _ => Reply.Fault($"no machine {machine}"),
    });
}
