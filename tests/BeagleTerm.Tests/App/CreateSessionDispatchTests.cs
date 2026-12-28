using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>createSession</c> is what every new and every restored local tab waits on, and it used to
/// build a second, complete <c>PowerShellHost</c> inside the GUI process — the "companion" — before
/// it answered: 6.6–10.9s per tab in the installed app's log ("createSession held the read thread
/// 7689ms"), more than the daemon's own session build, and paid again for every tab on every
/// reload. Nothing a tab does ran on that runspace: commands, completions, history, environment,
/// jobs and variables all go to the session server over the bridge. So the reply no longer waits
/// on a host, and these tests pin that by OUTCOME rather than by time — the GUI holds no
/// PowerShell session after a createSession, and the session it answered with is routable.
///
/// <para>
/// The first test predates that: the handler must still leave the transport read thread before
/// doing anything (its one await completes synchronously once the bridge is up).
/// </para>
/// </summary>
public sealed class CreateSessionDispatchTests : IDisposable
{
    private readonly SessionManager _sm = new();
    private readonly ServiceContainer _container;
    private readonly RecordingTransport _transport = new();
    private readonly ScriptedBridge _bridge = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly SessionTransportRegistry _registry = new();

    public CreateSessionDispatchTests()
    {
        _container = new ServiceContainer(_sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        _container.LocalBridgeManager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(_bridge);
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new TerminalExecutionHandler(sender, _sm, _container.SessionContextManager,
            _container.BackgroundManager, _container.PtySessionManager, _container.NotificationService,
            _container.LayoutService, retireManager: _registry.Unregister,
            connectedManagers: () => _registry.GetAll().Select(m => (m.SessionManagerId,
                m.Config is LocalTransportConfig ? _container.LocalBridgeManager.TryGetConnectedBridge(m.Config) : null)));
        handler.Register((t, h) => _routes[t] = h);
    }

    public void Dispose()
    {
        _container.Dispose();
        _sm.Dispose();
    }

    private Task Invoke(string type, string json) => _routes[type](JsonDocument.Parse(json).RootElement);

    private JsonElement Reply(string type, string correlationId)
    {
        var raw = _transport.Snapshot().Single(m =>
            m.Contains($"\"type\":\"{type}\"") && m.Contains(correlationId));
        return JsonDocument.Parse(raw).RootElement.GetProperty("payload").Clone();
    }

    private async Task<string> CreateAsync(string sessionManagerId, string correlationId)
    {
        await Invoke("createSession",
            $$"""{ "name": "PowerShell", "processId": "proc-1", "sessionManagerId": "{{sessionManagerId}}", "correlationId": "{{correlationId}}" }""")
            .WaitAsync(TimeSpan.FromMinutes(2));
        return Reply("session:created", correlationId).GetProperty("sessionId").GetString()!;
    }

    [Fact]
    public async Task CreateSession_WithTheBridgeAlreadyUp_DoesNotCompleteOnItsCallersThread()
    {
        Assert.True(await _container.LocalBridgeManager.TryInitializeAsync());

        var route = Invoke("createSession", """{ "name": "probe", "processId": "proc-1", "correlationId": "corr-cs" }""");

        // Pre-fix this returned an already-completed task: a PowerShellHost had been built on the
        // caller's (read) thread before it got back.
        Assert.False(route.IsCompleted,
            "createSession ran to completion on its caller's thread — the transport read thread.");

        await route.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Contains("corr-cs", _transport.Snapshot().Single(m => m.Contains("\"session:created\"")));
    }

    /// <summary>
    /// The regression itself: the GUI built a PowerShell session per tab. Pre-fix this failed with
    /// one session in <see cref="SessionManager.ListSessions"/> — a whole host, for nothing.
    /// </summary>
    [Fact]
    public async Task CreateSession_BuildsNoPowerShellSessionInTheGui_AndTheSessionIsRoutable()
    {
        var sessionId = await CreateAsync("sm-1", "corr-a");

        Assert.Empty(_sm.ListSessions());
        Assert.False(string.IsNullOrEmpty(sessionId));

        // Routable by either id, and addressed to the daemon under the session-manager id.
        var ctx = Assert.IsType<BridgeSessionContext>(_container.SessionContextManager.GetContext(sessionId));
        Assert.Same(ctx, _container.SessionContextManager.GetContext("sm-1"));
        Assert.Equal("sm-1", ctx.SessionManagerId);
        Assert.Equal("local", ctx.ConnectionKey);
        Assert.Equal("PowerShell", Reply("session:created", "corr-a").GetProperty("name").GetString());
    }

    /// <summary>
    /// A reload's restore re-creates the session for a manager id still registered from the
    /// previous page. The new registration replaces the old one — never two contexts for one
    /// manager, and never the old id left resolving.
    /// </summary>
    [Fact]
    public async Task CreateSession_AgainForTheSameManager_ReplacesTheStaleRegistration()
    {
        var first = await CreateAsync("sm-1", "corr-1");
        var second = await CreateAsync("sm-1", "corr-2");

        Assert.NotEqual(first, second);
        Assert.False(_container.SessionContextManager.IsRegistered(first));
        Assert.Equal(second, _container.SessionContextManager.GetContext("sm-1").Id);
        Assert.Empty(_sm.ListSessions());
    }

    /// <summary>A reset stops the managers it can reach; a request that still names one is told so, and gets no new context.</summary>
    [Fact]
    public async Task CloseAllSessions_RetiresTheManagersItStopped()
    {
        using var retirement = SessionManagerRetirement.FollowRegistry(_registry, _container.SessionContextManager, _ => { });
        _registry.Register("sm-1", new LocalTransportConfig());
        await CreateAsync("sm-1", "corr-1");
        var context = Assert.IsType<BridgeSessionContext>(_container.SessionContextManager.GetContext("sm-1"));
        await context.GetHistoryAsync().WaitAsync(TimeSpan.FromMinutes(2));
        Assert.NotNull(context.BoundBridge);

        await Invoke("closeAllSessions", "{}").WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Empty(_registry.GetAll());
        Assert.Null(_container.SessionContextManager.TryGetContext("sm-1"));
    }

    /// <summary>
    /// A terminal tile's manager has no context until something names it, and a tab that made no request holds no bridge.
    /// The reset passed both over, and their terminals went on running into the next browser test.
    /// </summary>
    [Fact]
    public async Task CloseAllSessions_StopsEveryConnectedManager_AlsoOneThatMadeNoRequest()
    {
        Assert.True(await _container.LocalBridgeManager.TryInitializeAsync());
        _registry.Register("sm-tile", new LocalTransportConfig());
        _registry.Register("sm-idle", new LocalTransportConfig());
        _registry.Register("sm-away", new WslTransportConfig { Distro = "nowhere" });
        await CreateAsync("sm-idle", "corr-1");
        Assert.Empty(_container.SessionContextManager.GetBoundSessions());

        await Invoke("closeAllSessions", "{}").WaitAsync(TimeSpan.FromMinutes(2));

        var stopped = _bridge.Requests.Where(r => r.Method == "sm.disconnect").ToList();
        Assert.Equal(2, stopped.Count);
        Assert.Single(stopped, r => r.Params.Contains("\"sm-tile\""));
        Assert.Single(stopped, r => r.Params.Contains("\"sm-idle\""));
        Assert.All(stopped, r => Assert.Contains("\"allProcesses\":true", r.Params));
        Assert.Equal("sm-away", Assert.Single(_registry.GetAll()).SessionManagerId);
    }

    /// <summary>
    /// <c>bashMode:status</c> reported the COMPANION's PsBash load — a module in a runspace no
    /// command ran on. It now asks the session manager the tab's commands actually run on. Pre-fix
    /// this answered <c>loaded: true</c> (the companion loaded fine) while the daemon's had failed.
    /// </summary>
    [Fact]
    public async Task BashModeStatus_ReportsTheDaemonManagersPsBash_NotAGuiRunspace()
    {
        _bridge.On("sm.status", """{ "isRunning": false, "psBashLoaded": false, "psBashError": "module missing" }""");
        var sessionId = await CreateAsync("sm-1", "corr-c");

        await Invoke("bashMode:status", $$"""{ "sessionId": "{{sessionId}}", "correlationId": "corr-b" }""")
            .WaitAsync(TimeSpan.FromMinutes(2));

        var reply = Reply("bashMode:status:result", "corr-b");
        Assert.False(reply.GetProperty("loaded").GetBoolean());
        Assert.Equal("module missing", reply.GetProperty("error").GetString());
        Assert.Equal(sessionId, reply.GetProperty("sessionId").GetString());

        var asked = Assert.Single(_bridge.Requests, r => r.Method == "sm.status");
        Assert.Contains("\"sm-1\"", asked.Params);
        Assert.Empty(_sm.ListSessions());
    }

    /// <summary>With no session named it used to BUILD the GUI's default session to answer.</summary>
    [Fact]
    public async Task BashModeStatus_WithNoSessionNamed_AsksTheLocalSession_AndBuildsNothing()
    {
        _bridge.On("sm.status", """{ "isRunning": false, "psBashLoaded": true, "psBashError": null }""");
        await CreateAsync("sm-1", "corr-c");

        await Invoke("bashMode:status", """{ "correlationId": "corr-n" }""").WaitAsync(TimeSpan.FromMinutes(2));

        Assert.True(Reply("bashMode:status:result", "corr-n").GetProperty("loaded").GetBoolean());
        Assert.Empty(_sm.ListSessions());
    }

    /// <summary>
    /// "Cannot tell" is an error reply, never <c>loaded: false</c>: the frontend raises the load
    /// warning only on a real answer. An unknown session and a daemon that does not report the
    /// field (an older build) are both "cannot tell".
    /// </summary>
    [Theory]
    [InlineData("unknown-session", """{ "isRunning": false }""")]
    [InlineData(null, """{ "isRunning": false }""")]
    public async Task BashModeStatus_ThatCannotTell_RepliesWithAnError(string? sessionId, string statusReply)
    {
        _bridge.On("sm.status", statusReply);
        var created = await CreateAsync("sm-1", "corr-c");

        await Invoke("bashMode:status", $$"""{ "sessionId": "{{sessionId ?? created}}", "correlationId": "corr-e" }""")
            .WaitAsync(TimeSpan.FromMinutes(2));

        Reply("bashMode:status:error", "corr-e");
        Assert.DoesNotContain(_transport.Snapshot(), m => m.Contains("bashMode:status:result"));
    }

    [Fact]
    public async Task CloseSession_UnregistersTheSession()
    {
        var sessionId = await CreateAsync("sm-1", "corr-x");

        await Invoke("closeSession", $$"""{ "sessionId": "{{sessionId}}" }""").WaitAsync(TimeSpan.FromMinutes(2));

        Assert.False(_container.SessionContextManager.IsRegistered(sessionId));
        Assert.False(_container.SessionContextManager.IsRegistered("sm-1"));
    }

    /// <summary>A bridge that answers each method from a script and records what it was asked.</summary>
    internal sealed class ScriptedBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, string> _answers = new();
        public ConcurrentQueue<(string Method, string Params)> RequestLog { get; } = new();
        public IReadOnlyList<(string Method, string Params)> Requests => RequestLog.ToArray();

        public void On(string method, string resultJson) => _answers[method] = resultJson;

        public string Host => "local";
#pragma warning disable CS0067
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            RequestLog.Enqueue((method, JsonSerializer.Serialize(@params)));
            if (!_answers.TryGetValue(method, out var json))
                return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32601, $"unscripted: {method}")));
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(new JsonRpcResponse(1L, doc.RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    internal sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
