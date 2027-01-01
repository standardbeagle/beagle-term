using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>sm:exec</c> with <c>routePty: true</c>: the routing decision that used to be a separate
/// <c>pty:resolveCommand</c> round trip, folded into the exec. A PowerShell command must cost one
/// host request and execute; a command that needs a terminal must come back as
/// <c>sm:exec:routed</c> and execute NOTHING; every answer echoes the request's ids.
/// </summary>
public sealed class SmExecRoutingTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly ScriptedBridge _bridge = new();
    private readonly SessionTransportRegistry _registry = new();
    private readonly SmHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public SmExecRoutingTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // The tab's manager is one this backend connected: an exec naming an id it does not know is refused (see
        // UnknownManager_IsRefused_NeverRunOnTheLocalRoute), never sent to this computer's daemon.
        _registry.Register("sm-1", new LocalTransportConfig());
        _handler = new SmHandler(sender, new StubBridgeManager(_bridge), new StubResolver(), _registry);
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    public void Dispose() => _handler.Dispose();

    private Task Exec(string command, bool routePty = true, string sessionManagerId = "sm-1")
        => _routes["sm:exec"](JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            sessionManagerId,
            command,
            executionId = "pending-1",
            correlationId = "c1",
            routePty,
        })).RootElement);

    private (string Type, JsonElement Payload) SingleMessage()
    {
        var raw = Assert.Single(_transport.Snapshot());
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>
    /// <c>clear</c> / <c>cls</c> / <c>Clear-Host</c> are a view action: nothing reaches the daemon, and
    /// <c>terminal:clear</c> names the asking execution so the page clears the process that ran it —
    /// a manager id alone matched whichever process rode the manager first (a claude tile), and the
    /// console the user typed into kept every block.
    /// </summary>
    [Theory]
    [InlineData("clear", true)]
    [InlineData("cls", true)]
    [InlineData("Clear-Host", true)]
    [InlineData("  clear  ", false)]
    [InlineData("cls", false)]
    public async Task Clear_IsAViewAction_NamingTheExecutionThatAsked(string command, bool routePty)
    {
        await Exec(command, routePty);

        Assert.Empty(_bridge.Sent);
        var messages = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (Type: doc.RootElement.GetProperty("type").GetString(), Payload: doc.RootElement.GetProperty("payload").Clone());
        }).ToList();
        Assert.Equal(new[] { "terminal:clear", "sm:exec:complete" }, messages.Select(m => m.Type).ToArray());
        Assert.Equal("sm-1", messages[0].Payload.GetProperty("sessionId").GetString());
        Assert.Equal("pending-1", messages[0].Payload.GetProperty("executionId").GetString());
        Assert.Equal("pending-1", messages[1].Payload.GetProperty("executionId").GetString());
        Assert.Equal(0, messages[1].Payload.GetProperty("exitCode").GetInt32());
    }

    /// <summary>
    /// A command names its tab's manager, and the tab's badge names that manager's host. An id this backend does not
    /// know used to fall through to the LOCAL route: an SSH tab whose manager had been retired (its daemon said it no
    /// longer held it) ran <c>cd /tmp; Get-Location</c> on this computer and printed <c>C:\tmp</c> under a badge that
    /// named the host. It is refused before any bridge is asked, with the code the page recovers from by reconnecting
    /// the tab on its own host and sending the command again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownManager_IsRefused_NeverRunOnTheLocalRoute(bool wasRemote)
    {
        if (wasRemote)
        {
            // What the failing run had: an SSH tab's manager, retired by SessionManagerRetirement.
            _registry.Register("sm-gone", new WorkspaceTransportConfig { Hostname = "fixture-host", Port = 2232, Username = "testuser" });
            _registry.Unregister("sm-gone");
        }

        await Exec("cd /tmp; Get-Location", sessionManagerId: "sm-gone");

        Assert.Empty(_bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:error", type);
        Assert.Equal(BridgeRefusals.SessionManagerGoneCode, payload.GetProperty("code").GetString());
        Assert.Equal("pending-1", payload.GetProperty("executionId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-gone", payload.GetProperty("sessionId").GetString());
    }

    /// <summary>A manager retired with its replaced daemon is refused the same way: its processes went with it.</summary>
    [Fact]
    public async Task ManagerRetiredWithItsDaemon_IsRefused_NeverRunOnTheLocalRoute()
    {
        _registry.Register("sm-old", new WorkspaceTransportConfig { Hostname = "fixture-host", Port = 2232, Username = "testuser" },
            "proc-1", "d-old");
        Assert.NotNull(_registry.RetireWithDaemon("sm-old"));

        await Exec("Get-Location", sessionManagerId: "sm-old");

        Assert.Empty(_bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:error", type);
        Assert.Equal(BridgeRefusals.SessionManagerGoneCode, payload.GetProperty("code").GetString());
    }

    /// <summary>
    /// A typed line carries its key and the stored rules to the session's host, which decides; the page's own fast
    /// path is skipped, or a rule could never take a cmdlet. The answer goes back on both replies.
    /// </summary>
    [Theory]
    [InlineData("ps", "sm:exec:started")]
    [InlineData("pty", "sm:exec:routed")]
    public async Task ATypedLine_CarriesItsKeyAndTheRules_AndTheReplySaysWhatRanInstead(string route, string message)
    {
        using var store = TempStore.Create();
        const string rules = """{"version":1,"enter":"standard"}""";
        store.SetUiPreference("settings.console.enhancedCommands", rules);
        using var handler = new SmHandler(new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new StubBridgeManager(_bridge), new StubResolver(), _registry, store);
        handler.Register((type, h) => _routes[type] = h);
        _bridge.Script["sm.execRouted"] = () => Result(JsonSerializer.Serialize(new
        {
            sessionId = "sm-1", route, executionId = route == "ps" ? "ex-1" : null,
            enhanced = new { ruleId = "my-1", title = "lazygit", view = false },
        }));

        await _routes["sm:exec"](JsonDocument.Parse("""
            { "sessionManagerId": "sm-1", "command": "Write-Output 1", "executionId": "pending-1", "correlationId": "c1", "routePty": true, "enhance": "other" }
            """).RootElement);

        var sent = JsonSerializer.SerializeToElement(Assert.Single(_bridge.SentParams)).GetProperty("enhance");
        Assert.Equal(("other", rules), (sent.GetProperty("key").GetString(), sent.GetProperty("rules").GetString()));
        var (type, payload) = SingleMessage();
        Assert.Equal(message, type);
        Assert.Equal("lazygit", payload.GetProperty("enhanced").GetProperty("title").GetString());
    }

    [Fact]
    public async Task ALineNobodyTyped_IsNeverSentWithAKey()
    {
        _bridge.Script["sm.execRouted"] = () => Result("""{ "sessionId": "sm-1", "executionId": "ex-2", "route": "ps" }""");

        await Exec("git status");

        Assert.False(JsonSerializer.SerializeToElement(Assert.Single(_bridge.SentParams)).TryGetProperty("enhance", out var e) && e.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task StaticallyPowerShell_IsOneExec_WithNoResolve()
    {
        _bridge.Script["sm.exec"] = () => Result("""{ "sessionId": "sm-1", "executionId": "ex-1" }""");

        await Exec("Write-Output 1");

        Assert.Equal(new[] { "sm.exec" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:started", type);
        Assert.Equal("ex-1", payload.GetProperty("executionId").GetString());
        Assert.Equal("pending-1", payload.GetProperty("clientExecutionId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// The GUI asks for rows in batches (<c>sm.objects</c>, forwarded as <c>sm:objects</c>): without the flag the
    /// daemon sends one <c>sm.object</c> frame per row, and a 10,000-entry <c>ls</c> is 10,000 frames on every hop.
    /// </summary>
    [Fact]
    public async Task Exec_AsksTheDaemonForObjectBatches()
    {
        _bridge.Script["sm.exec"] = () => Result("""{ "sessionId": "sm-1", "executionId": "ex-1" }""");

        await Exec("Write-Output 1", routePty: false);

        var sent = Assert.IsType<Dictionary<string, object?>>(Assert.Single(_bridge.SentParams));
        Assert.Equal(true, sent["objectBatches"]);
        Assert.Equal(true, sent["outputBatches"]);
        Assert.Equal("listing", sent["rows"]);
    }

    [Fact]
    public async Task NeedsTheRunspace_PowerShellRoute_IsOneExecRouted()
    {
        _bridge.Script["sm.execRouted"] = () =>
            Result("""{ "sessionId": "sm-1", "executionId": "ex-2", "route": "ps" }""");

        await Exec("my-function arg");

        Assert.Equal(new[] { "sm.execRouted" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:started", type);
        Assert.Equal("ex-2", payload.GetProperty("executionId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Theory]
    [InlineData("htop", null)]
    [InlineData("vim notes.txt", null)]
    [InlineData("lg", "lazygit")]
    public async Task NeedsATerminal_IsRoutedToPty_AndNothingExecutes(string command, string? resolved)
    {
        _bridge.Script["sm.execRouted"] = () => Result(JsonSerializer.Serialize(
            new { sessionId = "sm-1", route = "pty", resolvedCommand = resolved }));

        await Exec(command);

        Assert.Equal(new[] { "sm.execRouted" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:routed", type);
        Assert.Equal("pty", payload.GetProperty("route").GetString());
        Assert.Equal(resolved, payload.GetProperty("resolvedCommand").GetString());
        Assert.Equal("pending-1", payload.GetProperty("clientExecutionId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionId").GetString());
    }

    // The host's launch argv (aliases, `~`, `$VAR`, globs expanded where the program runs) is
    // forwarded as-is: the frontend spawns it instead of re-tokenizing the typed line.
    [Fact]
    public async Task PtyRoute_ForwardsTheHostsLaunchArgv()
    {
        _bridge.Script["sm.execRouted"] = () => Result("""
            { "sessionId": "sm-1", "route": "pty", "resolvedCommand": "claude -c", "argv": ["claude", "-c", "/home/u/a b.md"] }
            """);

        await Exec("cdsp ~/'a b.md'");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:routed", type);
        Assert.Equal(new[] { "claude", "-c", "/home/u/a b.md" },
            payload.GetProperty("argv").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task PtyRoute_FromADaemonWithoutArgv_SaysNothingAboutIt()
    {
        _bridge.Script["sm.execRouted"] = () => Result("""{ "sessionId": "sm-1", "route": "pty", "resolvedCommand": null }""");

        await Exec("htop");

        var (_, payload) = SingleMessage();
        Assert.True(!payload.TryGetProperty("argv", out var argv) || argv.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task HostRefusal_AnswersOnTheExecErrorChannel_WithTheRequestsIds()
    {
        _bridge.Script["sm.execRouted"] = () => Error(JsonRpcProtocol.InternalError,
            "The session is busy running a command; try again when it finishes");

        await Exec("htop");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("pending-1", payload.GetProperty("executionId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task OlderDaemon_PtyCommand_ResolvesFirst_AndExecutesNothing()
    {
        _bridge.Script["sm.execRouted"] = () => Error(JsonRpcProtocol.MethodNotFound, "Method not found");
        _bridge.Script["ps.resolveCommand"] = () => Result("""{ "recommendPty": true, "resolvedCommand": null }""");

        await Exec("htop");

        Assert.Equal(new[] { "sm.execRouted", "ps.resolveCommand" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:routed", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("pending-1", payload.GetProperty("clientExecutionId").GetString());
    }

    [Fact]
    public async Task OlderDaemon_PowerShellCommand_ResolvesThenExecutes()
    {
        _bridge.Script["sm.execRouted"] = () => Error(JsonRpcProtocol.MethodNotFound, "Method not found");
        _bridge.Script["ps.resolveCommand"] = () => Result("""{ "recommendPty": false }""");
        _bridge.Script["sm.exec"] = () => Result("""{ "sessionId": "sm-1", "executionId": "ex-3" }""");

        await Exec("my-function");

        Assert.Equal(new[] { "sm.execRouted", "ps.resolveCommand", "sm.exec" }, _bridge.Sent);
        Assert.Equal("sm:exec:started", SingleMessage().Type);
    }

    [Fact]
    public async Task OlderDaemon_ResolveRefused_IsAnError_NotAGuess()
    {
        _bridge.Script["sm.execRouted"] = () => Error(JsonRpcProtocol.MethodNotFound, "Method not found");
        _bridge.Script["ps.resolveCommand"] = () => Error(JsonRpcProtocol.InternalError, "busy");

        await Exec("htop");

        Assert.Equal(new[] { "sm.execRouted", "ps.resolveCommand" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:exec:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task WithoutRoutePty_ExecIsUnchanged_EvenForATui()
    {
        _bridge.Script["sm.exec"] = () => Result("""{ "sessionId": "sm-1", "executionId": "ex-4" }""");

        await Exec("htop", routePty: false);

        Assert.Equal(new[] { "sm.exec" }, _bridge.Sent);
        Assert.Equal("sm:exec:started", SingleMessage().Type);
    }

    private static JsonRpcResponse Result(string json)
        => new(1L, JsonDocument.Parse(json).RootElement.Clone(), null);

    private static JsonRpcResponse Error(int code, string message)
        => new(1L, null, new JsonRpcError(code, message));

    // -- Stubs ----------------------------------------------------------------

    /// <summary>Answers each method from <see cref="Script"/>; an unscripted method is a test failure.</summary>
    private sealed class ScriptedBridge : ISessionBridge
    {
        public Dictionary<string, Func<JsonRpcResponse>> Script { get; } = new(StringComparer.Ordinal);
        public List<string> Sent { get; } = [];
        public List<object?> SentParams { get; } = [];

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            Sent.Add(method);
            SentParams.Add(@params);
            return Script.TryGetValue(method, out var answer)
                ? Task.FromResult(answer())
                : throw new InvalidOperationException($"unscripted bridge request: {method}");
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose()
        {
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("noop", null));
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }
    }

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class StubResolver : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config)
        {
            config = null;
            return false;
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => null;
        public bool IsRemoteDaemon(TransportConfig? config) => false;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }

        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
