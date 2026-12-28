using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/user-consent-race.kdl: the real <see cref="UserConsent"/> and the window's real <c>surface.action</c>.
///
/// Bindings: the agent's request is <c>UserConsent.AskAsync</c>, as OwnershipGuard calls it; timeUp ends its time, and it
/// parks at <c>consent.timeUp</c>; agentLeaves cancels its token, and it parks at <c>consent.gone</c>; the actions that count
/// let it go on; allow, deny and allowLate are the window's
/// buttons. Observed: what the asker was given, and the reply the window got.
/// </summary>
sealed class UserConsentDriver : IScenarioDriver
{
    public const string Fixture = "an-agent-asks-the-user";
    private const string Asker = "asker";
    private const string TimeUp = "consent.timeUp";
    private const string Gone = "consent.gone";
    private const string Terminal = "held-terminal";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly OneTimer _minute = new();
    private readonly CancellationTokenSource _connection = new();
    private readonly Peer _window = new(new ConcurrentDictionary<string, ServerClient>(StringComparer.Ordinal));
    private readonly SurfaceRpcHandler _surfaces = new(_ => null);
    private Task<UserConsent.Outcome> _asked = null!;
    private string _question = "";
    private string? _answer;

    public UserConsentDriver()
    {
        _window.Client.TryDeclareWindow();
        _surfaces.Consent.Time = _minute;
        _seams.Arm(Asker, TimeUp, Gone);
    }

    public void Dispose()
    {
        _seams.Dispose();
        _connection.Dispose();
    }

    public async Task<Reply?> StartAsync()
    {
        // Nothing is asked without a window that is shown it.
        await Rpc.CallAsync(_surfaces, _window, "surface.list", new JsonObject { ["window"] = true, ["subscribe"] = true });
        _asked = Task.Run(() =>
        {
            SeamControl.Actor = Asker;
            return _surfaces.Consent.AskAsync("agent", _window.Client.Id, Terminal, "An agent", "end", "a shell", _connection.Token);
        });
        if (!await Waits.UntilAsync(() => _minute.Armed)) return Reply.Fault("the question was never asked");
        _question = _surfaces.Store.List().Single(UserConsent.IsConsent).Id;
        return null;
    }

    private async Task<Reply> PressAsync(string action, string accepted)
    {
        var reply = await Rpc.CallAsync(_surfaces, _window, "surface.action",
            new JsonObject { ["ownerProcessId"] = Terminal, ["id"] = _question, ["actionId"] = action });
        var refused = Rpc.Refusal(reply);
        _answer = refused is null ? accepted : refused.Code == "expired" ? "TooLate" : $"Other({refused.Code})";
        // Unless it stands at its pause point, the answer reaches the asker at once.
        if (refused is null && _seams.ParkedAt(Asker) is null) await _asked.WaitAsync(Bound);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "timeUp":
                _minute.Fire();
                return await _seams.UntilParkedAsync(Asker, TimeUp) ? Reply.Done() : Reply.Fault("the end of the time never came");
            case "agentLeaves":
                _ = Task.Run(_connection.Cancel);
                return await _seams.UntilParkedAsync(Asker, Gone) ? Reply.Done() : Reply.Fault("the end of the connection never came");
            case "endCounts":
            case "yesCounts":
            case "noCounts":
            case "goneCounts":
            case "yesStillCounts":
            case "noStillCounts":
                if (!_seams.Go(Asker)) return Reply.Fault("the asker was not parked");
                try { await _asked.WaitAsync(Bound); }
                catch (OperationCanceledException) when (_asked.IsCanceled) { }
                return Reply.Done();
            case "allow":
            case "allowLate":
                return await PressAsync(UserConsent.AllowAction, "Yes");
            case "deny":
                return await PressAsync(UserConsent.DenyAction, "No");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine == "Answer"
        ? _answer ?? "None"
        : _seams.ParkedAt(Asker) is { } point ? point == Gone ? "Leaving" : "TimeUp"
        : !_asked.IsCompleted ? "Waiting"
        : _asked.IsCanceled ? "Gone"
        : _asked.Result switch
        {
            UserConsent.Outcome.Allowed => "Allowed",
            UserConsent.Outcome.Declined => "Declined",
            _ => "Unanswered",
        }));

    /// <summary>A clock whose one timer ends when the scenario says so.</summary>
    private sealed class OneTimer : TimeProvider, ITimer
    {
        private Action? _end;
        public bool Armed => Volatile.Read(ref _end) is not null;

        /// <summary>On a pool thread, as a timer's callback is: the asker may go on, and park, on it.</summary>
        public void Fire() => Task.Run(Volatile.Read(ref _end)!);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Volatile.Write(ref _end, () => callback(state));
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
