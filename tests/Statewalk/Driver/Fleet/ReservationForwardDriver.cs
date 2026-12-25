using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/reservation-forward-race.kdl over two daemons' real fleet handlers, t1's and hub's, and a real
/// <see cref="DaemonDesktopBackend"/> for each window between them. A window's <c>fleet.reserve</c> is held on its way to hub
/// until the scenario grants it, and hub's answer on its way back until the scenario brings it; everything else passes at once.
///
/// Bindings: send = w1 is the window t1's daemon asked, of those attached; cut* = the link's two ends, as SessionServer cleans a client up (its subscription first) and as the bridge says it
/// dropped; die = the same for the link to hub; arrive* = a window attaches and the give-backs are tried again (the
/// handler's own timer does that every 30 s). What a step makes either side give back has reached hub before the step ends.
/// </summary>
sealed class ReservationForwardDriver : IScenarioDriver
{
    public const string Fixture = "a-terminal-that-reserves-on-hub";
    private const string HostOfT1 = "workspace://me@box:22";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly HashSet<string> _live = [];
    private readonly string _pid = "sw-t1-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly HoldBox _hubBox = new("hub"), _herebox = new("box", aggregates: false);
    private readonly DesktopChangeFeed _feed = new();
    private readonly FleetRpcHandler _here, _hub;
    private readonly List<App> _apps = [];
    private Flight? _flight;
    private bool _notified, _late;

    public ReservationForwardDriver()
    {
        _live.Add(_pid);
        _token = ProcessTokens.Issue(_pid);
        _here = new FleetRpcHandler(null, null, _feed, pid => { lock (_live) return _live.Contains(pid); }, _ => "t1", allocations: _herebox.Allocations);
        _hub = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => false, _ => null, allocations: _hubBox.Allocations);
    }

    public async Task<Reply?> StartAsync()
    {
        await _hubBox.PollAsync();
        await _herebox.PollAsync();
        await AttachAsync();
        return null;
    }

    private async Task AttachAsync()
    {
        var app = new App(this);
        _apps.Add(app);
        await app.StartAsync();
    }

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        _here.Dispose();
        _hub.Dispose();
        ProcessTokens.Revoke(_pid);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var w1 = _apps[0];
        switch (r.Action)
        {
            case "send":
                _flight = Flight.Send("q1", _here, new Peer(), "fleet.reserve",
                    new JsonObject { ["machine"] = "hub", ["kind"] = "build", ["callerToken"] = _token });
                await Waits.UntilAsync(() => _apps.Exists(a => a.ToHub.Asked) || _flight.Reply.IsCompleted);
                var asked = _apps.FindIndex(a => a.ToHub.Asked);
                if (asked < 0) return Reply.Fault($"no window passed the request on ({_flight.Outcome})");
                // w1 is the window that carries the request; with two attached, which one that is, is the daemon's choice.
                (_apps[0], _apps[asked]) = (_apps[asked], _apps[0]);
                return Reply.Done();
            case "grant" or "grantToNobody":
                w1.ToHub.Pass.SetResult();
                await w1.ToHub.Performed.Task.WaitAsync(Bound);
                return Reply.Done();
            case "answer" or "answerGone":
                w1.ToHub.Answer.SetResult();
                return await EndedAsync();
            case "cut" or "cutGone" or "cutAlone":
                w1.ToT1.Cut();
                return _flight is null ? Reply.Done() : await EndedAsync();
            case "die":
                w1.ToHub.Cut();
                return Reply.Done();
            case "arrive" or "arriveOwed":
                await AttachAsync();
                _here.RetryOwed();
                await _here.GivenBack.WaitAsync(Bound);
                return Reply.Done();
            case "late":
                var listed = _hubBox.State == "Held";
                w1.ToHub.Answer.SetResult();
                // It asks hub to end it either way; hub answers not-found for one that has ended.
                if (!await Waits.UntilAsync(() => w1.ToHub.GaveBack)) return Reply.Fault($"the window gave nothing back (hub {(listed ? "listed" : "had ended")} it)");
                _late = true;
                return Reply.Done();
            case "leave":
                lock (_live) _live.Remove(_pid);
                return Reply.Done();
            case "notified" or "notifiedAlone":
                ProcessTokens.Revoke(_pid);
                _notified = true;
                _here.OnProcessGone(_pid);
                await _here.GivenBack.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> EndedAsync()
    {
        if (!await Waits.UntilAsync(() => _flight!.Reply.IsCompleted)) return Reply.Fault("q1 was not answered");
        await _here.GivenBack.WaitAsync(Bound);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        bool live;
        lock (_live) live = _live.Contains(_pid);
        return Task.FromResult(machine switch
        {
            "Terminal" => Reply.Ok(live ? "Live" : _notified ? "Gone" : "Leaving"),
            "Window" => Reply.Ok(_apps[0].ToHub.IsCut ? "Dead" : _feed.WindowsByPreference(null).Contains(_apps[0].ToT1.ClientId) ? "Open" : "Cut"),
            "Another" => Reply.Ok(_apps.Count > 1 && _feed.WindowsByPreference(null).Contains(_apps[1].ToT1.ClientId) ? "There" : "Away"),
            "Reservation" => Reply.Ok(_hubBox.State ?? "Absent"),
            "Request" => Reply.Ok(_flight is null ? "Unsent" : _flight.Outcome switch
            {
                null => "Sent",
                "" => "Answered",
                "window-gone" => _late ? "Late" : "Failed",
                var o => $"Answered({o})",
            }),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }

    /// <summary>One window's app: its backend, linked to hub (this computer's daemon) and to t1's.</summary>
    private sealed class App : IDisposable
    {
        private readonly DaemonDesktopBackend _backend;
        public Link ToHub { get; }
        public Link ToT1 { get; }

        public App(ReservationForwardDriver d)
        {
            ToHub = new Link(d._hub, new DesktopChangeFeed(), holdsReserve: true);
            ToT1 = new Link(d._here, d._feed, holdsReserve: false);
            _backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? ToHub : ToT1), notify: (_, _) => { })
            {
                MachineName = "hub",
            };
        }

        public async Task StartAsync()
        {
            await _backend.GetLayoutAsync(null);
            await _backend.GetLayoutAsync(HostOfT1);
            ToT1.Subscribe();
        }

        public void Dispose() => _backend.Dispose();
    }

    /// <summary>A window's connection to a daemon: fleet requests go to the daemon's own handler, the rest gets an empty answer.</summary>
    private sealed class Link(FleetRpcHandler daemon, DesktopChangeFeed feed, bool holdsReserve) : ISessionBridge
    {
        private readonly Peer _peer = new();
        public string ClientId => _peer.Client.Id;
        public string Host => "daemon";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public volatile bool Asked, IsCut, GaveBack;
        public TaskCompletionSource Pass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Performed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Subscribe()
        {
            _peer.Client.TryDeclareWindow();
            feed.Subscribe(ClientId, window: true, line =>
            {
                using var frame = JsonDocument.Parse(line);
                NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(frame.RootElement.GetProperty("method").GetString()!,
                    frame.RootElement.GetProperty("params").Clone()));
                return Task.CompletedTask;
            });
        }

        public void Cut()
        {
            IsCut = true;
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("cut", null));
            _peer.Client.MarkDisconnectCleanupStarted();
            feed.Unsubscribe(ClientId);
            daemon.CleanupClient(ClientId);
        }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            if (!method.StartsWith("fleet.", StringComparison.Ordinal) || method == "fleet.subscribe")
                return new JsonRpcResponse(1L, JsonDocument.Parse("""{"daemonInstanceId":"d","rev":0,"desktops":[],"ok":true}""").RootElement.Clone(), null);
            var held = holdsReserve && method == "fleet.reserve";
            if (held)
            {
                Asked = true;
                await Pass.Task;
            }
            else if (IsCut) throw new IOException("the link is cut");
            var frame = await Rpc.CallAsync(daemon, _peer, method, JsonSerializer.SerializeToNode(@params, Web)!.AsObject(), CancellationToken.None);
            if (method == "fleet.unreserve" && JsonSerializer.SerializeToNode(@params, Web)!["allocationId"] is not null) GaveBack = true;
            if (held)
            {
                Performed.SetResult();
                await Answer.Task;
            }
            return frame.TryGetProperty("error", out var e)
                ? new JsonRpcResponse(1L, null, e.Deserialize<JsonRpcError>(Web))
                : new JsonRpcResponse(1L, frame.GetProperty("result").Clone(), null);
        }

        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
