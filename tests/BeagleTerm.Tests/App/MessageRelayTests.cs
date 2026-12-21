using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's half of the mailbox across hosts (DaemonDesktopBackend.Messages, MessageHosts): a host name
/// finds exactly one bridge or none, a send is relayed to the named host as the sender the asking daemon proved
/// with the host it ARRIVED on, and a refusal comes back as a fixed word.
/// </summary>
public sealed class MessageRelayTests
{
    private const string Buildhost3 = "workspace://me@buildhost3:22";

    // ---- MessageHosts -------------------------------------------------------------------------

    [Theory]
    [InlineData("buildhost3", Buildhost3)]
    [InlineData("me@buildhost3:22", Buildhost3)]
    [InlineData("BUILDHOST3", Buildhost3)]
    [InlineData(Buildhost3, Buildhost3)]
    [InlineData("local", null)]
    [InlineData("basehub", null)]
    public void AHostName_FindsItsBridge(string reference, string? expected)
    {
        var (match, host) = MessageHosts.Resolve([null, Buildhost3], reference, "basehub");
        Assert.Equal(MessageHosts.Match.One, match);
        Assert.Equal(expected, host);
    }

    [Theory]
    [InlineData("me@buildhost3:22", "buildhost3")]
    [InlineData("buildhost3:2200", "buildhost3")]
    [InlineData("Ubuntu-24.04", "Ubuntu-24.04")]
    [InlineData("me@[::1]:22", "::1")]
    public void AShortName_IsTheConnectionKeysHost_NeverAnSshConfigResolution(string key, string expected)
    {
        Assert.Equal(expected, MessageHosts.ShortName(key));
    }

    [Fact]
    public void AnUnknownName_FindsNothing()
    {
        Assert.Equal(MessageHosts.Match.None, MessageHosts.Resolve([null, Buildhost3], "build9", "basehub").Match);
    }

    [Fact]
    public void AShortNameTwoHostsShare_IsAmbiguous_ButTheirKeysAreNot()
    {
        var twin = "workspace://ops@buildhost3:2200";
        Assert.Equal(MessageHosts.Match.Many, MessageHosts.Resolve([null, Buildhost3, twin], "buildhost3", "basehub").Match);
        Assert.Equal((MessageHosts.Match.One, twin), MessageHosts.Resolve([null, Buildhost3, twin], "ops@buildhost3:2200", "basehub"));
    }

    [Fact]
    public void AMachineNameARemoteHostAlsoAnswersTo_IsAmbiguous_NotThisComputer()
    {
        Assert.Equal(MessageHosts.Match.Many, MessageHosts.Resolve([null, Buildhost3], "buildhost3", "buildhost3").Match);
        Assert.Equal((MessageHosts.Match.One, (string?)null), MessageHosts.Resolve([null, Buildhost3], "local", "buildhost3"));
        Assert.Equal((MessageHosts.Match.One, Buildhost3), MessageHosts.Resolve([null, Buildhost3], "me@buildhost3:22", "buildhost3"));
    }

    [Fact]
    public void ASender_IsLabelledByItsConnectionKey_OrThisComputersName()
    {
        Assert.Equal("me@buildhost3:22", MessageHosts.Label(Buildhost3, "basehub"));
        Assert.Equal("basehub", MessageHosts.Label(null, "basehub"));
        Assert.Equal("basehub", MessageHosts.Label("local", "basehub"));
    }

    // ---- the relay ----------------------------------------------------------------------------

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class FakeDaemon(string clientId, Func<string, JsonElement, JsonRpcResponse?>? answer = null) : ISessionBridge
    {
        private readonly object _gate = new();
        private readonly List<(string Method, JsonElement Args)> _calls = [];
        public string Host => "fake";
        public string? ClientId => clientId;
        private EventHandler<WorkspaceNotificationEventArgs>? _notification;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived
        {
            add => _notification += value;
            remove => _notification -= value;
        }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public List<(string Method, JsonElement Args)> Calls { get { lock (_gate) return [.. _calls]; } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var args = JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            lock (_gate) _calls.Add((method, args));
            if (answer?.Invoke(method, args) is { } custom) return Task.FromResult(custom);
            var result = method switch
            {
                "desktop.list" => J("""{"daemonInstanceId":"d","rev":0,"desktops":[]}"""),
                "desktop.subscribe" => J("""{"daemonInstanceId":"d","rev":1}"""),
                "msg.directory" => J("""{"processes":[{"processId":"p7","address":"%3","agent":"claude"}]}"""),
                _ => J("""{"ok":true}"""),
            };
            return Task.FromResult(new JsonRpcResponse(1, result, null));
        }

        public void Raise(string method, string json) =>
            _notification?.Invoke(this, new WorkspaceNotificationEventArgs(method, J(json)));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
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

    private static JsonElement ForwardResult(FakeDaemon d) => d.Calls.Single(c => c.Method == "msg.forwardResult").Args;

    /// <summary>The window's courier: its desktop backend is disposed once no message is being carried.</summary>
    [Fact]
    public async Task TheWindowsBackendIsDisposed_OnceNothingIsBeingCarried()
    {
        using var go = new ManualResetEventSlim();
        var local = new FakeDaemon("gui-local", (m, _) => { if (m == "delivery.courier") go.Wait(TestTimeouts.Hang); return null; });
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { }) { MachineName = "basehub" };
        try
        {
            await backend.GetLayoutAsync(null);
            await Until(() => local.Calls.Any(c => c.Method == "delivery.courier"));

            var closing = backend.DisposeAsync().AsTask();
            await Task.WhenAny(closing, Task.Delay(200));
            Assert.False(closing.IsCompleted, "the backend was disposed with a pass still running");
            go.Set();
            await closing.WaitAsync(TestTimeouts.Hang);
        }
        finally { go.Set(); }
    }

    [Fact]
    public async Task ASend_IsRelayedToTheNamedHost_AsTheProvenSender_FromTheHostItArrivedOn()
    {
        var relayed = J("""{"messageId":"m40","thread":"m40","results":[{"address":"%3","delivered":true,"mode":"mailbox","status":"queued"}]}""");
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote", (m, _) => m == "msg.relay" ? new JsonRpcResponse(1, relayed, null) : null);
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync(Buildhost3);

        // This computer's daemon asks: its claim "host" in from is ignored; the host is the bridge it came on.
        local.Raise("msg.forwardRequested", """{"forwardId":"f1","op":"send","host":"buildhost3","params":{"to":"agnt-34","text":"hi","thread":"t1","label":"lead"},"from":{"address":"%1","processId":"p1","name":"lead","verified":true,"host":"forged"}}""");
        await Until(() => local.Calls.Any(c => c.Method == "msg.forwardResult"));

        var relay = Assert.Single(remote.Calls, c => c.Method == "msg.relay").Args;
        Assert.Equal("agnt-34", relay.GetProperty("to").GetString());
        Assert.Equal("t1", relay.GetProperty("thread").GetString());
        Assert.Equal("basehub", relay.GetProperty("from").GetProperty("host").GetString());
        Assert.Equal("%1", relay.GetProperty("from").GetProperty("address").GetString());
        Assert.True(relay.GetProperty("from").GetProperty("verified").GetBoolean());
        Assert.True(relay.GetProperty("window").GetBoolean());

        var answer = ForwardResult(local);
        Assert.Equal("f1", answer.GetProperty("forwardId").GetString());
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("me@buildhost3:22", answer.GetProperty("result").GetProperty("host").GetString());
        Assert.Equal("m40", answer.GetProperty("result").GetProperty("messageId").GetString());
    }

    [Fact]
    public async Task AnUnknownHost_IsAnsweredNoHost_AndNothingIsRelayed()
    {
        var local = new FakeDaemon("gui-local");
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(local), notify: (_, _) => { }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        local.Raise("msg.forwardRequested", """{"forwardId":"f2","op":"send","host":"build9","params":{"to":"%3","text":"x"},"from":{"address":"%1","verified":true}}""");
        await Until(() => local.Calls.Any(c => c.Method == "msg.forwardResult"));
        var answer = ForwardResult(local);
        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("no-host", answer.GetProperty("reason").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method == "msg.relay");
    }

    [Fact]
    public async Task ATargetsRefusal_ComesBackAsItsWord_OrRefused()
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote", (m, _) => m == "msg.relay"
            ? new JsonRpcResponse(1, null, new JsonRpcError(-32602, "Recipient name is ambiguous",
                J("""{"reason":"ambiguous","candidates":["%3","%4"]}""")))
            : null);
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync(Buildhost3);
        local.Raise("msg.forwardRequested", """{"forwardId":"f3","op":"send","host":"buildhost3","params":{"to":"claude","text":"x"},"from":{"address":"%1","verified":true}}""");
        await Until(() => local.Calls.Any(c => c.Method == "msg.forwardResult"));
        var answer = ForwardResult(local);
        Assert.Equal("ambiguous", answer.GetProperty("reason").GetString());
        Assert.Equal("%3, %4", answer.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task TheDirectory_ListsEveryHost_MarkingTheOneThatAsked()
    {
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote");
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync(Buildhost3);
        remote.Raise("msg.forwardRequested", """{"forwardId":"f4","op":"directory"}""");
        await Until(() => remote.Calls.Any(c => c.Method == "msg.forwardResult"));
        var hosts = ForwardResult(remote).GetProperty("result").GetProperty("hosts").EnumerateArray().ToList();
        Assert.Equal(2, hosts.Count);
        var far = hosts.Single(h => h.GetProperty("host").GetString() == "me@buildhost3:22");
        Assert.True(far.GetProperty("self").GetBoolean());
        Assert.Equal("buildhost3", far.GetProperty("label").GetString());
        var here = hosts.Single(h => h.GetProperty("host").GetString() == "basehub");
        Assert.False(here.GetProperty("self").GetBoolean());
        Assert.Equal("claude", here.GetProperty("processes")[0].GetProperty("agent").GetString());
    }

    /// <summary>
    /// One SSH host under two spellings (with and without its port): the connection manager answers both with one bridge. It is one host
    /// in the directory and its address is not ambiguous, and what its daemon asks of the window is done once.
    /// </summary>
    [Fact]
    public async Task AHostReachedByTwoSpellings_IsOneHost_AndIsServedOnce()
    {
        const string spelled = "workspace://me@buildhost3", withPort = "workspace://me@buildhost3:22";
        var status = J("""{"messages":[{"id":"m1","state":"read"}]}""");
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote", (m, _) => m == "msg.status" ? new JsonRpcResponse(1, status, null) : null);
        var told = new System.Collections.Concurrent.ConcurrentQueue<(string Type, string? Host)>();
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (type, args) => told.Enqueue((type, JsonSerializer.SerializeToElement(args).TryGetProperty("host", out var h) ? h.GetString() : null))) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync(spelled);
        await backend.GetLayoutAsync(withPort);

        remote.Raise("msg.forwardRequested", """{"forwardId":"f5","op":"directory"}""");
        await Until(() => remote.Calls.Any(c => c.Method == "msg.forwardResult"));
        var hosts = ForwardResult(remote).GetProperty("result").GetProperty("hosts").EnumerateArray().ToList();
        Assert.Equal(["basehub", "me@buildhost3:22"], hosts.Select(h => h.GetProperty("host").GetString()).Order(StringComparer.Ordinal));
        Assert.True(hosts.Single(h => h.GetProperty("host").GetString() == "me@buildhost3:22").GetProperty("self").GetBoolean());

        local.Raise("msg.forwardRequested", """{"forwardId":"f6","op":"status","host":"me@buildhost3:22","params":{"ids":["m1"]}}""");
        await Until(() => local.Calls.Any(c => c.Method == "msg.forwardResult"));
        var answer = ForwardResult(local);
        Assert.True(answer.GetProperty("ok").GetBoolean(), answer.GetRawText());

        // One subscription, and a split typed there once opens one pane; a change is told under both names, as the page knows the host by either.
        Assert.Single(remote.Calls, c => c.Method == "desktop.subscribe");
        remote.Raise("desktop.splitRequested", "{}");
        Assert.Equal(1, told.Count(t => t.Type == "desktop:splitRequested"));
        remote.Raise("desktop.changed", """{"daemonInstanceId":"d","rev":2,"op":"rename","desktops":[]}""");
        Assert.Equal([spelled, withPort], told.Where(t => t.Type == "desktop:changed").Select(t => t.Host));
        Assert.Equal([spelled, withPort], told.Where(t => t.Type == "desktop:subscribed" && t.Host is not null).Select(t => t.Host));
    }

    /// <summary>The name that subscribed leads elsewhere now (its profile was changed): the other still uses the connection, which stays subscribed.</summary>
    [Fact]
    public async Task WhenOneOfTwoSpellingsGoesAway_TheHostStaysSubscribedForTheOther()
    {
        const string spelled = "workspace://me@buildhost3", withPort = "workspace://me@buildhost3:22";
        var (local, remote, other) = (new FakeDaemon("gui-local"), new FakeDaemon("gui-remote"), new FakeDaemon("gui-other"));
        var moved = false;
        var splits = 0;
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : moved && host == spelled ? other : remote),
            notify: (type, _) => { if (type == "desktop:splitRequested") Interlocked.Increment(ref splits); }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(spelled);
        await backend.GetLayoutAsync(withPort);
        moved = true;
        await backend.GetLayoutAsync(spelled);
        remote.Raise("desktop.splitRequested", "{}");
        Assert.Equal(1, splits);
        other.Raise("desktop.splitRequested", "{}");
        Assert.Equal(2, splits);
    }

    /// <summary>A desktop on such a host is listed under both spellings and is still one desktop: an edit forwarded for it by name reaches it once.</summary>
    [Fact]
    public async Task ADesktopOnAHostWithTwoSpellings_IsNotAmbiguous()
    {
        var rows = J("""{"daemonInstanceId":"d","rev":0,"desktops":[{"id":"desk-1","name":"fleet","processes":[]}]}""");
        var local = new FakeDaemon("gui-local");
        var remote = new FakeDaemon("gui-remote", (m, _) => m == "desktop.list" ? new JsonRpcResponse(1, rows, null) : null);
        var backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is null ? local : remote),
            notify: (_, _) => { }) { MachineName = "basehub" };
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@buildhost3");
        await backend.GetLayoutAsync("workspace://me@buildhost3:22");
        local.Raise("desktop.forwardRequested", """{"forwardId":"f7","method":"desktop.rename","desktop":"fleet","params":{"name":"crew"}}""");
        await Until(() => local.Calls.Any(c => c.Method == "desktop.forwardResult"));
        Assert.Single(remote.Calls, c => c.Method == "desktop.rename");
    }
}
