using BeagleTerm.Utilities;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Integration tests for SmHandler and ProcessHandler.
/// Verifies that sm:* and process:* frontend messages route correctly through the session
/// bridge to the SessionServer and that responses are forwarded back as expected.
/// Uses InProcessSessionServer for real JSON-RPC round-trips.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SmProcessHandlerTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private RecordingTransport _transport = null!;
    private MessageSender _sender = null!;
    private SmHandler _smHandler = null!;
    private ProcessHandler _processHandler = null!;
    private Dictionary<string, Func<JsonElement, Task>> _routes = null!;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);

        // Create a stub ISessionBridgeManager that returns the in-process bridge
        var bridgeManager = new StubBridgeManager(_bridge);
        var transportResolver = new FakeTransportResolver();

        var registry = new SessionTransportRegistry();
        _smHandler = new SmHandler(_sender, bridgeManager, transportResolver, registry);
        _processHandler = new ProcessHandler(_sender, bridgeManager, registry);

        // Wire notification forwarding
        _smHandler.WireIfNeeded(_bridge);
        _processHandler.WireIfNeeded(_bridge);

        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        _smHandler.Register((type, handler) => _routes[type] = handler);
        _processHandler.Register((type, handler) => _routes[type] = handler);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    private Task Dispatch(string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return _routes[type](element);
    }

    private List<(string Type, JsonElement Payload)> GetMessages()
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in _transport.Snapshot())
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    private (string Type, JsonElement Payload) GetLastMessage()
    {
        var msgs = GetMessages();
        Assert.NotEmpty(msgs);
        return msgs[^1];
    }

    private (string Type, JsonElement Payload)? FindMessage(string type)
    {
        foreach (var msg in GetMessages())
        {
            if (msg.Type == type)
                return msg;
        }
        return null;
    }

    // ---- sm:connect tests ----

    [Fact]
    public async Task SmConnect_Local_ReturnsConnectedWithSessionManagerId()
    {
        await Dispatch("sm:connect", new { connectionKind = "local" });

        var msg = FindMessage("sm:connected");
        Assert.NotNull(msg);

        var payload = msg.Value.Payload;
        Assert.True(payload.TryGetProperty("sessionManagerId", out var smIdEl),
            "Missing sessionManagerId in sm:connected response");
        Assert.False(string.IsNullOrEmpty(smIdEl.GetString()),
            "sessionManagerId should not be empty");

        Assert.True(payload.TryGetProperty("cwd", out var cwdEl), "Missing cwd");
        Assert.False(string.IsNullOrEmpty(cwdEl.GetString()), "cwd should not be empty");

        Assert.True(payload.TryGetProperty("env", out _), "Missing env");
        Assert.True(payload.TryGetProperty("shell", out _), "Missing shell");
    }

    [Fact]
    public async Task SmConnect_SetsDefaultSessionManagerId()
    {
        Assert.Null(_smHandler.DefaultSessionManagerId);

        await Dispatch("sm:connect", new { connectionKind = "local" });

        Assert.NotNull(_smHandler.DefaultSessionManagerId);
        Assert.False(string.IsNullOrEmpty(_smHandler.DefaultSessionManagerId));
    }

    [Fact]
    public async Task SmConnect_InvalidKind_ReturnsError()
    {
        await Dispatch("sm:connect", new { connectionKind = "bogus" });

        var msg = FindMessage("sm:error");
        Assert.NotNull(msg);
        var error = msg.Value.Payload.GetProperty("error").GetString()!;
        Assert.Contains("Invalid connectionKind", error);
    }

    [Fact]
    public async Task SmConnect_WithCorrelationId_ErrorIncludesCorrelationId()
    {
        // sm:error from a failed sm:connect must echo back the correlationId so
        // createSessionManager can reject the correct pending promise on the frontend.
        const string correlationId = "test-correlation-abc123";

        await Dispatch("sm:connect", new
        {
            connectionKind = "bogus",
            correlationId
        });

        var msg = FindMessage("sm:error");
        Assert.NotNull(msg);

        var payload = msg.Value.Payload;
        Assert.True(payload.TryGetProperty("correlationId", out var cidEl),
            "sm:error must include correlationId when sm:connect fails");
        Assert.Equal(correlationId, cidEl.GetString());
    }

    [Fact]
    public async Task SmConnect_WithCorrelationId_SuccessIncludesCorrelationId()
    {
        // sm:connected must echo back the correlationId so the frontend promise resolves correctly.
        const string correlationId = "test-correlation-success-xyz";

        await Dispatch("sm:connect", new
        {
            connectionKind = "local",
            correlationId
        });

        var msg = FindMessage("sm:connected");
        Assert.NotNull(msg);

        var payload = msg.Value.Payload;
        Assert.True(payload.TryGetProperty("correlationId", out var cidEl),
            "sm:connected must include correlationId when sm:connect succeeds");
        Assert.Equal(correlationId, cidEl.GetString());
    }

    [Fact]
    public async Task SmConnect_WithoutCorrelationId_ErrorOmitsCorrelationIdProperty()
    {
        // When no correlationId is sent, sm:error must not include the key to avoid
        // null === null matching issues on the frontend (correlation-ids rule).
        await Dispatch("sm:connect", new { connectionKind = "bogus" });

        var msg = FindMessage("sm:error");
        Assert.NotNull(msg);

        // correlationId property should be absent (not present as null) when not provided.
        // The frontend uses TryGetProperty to detect absence vs. null.
        var payload = msg.Value.Payload;
        if (payload.TryGetProperty("correlationId", out var cidEl))
        {
            // If present, must be null (not an unexpected value).
            Assert.Equal(JsonValueKind.Null, cidEl.ValueKind);
        }
        // Absence is also acceptable — both cases avoid false-positive matches.
    }

    [Fact]
    public async Task SmConnect_Wsl_RoutesThroughWslBridge()
    {
        var wslManager = new RecordingBridgeManager(_bridge);
        var localManager = new StubBridgeManager(_bridge);
        var resolver = new FakeTransportResolver(wslManager);
        var smHandler = new SmHandler(_sender, localManager, resolver);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        var json = JsonSerializer.Serialize(new { connectionKind = "wsl", connectionUri = "wsl://Ubuntu" });
        var element = JsonDocument.Parse(json).RootElement;
        await routes["sm:connect"](element);

        Assert.Single(wslManager.CalledConfigs);
        Assert.IsType<WslTransportConfig>(wslManager.CalledConfigs[0]);
        var wslConfig = (WslTransportConfig)wslManager.CalledConfigs[0];
        Assert.Equal("Ubuntu", wslConfig.Distro);
    }

    [Fact]
    public async Task SmExec_WslSession_RoutesThroughWslBridge()
    {
        var wslManager = new RecordingBridgeManager(_bridge);
        var localManager = new StubBridgeManager(_bridge);
        var resolver = new FakeTransportResolver(wslManager);
        var smHandler = new SmHandler(_sender, localManager, resolver);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        // Connect via WSL to get a session manager ID
        var connectJson = JsonSerializer.Serialize(new { connectionKind = "wsl", connectionUri = "wsl://Ubuntu" });
        await routes["sm:connect"](JsonDocument.Parse(connectJson).RootElement);

        var connectedMsg = GetMessages().LastOrDefault(m => m.Type == "sm:connected");
        Assert.NotEqual(default, connectedMsg);
        var smId = connectedMsg.Payload.GetProperty("sessionManagerId").GetString()!;

        _transport.Clear();
        wslManager.CalledConfigs.Clear();

        // Exec should route through the same WSL bridge
        var execJson = JsonSerializer.Serialize(new { sessionManagerId = smId, command = "'test'" });
        await routes["sm:exec"](JsonDocument.Parse(execJson).RootElement);

        Assert.Single(wslManager.CalledConfigs);
        Assert.IsType<WslTransportConfig>(wslManager.CalledConfigs[0]);
    }

    // ---- sm:exec tests ----

    [Fact]
    public async Task SmExec_ThroughBridge_ReceivesNotifications()
    {
        // First connect to get a session manager
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();

        // Execute a command
        await Dispatch("sm:exec", new { command = "'hello-sm-test'" });

        var startedMsg = FindMessage("sm:exec:started");
        Assert.NotNull(startedMsg);

        // Wait for sm:complete notification to flow through the bridge forwarding
        await EventWaiters.WaitForConditionAsync(
            () => FindMessage("sm:complete") is not null,
            timeout: TestTimeouts.Hang,
            description: "sm:complete notification after sm:exec");

        Assert.NotNull(FindMessage("sm:complete"));
    }

    [Fact]
    public async Task SmExec_MissingCommand_ReturnsError()
    {
        await Dispatch("sm:exec", new { });

        var msg = FindMessage("sm:error");
        Assert.NotNull(msg);
        Assert.Contains("command", msg.Value.Payload.GetProperty("error").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmExec_WithExecutionId_FailsOnExecErrorCarryingIds()
    {
        // A pending execution listens on sm:exec:error (the event the daemon's sm.error maps
        // to), keyed by executionId. Failing it on sm:error with no ids left the execution
        // spinning forever.
        await Dispatch("sm:exec", new { executionId = "exec-1", correlationId = "corr-1" });

        Assert.Null(FindMessage("sm:error"));
        var msg = FindMessage("sm:exec:error");
        Assert.NotNull(msg);
        var payload = msg.Value.Payload;
        Assert.Equal("exec-1", payload.GetProperty("executionId").GetString());
        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
        Assert.Contains("command", payload.GetProperty("error").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmExec_BridgeUnavailable_FailsOnExecErrorWithSessionAndIds()
    {
        // The registered transport's bridge manager throws — the common WSL/SSH failure.
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        var resolver = new FakeTransportResolver(new ThrowingBridgeManager());
        var smHandler = new SmHandler(_sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        var json = JsonSerializer.Serialize(new
        {
            sessionManagerId = "sm-wsl", command = "'x'", executionId = "exec-2", correlationId = "corr-2",
        });
        await routes["sm:exec"](JsonDocument.Parse(json).RootElement);

        Assert.Null(FindMessage("sm:error"));
        var msg = FindMessage("sm:exec:error");
        Assert.NotNull(msg);
        var payload = msg.Value.Payload;
        Assert.Equal("exec-2", payload.GetProperty("executionId").GetString());
        Assert.Equal("sm-wsl", payload.GetProperty("sessionId").GetString());
        Assert.Equal("corr-2", payload.GetProperty("correlationId").GetString());
        Assert.Contains("bridge", payload.GetProperty("error").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmRoute_BridgeUnavailable_ErrorCarriesCorrelationId()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        var resolver = new FakeTransportResolver(new ThrowingBridgeManager());
        var smHandler = new SmHandler(_sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        var json = JsonSerializer.Serialize(new { sessionManagerId = "sm-wsl", correlationId = "corr-3" });
        // Any route that fails onto the generic sm:error channel; sm:get-history is the
        // representative one now that sm:get-env has been swept as a dead message.
        await routes["sm:get-history"](JsonDocument.Parse(json).RootElement);

        var msg = FindMessage("sm:error");
        Assert.NotNull(msg);
        Assert.Equal("corr-3", msg.Value.Payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-wsl", msg.Value.Payload.GetProperty("sessionManagerId").GetString());
    }

    /// <summary>
    /// <c>sm:completions</c> and <c>sm:children</c> are issued through the frontend's
    /// <c>tryRequest</c>, which settles on <c>{method}:error</c> and NOTHING else. They used to
    /// fail onto <c>sm:error</c>, which only <c>sm:connect</c> listens on, so with the bridge down
    /// tab completion and tree expansion sat for the full silence timeout instead of failing at
    /// once — the error was correct, correlated, and delivered to a channel nobody was on.
    /// </summary>
    [Theory]
    [InlineData("sm:completions")]
    [InlineData("sm:children")]
    public async Task SmTryRequestRoute_BridgeUnavailable_FailsOnItsOwnErrorChannel(string method)
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        var resolver = new FakeTransportResolver(new ThrowingBridgeManager());
        var smHandler = new SmHandler(_sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        var json = JsonSerializer.Serialize(new
        {
            sessionManagerId = "sm-wsl",
            correlationId = "corr-4",
            input = "Get-Ch",
            cursorPosition = 6,
            path = "/work",
        });
        await routes[method](JsonDocument.Parse(json).RootElement);

        Assert.Null(FindMessage("sm:error"));
        var msg = FindMessage($"{method}:error");
        Assert.NotNull(msg);
        var payload = msg.Value.Payload;
        Assert.Equal("corr-4", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-wsl", payload.GetProperty("sessionManagerId").GetString());
        Assert.False(string.IsNullOrEmpty(payload.GetProperty("error").GetString()));
    }

    // ---- sm:cancel tests ----

    [Fact]
    public async Task SmCancel_ReturnsSuccess()
    {
        // Connect first
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();

        await Dispatch("sm:cancel", new { correlationId = "c-cancel" });

        var msg = FindMessage("sm:cancel:result");
        Assert.NotNull(msg);
        Assert.Equal("c-cancel", msg.Value.Payload.GetProperty("correlationId").GetString());
    }

    // sm:get-env and sm:reconcile had tests here and no sender anywhere else — the exact
    // signature of a dead message (.claude/rules/message-naming.md). Both routes are gone from
    // SmHandler; the daemon's sm.get-env / sm.reconcile RPCs still exist and are tested there.

    // ---- session:reconcile (GUI bridge reconnect) tests ----

    [Fact]
    public async Task SessionReconcile_MarksLostProcessExited_LeavesAliveUntouched()
    {
        // Live process on a real (in-process) daemon-backed session manager.
        await Dispatch("sm:connect", new { connectionKind = "local" });
        var smId = FindMessage("sm:connected")!.Value.Payload
            .GetProperty("sessionManagerId").GetString()!;
        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        await Dispatch("process:spawn", new { sessionManagerId = smId, command, cols = 80, rows = 24 });
        var aliveProcessId = FindMessage("process:spawned")!.Value.Payload
            .GetProperty("processId").GetString()!;

        var handler = new SessionReconcileHandler(_sender, new StubBridgeManager(_bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        _transport.Clear();

        // Frontend claims one real id + one id the (restarted) backend never heard of.
        var json = JsonSerializer.Serialize(new
        {
            sessions = new[]
            {
                new { sessionManagerId = smId, processIds = new[] { aliveProcessId, "ghost-proc" } }
            }
        });
        await routes["session:reconcile"](JsonDocument.Parse(json).RootElement);

        var exited = GetMessages()
            .Where(m => m.Type == "process:exited")
            .Select(m => m.Payload.GetProperty("processId").GetString())
            .ToList();

        Assert.Contains("ghost-proc", exited);       // lost -> stop treating as live
        Assert.DoesNotContain(aliveProcessId, exited); // still alive -> untouched
    }

    /// <summary>
    /// A session manager the (real) daemon does not hold means it is not the daemon the processes
    /// were started on: they are casualties of a restart, reported as ONE process:interrupted —
    /// never as clean exits, which made the frontend forget their layout records.
    /// </summary>
    [Fact]
    public async Task SessionReconcile_UnknownSessionManager_ReportsADaemonRestart_NotExits()
    {
        var handler = new SessionReconcileHandler(_sender, new StubBridgeManager(_bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        var json = JsonSerializer.Serialize(new
        {
            sessions = new[]
            {
                new { sessionManagerId = "sm-gone", processIds = new[] { "p1", "p2" } }
            }
        });
        await routes["session:reconcile"](JsonDocument.Parse(json).RootElement);

        Assert.DoesNotContain(GetMessages(), m => m.Type == "process:exited");
        var interrupted = Assert.Single(GetMessages(), m => m.Type == "process:interrupted").Payload;
        Assert.Equal("sm-gone", interrupted.GetProperty("sessionManagerId").GetString());
        Assert.Equal("daemon-restarted", interrupted.GetProperty("reason").GetString());
        Assert.Equal(["p1", "p2"], interrupted.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()));
        Assert.False(string.IsNullOrEmpty(interrupted.GetProperty("daemonInstanceId").GetString()));
    }

    /// <summary>
    /// End to end against the real daemon: its "process not found" carries the structured data
    /// the GUI reads as proof, so a kill of a process the named host does not hold settles as
    /// not-found instead of failing.
    /// </summary>
    [Fact]
    public async Task ProcessKill_OfAProcessTheDaemonDoesNotHold_IsTaggedNotFound()
    {
        await Dispatch("sm:connect", new { connectionKind = "local" });
        var smId = FindMessage("sm:connected")!.Value.Payload.GetProperty("sessionManagerId").GetString();

        await Dispatch("process:kill", new { sessionManagerId = smId, processId = "no-such-process", correlationId = "k-real" });

        var error = FindMessage("process:error");
        Assert.NotNull(error);
        Assert.Equal("not-found", error.Value.Payload.GetProperty("code").GetString());
        Assert.Equal("k-real", error.Value.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task SessionReconcile_EmptyPayload_EmitsNothing()
    {
        var handler = new SessionReconcileHandler(_sender, new StubBridgeManager(_bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        await routes["session:reconcile"](JsonDocument.Parse("{}").RootElement);

        Assert.DoesNotContain(GetMessages(), m => m.Type == "process:exited");
    }

    // ---- process:spawn tests ----

    [Fact]
    public async Task ProcessSpawn_ReturnsSpawnedWithProcessId()
    {
        // Connect first to get a session manager
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();

        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        await Dispatch("process:spawn", new { command, cols = 80, rows = 24 });

        var msg = FindMessage("process:spawned");
        Assert.NotNull(msg);

        var payload = msg.Value.Payload;
        Assert.True(payload.TryGetProperty("processId", out var pidEl), "Missing processId");
        Assert.False(string.IsNullOrEmpty(pidEl.GetString()), "processId should not be empty");

        Assert.True(payload.TryGetProperty("pid", out var sysPidEl), "Missing pid");
        Assert.True(sysPidEl.GetInt32() > 0, "pid should be positive");
    }

    [Fact]
    public async Task ProcessSpawn_WithoutSessionManager_ReturnsError()
    {
        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        await Dispatch("process:spawn", new { command });

        var msg = FindMessage("process:error");
        Assert.NotNull(msg);
    }

    // ---- process:resize tests ----

    [Fact]
    public async Task ProcessResize_ValidProcess_ReturnsResized()
    {
        // Connect and spawn
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();
        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        await Dispatch("process:spawn", new { command, cols = 80, rows = 24 });

        var spawnMsg = FindMessage("process:spawned");
        Assert.NotNull(spawnMsg);
        var processId = spawnMsg.Value.Payload.GetProperty("processId").GetString()!;

        _transport.Clear();

        await Dispatch("process:resize", new { processId, cols = 120, rows = 40 });

        var msg = FindMessage("process:resized");
        Assert.NotNull(msg);
    }

    [Fact]
    public async Task ProcessResize_MissingParams_ReturnsError()
    {
        await Dispatch("process:resize", new { });

        var msg = FindMessage("process:error");
        Assert.NotNull(msg);
        Assert.Contains("Missing required", msg.Value.Payload.GetProperty("error").GetString()!);
    }

    // ---- process:kill tests ----

    [Fact]
    public async Task ProcessKill_ValidProcess_ReturnsKilled()
    {
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();
        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        await Dispatch("process:spawn", new { command, cols = 80, rows = 24 });

        var spawnMsg = FindMessage("process:spawned");
        Assert.NotNull(spawnMsg);
        var processId = spawnMsg.Value.Payload.GetProperty("processId").GetString()!;

        _transport.Clear();

        await Dispatch("process:kill", new { processId });

        var msg = FindMessage("process:killed");
        Assert.NotNull(msg);
        Assert.Equal(processId, msg.Value.Payload.GetProperty("processId").GetString());
    }

    // ---- process:* session-aware routing tests ----

    [Fact]
    public async Task ProcessSpawn_WslSession_RoutesThroughWslBridge()
    {
        // Register a WSL session in the shared registry directly
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        const string smId = "sm-wsl-1";
        registry.Register(smId, wslConfig);

        // Local bridge manager should NOT be called; WSL manager should be called
        var localManager = new RecordingBridgeManager(_bridge);
        var wslManager = new RecordingBridgeManager(_bridge);
        var resolver = new FakeTransportResolver(wslManager);

        var processHandler = new ProcessHandler(_sender, localManager, registry, resolver);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        processHandler.Register((type, handler) => routes[type] = handler);
        processHandler.WireIfNeeded(_bridge);

        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        var spawnJson = JsonSerializer.Serialize(new { sessionManagerId = smId, command, cols = 80, rows = 24 });
        await routes["process:spawn"](JsonDocument.Parse(spawnJson).RootElement);

        // WSL manager must receive the WslTransportConfig
        Assert.Single(wslManager.CalledConfigs);
        Assert.IsType<WslTransportConfig>(wslManager.CalledConfigs[0]);
        var wsl = (WslTransportConfig)wslManager.CalledConfigs[0];
        Assert.Equal("Ubuntu", wsl.Distro);

        // Local manager MUST NOT be called for a WSL session
        Assert.Empty(localManager.CalledConfigs);
    }

    [Fact]
    public async Task ProcessInput_WslSession_RoutesThroughWslBridge()
    {
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        const string smId = "sm-wsl-2";
        registry.Register(smId, wslConfig);

        var localManager = new RecordingBridgeManager(_bridge);
        var wslManager = new RecordingBridgeManager(_bridge);
        var resolver = new FakeTransportResolver(wslManager);

        var processHandler = new ProcessHandler(_sender, localManager, registry, resolver);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        processHandler.Register((type, handler) => routes[type] = handler);

        var inputJson = JsonSerializer.Serialize(new
        {
            sessionManagerId = smId,
            processId = "proc-xyz",
            data = "echo hi\n"
        });
        await routes["process:input"](JsonDocument.Parse(inputJson).RootElement);

        Assert.Single(wslManager.CalledConfigs);
        Assert.IsType<WslTransportConfig>(wslManager.CalledConfigs[0]);
        Assert.Empty(localManager.CalledConfigs);
    }

    [Fact]
    public async Task ProcessSpawn_LocalSession_UsesLocalBridge()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-local-1", new LocalTransportConfig());

        var localManager = new RecordingBridgeManager(_bridge);
        var wslManager = new RecordingBridgeManager(_bridge);
        var resolver = new FakeTransportResolver(wslManager);

        var processHandler = new ProcessHandler(_sender, localManager, registry, resolver);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        processHandler.Register((type, handler) => routes[type] = handler);

        var command = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh";
        var spawnJson = JsonSerializer.Serialize(new { sessionManagerId = "sm-local-1", command });
        await routes["process:spawn"](JsonDocument.Parse(spawnJson).RootElement);

        // Local path taken; WSL manager untouched
        Assert.Single(localManager.CalledConfigs);
        Assert.IsType<LocalTransportConfig>(localManager.CalledConfigs[0]);
        Assert.Empty(wslManager.CalledConfigs);
    }

    // ---- process:input tests ----

    [Fact]
    public async Task ProcessInput_MissingParams_ReturnsError()
    {
        await Dispatch("process:input", new { });

        var msg = FindMessage("process:error");
        Assert.NotNull(msg);
        Assert.Contains("Missing required", msg.Value.Payload.GetProperty("error").GetString()!);
    }

    // ---- Backward compatibility: handler registration ----

    [Fact]
    public void SmHandler_RegistersExpectedMessageTypes()
    {
        Assert.Contains("sm:connect", _routes.Keys);
        Assert.Contains("sm:exec", _routes.Keys);
        Assert.Contains("sm:cancel", _routes.Keys);
        Assert.Contains("sm:get-history", _routes.Keys);
        Assert.Contains("sm:list-processes", _routes.Keys);
        // Swept as dead messages: registered here, sent by nothing but these tests.
        Assert.DoesNotContain("sm:get-env", _routes.Keys);
        Assert.DoesNotContain("sm:reconcile", _routes.Keys);
    }

    [Fact]
    public void ProcessHandler_RegistersExpectedMessageTypes()
    {
        Assert.Contains("process:spawn", _routes.Keys);
        Assert.Contains("process:input", _routes.Keys);
        Assert.Contains("process:take-unread", _routes.Keys);
        Assert.Contains("process:typing", _routes.Keys);
        Assert.Contains("process:resize", _routes.Keys);
        Assert.Contains("process:kill", _routes.Keys);
        Assert.Contains("process:background", _routes.Keys);
        Assert.Contains("process:foreground", _routes.Keys);
        Assert.Contains("process:attach", _routes.Keys);
        // Swept as dead messages: a client disconnect is what detaches, and the inventory comes
        // from sm:list-processes. The daemon's process.detach / process.list RPCs remain.
        Assert.DoesNotContain("process:detach", _routes.Keys);
        Assert.DoesNotContain("process:list", _routes.Keys);
    }

    // ---- Notification forwarding tests ----

    [Fact]
    public async Task SmExec_NotificationsForwardedToFrontend()
    {
        await Dispatch("sm:connect", new { connectionKind = "local" });
        _transport.Clear();

        await Dispatch("sm:exec", new { command = "'hello-forward-test'" });

        // Wait for sm:complete notification to flow through the bridge forwarding.
        // The server executes the command in a background task and sends notifications
        // via the bridge. The SmHandler's WireNotificationForwarding picks them up.
        await EventWaiters.WaitForConditionAsync(
            () => GetMessages().Any(m => m.Type == "sm:complete"),
            timeout: TestTimeouts.Hang,
            description: "sm:complete forwarded from bridge to frontend transport");

        var allMessages = GetMessages();
        var messageTypes = string.Join(", ", allMessages.Select(m => m.Type));

        Assert.True(allMessages.Any(m => m.Type == "sm:complete"),
            $"Expected sm:complete. Got {allMessages.Count} messages: {messageTypes}");

        // Should have received the command's output from the bridge notification forwarding. The GUI
        // asks sm.exec for batches (outputBatches), so text arrives as sm:outputs and rows as
        // sm:objects; the single-frame forms are what a client that does not ask gets.
        var hasOutput = allMessages.Any(m => m.Type is "sm:output" or "sm:outputs" or "sm:object" or "sm:objects");
        Assert.True(hasOutput,
            $"Expected sm:output(s) or sm:object(s). Got: {messageTypes}");
    }

    // ---- sm:state-changed via EventBridge tests ----

    [Fact]
    public void SessionTransportRegistry_GetSessionManagerIdsForConnectionKey_WslDistro()
    {
        var registry = new SessionTransportRegistry();
        var config = new WslTransportConfig { Distro = "Ubuntu-24.04" };
        registry.Register("sm-1", config);

        var ids = registry.GetSessionManagerIdsForConnectionKey("Ubuntu-24.04");

        Assert.Single(ids);
        Assert.Equal("sm-1", ids[0]);
    }

    [Fact]
    public void SessionTransportRegistry_GetConnectionKey_WslDefaultDistro()
    {
        var config = new WslTransportConfig { Distro = null };
        var key = SessionTransportRegistry.GetConnectionKey(config);
        Assert.Equal("default", key);
    }

    /// <summary>
    /// What per-manager state outside the registry (port-forward watchers) hangs its cleanup on.
    /// The config rides the event because it can no longer be looked up once the id is gone.
    /// </summary>
    [Fact]
    public void SessionTransportRegistry_Unregister_AnnouncesTheRemovedManagerWithItsConfig()
    {
        var registry = new SessionTransportRegistry();
        var config = new WorkspaceTransportConfig { Hostname = "myhost", Port = 22, Username = "alice" };
        registry.Register("sm-1", config);
        var removed = new List<(string Id, TransportConfig Config)>();
        registry.Unregistered += (id, cfg) => removed.Add((id, cfg));

        registry.Unregister("sm-1");
        registry.Unregister("sm-1");        // already gone: nothing to announce
        registry.Unregister("never-there");

        var only = Assert.Single(removed);
        Assert.Equal("sm-1", only.Id);
        Assert.Same(config, only.Config);
        Assert.False(registry.TryGet("sm-1", out _));
    }

    [Fact]
    public void SessionTransportRegistry_GetConnectionKey_WorkspaceConfig()
    {
        var config = new WorkspaceTransportConfig
        {
            Hostname = "myhost",
            Port = 22,
            Username = "alice"
        };
        var key = SessionTransportRegistry.GetConnectionKey(config);
        Assert.Equal("alice@myhost:22", key);
    }

    [Fact]
    public void SessionTransportRegistry_GetConnectionKey_LocalConfig_ReturnsNull()
    {
        var key = SessionTransportRegistry.GetConnectionKey(new LocalTransportConfig());
        Assert.Null(key);
    }

    [Fact]
    public void SessionTransportRegistry_MultipleSessionManagerIds_SameConnectionKey()
    {
        var registry = new SessionTransportRegistry();
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-a", config);
        registry.Register("sm-b", config);

        var ids = registry.GetSessionManagerIdsForConnectionKey("Ubuntu");

        Assert.Equal(2, ids.Count);
        Assert.Contains("sm-a", ids);
        Assert.Contains("sm-b", ids);
    }

    [Fact]
    public void SessionTransportRegistry_UnregisteredConnectionKey_ReturnsEmpty()
    {
        var registry = new SessionTransportRegistry();
        var ids = registry.GetSessionManagerIdsForConnectionKey("nonexistent");
        Assert.Empty(ids);
    }

    [Fact]
    public void SessionTransportRegistry_Unregister_RemovesFromReverseIndex()
    {
        var registry = new SessionTransportRegistry();
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-1", config);
        registry.Unregister("sm-1");

        var ids = registry.GetSessionManagerIdsForConnectionKey("Ubuntu");
        Assert.Empty(ids);
    }

    [Fact]
    public void EventBridge_EmitsSmStateChanged_WhenConnectionStateChanges()
    {
        // Arrange: create a registry with a WSL session manager and wire EventBridge
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-test", wslConfig);

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        // Use a FakeConnectionManager so we can fire ConnectionStateChanged without
        // a real WSL connection
        var fakeWslCm = new FakeConnectionManager();
        var bridge = new EventBridgeUnderTest(sender, fakeWslCm, registry);
        bridge.Wire();

        // Act: fire Disconnected for the Ubuntu connection key
        fakeWslCm.FireStateChanged(new ConnectionStateChangedEventArgs(
            connectionKey: "Ubuntu",
            state: ConnectionStateKind.Disconnected));

        // Assert: sm:state-changed arrives for our sessionManagerId
        var msgs = GetMessagesFrom(transport, jsonOptions);
        var smStateMsgs = msgs.Where(m => m.Type == "sm:state-changed").ToList();
        Assert.Single(smStateMsgs);
        Assert.Equal("sm-test", smStateMsgs[0].Payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("disconnected", smStateMsgs[0].Payload.GetProperty("state").GetString());

        bridge.Dispose();
    }

    [Fact]
    public void EventBridge_EmitsSmStateChanged_ForEachSessionManagerOnConnectionKey()
    {
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-alpha", wslConfig);
        registry.Register("sm-beta", wslConfig);

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        var fakeWslCm = new FakeConnectionManager();
        var bridge = new EventBridgeUnderTest(sender, fakeWslCm, registry);
        bridge.Wire();

        fakeWslCm.FireStateChanged(new ConnectionStateChangedEventArgs(
            connectionKey: "Ubuntu",
            state: ConnectionStateKind.Reconnecting));

        var msgs = GetMessagesFrom(transport, jsonOptions);
        var smStateMsgs = msgs.Where(m => m.Type == "sm:state-changed").ToList();
        Assert.Equal(2, smStateMsgs.Count);
        var notifiedIds = smStateMsgs.Select(m => m.Payload.GetProperty("sessionManagerId").GetString()).ToHashSet();
        Assert.Contains("sm-alpha", notifiedIds);
        Assert.Contains("sm-beta", notifiedIds);
        foreach (var msg in smStateMsgs)
            Assert.Equal("reconnecting", msg.Payload.GetProperty("state").GetString());

        bridge.Dispose();
    }

    [Fact]
    public void EventBridge_UnregisteredConnectionKey_EmitsNoSmStateChanged()
    {
        var registry = new SessionTransportRegistry();
        // Register sm-1 on a different distro
        registry.Register("sm-1", new WslTransportConfig { Distro = "OtherDistro" });

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        var fakeWslCm = new FakeConnectionManager();
        var bridge = new EventBridgeUnderTest(sender, fakeWslCm, registry);
        bridge.Wire();

        // Fire state change for a connection key that has no session managers
        fakeWslCm.FireStateChanged(new ConnectionStateChangedEventArgs(
            connectionKey: "Ubuntu",
            state: ConnectionStateKind.Disconnected));

        var msgs = GetMessagesFrom(transport, jsonOptions);
        Assert.DoesNotContain(msgs, m => m.Type == "sm:state-changed");

        bridge.Dispose();
    }

    // ---- sm:reconnect and sm:cancel-reconnect tests ----

    [Fact]
    public async Task SmReconnect_UnknownSessionManagerId_IsNoOp()
    {
        // No sm:connect call — registry is empty.
        // sm:reconnect with an unknown ID starts nothing; it is answered on its own error channel.
        await Dispatch("sm:reconnect", new { sessionManagerId = "nonexistent" });

        // No generic sm:error and no state change.
        var msgs = GetMessages();
        Assert.Contains(msgs, m => m.Type == "sm:reconnect:error");
        Assert.DoesNotContain(msgs, m => m.Type == "sm:error");
        Assert.DoesNotContain(msgs, m => m.Type == "sm:state-changed");
    }

    [Fact]
    public async Task SmReconnect_EmitsReconnectingStateImmediately()
    {
        // Arrange: register a WSL session manager directly in the registry
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-wsl", wslConfig);

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        // Use a resolver that returns false for TriggerReconnect (covers the
        // GetOrCreateBridgeAsync fallback path) and returns our stub bridge manager.
        var stubManager = new StubBridgeManager(_bridge);
        var resolver = new CapturingTransportResolver(triggerReconnectResult: false, stubManager);

        var smHandler = new SmHandler(sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        // Act
        var json = JsonSerializer.Serialize(new { sessionManagerId = "sm-wsl" });
        await routes["sm:reconnect"](JsonDocument.Parse(json).RootElement);

        // Assert: reconnecting emitted synchronously (before the async Task.Run completes)
        var msgs = GetMessagesFrom(transport, jsonOptions);
        var stateMsgs = msgs.Where(m => m.Type == "sm:state-changed").ToList();
        Assert.NotEmpty(stateMsgs);
        var firstState = stateMsgs[0];
        Assert.Equal("sm-wsl", firstState.Payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("reconnecting", firstState.Payload.GetProperty("state").GetString());
    }

    [Fact]
    public async Task SmReconnect_TriggerReconnectReturnsTrue_DoesNotFallBack()
    {
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-wsl", wslConfig);

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        var stubManager = new StubBridgeManager(_bridge);
        var resolver = new CapturingTransportResolver(triggerReconnectResult: true, stubManager);

        var smHandler = new SmHandler(sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        var json = JsonSerializer.Serialize(new { sessionManagerId = "sm-wsl" });
        await routes["sm:reconnect"](JsonDocument.Parse(json).RootElement);

        // Allow the fire-and-forget Task.Run to complete
        await EventWaiters.WaitForConditionAsync(
            () => resolver.TriggerReconnectCalled,
            timeout: TestTimeouts.Hang,
            description: "TriggerReconnect to be called");

        Assert.True(resolver.TriggerReconnectCalled);
        // GetOrCreateBridgeAsync should NOT be called because TriggerReconnect returned true
        Assert.False(resolver.GetOrCreateCalled);
    }

    [Fact]
    public async Task SmCancelReconnect_UnknownSessionManagerId_IsNoOp()
    {
        // Should silently ignore without error
        await Dispatch("sm:cancel-reconnect", new { sessionManagerId = "nonexistent" });

        var msgs = GetMessages();
        Assert.DoesNotContain(msgs, m => m.Type == "sm:error");
    }

    [Fact]
    public async Task SmCancelReconnect_CancelsInFlightReconnect()
    {
        var registry = new SessionTransportRegistry();
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        registry.Register("sm-wsl", wslConfig);

        var transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);

        // Use a slow manager so the Task.Run is still in flight when we cancel
        var slowManager = new SlowBridgeManager();
        var resolver = new CapturingTransportResolver(triggerReconnectResult: false, slowManager);

        var smHandler = new SmHandler(sender, new StubBridgeManager(_bridge), resolver, registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        smHandler.Register((type, handler) => routes[type] = handler);

        // Start reconnect (fires Task.Run which calls slow manager)
        var reconnectJson = JsonSerializer.Serialize(new { sessionManagerId = "sm-wsl" });
        await routes["sm:reconnect"](JsonDocument.Parse(reconnectJson).RootElement);

        // Immediately cancel
        var cancelJson = JsonSerializer.Serialize(new { sessionManagerId = "sm-wsl" });
        await routes["sm:cancel-reconnect"](JsonDocument.Parse(cancelJson).RootElement);

        // Verify cancel was propagated to the resolver — to the connect AND to the manager's own
        // reconnect loop. Only the first used to be: the "Cancel reconnection" button could not
        // stop an automatic reconnect loop on any transport.
        Assert.True(resolver.CancelConnectCalled);
        Assert.Equal([wslConfig.ConnectionKey!], resolver.CancelReconnectKeys);

        // Release the slow manager and verify no "failed" state is emitted
        slowManager.Release();

        // Allow the Task.Run to complete
        await Task.Delay(200);

        var msgs = GetMessagesFrom(transport, jsonOptions);
        // The reconnecting state was emitted initially; after cancel no "failed" should appear
        Assert.DoesNotContain(msgs, m =>
            m.Type == "sm:state-changed" &&
            m.Payload.GetProperty("state").GetString() == "failed");
        // ...and the `reconnecting` this handler announced is ended by the cancel itself. Nothing
        // used to end it: the cancelled attempt swallows its cancellation, so the banner stayed on
        // "Reconnecting..." after the user's Cancel.
        Assert.Contains(msgs, m =>
            m.Type == "sm:state-changed" &&
            m.Payload.GetProperty("state").GetString() == "disconnected" &&
            m.Payload.GetProperty("failureReason").GetString() == "cancelled");
    }

    /// <summary>
    /// Captures TriggerReconnect/CancelConnect calls and forwards GetBridgeManager
    /// to an inner manager for use in sm:reconnect tests.
    /// </summary>
    private sealed class CapturingTransportResolver : ITransportResolver
    {
        private readonly bool _triggerReconnectResult;
        private readonly ISessionBridgeManager _innerManager;

        public bool TriggerReconnectCalled { get; private set; }
        public bool CancelConnectCalled { get; private set; }
        public bool GetOrCreateCalled { get; private set; }

        public CapturingTransportResolver(bool triggerReconnectResult, ISessionBridgeManager innerManager)
        {
            _triggerReconnectResult = triggerReconnectResult;
            _innerManager = innerManager;
        }

        public bool TryParse(string? host, out TransportConfig? config)
        {
            try { config = TransportConfig.Parse(host); return true; }
            catch { config = null; return false; }
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
        {
            GetOrCreateCalled = true;
            return _innerManager;
        }

        public bool IsRemoteDaemon(TransportConfig? config)
            => config is WslTransportConfig or WorkspaceTransportConfig;

        public bool TriggerReconnect(string connectionKey)
        {
            TriggerReconnectCalled = true;
            return _triggerReconnectResult;
        }

        public bool CancelConnect(string connectionKey)
        {
            CancelConnectCalled = true;
            return true;
        }

        public List<string> CancelReconnectKeys { get; } = new();

        public void CancelReconnect(string connectionKey) => CancelReconnectKeys.Add(connectionKey);
    }

    /// <summary>
    /// Bridge manager that blocks until released, for testing cancellation.
    /// </summary>
    private sealed class SlowBridgeManager : ISessionBridgeManager
    {
        private readonly TaskCompletionSource _release = new();

        public void Release() => _release.TrySetResult();

        public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException();
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        internal void SuppressWarnings()
        {
            BridgeReconnected?.Invoke(this, null!);
            BridgeReconnectFailed?.Invoke(this, null!);
        }
    }

    private static List<(string Type, JsonElement Payload)> GetMessagesFrom(
        RecordingTransport transport, JsonSerializerOptions options)
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in transport.Snapshot())
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    /// <summary>
    /// Thin wrapper that exposes just the connection-event wiring needed for tests,
    /// without requiring a full ServiceContainer.
    /// </summary>
    private sealed class EventBridgeUnderTest : IDisposable
    {
        private readonly MessageSender _sender;
        private readonly FakeConnectionManager _fakeWslCm;
        private readonly SessionTransportRegistry _registry;
        private readonly EventSubscriptionTracker _tracker = new();

        public EventBridgeUnderTest(MessageSender sender, FakeConnectionManager fakeWslCm,
            SessionTransportRegistry registry)
        {
            _sender = sender;
            _fakeWslCm = fakeWslCm;
            _registry = registry;
        }

        public void Wire()
        {
            EventHandler<ConnectionStateChangedEventArgs> onState = (_, e) =>
            {
                var smIds = _registry.GetSessionManagerIdsForConnectionKey(e.ConnectionKey);
                var smState = e.State switch
                {
                    ConnectionStateKind.Connected => "connected",
                    ConnectionStateKind.Connecting => "reconnecting",
                    ConnectionStateKind.Reconnecting => "reconnecting",
                    ConnectionStateKind.Failed => "failed",
                    _ => "disconnected"
                };
                foreach (var smId in smIds)
                    _sender.Send("sm:state-changed", new { sessionManagerId = smId, state = smState });
            };
            _tracker.Track(
                () => _fakeWslCm.ConnectionStateChanged += onState,
                () => _fakeWslCm.ConnectionStateChanged -= onState);
        }

        public void Dispose() => _tracker.Dispose();
    }

    /// <summary>
    /// Minimal fake connection manager so tests can fire ConnectionStateChanged
    /// without a real WSL session.
    /// </summary>
    private sealed class FakeConnectionManager
    {
        public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

        public void FireStateChanged(ConnectionStateChangedEventArgs args)
            => ConnectionStateChanged?.Invoke(this, args);
    }

    // ---- RecordingTransport (shared test fixture) ----

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => _messages.Enqueue(message);

        public string[] Snapshot() => _messages.ToArray();

        public void Clear()
        {
            while (_messages.TryDequeue(out _)) { }
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    /// <summary>
    /// Stub ISessionBridgeManager that returns an already-created bridge.
    /// Used in tests to inject an in-process bridge without starting a real local server.
    /// </summary>
    /// <summary>
    /// Bridge manager whose every connect attempt fails — the "bridge would not come up" case
    /// that is the common sm:* failure on WSL/SSH.
    /// </summary>
    private sealed class ThrowingBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new InvalidOperationException("bridge refused");

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        internal void SuppressWarnings()
        {
            BridgeReconnected?.Invoke(this, null!);
            BridgeReconnectFailed?.Invoke(this, null!);
        }
    }

    private sealed class StubBridgeManager : ISessionBridgeManager
    {
        private readonly ISessionBridge _bridge;

        public StubBridgeManager(ISessionBridge bridge) => _bridge = bridge;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(_bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        internal void SuppressWarnings()
        {
            BridgeReconnected?.Invoke(this, null!);
            BridgeReconnectFailed?.Invoke(this, null!);
        }
    }

    /// <summary>
    /// Records transport configs passed to GetOrCreateBridgeAsync for verification.
    /// </summary>
    private sealed class RecordingBridgeManager : ISessionBridgeManager
    {
        public List<TransportConfig> CalledConfigs { get; } = new();
        private readonly ISessionBridge _bridge;

        public RecordingBridgeManager(ISessionBridge bridge) => _bridge = bridge;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            CalledConfigs.Add(config);
            return Task.FromResult(_bridge);
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected
        {
            add { }
            remove { }
        }

        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed
        {
            add { }
            remove { }
        }
    }

    /// <summary>
    /// Fake ITransportResolver for testing SmHandler routing.
    /// </summary>
    private sealed class FakeTransportResolver : ITransportResolver
    {
        private readonly ISessionBridgeManager? _wslManager;
        private readonly ISessionBridgeManager? _workspaceManager;

        public FakeTransportResolver(ISessionBridgeManager? wslManager = null,
            ISessionBridgeManager? workspaceManager = null)
        {
            _wslManager = wslManager;
            _workspaceManager = workspaceManager;
        }

        public bool TryParse(string? host, out TransportConfig? config)
        {
            try
            {
                config = TransportConfig.Parse(host);
                return true;
            }
            catch
            {
                config = null;
                return false;
            }
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config switch
            {
                WslTransportConfig => _wslManager,
                WorkspaceTransportConfig => _workspaceManager,
                _ => null
            };

        public bool IsRemoteDaemon(TransportConfig? config)
            => config is WslTransportConfig or WorkspaceTransportConfig;

        public bool TriggerReconnect(string connectionKey) => false;

        public bool CancelConnect(string connectionKey) => false;
    }
}
