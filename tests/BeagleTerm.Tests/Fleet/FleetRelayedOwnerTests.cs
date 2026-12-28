using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetQueueControlTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Whose run it is when the terminal that asks is on another host than the daemon that polls the fleet: the request goes from its
/// own daemon through the window to the aggregating one. Real fleet handlers on every host and the real window between them; tman is fake.
/// </summary>
public sealed class FleetRelayedOwnerTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string HubUri = "workspace://me@hub:22";
    private const string OtherUri = "workspace://me@other:22";
    private const string HubId = "h-00000000000000000000000000000001";
    private const string OtherId = "h-00000000000000000000000000000002";
    private readonly List<string> _issued = [];

    public void Dispose()
    {
        foreach (var pid in _issued) ProcessTokens.Revoke(pid);
    }

    private (string Pid, string Token) Terminal()
    {
        var pid = "p-" + Guid.NewGuid().ToString("N")[..10];
        _issued.Add(pid);
        return (pid, ProcessTokens.Issue(pid));
    }

    [Theory]
    [InlineData("fleet.prio", "prio")]
    [InlineData("fleet.cancel", "kill")]
    public async Task ATerminalOnAnotherHost_ControlsTheRunItStarted_AndNoOther(string method, string command)
    {
        var (mine, token) = Terminal();
        var (_, neighbour) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);

        // Another terminal of the same host, and the run's own terminal asking for somebody else's run.
        Assert.Equal("not-yours", Reason(await net.Hub.Ask(method, "w-mine", neighbour)));
        Assert.Equal("not-yours", Reason(await net.Hub.Ask(method, "w-other", token)));
        Assert.Empty(net.Sent(command));

        var own = await net.Hub.Ask(method, "w-mine", token);
        // A cancel goes on to tman kill, which this test runs nowhere: the run was the caller's, so it was asked.
        if (method == "fleet.cancel") Assert.NotEqual("not-yours", Reason(own));
        else Assert.True(own.TryGetProperty("result", out _));
        Assert.Contains("w-mine", Assert.Single(net.Sent(command)));
    }

    /// <summary>A lane on another host: its run names the operation it started, and its own daemon says who started that.</summary>
    [Theory]
    [InlineData("fleet.prio", "prio")]
    [InlineData("fleet.cancel", "kill")]
    public async Task ATerminalOnAnotherHost_ControlsTheRunItsOperationStarted_AsItsDaemonSays(string method, string command)
    {
        var (lane, token) = Terminal();
        var (operation, _) = Terminal();
        var (_, neighbour) = Terminal();
        await using var net = await Net.New(operation);
        net.Hub.Terminals.Add(operation);
        net.Hub.Terminals.Add(lane);
        net.Hub.StartedBy[operation] = [lane];

        Assert.Equal("not-yours", Reason(await net.Hub.Ask(method, "w-mine", neighbour)));
        // The same token on a host that did not start it.
        Assert.Equal("not-yours", Reason(await net.Other.Ask(method, "w-mine", token)));
        Assert.Empty(net.Sent(command));

        var own = await net.Hub.Ask(method, "w-mine", token);
        if (method == "fleet.cancel") Assert.NotEqual("not-yours", Reason(own));
        else Assert.True(own.TryGetProperty("result", out _));
        Assert.Contains("w-mine", Assert.Single(net.Sent(command)));
    }

    [Fact]
    public async Task TheSameProcessId_OnAnotherHost_IsNotTheOwner()
    {
        var (mine, token) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);

        // The token is good on `other` too: only the host tells the two apart.
        Assert.Equal("not-yours", Reason(await net.Other.Ask("fleet.prio", "w-mine", token)));
        Assert.Empty(net.Sent("prio"));
    }

    [Fact]
    public async Task ACallersOwnWordForWhoItIs_IsNeverPassedOn()
    {
        var (mine, _) = Terminal();
        var (_, forger) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        var claim = new { host = "me@hub:22", address = "me@hub:22", hostId = HubId, processId = mine };

        Assert.Equal("not-yours", Reason(await net.Other.Ask("fleet.prio", "w-mine", forger, claim)));
        Assert.Equal("not-yours", Reason(await net.Hub.Ask("fleet.prio", "w-mine", forger, claim)));
        Assert.Equal("no-identity", Reason(await net.Aggregator(NewPeer(), "fleet.prio", "w-mine", claim)));
        // A terminal of the aggregating host that also calls itself a window.
        Assert.Equal("no-identity", Reason(await Call(net.Fleet, NewPeer(), "fleet.prio",
            new { allocationId = "w-mine", priority = 3, window = true, callerToken = forger, onBehalfOf = claim })));
        Assert.Empty(net.Sent("prio"));
    }

    [Fact]
    public async Task ATerminalOnAnotherHost_CannotStartItsOwnRunNow()
    {
        var (mine, token) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        Assert.Equal("start-is-the-users", Reason(await net.Hub.Ask("fleet.startNow", "w-mine", token)));
        Assert.Empty(net.Sent("start-now"));
    }

    [Fact]
    public async Task ATerminalOnAnotherHost_CannotRaiseItsOwnRun()
    {
        var (mine, token) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        Assert.Equal("not-lower", Reason(await net.Hub.Ask("fleet.prio", "w-mine", token, priority: 3)));
        Assert.Empty(net.Sent("prio"));
    }

    [Fact]
    public async Task ARunNobodyCanPlace_IsNobodys_ButTheUsers()
    {
        var (mine, token) = Terminal();
        await using var net = await Net.New(mine); // no host says it has that terminal

        Assert.Equal("not-yours", Reason(await net.Hub.Ask("fleet.prio", "w-mine", token)));
        Assert.Empty(net.Sent("prio"));

        Assert.True((await Call(net.Fleet, NewWindow(), "fleet.prio", new { allocationId = "w-mine", priority = 3, force = "user" })).TryGetProperty("result", out _));
        Assert.Single(net.Sent("prio"));

        // Its host is found by the next trace (a window was not there for the first): the owner's own request looks again.
        net.Hub.Terminals.Add(mine);
        Assert.True((await net.Hub.Ask("fleet.prio", "w-mine", token)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task ALanesRun_FirstTracedWithNoWindowThere_IsLookedUpAgainWhenTheLaneAsks()
    {
        var (lane, token) = Terminal();
        var (operation, _) = Terminal();
        await using var net = await Net.New(operation);
        // The first trace finds the operation's name on the run, and no host that has it.
        Assert.Equal("not-yours", Reason(await net.Hub.Ask("fleet.prio", "w-mine", token)));

        net.Hub.Terminals.Add(operation);
        net.Hub.StartedBy[operation] = [lane];
        Assert.True((await net.Hub.Ask("fleet.prio", "w-mine", token)).TryGetProperty("result", out _));
        Assert.Single(net.Sent("prio"));
    }

    [Theory]
    [InlineData("fleet.prio")]
    [InlineData("fleet.cancel")]
    [InlineData("fleet.startNow")]
    [InlineData("fleet.overuseReply")]
    public async Task ARequestWithoutAProvenTerminal_IsRefusedOnItsOwnHost(string method)
    {
        var (mine, _) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        Assert.Equal("no-identity", Reason(await net.Hub.Ask(method, "w-mine", "no-such-token")));
        Assert.Equal("no-identity", Reason(await Call(net.Hub.Fleet, NewPeer(), method,
            new { machine = "testbox", allocationId = "w-mine", priority = -3, incident = "ou-1", action = "finishing" })));
        Assert.Empty(net.Sent("prio"));
        Assert.Empty(net.Sent("kill"));
    }

    // ---- which host it is ---------------------------------------------------------------------------

    [Theory]
    // One host by two routes: an alias, a default port written out.
    [InlineData("me@hub-alias:22", HubId, "me@hub:22", HubId, true)]
    [InlineData("me@hub", HubId, "me@hub:22", HubId, true)]
    // A host whose id is not known (an older daemon) is compared by how the window reaches it.
    [InlineData("me@hub:22", null, "me@hub:22", HubId, true)]
    [InlineData("me@hub:22", HubId, "me@hub:22", null, true)]
    [InlineData("me@hub-alias:22", null, "me@hub:22", HubId, false)]
    // Another machine answers at that address now.
    [InlineData("me@hub:22", OtherId, "me@hub:22", HubId, false)]
    [InlineData("me@other:22", OtherId, "me@hub:22", HubId, false)]
    public void HostsAreTheSame_ByTheirId_ElseByTheWindowsNameForThem(string address, string? id, string originKey, string? originId, bool same)
    {
        var caller = new FleetHolder(address, "p-1", null) { HostId = id };
        Assert.Equal(same, caller.Started(new FleetOriginWire("label", "hub", "p-1", HostKey: originKey, HostId: originId)));
        Assert.False(caller.Started(new FleetOriginWire("label", "hub", "p-2", HostKey: originKey, HostId: originId)));
    }

    [Fact]
    public void AnOriginWithoutAHost_OrATerminalOfThisDaemon_IsNotARelayedCallersRun()
    {
        var caller = new FleetHolder("me@hub:22", "p-1", null) { HostId = HubId };
        Assert.False(caller.Started(null));
        Assert.False(caller.Started(new FleetOriginWire("unknown")));
        Assert.False(caller.Started(new FleetOriginWire("label", "hub", "p-1")));
        Assert.False(new FleetHolder(FleetHolder.LocalHost, "p-1", null).Started(new FleetOriginWire("label", "x", "p-1", HostKey: "local")));
    }

    [Fact]
    public void AReservation_IsItsHolders_ByEveryRouteToItsHost()
    {
        var held = new FleetHolder("me@hub:22", "p-1", null) { HostId = HubId };
        Assert.True(held.SameAs(new FleetHolder("me@hub-alias:22", "p-1", null) { HostId = HubId }));
        Assert.True(held.SameAs(new FleetHolder("me@hub:22", "p-1", null)));
        Assert.False(held.SameAs(new FleetHolder("me@hub-alias:22", "p-1", null)));
        Assert.False(held.SameAs(new FleetHolder("me@other:22", "p-1", null) { HostId = OtherId }));
        Assert.False(held.SameAs(new FleetHolder("me@hub:22", "p-2", null) { HostId = HubId }));
    }

    [Fact]
    public async Task TheHostsId_IsForTheDaemonsRules_NotInTheSnapshotItSends()
    {
        var (mine, _) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        Assert.Equal(HubId, (await net.Origins.TraceNowAsync("testbox", "w-mine"))!.HostId);
        Assert.DoesNotContain(HubId, JsonSerializer.Serialize(new FleetOriginWire("label", "hub", mine, HostKey: "me@hub:22", HostId: HubId)));
    }

    [Fact]
    public async Task ADaemonThatAnswersForAnothersTerminal_DoesNotWin_OverTheHostTheQuestionNames()
    {
        var (mine, _) = Terminal();
        await using var net = await Net.New(mine);
        net.Hub.Terminals.Add(mine);
        // An older daemon, whose desktop shows the hub's terminal: it finds it too, and is the first to say so.
        net.Other.Terminals.Add(mine);
        net.Other.CallsItself = "other";
        net.Hub.Before = net.Other.Answered;
        Assert.Equal(HubId, (await net.Local.DescribeAsync(mine, "hub"))!.HostId);
        // With no host named, the first to answer is taken: the hub is still thinking.
        var hubMayAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        net.Hub.Before = hubMayAnswer.Task;
        Assert.Equal(OtherId, (await net.Local.DescribeAsync(mine, null))!.HostId);
        hubMayAnswer.SetResult();
        // Where the named host is gone, an answer from any other is better than none.
        Assert.NotNull(await net.Local.DescribeAsync(mine, "a-host-that-is-gone"));
    }

    // ---- three daemons and a window -----------------------------------------------------------------

    private sealed class Net : IAsyncDisposable
    {
        private readonly List<IReadOnlyList<string>> _calls;
        private readonly FleetAllocations _alloc;
        private readonly Host _local;
        private readonly DaemonDesktopBackend _window;
        public FleetRpcHandler Fleet => _local.Fleet;
        public Host Local => _local;
        public FleetOrigins Origins => _alloc.Origins!;
        public Host Hub { get; } = new("hub", HubId);
        public Host Other { get; } = new("other", OtherId);

        private Net(FleetAllocations alloc, List<IReadOnlyList<string>> calls)
        {
            _calls = calls;
            _alloc = alloc;
            _local = new Host("testbox", "h-0000000000000000000000000000000a", alloc);
            alloc.UseOrigins(new FleetOrigins(_local.TraceAsync, () => { }));
            _window = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(
                host is null ? _local : host == HubUri ? Hub : host == OtherUri ? Other : throw new InvalidOperationException(host)),
                notify: (_, _) => { }); // a window: it subscribes to each host, and so its courier carries there
        }

        /// <summary>The window's computer polls testbox, where <c>w-mine</c> was started by <paramref name="owner"/>'s terminal on the hub.</summary>
        public static async Task<Net> New(string owner)
        {
            var queue = $$$"""
                {"schema":1,"queues":[{"name":"default","budget":{"cores":4,"memMb":8192},"booked":{"cores":4,"memMb":4096},"free":{"cores":0,"memMb":4096},"admitted":[],
                  "waiting":[{"id":"w-mine","state":"queued","command":"make","cores":1,"memMb":1024,"position":1,"priority":0,"labels":{"btproc":"{{{owner}}}"}},
                             {"id":"w-other","state":"queued","command":"make","cores":1,"memMb":1024,"position":2,"priority":0,"labels":{}}]}]}
                """;
            List<IReadOnlyList<string>> calls = [];
            var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
                transportOf: s => new NoTman(s.Name, calls), startPolling: false, localName: "testbox");
            var net = new Net(alloc, calls);
            var poller = alloc.Poller(alloc.LocalMachine)!;
            poller.Run = (_, args, _, _) =>
            {
                lock (net._calls) net._calls.Add(args);
                return Task.FromResult(new TmanResult(0, args[0] switch
                {
                    "queue" => queue,
                    "ls" => "{\"runs\":[],\"holds\":[]}",
                    _ => "{\"changed\":[]}",
                }, "", false, false));
            };
            await poller.PollOnceAsync(CancellationToken.None);
            foreach (var host in new[] { null, HubUri, OtherUri }) await net._window.GetLayoutAsync(host);
            // Every host has said which it is (the courier introduces itself a second time once it knows them all).
            var deadline = DateTime.UtcNow + Bound;
            while (new[] { net._local, net.Hub, net.Other }.Any(h => h.ToldOf < 3))
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("the hosts were not introduced: " + string.Join("; ", new[] { net._local, net.Hub, net.Other }.Select(h => h.Said)));
                await Task.Delay(10);
            }
            return net;
        }

        public List<string> Sent(string command)
        {
            lock (_calls) return _calls.Where(c => c[0] == command).Select(c => string.Join(' ', c)).ToList();
        }

        public Task<JsonElement> Aggregator(Peer peer, string method, string run, object onBehalfOf) =>
            Call(Fleet, peer, method, new { machine = "testbox", allocationId = run, priority = -3, onBehalfOf });

        public ValueTask DisposeAsync()
        {
            _window.Dispose();
            foreach (var h in new[] { _local, Hub, Other }) h.Dispose();
            _alloc.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The transport a <c>tman kill</c> goes through (<c>fleet.cancel</c> runs it, not the poller): it notes the command and runs nothing, as a
    /// transport that refuses the arguments does, so the run is answered as not cancelled and no real tman is asked.
    /// </summary>
    private sealed class NoTman(string machine, List<IReadOnlyList<string>> calls) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs)
        {
            lock (calls) calls.Add(tmanArgs);
            throw new ArgumentException("not run in a test");
        }
    }

    /// <summary>One host's daemon as the window reaches it: its fleet handler, its terminals and its id.</summary>
    private sealed class Host : ISessionBridge
    {
        private readonly string _id;
        private readonly FleetAllocations _alloc;
        private readonly Peer _windowPeer = NewWindow();
        private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _traces = [];
        private int _toldOf;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _asked = new();
        /// <summary>What it was asked, for a test that times out.</summary>
        public string Said => $"{_id[^1..]} told of {ToldOf}: {string.Join(",", _asked)}";
        public FleetRpcHandler Fleet { get; }
        /// <summary>The terminals its <c>provenance.describe</c> finds.</summary>
        public HashSet<string> Terminals { get; } = [];
        /// <summary>Who it says started one of them.</summary>
        public Dictionary<string, string[]> StartedBy { get; } = [];
        public string CallsItself { get; set; } = "hub";
        /// <summary>Done once it has answered a <c>provenance.describe</c>.</summary>
        public Task Answered => _answered.Task;
        /// <summary>What it waits for before it answers one.</summary>
        public Task Before { get; set; } = Task.CompletedTask;
        private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ToldOf => Volatile.Read(ref _toldOf);
        string ISessionBridge.Host => "fake";
        public string? ClientId => _windowPeer.Client.Id;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Host(string name, string id, FleetAllocations? aggregating = null)
        {
            _id = id;
            _alloc = aggregating ?? new FleetAllocations(aggregates: false, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
                transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: name);
            var feed = new DesktopChangeFeed();
            Assert.True(feed.Subscribe(_windowPeer.Client.Id, window: true, line =>
            {
                var frame = J(line);
                Raise(frame.GetProperty("method").GetString()!, frame.GetProperty("params"));
                return Task.CompletedTask;
            }));
            Fleet = new FleetRpcHandler(aggregating is null ? null : new FleetLeaseTable(), null, feed, pid => aggregating is null || Terminals.Contains(pid), pid => "name of " + pid, allocations: _alloc);
        }

        /// <summary>A terminal here asks its own daemon, as <c>bctl</c> does.</summary>
        public Task<JsonElement> Ask(string method, string run, string token, object? onBehalfOf = null, int priority = -3) =>
            Call(Fleet, NewPeer(), method, new { machine = "testbox", allocationId = run, priority, callerToken = token, onBehalfOf, hostId = HubId });

        /// <summary>As <see cref="ProvenanceRpcHandler"/> traces a run by its label: every host is asked, through the window.</summary>
        public async Task<ProvenanceAnswer?> TraceAsync(string machine, string runId, CancellationToken ct)
        {
            var run = _alloc.Snapshot().Allocations.First(a => a.Id == runId);
            if (!run.Labels.TryGetValue("btproc", out var pid)) return new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, []);
            var found = await DescribeAsync(pid, null, ct);
            return new ProvenanceAnswer(ProvenanceAnswer.Label, found, [], null, found?.Host, pid);
        }

        public async Task<TerminalInfo?> DescribeAsync(string processId, string? host, CancellationToken ct = default)
        {
            var forwardId = Guid.NewGuid().ToString("N");
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_traces) _traces[forwardId] = answer;
            Raise("provenance.forwardRequested", J(JsonSerializer.Serialize(new { forwardId, op = "describe", @params = new { processId, host } })));
            return ProvenanceRpcHandler.ReadTerminal(await answer.Task.WaitAsync(Bound, ct));
        }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var args = JsonSerializer.SerializeToElement(@params ?? new { }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            _asked.Enqueue(method == "delivery.courier" && args.TryGetProperty("hosts", out var told) ? $"{method}({told.GetArrayLength()})" : method);
            switch (method)
            {
                case "fleet.forwardResult" or "fleet.prio" or "fleet.startNow" or "fleet.cancel":
                    var reply = await Call(Fleet, _windowPeer, method, args);
                    return reply.TryGetProperty("error", out var e)
                        ? new JsonRpcResponse(1, null, new JsonRpcError(e.GetProperty("code").GetInt32(), "refused", e.GetProperty("data")))
                        : new JsonRpcResponse(1, reply.GetProperty("result"), null);
                case "provenance.describe":
                    var pid = args.GetProperty("processId").GetString()!;
                    await Before.WaitAsync(Bound, ct);
                    _answered.TrySetResult();
                    // A host that says it is another one is not believed.
                    return Ok(Terminals.Contains(pid) ? new { found = true, host = CallsItself, processId = pid, hostKey = "me@x:22", hostId = OtherId, startedBy = StartedBy.GetValueOrDefault(pid) } : new { found = false });
                case "provenance.forwardResult":
                    lock (_traces) _traces[args.GetProperty("forwardId").GetString()!].TrySetResult(args.GetProperty("result"));
                    return Ok(new { settled = true });
                case "delivery.courier":
                    if (args.TryGetProperty("hosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array) Volatile.Write(ref _toldOf, hosts.GetArrayLength());
                    return Ok(new { hostId = _id, daemonInstanceId = "i" + _id, given = true });
                case "desktop.list": return Ok(new { daemonInstanceId = "d", rev = 0, desktops = Array.Empty<object>() });
                case "desktop.subscribe": return Ok(new { daemonInstanceId = "d", rev = 1 });
                case "fleet.home": return Ok(new { owner = _alloc.Aggregates, declared = false, decided = true, aggregates = _alloc.Aggregates });
                default: return Ok(new { ok = true });
            }
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose()
        {
            Fleet.Dispose();
            if (!_alloc.Aggregates) _alloc.Dispose();
        }

        private void Raise(string method, JsonElement args) => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, args));
        private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
        private static JsonRpcResponse Ok(object result) => new(1, JsonSerializer.SerializeToElement(result), null);
    }
}
