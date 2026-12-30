using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's end of desktop.changed: every bridge the backend reaches is subscribed as a
/// window, what a daemon announces reaches the frontend with its host, the frontend's request id
/// travels as the daemon's origin, and an edit a CLI on another host could not make itself is
/// performed on the host that owns the desktop.
/// </summary>
public sealed class DaemonDesktopLiveTests
{
    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class FakeDaemon(string clientId) : ISessionBridge
    {
        private readonly object _gate = new();
        private readonly List<(string Method, JsonElement Args)> _calls = [];
        public string Host => "fake";
        public string? ClientId => clientId;
        public string DesktopsJson { get; set; } = "[]";
        /// <summary>What this daemon says became of the window's key.</summary>
        public string WindowKeyState { get; set; } = "added";
        /// <summary>What this daemon's <c>fleet.home</c> says it owns; an older daemon's bare answer by default.</summary>
        public string FleetHomeJson { get; set; } = """{"ok":true}""";
        public int Subscribers => _notification?.GetInvocationList().Length ?? 0;
        private EventHandler<WorkspaceNotificationEventArgs>? _notification;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived
        {
            add => _notification += value;
            remove => _notification -= value;
        }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("gone"));

        public List<(string Method, JsonElement Args)> Calls { get { lock (_gate) return [.. _calls]; } }

        /// <summary>A method this daemon takes and never answers (a hung host daemon).</summary>
        public string? HangsOn { get; set; }

        /// <summary>What it answers to one method, when the test says when.</summary>
        public (string Method, Task<string> Json)? Answers { get; set; }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (_gate) _calls.Add((method, JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            if (method == HangsOn) return new TaskCompletionSource<JsonRpcResponse>().Task;
            if (Answers is { } a && method == a.Method)
                return a.Json.ContinueWith(t => new JsonRpcResponse(1, J(t.Result), null), TaskScheduler.Default);
            var result = method switch
            {
                "desktop.list" => J($$"""{"daemonInstanceId":"d","rev":0,"desktops":{{DesktopsJson}}}"""),
                "desktop.subscribe" => J("""{"daemonInstanceId":"d","rev":7}"""),
                "fleet.home" => J(FleetHomeJson),
                "fleet.windowKey" => J($$"""{"state":"{{WindowKeyState}}"}"""),
                _ => J("""{"ok":true}"""),
            };
            return Task.FromResult(new JsonRpcResponse(1, result, null));
        }

        public void Raise(string method, string json) =>
            _notification?.Invoke(this, new WorkspaceNotificationEventArgs(method, J(json)));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static string Desktop(string id, string processId = "p1", string daemonProcessId = "proc-1") =>
        $$"""{"id":"{{id}}","name":"{{id}}","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[{"id":"{{processId}}","name":"shell","type":"pty","state":"running","isForeground":false,"sortOrder":0,"daemonProcessId":"{{daemonProcessId}}"}]}""";

    private sealed class Sent
    {
        private readonly object _gate = new();
        private readonly List<(string Type, JsonElement Payload)> _items = [];
        public void Add(string type, object payload)
        {
            lock (_gate) _items.Add((type, JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        }
        public List<(string Type, JsonElement Payload)> Items { get { lock (_gate) return [.. _items]; } }
    }

    private static (DaemonDesktopBackend Backend, FakeDaemon Local, FakeDaemon Remote, Sent Sent) Make()
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote");
        var sent = new Sent();
        var backend = new DaemonDesktopBackend(
            (host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: sent.Add);
        return (backend, local, remote, sent);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task EveryBridgeReached_IsSubscribedAsAWindow_Once()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        await Until(() => local.Calls.Any(c => c.Method == "desktop.subscribe") && remote.Calls.Any(c => c.Method == "desktop.subscribe"));
        var sub = Assert.Single(remote.Calls, c => c.Method == "desktop.subscribe");
        Assert.True(sub.Args.GetProperty("window").GetBoolean());
        Assert.Equal(1, remote.Subscribers);
    }

    /// <summary>The other host is offered the key as soon as it knows this window; the window's own computer never is.</summary>
    [Theory]
    [InlineData("added", false)]
    [InlineData("present", false)]
    [InlineData("no-tman", false)]
    [InlineData("other", true)]
    [InlineData("not-private", true)]
    [InlineData("unusable", true)]
    public async Task AnotherHost_IsOfferedTheWindowsKey_AndTheUserIsToldWhenItIsNotUsed(string state, bool told)
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote") { WindowKeyState = state };
        var sent = new Sent();
        var offers = 0;
        var keys = new WindowKeyHandOver(() => "the-public-half", sent.Add);
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote), notify: sent.Add)
        {
            OfferKey = async (host, bridge) => { await keys.OfferAsync(host, bridge); await keys.OfferAsync(host, bridge); Interlocked.Increment(ref offers); },
        };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        await Until(() => Volatile.Read(ref offers) == 1 && local.Calls.Any(c => c.Method == "events.subscribe"));

        var order = remote.Calls.Select(c => c.Method).ToList();
        Assert.True(order.IndexOf("desktop.subscribe") < order.IndexOf("fleet.windowKey"));
        Assert.Equal("the-public-half", remote.Calls.First(c => c.Method == "fleet.windowKey").Args.GetProperty("publicKey").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "fleet.windowKey");
        // Offered twice, said once.
        var notes = sent.Items.Where(s => s.Type == "notification:new").ToList();
        Assert.Equal(told ? 1 : 0, notes.Count);
        if (told) Assert.Contains("buildhost2", notes[0].Payload.GetProperty("message").GetString());
    }

    /// <summary>Two hosts behind one name are two hosts, and a key that is replaced after it was in use is told again.</summary>
    [Fact]
    public async Task TheUserIsTold_ForEachHost_AndAgainAfterTheKeyWasInUse()
    {
        var sent = new Sent();
        var keys = new WindowKeyHandOver(() => "the-public-half", sent.Add);
        var remote = new FakeDaemon("gui-remote") { WindowKeyState = "other" };
        await keys.OfferAsync("me@gateway:2201", remote);
        await keys.OfferAsync("me@gateway:2202", remote);
        await keys.OfferAsync("me@gateway:2202", remote);
        var notes = sent.Items.Where(s => s.Type == "notification:new").ToList();
        Assert.Equal(2, notes.Count);
        Assert.Contains("me@gateway:2201", notes[0].Payload.GetProperty("message").GetString());
        Assert.Contains("me@gateway:2202", notes[1].Payload.GetProperty("message").GetString());

        remote.WindowKeyState = "added";
        await keys.OfferAsync("me@gateway:2201", remote);
        remote.WindowKeyState = "other";
        await keys.OfferAsync("me@gateway:2201", remote);
        Assert.Equal(3, sent.Items.Count(s => s.Type == "notification:new"));
    }

    [Fact]
    public async Task AWindowWithoutAKey_IsConnectedAllTheSame()
    {
        var remote = new FakeDaemon("gui-remote");
        await new WindowKeyHandOver(() => throw new System.Security.Cryptography.CryptographicException("locked"), new Sent().Add).OfferAsync("buildhost2", remote);
        Assert.Empty(remote.Calls);
    }

    [Fact]
    public async Task ADaemonsChange_ReachesTheFrontend_WithItsHost_AndTeachesTheRouting()
    {
        var (backend, local, remote, sent) = Make();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        // A CLI on buildhost2 created a desktop there.
        remote.Raise("desktop.changed", $$"""{"daemonInstanceId":"d","rev":8,"origin":{"clientId":"cli-1","requestId":null},"op":"create","desktopId":"fleet","desktops":[{{Desktop("fleet")}}]}""");

        var changed = Assert.Single(sent.Items, s => s.Type == "desktop:changed").Payload;
        Assert.Equal("workspace://me@buildhost2:22", changed.GetProperty("host").GetString());
        Assert.Equal(8, changed.GetProperty("rev").GetInt64());
        Assert.False(changed.GetProperty("self").GetBoolean());

        // An edit of it from this window now goes to buildhost2, not to this computer's daemon.
        await backend.RenameAsync("fleet", "x");
        Assert.Contains(remote.Calls, c => c.Method == "desktop.rename");
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.rename");
    }

    [Fact]
    public async Task TheUnplacedList_IsToldOfStartsAndExits_OncePerBurst_PerHost()
    {
        var (backend, local, remote, sent) = Make();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        await Until(() => remote.Calls.Any(c => c.Method == "events.subscribe"));
        var sub = Assert.Single(remote.Calls, c => c.Method == "events.subscribe").Args;
        Assert.Equal(DaemonDesktopBackend.UnplacedSubscriptionId, sub.GetProperty("subscriptionId").GetString());
        Assert.Contains("process.started", sub.GetProperty("types").EnumerateArray().Select(t => t.GetString()));
        // Subscribing asks once, for whatever changed before it.
        await Until(() => sent.Items.Count(s => s.Type == "process:unplacedChanged") == 1);

        for (var i = 0; i < 5; i++)
            remote.Raise("events.event", "{\"subscriptionId\":\"" + DaemonDesktopBackend.UnplacedSubscriptionId + "\",\"event\":{\"type\":\"process.started\"}}");
        remote.Raise("events.event", """{"subscriptionId":"someone-else","event":{"type":"process.started"}}""");

        await Until(() => sent.Items.Count(s => s.Type == "process:unplacedChanged") == 2);
        await Task.Delay(400);
        var told = sent.Items.Where(s => s.Type == "process:unplacedChanged").ToList();
        Assert.Equal(2, told.Count);
        Assert.Equal("workspace://me@buildhost2:22", told[1].Payload.GetProperty("host").GetString());
        GC.KeepAlive(local);
    }

    [Fact]
    public async Task AnEchoOfThisBackendsOwnEdit_IsMarkedSelf()
    {
        var (backend, local, _, sent) = Make();
        await backend.GetLayoutAsync(null);
        local.Raise("desktop.changed", """{"daemonInstanceId":"d","rev":9,"origin":{"clientId":"gui-local","requestId":"c-1"},"op":"rename","desktops":[]}""");
        Assert.True(Assert.Single(sent.Items, s => s.Type == "desktop:changed").Payload.GetProperty("self").GetBoolean());
    }

    [Fact]
    public async Task TheFrontendsRequestId_TravelsAsTheDaemonsOrigin()
    {
        var (backend, local, _, _) = Make();
        DesktopOrigin.RequestId.Value = "corr-42";
        try { await backend.RenameAsync("d1", "x"); }
        finally { DesktopOrigin.RequestId.Value = null; }

        var rename = Assert.Single(local.Calls, c => c.Method == "desktop.rename").Args;
        Assert.Equal("corr-42", rename.GetProperty("originRequestId").GetString());
        Assert.Equal("x", rename.GetProperty("name").GetString());
    }

    [Fact]
    public async Task FocusAndSplitRequests_AreRelayed_ToTheFrontend()
    {
        var (backend, _, remote, sent) = Make();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        remote.Raise("desktop.focusRequested", """{"desktop":"fleet"}""");
        remote.Raise("desktop.splitRequested", """{"process":"proc-1","dir":"right"}""");

        Assert.Equal("fleet", Assert.Single(sent.Items, s => s.Type == "desktop:focusRequested").Payload.GetProperty("desktop").GetString());
        Assert.Equal("proc-1", Assert.Single(sent.Items, s => s.Type == "desktop:splitRequested").Payload.GetProperty("process").GetString());
    }

    [Fact]
    public async Task AForwardedFleetRequest_IsPerformedOnTheLocalDaemon_AsTheProcessItsHostProved()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        // A remote daemon cannot name the host, slip in a token, or force a release as the user.
        remote.Raise("fleet.forwardRequested", """{"forwardId":"f1","method":"fleet.lease","processId":"proc-7","processName":"claude","timeoutMs":30000,"params":{"target":"e2e-windows","reason":"e2e","onBehalfOf":{"host":"local","processId":"proc-1"},"callerToken":"t","force":"user"}}""");
        remote.Raise("fleet.forwardRequested", """{"forwardId":"f2","method":"desktop.shutdown","processId":"proc-7","params":{}}""");

        await Until(() => remote.Calls.Count(c => c.Method == "fleet.forwardResult") == 2);
        var lease = Assert.Single(local.Calls, c => c.Method == "fleet.lease").Args;
        Assert.Equal("e2e-windows", lease.GetProperty("target").GetString());
        Assert.True(lease.GetProperty("window").GetBoolean());
        var behalf = lease.GetProperty("onBehalfOf");
        Assert.Equal("proc-7", behalf.GetProperty("processId").GetString());
        Assert.Equal("claude", behalf.GetProperty("name").GetString());
        Assert.Equal(DaemonDesktopBackend.WindowHostKey("workspace://me@buildhost2:22"), behalf.GetProperty("host").GetString());
        Assert.NotEqual("local", behalf.GetProperty("host").GetString());
        Assert.False(lease.TryGetProperty("callerToken", out _));
        Assert.False(lease.TryGetProperty("force", out _));

        var answers = remote.Calls.Where(c => c.Method == "fleet.forwardResult").Select(c => c.Args).ToList();
        Assert.True(answers.Single(a => a.GetProperty("forwardId").GetString() == "f1").GetProperty("ok").GetBoolean());
        var refused = answers.Single(a => a.GetProperty("forwardId").GetString() == "f2");
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("bad-request", refused.GetProperty("reason").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.shutdown");
    }

    private const string HubHome = """{"owner":true,"declared":true,"decided":true,"hub":"basehub","aggregates":false}""";
    private const string AggregatorOnly = """{"owner":false,"declared":false,"decided":true,"hub":"basehub","aggregates":true}""";
    private const string BothPlanes = """{"owner":true,"declared":false,"decided":true,"hub":null,"aggregates":true}""";

    private static string Forward(string id, string method, string? plane, string pars = "{}")
    {
        var planeField = plane is null ? "" : "\"plane\":\"" + plane + "\",";
        return $$"""{"forwardId":"{{id}}","method":"{{method}}",{{planeField}}"processId":"proc-7","processName":"claude","timeoutMs":30000,"params":{{pars}}}""";
    }

    private static JsonElement ResultOf(FakeDaemon from, string forwardId) =>
        from.Calls.Where(c => c.Method == "fleet.forwardResult").Select(c => c.Args)
            .Single(a => a.GetProperty("forwardId").GetString() == forwardId);

    [Fact]
    public async Task AForwardedOveruseReply_FromTheHubThatHoldsTheLeases_IsPerformedOnTheAggregator_NotHandedBack()
    {
        // basehub owns the lease table (declared home) and does not aggregate; basebox's local daemon,
        // which raised the incident, aggregates. The hub's agent answers its over-use message.
        var (backend, local, remote, _) = Make();
        remote.FleetHomeJson = HubHome;
        local.FleetHomeJson = AggregatorOnly;
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        remote.Raise("fleet.forwardRequested", Forward("f1", "fleet.overuseReply", "allocation", """{"incident":"ou-1","action":"fix","note":"capping"}"""));
        await Until(() => remote.Calls.Any(c => c.Method == "fleet.forwardResult"));

        var answer = ResultOf(remote, "f1");
        Assert.True(answer.GetProperty("ok").GetBoolean(), answer.GetRawText());
        var reply = Assert.Single(local.Calls, c => c.Method == "fleet.overuseReply").Args;
        Assert.Equal("ou-1", reply.GetProperty("incident").GetString());
        Assert.Equal("fix", reply.GetProperty("action").GetString());
        Assert.Equal(DaemonDesktopBackend.WindowHostKey("workspace://me@basehub:22"), reply.GetProperty("onBehalfOf").GetProperty("host").GetString());
        Assert.DoesNotContain(remote.Calls, c => c.Method == "fleet.overuseReply");

        // The lease plane still goes to the hub: a lease the local daemon forwards is performed there.
        local.Raise("fleet.forwardRequested", Forward("f2", "fleet.lease", "lease", """{"target":"win-e2e"}"""));
        await Until(() => local.Calls.Any(c => c.Method == "fleet.forwardResult"));
        Assert.True(ResultOf(local, "f2").GetProperty("ok").GetBoolean());
        Assert.Single(remote.Calls, c => c.Method == "fleet.lease");
        Assert.DoesNotContain(local.Calls, c => c.Method == "fleet.lease");
    }

    /// <summary>A forwarded request that acts names the terminal that asks; one that only reads need not.</summary>
    [Fact]
    public async Task AForwardedRequestThatActs_NamesItsTerminal_AndReadingNeedsNone()
    {
        var (backend, local, remote, _) = Make();
        local.FleetHomeJson = BothPlanes;
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        string[] acting = ["fleet.overuseReply", "fleet.cancel", "fleet.prio", "fleet.startNow", "fleet.release", "fleet.unreserve"];
        foreach (var method in acting)
            remote.Raise("fleet.forwardRequested", $$$"""{"forwardId":"{{{method}}}","method":"{{{method}}}","timeoutMs":30000,"params":{"incident":"ou-1","action":"finishing"}}""");
        remote.Raise("fleet.forwardRequested", """{"forwardId":"read","method":"fleet.stats","plane":"allocation","timeoutMs":30000,"params":{}}""");
        await Until(() => remote.Calls.Count(c => c.Method == "fleet.forwardResult") == acting.Length + 1);

        foreach (var method in acting)
        {
            Assert.Equal("no-identity", ResultOf(remote, method).GetProperty("reason").GetString());
            Assert.DoesNotContain(local.Calls, c => c.Method == method);
        }
        Assert.True(ResultOf(remote, "read").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task OneDaemonOwningBothPlanes_PerformsEitherKindOfForward()
    {
        // No hub named: the window's local daemon owns the lease table and aggregates.
        var (backend, local, remote, _) = Make();
        local.FleetHomeJson = BothPlanes;
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        remote.Raise("fleet.forwardRequested", Forward("f1", "fleet.overuseReply", "allocation", """{"incident":"ou-1","action":"ack"}"""));
        remote.Raise("fleet.forwardRequested", Forward("f2", "fleet.lease", "lease", """{"target":"win-e2e"}"""));
        remote.Raise("fleet.forwardRequested", Forward("f3", "fleet.reserve", "allocation", """{"machine":"basebox","cores":4}"""));
        await Until(() => remote.Calls.Count(c => c.Method == "fleet.forwardResult") == 3);

        foreach (var id in new[] { "f1", "f2", "f3" }) Assert.True(ResultOf(remote, id).GetProperty("ok").GetBoolean(), id);
        Assert.Single(local.Calls, c => c.Method == "fleet.overuseReply");
        Assert.Single(local.Calls, c => c.Method == "fleet.lease");
        Assert.Single(local.Calls, c => c.Method == "fleet.reserve");
        Assert.DoesNotContain(remote.Calls, c => c.Method is "fleet.overuseReply" or "fleet.lease" or "fleet.reserve");
    }

    /// <summary>
    /// The owner granted a reservation that its terminal was never told of. It has no TTL, so the window gives it back. An
    /// answer that proves nothing (an older daemon says no more than ok) leaves it to the terminal.
    /// </summary>
    [Theory]
    [InlineData("told", false)]
    [InlineData("nobody waits", true)]
    [InlineData("the budget ran out", true)]
    [InlineData("the link dropped", true)]
    public async Task AGrantNobodyWasToldOf_IsGivenBackByTheWindow(string what, bool givenBack)
    {
        var (backend, local, remote, _) = Make();
        local.FleetHomeJson = BothPlanes;
        var granted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        local.Answers = ("fleet.reserve", granted.Task);
        if (what is "told" or "nobody waits")
            remote.Answers = ("fleet.forwardResult", Task.FromResult(what == "told" ? """{"settled":true}""" : """{"settled":false}"""));
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        var forward = Forward("f1", "fleet.reserve", "allocation", """{"machine":"basebox","cores":4}""");
        remote.Raise("fleet.forwardRequested", what == "the budget ran out" ? forward.Replace("30000", "50") : forward);
        await Until(() => local.Calls.Any(c => c.Method == "fleet.reserve"));
        if (what == "the budget ran out")
        {
            await Until(() => remote.Calls.Any(c => c.Method == "fleet.forwardResult"));
            Assert.Equal("timeout", ResultOf(remote, "f1").GetProperty("reason").GetString());
        }
        if (what == "the link dropped") remote.Drop();
        granted.SetResult("""{"allocation":{"id":"fa-1"}}""");

        if (givenBack)
        {
            await Until(() => local.Calls.Any(c => c.Method == "fleet.unreserve"));
            var back = Assert.Single(local.Calls, c => c.Method == "fleet.unreserve").Args;
            Assert.Equal("fa-1", back.GetProperty("allocationId").GetString());
            Assert.Equal("proc-7", back.GetProperty("onBehalfOf").GetProperty("processId").GetString());
            Assert.True(back.GetProperty("window").GetBoolean());
            return;
        }
        await Until(() => remote.Calls.Any(c => c.Method == "fleet.forwardResult"));
        // A second forward goes through after it, so a give-back would have been seen by now.
        remote.Raise("fleet.forwardRequested", Forward("f2", "fleet.overuseReply", "allocation", """{"incident":"ou-1","action":"ack"}"""));
        await Until(() => remote.Calls.Count(c => c.Method == "fleet.forwardResult") == 2);
        Assert.DoesNotContain(local.Calls, c => c.Method == "fleet.unreserve");
    }

    [Fact]
    public async Task AnAllocationForward_WithNoAggregatorBesideItsSender_IsUnreachable_AndAnUnknownPlaneIsRefused()
    {
        // Only the sender says it aggregates: the window does not hand it back, and guesses no other daemon.
        var (backend, local, remote, _) = Make();
        remote.FleetHomeJson = """{"owner":true,"declared":true,"decided":true,"aggregates":true}""";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        remote.Raise("fleet.forwardRequested", Forward("f1", "fleet.overuseReply", "allocation", """{"incident":"ou-1","action":"ack"}"""));
        remote.Raise("fleet.forwardRequested", Forward("f2", "fleet.overuseReply", "everything"));
        await Until(() => remote.Calls.Count(c => c.Method == "fleet.forwardResult") == 2);

        Assert.Equal("unreachable", ResultOf(remote, "f1").GetProperty("reason").GetString());
        Assert.Equal("bad-request", ResultOf(remote, "f2").GetProperty("reason").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "fleet.overuseReply");
        Assert.DoesNotContain(remote.Calls, c => c.Method == "fleet.overuseReply");
    }

    [Fact]
    public async Task TheLocalDaemonsFleetEvents_TellThePageToAskAgain()
    {
        var (backend, local, remote, sent) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        await Until(() => local.Calls.Any(c => c.Method == "events.subscribe"
            && c.Args.GetProperty("subscriptionId").GetString() == DaemonDesktopBackend.FleetSubscriptionId));
        await Until(() => remote.Calls.Any(c => c.Method == "events.subscribe"));
        Assert.DoesNotContain(remote.Calls, c => c.Method == "events.subscribe"
            && c.Args.GetProperty("subscriptionId").GetString() == DaemonDesktopBackend.FleetSubscriptionId);

        await Until(() => sent.Items.Any(i => i.Type == "fleet:changed")); // the catch-up after subscribing
        var before = sent.Items.Count(i => i.Type == "fleet:changed");
        await Task.Delay(300);
        local.Raise("events.event", "{\"subscriptionId\":\"" + DaemonDesktopBackend.FleetSubscriptionId + "\",\"event\":{\"type\":\"fleet.leased\"}}");
        await Until(() => sent.Items.Count(i => i.Type == "fleet:changed") > before);
    }

    [Fact]
    public async Task AForwardedDock_IsPerformedOnTheHostThatOwnsTheDesktop()
    {
        var (backend, local, remote, _) = Make();
        // This computer's daemon owns the desktop; the terminal on it runs on buildhost2 as proc-9.
        local.DesktopsJson = $"[{Desktop("main", processId: "tile-1", daemonProcessId: "proc-9")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("desktop.forwardRequested", """{"forwardId":"f1","method":"desktop.setPlacement","process":"proc-9","params":{"placement":"drawer"}}""");

        await Until(() => remote.Calls.Any(c => c.Method == "desktop.forwardResult"));
        var placement = Assert.Single(local.Calls, c => c.Method == "desktop.setPlacement").Args;
        Assert.Equal("tile-1", placement.GetProperty("processId").GetString());
        Assert.Equal("drawer", placement.GetProperty("placement").GetString());
        var answer = remote.Calls.Single(c => c.Method == "desktop.forwardResult").Args;
        Assert.Equal("f1", answer.GetProperty("forwardId").GetString());
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Contains(Environment.MachineName, answer.GetProperty("owner").GetString());
    }

    /// <summary>
    /// A host's daemon may have only its own desktop shut down through this window, and gets the records
    /// that are still running back when it could not be finished.
    /// </summary>
    [Fact]
    public async Task AForwardedShutdown_RunsTheWindowsOwn_OnlyForADesktopOfTheHostThatAsked()
    {
        var (backend, local, remote, _) = Make();
        local.DesktopsJson = $"[{Desktop("mine")}]";
        remote.DesktopsJson = $"[{Desktop("theirs")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        var asked = new List<(string Id, string? Host)>();
        backend.ShutdownForwarded = (id, host) =>
        {
            asked.Add((id, host));
            return Task.FromResult<(bool, string?, object?)>((false, "work-running", new { failures = new[] { new { id = "p" } } }));
        };

        remote.Raise("desktop.forwardRequested", """{"forwardId":"f1","method":"desktop.shutdown","desktop":"theirs"}""");
        remote.Raise("desktop.forwardRequested", """{"forwardId":"f2","method":"desktop.shutdown","desktop":"mine"}""");
        await Until(() => remote.Calls.Count(c => c.Method == "desktop.forwardResult") == 2);

        Assert.Equal([("theirs", "workspace://me@buildhost2:22")], asked);
        var answers = remote.Calls.Where(c => c.Method == "desktop.forwardResult")
            .ToDictionary(c => c.Args.GetProperty("forwardId").GetString()!, c => c.Args);
        Assert.Equal("work-running", answers["f1"].GetProperty("reason").GetString());
        Assert.Equal("p", answers["f1"].GetProperty("result").GetProperty("failures")[0].GetProperty("id").GetString());
        Assert.Equal("not-found", answers["f2"].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AForwardNamingNothingKnown_IsAnsweredNotFound_AndAnAmbiguousNameAmbiguous()
    {
        var (backend, local, remote, _) = Make();
        local.DesktopsJson = $"[{Desktop("aaaa-1")},{Desktop("aaaa-2", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("desktop.forwardRequested", """{"forwardId":"f1","method":"desktop.rename","desktop":"nope","params":{"name":"x"}}""");
        remote.Raise("desktop.forwardRequested", """{"forwardId":"f2","method":"desktop.rename","desktop":"aaaa","params":{"name":"x"}}""");
        await Until(() => remote.Calls.Count(c => c.Method == "desktop.forwardResult") == 2);

        var answers = remote.Calls.Where(c => c.Method == "desktop.forwardResult")
            .ToDictionary(c => c.Args.GetProperty("forwardId").GetString()!, c => c.Args);
        Assert.Equal("not-found", answers["f1"].GetProperty("reason").GetString());
        Assert.Equal("ambiguous", answers["f2"].GetProperty("reason").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.rename");
    }

    [Fact]
    public async Task AMoveBetweenDesktopsOfDifferentOwners_AddsOnTheNewOwnerBeforeForgettingOnTheOld()
    {
        var (backend, local, remote, _) = Make();
        local.DesktopsJson = $"[{Desktop("here", "p1", "proc-1")}]";
        remote.DesktopsJson = $"[{Desktop("there", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        await backend.MoveProcessAsync("p1", "there");

        var add = Assert.Single(remote.Calls, c => c.Method == "desktop.addProcess").Args;
        Assert.Equal("p1", add.GetProperty("process").GetProperty("id").GetString());
        Assert.Equal("proc-1", add.GetProperty("process").GetProperty("daemonProcessId").GetString());
        Assert.Contains(local.Calls, c => c.Method == "desktop.removeProcess");
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.moveProcess");
    }

    /// <summary>
    /// A cross-host move carries the session work the process runs (an inline PTY, a claude chat)
    /// to the new owner — recorded there BEFORE it is forgotten on the old one — and leaves the
    /// old desktop's bindings (a widget panel) alone. Left behind, a shutdown of the old desktop
    /// stopped work that was now on screen on the other host's desktop. Both the explicit move and
    /// the frontend's re-add (desktop:addProcess onto the other host) take this path.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveBetweenOwners_CarriesTheProcessesSessionAttachments(bool viaReAdd)
    {
        var (backend, local, remote, _) = Make();
        var here = Desktop("here", "p1", "proc-1").TrimEnd('}') + """
            ,"attachments":[
              {"id":"pty-1","kind":"pty","ownerProcessId":"p1","command":"vim"},
              {"id":"claude-1","kind":"claude","ownerProcessId":"p1","command":"claude","payload":"{\"launchCwd\":\"/w\"}"},
              {"id":"widget-1","kind":"widget","ownerProcessId":"p1"},
              {"id":"other-1","kind":"pty","ownerProcessId":"p9","command":"top"}]}
            """;
        local.DesktopsJson = $"[{here}]";
        remote.DesktopsJson = $"[{Desktop("there", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        if (viaReAdd)
            await backend.AddProcessAsync("there", new BeagleTerm.Store.DesktopProcess
            {
                Id = "p1", DesktopId = "there", Name = "shell", Type = "pty", DaemonProcessId = "proc-1",
            });
        else
            await backend.MoveProcessAsync("p1", "there");

        var recorded = remote.Calls.Where(c => c.Method == "desktop.recordAttachment").Select(c => c.Args).ToList();
        Assert.Equal(new[] { "pty-1", "claude-1" }, recorded.Select(a => a.GetProperty("id").GetString()));
        Assert.All(recorded, a => Assert.Equal("there", a.GetProperty("desktopId").GetString()));
        Assert.Equal("/w", recorded[1].GetProperty("payload").GetProperty("launchCwd").GetString());

        var forgotten = local.Calls.Where(c => c.Method == "desktop.forgetAttachment")
            .Select(c => c.Args.GetProperty("id").GetString()).ToList();
        Assert.Equal(new[] { "pty-1", "claude-1" }, forgotten);
        Assert.Contains(local.Calls, c => c.Method == "desktop.removeProcess");
        // Not the user closing it: the old host keeps what it recorded of a terminal it still runs or lost.
        Assert.All(local.Calls.Where(c => c.Method is "desktop.removeProcess" or "desktop.forgetAttachment"),
            c => Assert.Equal("moved", c.Args.GetProperty("reason").GetString()));
    }

    /// <summary>A console's shells stay on their desktop: between two owners neither daemon sees both rows, so this refuses.</summary>
    [Theory]
    [InlineData("cli", false)]
    [InlineData("cli", true)]
    [InlineData("machine-shell", false)]
    public async Task AShellOfAConsole_IsNotMovedToAnotherOwnersDesktop(string role, bool viaReAdd)
    {
        var (backend, local, remote, _) = Make();
        var here = Desktop("here", "p1", "proc-1").Replace("\"id\":\"p1\"", $"\"id\":\"p1\",\"role\":\"{role}\"");
        Assert.Contains(role, here);
        local.DesktopsJson = $"[{here}]";
        remote.DesktopsJson = $"[{Desktop("there", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        await Assert.ThrowsAsync<DesktopHostException>(() => viaReAdd
            ? backend.AddProcessAsync("there", new BeagleTerm.Store.DesktopProcess { Id = "p1", DesktopId = "there", Name = "shell", Type = "powershell" })
            : backend.MoveProcessAsync("p1", "there"));

        Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.addProcess");
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.removeProcess");
    }

    [Fact]
    public async Task AMoveWithinOneOwner_IsOneMoveProcessCall()
    {
        var (backend, local, _, _) = Make();
        local.DesktopsJson = $"[{Desktop("a", "p1")},{Desktop("b", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);

        await backend.MoveProcessAsync("p1", "b");

        Assert.Single(local.Calls, c => c.Method == "desktop.moveProcess");
        Assert.DoesNotContain(local.Calls, c => c.Method is "desktop.addProcess" or "desktop.removeProcess");
    }

    [Fact]
    public async Task TheDirectory_ToldToEachDaemon_ListsOnlyTheOtherHostsDesktops()
    {
        var (backend, local, remote, _) = Make();
        local.DesktopsJson = $"[{Desktop("here")}]";
        remote.DesktopsJson = $"[{Desktop("there", "p2", "proc-2")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        var toRemote = backend.DirectoryFor("workspace://me@buildhost2:22");
        var json = JsonSerializer.SerializeToElement(toRemote);
        var entry = Assert.Single(json.EnumerateArray());
        Assert.Equal("here", entry.GetProperty("id").GetString());
        Assert.Contains(Environment.MachineName, entry.GetProperty("owner").GetString());

        await Until(() => remote.Calls.Any(c => c.Method == "desktop.directory"));
    }

    [Fact]
    public async Task Dispose_DropsEveryBridgeSubscription()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        Assert.Equal(1, local.Subscribers);

        backend.Dispose();

        Assert.Equal(0, local.Subscribers);
        Assert.Equal(0, remote.Subscribers);
    }

    // -- window.call ------------------------------------------------------------------------------

    private sealed class PageTransport : BeagleTerm.App.IMessageTransport
    {
        private readonly object _gate = new();
        private readonly List<JsonElement> _sent = [];
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) { lock (_gate) _sent.Add(J(message)); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public List<JsonElement> Sent { get { lock (_gate) return [.. _sent]; } }
        public JsonElement? Find(string type) =>
            Sent.Where(m => m.GetProperty("type").GetString() == type).Select(m => (JsonElement?)m.GetProperty("payload")).FirstOrDefault();
    }

    private static (DaemonDesktopBackend Backend, FakeDaemon Remote, PageTransport Page, BeagleTerm.App.WindowHub Hub) MakeWithWindow()
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote");
        var page = new PageTransport();
        var hub = new BeagleTerm.App.WindowHub(new MessageSender(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var backend = new DaemonDesktopBackend(
            (host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }, windows: hub);
        return (backend, remote, page, hub);
    }

    [Fact]
    public async Task ADaemonsWindowCall_ReachesThePage_WithItsHost_AndIsAnsweredOnTheSameBridge()
    {
        var (backend, remote, page, hub) = MakeWithWindow();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("window.callRequested", """{"callId":"c1","domain":"editor","cmd":"open","args":{"path":"/srv/app/main.go"},"callerProcessId":"proc-7","timeoutMs":30000}""");
        await Until(() => page.Find("window:call") is not null);
        var cmd = page.Find("window:call")!.Value;
        // The page keys terminals by connection key, not by the owner URI the bridge is keyed by.
        Assert.Equal("me@buildhost2:22", cmd.GetProperty("host").GetString());
        Assert.Equal("editor", cmd.GetProperty("domain").GetString());
        Assert.Equal("open", cmd.GetProperty("cmd").GetString());
        Assert.Equal("proc-7", cmd.GetProperty("callerProcessId").GetString());
        Assert.Equal("/srv/app/main.go", cmd.GetProperty("args").GetProperty("path").GetString());
        Assert.Null(page.Find("window:command")); // the older, unrelated message is left alone

        hub.Complete(J($$$"""{"correlationId":"{{{cmd.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"id":"ed-1"}}"""));
        await Until(() => remote.Calls.Any(c => c.Method == "window.callResult"));
        var answer = remote.Calls.Single(c => c.Method == "window.callResult").Args;
        Assert.Equal("c1", answer.GetProperty("callId").GetString());
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("ed-1", answer.GetProperty("result").GetProperty("id").GetString());
    }

    [Fact]
    public async Task APagesRefusal_GoesBackAsAFixedReason_NeverItsOwnWords()
    {
        var (backend, remote, page, hub) = MakeWithWindow();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("window.callRequested", """{"callId":"c1","domain":"editor","cmd":"close","args":{"id":"ed-1"},"callerProcessId":null}""");
        remote.Raise("window.callRequested", """{"callId":"c2","domain":"editor","cmd":"close","args":{"id":"ed-2"},"callerProcessId":null}""");
        await Until(() => page.Sent.Count(m => m.GetProperty("type").GetString() == "window:call") == 2);
        var calls = page.Sent.Where(m => m.GetProperty("type").GetString() == "window:call").Select(m => m.GetProperty("payload")).ToList();
        string IdFor(string editor) => calls.Single(c => c.GetProperty("args").GetProperty("id").GetString() == editor).GetProperty("correlationId").GetString()!;

        hub.Complete(J($$"""{"correlationId":"{{IdFor("ed-1")}}","ok":false,"reason":"dirty","detail":"/home/me/secret.txt"}"""));
        hub.Complete(J($$"""{"correlationId":"{{IdFor("ed-2")}}","ok":false,"reason":"exploded at C:/Users/me","detail":"stack"}"""));
        await Until(() => remote.Calls.Count(c => c.Method == "window.callResult") == 2);
        var answers = remote.Calls.Where(c => c.Method == "window.callResult").ToDictionary(c => c.Args.GetProperty("callId").GetString()!, c => c.Args);

        Assert.Equal("dirty", answers["c1"].GetProperty("reason").GetString());
        Assert.Equal("failed", answers["c2"].GetProperty("reason").GetString());
        Assert.DoesNotContain("secret", answers["c1"].GetRawText());
        Assert.DoesNotContain("Users", answers["c2"].GetRawText());
        Assert.DoesNotContain("stack", answers["c2"].GetRawText());
    }

    [Fact]
    public async Task ABrowserWindowCall_TakesTheBrowserPanelPath()
    {
        var (backend, remote, page, hub) = MakeWithWindow();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("window.callRequested", """{"callId":"b1","domain":"browser","cmd":"click","args":{"panelId":"p1","selector":"#go"},"callerProcessId":null}""");
        await Until(() => page.Find("browser:command") is not null);
        var cmd = page.Find("browser:command")!.Value;
        Assert.Equal("click", cmd.GetProperty("cmd").GetString());
        Assert.Equal("p1", cmd.GetProperty("panelId").GetString());
        Assert.Equal("#go", cmd.GetProperty("args").GetProperty("selector").GetString());

        hub.Complete(J($$$"""{"correlationId":"{{{cmd.GetProperty("correlationId").GetString()}}}","ok":true,"result":{"clicked":true}}"""));
        await Until(() => remote.Calls.Any(c => c.Method == "window.callResult"));
        var answer = remote.Calls.Single(c => c.Method == "window.callResult").Args;
        Assert.True(answer.GetProperty("result").GetProperty("clicked").GetBoolean());
    }

    [Fact]
    public async Task ABrowserWindowCall_CarriesTheProvenCaller_SoThePageOpensBesideItAndForwardsItsPort()
    {
        var (backend, remote, page, _) = MakeWithWindow();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");

        remote.Raise("window.callRequested", """{"callId":"b2","domain":"browser","cmd":"open","args":{"url":"http://localhost:5173/","reuse":true},"callerProcessId":"proc-7"}""");
        await Until(() => page.Find("browser:command") is not null);
        var cmd = page.Find("browser:command")!.Value;
        Assert.Equal("open", cmd.GetProperty("cmd").GetString());
        Assert.Equal("proc-7", cmd.GetProperty("callerProcessId").GetString());
        Assert.True(cmd.GetProperty("args").GetProperty("reuse").GetBoolean());
    }

    [Fact]
    public async Task AWindowCall_WithNoPage_IsAnsweredNoWindow()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync("workspace://me@buildhost2:22");
        remote.Raise("window.callRequested", """{"callId":"c9","domain":"viewer","cmd":"list","args":null,"callerProcessId":null}""");
        await Until(() => remote.Calls.Any(c => c.Method == "window.callResult"));
        Assert.Equal("no-window", remote.Calls.Single(c => c.Method == "window.callResult").Args.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ThisComputersDaemon_ReadsAHostOverTheConnectionTheWindowHolds()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        local.Raise("fleet.forwardRequested", Forward("h1", "fleet.hostRead", "host", """{"uri":"workspace://me@basehub","what":"queue"}"""));
        await Until(() => local.Calls.Any(c => c.Method == "fleet.forwardResult"));
        Assert.True(ResultOf(local, "h1").GetProperty("ok").GetBoolean());
        var read = Assert.Single(remote.Calls, c => c.Method == "fleet.hostRead").Args;
        Assert.Equal("queue", read.GetProperty("what").GetString());
        Assert.True(read.GetProperty("window").GetBoolean());
        Assert.DoesNotContain(local.Calls, c => c.Method == "fleet.hostRead");
    }

    [Fact]
    public async Task AProcRead_CarriesItsPidsToTheHost()
    {
        var (backend, local, remote, _) = Make();
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        local.Raise("fleet.forwardRequested", Forward("h1", "fleet.hostRead", "host", """{"uri":"workspace://me@basehub","what":"proc","pids":[4321,4300]}"""));
        await Until(() => local.Calls.Any(c => c.Method == "fleet.forwardResult"));
        var read = Assert.Single(remote.Calls, c => c.Method == "fleet.hostRead").Args;
        Assert.Equal("proc", read.GetProperty("what").GetString());
        Assert.Equal([4321, 4300], read.GetProperty("pids").EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public async Task AHostDaemonThatDoesNotAnswerARead_IsReportedAsATimeout_SoTheAskerPauses()
    {
        var (backend, local, remote, _) = Make();
        backend.FleetHostReadBudget = TimeSpan.FromMilliseconds(100);
        remote.HangsOn = "fleet.hostRead";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        local.Raise("fleet.forwardRequested", Forward("h1", "fleet.hostRead", "host", """{"uri":"workspace://me@basehub","what":"queue"}"""));
        await Until(() => local.Calls.Any(c => c.Method == "fleet.forwardResult"));
        var answer = ResultOf(local, "h1");
        Assert.False(answer.GetProperty("ok").GetBoolean());
        // Not "unreachable": the asker pauses only on a timeout, and would otherwise wait the whole budget on every poll.
        Assert.Equal("timeout", answer.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AHostTheWindowIsNotConnectedTo_IsNotConnectedForARead_AndAnotherHostsDaemonIsToldNothing()
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote");
        var reached = new List<string?>();
        var backend = new DaemonDesktopBackend((host, _) =>
        {
            lock (reached) reached.Add(host);
            return Task.FromResult<ISessionBridge>(host is null ? local : remote);
        }, notify: (_, _) => { });
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@basehub:22");

        local.Raise("fleet.forwardRequested", Forward("h1", "fleet.hostRead", "host", """{"uri":"workspace://me@otherhost","what":"queue"}"""));
        local.Raise("fleet.forwardRequested", Forward("h2", "desktop.shutdown", "host", """{"uri":"workspace://me@basehub","what":"queue"}"""));
        remote.Raise("fleet.forwardRequested", Forward("h3", "fleet.hostRead", "host", """{"uri":"workspace://me@basehub","what":"queue"}"""));
        await Until(() => local.Calls.Count(c => c.Method == "fleet.forwardResult") == 2 && remote.Calls.Any(c => c.Method == "fleet.forwardResult"));

        Assert.Equal("unreachable", ResultOf(local, "h1").GetProperty("reason").GetString());
        Assert.False(ResultOf(local, "h2").GetProperty("ok").GetBoolean());
        Assert.Equal("unreachable", ResultOf(remote, "h3").GetProperty("reason").GetString());
        Assert.DoesNotContain(remote.Calls.Concat(local.Calls), c => c.Method is "fleet.hostRead" or "desktop.shutdown");
        lock (reached) Assert.DoesNotContain(reached, h => h?.Contains("otherhost") == true);
    }

    [Theory]
    [InlineData("workspace://me@203.0.113.7:2222", "me@203.0.113.7:2222")]
    [InlineData("workspace://me@203.0.113.7", "me@203.0.113.7:22")]
    [InlineData("wsl://Ubuntu", "Ubuntu")]
    [InlineData(null, null)]
    [InlineData("local", "local")]
    public void AWindowCallsHost_IsTheConnectionKeyTerminalsAreKeyedBy(string? host, string? expected)
        => Assert.Equal(expected, DaemonDesktopBackend.WindowHostKey(host));
}
