using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Fake session bridge for testing BridgeSessionContext without real connections.
/// </summary>
internal sealed class FakeBridge : ISessionBridge
{
    public string Host => "fake-host";

    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
#pragma warning disable CS0067 // Event never used -- required by interface
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

    /// <summary>Requests received by this bridge, for assertion.</summary>
    public List<(string Method, object? Params)> SentRequests { get; } = [];

    /// <summary>Queue of responses to return for SendRequestAsync calls.</summary>
    public Queue<JsonRpcResponse> ResponseQueue { get; } = new();

    /// <summary>When set, SendRequestAsync will await this before returning (for timing control).</summary>
    public TaskCompletionSource? RequestGate { get; set; }

    /// <summary>The token each request was sent with, in order.</summary>
    public List<CancellationToken> SentTokens { get; } = [];

    public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        lock (_sync)
        {
            SentRequests.Add((method, @params));
            SentTokens.Add(ct);
        }

        if (RequestGate != null)
            await RequestGate.Task;

        // Requests released by one gate resume on whatever threads the pool gives them: inline one
        // at a time usually, concurrently under load. An unlocked Count-then-Dequeue then handed
        // BOTH the head reply ([True, True] where one True and one False were queued).
        lock (_sync)
        {
            if (ResponseQueue.Count > 0)
                return ResponseQueue.Dequeue();
        }

        return new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null);
    }

    private readonly Lock _sync = new();

    public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>Fire a notification to simulate incoming server data.</summary>
    public void SimulateNotification(string method, object @params)
    {
        var json = JsonSerializer.Serialize(@params, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        var element = JsonDocument.Parse(json).RootElement;
        NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, element));
    }

    public void Dispose() { }
}

/// <summary>
/// Fake bridge manager that returns a pre-configured FakeBridge.
/// </summary>
internal sealed class FakeBridgeManager : ISessionBridgeManager
{
    public FakeBridge Bridge { get; } = new();

    /// <summary>How many times a bridge was acquired by the transport's bootstrap policy.</summary>
    public int GetOrCreateCalls { get; private set; }

    /// <summary>
    /// Failures to return from <see cref="GetOrCreateBridgeAsync"/>, in order, simulating an
    /// unreachable host whose connect deadline cannot be met.
    /// </summary>
    public Queue<Exception> GetOrCreateFailures { get; } = new();

    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        GetOrCreateCalls++;
        if (GetOrCreateFailures.Count > 0)
            return Task.FromException<ISessionBridge>(GetOrCreateFailures.Dequeue());
        return Task.FromResult<ISessionBridge>(Bridge);
    }

    public void RemoveBridge(TransportConfig config) { }

    // Suppress unused event warnings -- events required by interface
    internal void SuppressWarnings()
    {
        BridgeReconnected?.Invoke(this, null!);
        BridgeReconnectFailed?.Invoke(this, null!);
    }
}

public class BridgeSessionContextTests : IDisposable
{
    private readonly FakeBridgeManager _manager;
    private readonly WslTransportConfig _wslConfig;
    private readonly BridgeSessionContext _context;

    public BridgeSessionContextTests()
    {
        _manager = new FakeBridgeManager();
        _wslConfig = new WslTransportConfig { Distro = "Ubuntu" };
        _context = new BridgeSessionContext(_manager, _wslConfig, "test-session");
    }

    public void Dispose()
    {
        _context.Dispose();
    }

    [Fact]
    public void Id_ReturnsSessionId()
    {
        Assert.Equal("test-session", _context.Id);
    }

    /// <summary>
    /// The session's agents are a sub-context (<c>ISessionContext.Agents</c>), like its files and
    /// environment variables — not a set of members the session forwards by hand to its AI
    /// context. Twenty of those passthroughs sat here, three of them (<c>ai.*</c>) with no caller.
    /// </summary>
    [Fact]
    public void AgentOperations_AreASubContext_NotPassthroughsOnTheSession()
    {
        Assert.NotNull(typeof(ISessionContext).GetProperty("Agents"));

        var passthroughs = typeof(BridgeSessionContext)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .Where(n => n.Contains("Acp") || n.Contains("AiSession") || n.Contains("AiInput"))
            .ToList();
        Assert.Empty(passthroughs);
    }

    [Fact]
    public void Host_ReturnsDistroForWsl()
    {
        Assert.Equal("Ubuntu", _context.Host);
    }

    [Fact]
    public void Host_ReturnsHostnameForWorkspace()
    {
        var wsConfig = new WorkspaceTransportConfig { Hostname = "devbox.example.com" };
        using var ctx = new BridgeSessionContext(_manager, wsConfig, "ws-session");
        Assert.Equal("devbox.example.com", ctx.Host);
    }

    [Fact]
    public void Host_ReturnsWslDefaultWhenDistroNull()
    {
        var config = new WslTransportConfig { Distro = null };
        using var ctx = new BridgeSessionContext(_manager, config, "wsl-default");
        Assert.Equal("WSL", ctx.Host);
    }


    [Fact]
    public void CachedLocation_HasNoCwdUntilTheSessionReportsOne()
    {
        // Was the literal "~", and there was a synchronous accessor handing it out. That pairing
        // is what made it dangerous: the value feeds process working directories (git invocations,
        // a PTY's start directory), and "~" is shell notation, not a path — it reached
        // Process.Start and failed with "The directory name is invalid". Unknown now reads as
        // unknown, and callers go through GetSessionLocationAsync, which fetches rather than
        // guesses. EnvironmentInfo.Cwd keeps the "~" placeholder, because that one is display text.
        Assert.Null(_context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task GetHistory_ReturnsEmptyList()
    {
        var history = await _context.GetHistoryAsync();
        Assert.Empty(history);
    }

    [Fact]
    public void ClearScreen_DoesNotThrow()
    {
        _context.ClearScreen();
    }

    [Fact]
    public void Constructor_ThrowsOnNullBridgeManager()
    {
        Assert.Throws<ArgumentNullException>(() => new BridgeSessionContext(null!, _wslConfig, "s1"));
    }

    [Fact]
    public void Constructor_ThrowsOnNullConfig()
    {
        Assert.Throws<ArgumentNullException>(() => new BridgeSessionContext(_manager, null!, "s1"));
    }

    [Fact]
    public void Constructor_ThrowsOnNullSessionId()
    {
        Assert.Throws<ArgumentNullException>(() => new BridgeSessionContext(_manager, _wslConfig, null!));
    }

    [Fact]
    public async Task ExecuteAsync_SendsPsExecuteAndStreamsOutput()
    {
        var outputs = new List<string>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        // Queue a success response for ps.execute
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        var executeTask = _context.ExecuteAsync(
            "Get-Process",
            o => outputs.Add(o.Content),
            o => objects.Add(o),
            e => errors.Add(e));

        // deliberate: yield to let ExecuteAsync subscribe to bridge notifications before SimulateNotification fires
        await Task.Delay(50);

        // Simulate output notification
        _manager.Bridge.SimulateNotification("ps.output", new
        {
            sessionId = "test-session",
            output = new { content = "process list", stream = "stdout" }
        });

        // Simulate object notification
        _manager.Bridge.SimulateNotification("ps.object", new
        {
            sessionId = "test-session",
            data = new
            {
                id = "obj-1",
                typeName = "Process",
                displayName = "dotnet",
                kind = "process",
                properties = new Dictionary<string, object>()
            }
        });

        // Simulate error notification
        _manager.Bridge.SimulateNotification("ps.error", new
        {
            sessionId = "test-session",
            error = "access denied"
        });

        // Simulate complete notification with cwd update
        _manager.Bridge.SimulateNotification("ps.complete", new
        {
            sessionId = "test-session",
            exitCode = 0,
            cwd = "/home/user/work"
        });

        await executeTask;

        Assert.Single(outputs);
        Assert.Contains("process list", outputs[0]);
        Assert.Single(objects);
        Assert.Equal("dotnet", objects[0].DisplayName);
        Assert.Single(errors);
        Assert.Equal("access denied", errors[0]);

        // CWD should be updated from ps.complete
        Assert.Equal("/home/user/work", _context.CachedLocation.Cwd);

        // Verify ps.execute was sent
        Assert.Contains(_manager.Bridge.SentRequests, r => r.Method == "ps.execute");
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsRealExitCode_FromPsComplete()
    {
        // The terminal path's client leg: ExecuteAsync must surface the exit code carried by
        // ps.complete so TerminalExecutionHandler can report a real failure instead of a hardcoded 0.
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        var executeTask = _context.ExecuteAsync(
            "git push", _ => { }, _ => { }, _ => { });

        // deliberate: yield to let ExecuteAsync subscribe before SimulateNotification fires
        await Task.Delay(50);

        _manager.Bridge.SimulateNotification("ps.complete", new
        {
            sessionId = "test-session",
            exitCode = 7,
            cwd = "/home/user/work"
        });

        var exitCode = await executeTask;
        Assert.Equal(7, exitCode);
    }

    [Fact]
    public async Task ExecuteAsync_FiltersNotificationsBySessionId()
    {
        var outputs = new List<string>();

        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        var executeTask = _context.ExecuteAsync(
            "echo test",
            o => outputs.Add(o.Content),
            _ => { },
            _ => { });

        // deliberate: yield to let ExecuteAsync subscribe to bridge notifications before SimulateNotification fires
        await Task.Delay(50);

        // Notification for a DIFFERENT session -- should be ignored
        _manager.Bridge.SimulateNotification("ps.output", new
        {
            sessionId = "other-session",
            output = new { content = "wrong session", stream = "stdout" }
        });

        // Notification for OUR session
        _manager.Bridge.SimulateNotification("ps.output", new
        {
            sessionId = "test-session",
            output = new { content = "right session", stream = "stdout" }
        });

        _manager.Bridge.SimulateNotification("ps.complete", new
        {
            sessionId = "test-session",
            exitCode = 0
        });

        await executeTask;

        Assert.Single(outputs);
        Assert.Equal("right session", outputs[0]);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsErrorWhenRpcFails()
    {
        var errors = new List<string>();

        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "session not found")));

        await _context.ExecuteAsync(
            "broken",
            _ => { },
            _ => { },
            e => errors.Add(e));

        Assert.Single(errors);
        Assert.Contains("session not found", errors[0]);
    }

    [Fact]
    public async Task Cancel_NamesTheRunningCommand()
    {
        var errors = new List<string>();
        var execute = _context.ExecuteAsync("Start-Sleep 60", _ => { }, _ => { }, errors.Add);
        await SentAsync("ps.execute");

        _context.Cancel();
        await SentAsync("ps.cancel");

        Assert.NotNull(ExecutionIdOf("ps.execute"));
        Assert.Equal(ExecutionIdOf("ps.execute"), ExecutionIdOf("ps.cancel"));

        _manager.Bridge.SimulateNotification("ps.complete", new { sessionId = "test-session", exitCode = -1, cancelled = true });
        Assert.Equal(-1, await execute.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(BridgeSessionContext.CancelledMessage, Assert.Single(errors));
    }

    [Fact]
    public async Task Cancel_BeforeTheDaemonHasAnswered_WaitsForTheAnswer()
    {
        // Bound first: until then there is no bridge to cancel over.
        await _context.GetSessionBridgeAsync();
        var gate = _manager.Bridge.RequestGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execute = _context.ExecuteAsync("Start-Sleep 60", _ => { }, _ => { }, _ => { });
        await SentAsync("ps.execute");

        _context.Cancel();
        Assert.DoesNotContain(Sent(), r => r.Method == "ps.cancel");

        gate.SetResult();
        await SentAsync("ps.cancel");
        Assert.Equal(ExecutionIdOf("ps.execute"), ExecutionIdOf("ps.cancel"));

        _manager.Bridge.SimulateNotification("ps.complete", new { sessionId = "test-session", exitCode = -1 });
        await execute.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task Cancel_OfANamedTerminalExecution_IsSmCancel()
    {
        await _context.GetSessionBridgeAsync();

        _context.Cancel("exec-7");

        await SentAsync("sm.cancel");
        Assert.Equal("exec-7", ExecutionIdOf("sm.cancel"));
        Assert.DoesNotContain(Sent(), r => r.Method == "ps.cancel");
    }

    private List<(string Method, object? Params)> Sent()
    {
        try { return [.. _manager.Bridge.SentRequests]; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return []; } // being appended to
    }

    private Task SentAsync(string method) => EventWaiters.WaitForConditionAsync(
        () => Sent().Any(r => r.Method == method), timeout: TestTimeouts.Hang, description: $"{method} sent");

    private string? ExecutionIdOf(string method) =>
        JsonSerializer.SerializeToElement(Sent().First(r => r.Method == method).Params).GetProperty("executionId").GetString();

    [Fact]
    public void Cancel_DoesNotThrowWhenBridgeNotInitialized()
    {
        // Fresh context with no prior bridge use -- Cancel should be a no-op
        using var freshCtx = new BridgeSessionContext(_manager, _wslConfig, "fresh");
        freshCtx.Cancel();
    }

    [Fact]
    public async Task ResolveLaunch_AsksTheHostInTheNamedSession_AndReturnsItsArgv()
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L,
            JsonDocument.Parse("""{"argv": ["vim", "/home/u/a b.md"]}""").RootElement, null));

        var argv = await _context.ResolveLaunchAsync("vim ~/'a b.md'", "sm-remote", "/home/u");

        Assert.Equal(new[] { "vim", "/home/u/a b.md" }, argv);
        var (_, sent) = Assert.Single(_manager.Bridge.SentRequests, r => r.Method == "ps.resolveLaunch");
        var json = JsonSerializer.SerializeToElement(sent);
        Assert.Equal("sm-remote", json.GetProperty("sessionId").GetString());
        Assert.Equal("/home/u", json.GetProperty("cwd").GetString());
    }

    // A daemon from before the method: the caller falls back to the typed words, never an error.
    [Fact]
    public async Task ResolveLaunch_OnAnOlderDaemon_IsNull()
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found")));

        Assert.Null(await _context.ResolveLaunchAsync("htop"));
    }

    // The daemon does not know the session the line was typed in: said as that, so the page can reconnect and ask again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resolve_WhenTheNamedSessionHasEnded_SaysSo(bool launch)
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.InvalidParams,
            "Session manager not found",
            JsonDocument.Parse("""{"sessionManagerId":"sm-old","daemonInstanceId":"d2"}""").RootElement)));

        var ex = await Assert.ThrowsAsync<SessionEndedException>(async () =>
        {
            if (launch) await _context.ResolveLaunchAsync("cdsp", "sm-old");
            else await _context.ResolvePtyAsync("git status", "sm-old");
        });
        Assert.Equal(SessionEndedException.Text, ErrorSanitizer.ForClient(ex));
    }

    [Theory]
    [InlineData("""{"argv": null}""")]
    [InlineData("""{"argv": []}""")]
    [InlineData("""{"argv": ["htop", 3]}""")]
    [InlineData("""{}""")]
    public async Task ResolveLaunch_WithNoUsableArgv_IsNull(string result)
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonDocument.Parse(result).RootElement, null));

        Assert.Null(await _context.ResolveLaunchAsync("htop"));
    }

    [Fact]
    public async Task ResolvePty_SendsPsResolveCommandRpc()
    {
        var resultJson = """{"recommendPty": true}""";
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (result, _) = await _context.ResolvePtyAsync("git status");

        Assert.True(result);
        Assert.Contains(_manager.Bridge.SentRequests, r => r.Method == "ps.resolveCommand");
    }

    [Fact]
    public async Task ResolvePty_PutsNoTotalDeadlineAboveTheBridgesSilenceDeadline()
    {
        // A fixed 8s here cut short both a cold bridge acquisition and the daemon's deliberate
        // wait (up to 30s) for a running command, so routing fell through to "use a PTY" while the
        // daemon was heartbeating that it was still working. The bridge's silence deadline, which
        // those heartbeats restart, is the only clock the answer runs under.
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("""{"recommendPty": false}""").RootElement, null));

        Assert.False((await _context.ResolvePtyAsync("some-function")).UsePty);

        var sent = Assert.Single(_manager.Bridge.SentTokens);
        Assert.False(sent.CanBeCanceled);
    }

    [Fact]
    public async Task ResolvePty_ThrowsOnError_NoSilentPtyFallback()
    {
        // LYoRyeFvvAOI: a silent PTY default on bridge error masked the ls misroute bug.
        // The bridge context must now PROPAGATE the error; only HandlePtyResolveCommand
        // applies a last-resort PTY default (with the error attached for the frontend).
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "error")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _context.ResolvePtyAsync("unknown"));
        Assert.Contains("ps.resolveCommand failed", ex.Message);
    }

    [Fact]
    public async Task ResolvePty_ThrowsWhenResponseMissingRecommendPty()
    {
        // A malformed response (no recommendPty) must not silently route to PTY either.
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _context.ResolvePtyAsync("unknown"));
        Assert.Contains("recommendPty", ex.Message);
    }

    /// <summary>
    /// A resolve waiting on a slow bridge holds no thread. The synchronous <c>ResolvePty</c> this
    /// replaced blocked its caller on the bridge (<c>GetAwaiter().GetResult()</c>), so each resolve
    /// in flight during a reconnect parked a pool thread for the whole reconnect, and a few of them
    /// starved the pool the read loop and heartbeats run on.
    ///
    /// <para>
    /// ONE thread starts both resolves while the bridge is held open. If a resolve blocked, that
    /// thread would never get past the first one — the second request would never be sent and the
    /// bounded wait below fails the test instead of hanging it. Both outstanding at once, then both
    /// answered once the bridge is released, is only possible if neither held the thread.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ResolvePty_OnASlowBridge_ReturnsToTheCaller_AndConcurrentResolvesHoldNoThread()
    {
        // Released requests resume in no fixed order, and under load concurrently; FakeBridge
        // hands out its queued replies under a lock.
        var gate = new TaskCompletionSource();
        _manager.Bridge.RequestGate = gate;
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("""{"recommendPty": true}""").RootElement, null));
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(2L, JsonDocument.Parse("""{"recommendPty": false}""").RootElement, null));

        try
        {
            // Neither command is on the static fast path, so both must cross the bridge.
            var (first, second) = await Task.Run(() =>
                    (_context.ResolvePtyAsync("git status"), _context.ResolvePtyAsync("some-function")))
                .WaitAsync(TestTimeouts.Hang);

            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Equal(2, _manager.Bridge.SentRequests.Count(r => r.Method == "ps.resolveCommand"));

            gate.SetResult();

            var results = await Task.WhenAll(first, second).WaitAsync(TestTimeouts.Hang);
            // Both answered. Not WHICH answer each got: the fake bridge hands its queued replies out
            // in the order the released requests resume, and under load that is not the order they
            // were sent (seen once in a loaded run: [False, True]).
            Assert.Equal([false, true], results.Select(r => r.UsePty).Order());
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task GetEnvironmentInfo_ReturnsWslInfo()
    {
        var info = await _context.GetEnvironmentInfoAsync();

        Assert.Equal(Environment.UserName, info.User);
        Assert.Equal("Ubuntu", info.Hostname);
        Assert.Equal("~", info.Cwd);
        Assert.Equal("~", info.Home);
        Assert.Equal("Unix", info.Platform);
        Assert.Equal("7.4", info.PowerShellVersion);
    }

    /// <summary>The page keeps the branch it holds over a guess, and drops it when the daemon says there is none.</summary>
    [Fact]
    public async Task GetEnvironmentInfo_SaysWhetherTheDaemonAnswered()
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, JsonDocument.Parse("{\"cwd\":\"/w/app\"}").RootElement, null));
        var answered = await _context.GetEnvironmentInfoAsync();
        Assert.Equal("/w/app", answered.Cwd);
        Assert.False(answered.Fallback);

        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(2L, null, new JsonRpcError(-32000, "The session is busy running a command")));
        Assert.True((await _context.GetEnvironmentInfoAsync()).Fallback);
    }

    [Fact]
    public async Task GetEnvironmentInfo_ReturnsWorkspaceInfo()
    {
        var wsConfig = new WorkspaceTransportConfig
        {
            Hostname = "devbox.example.com",
            Username = "deploy"
        };
        using var ctx = new BridgeSessionContext(_manager, wsConfig, "ws-session");

        var info = await ctx.GetEnvironmentInfoAsync();

        Assert.Equal("deploy", info.User);
        Assert.Equal("devbox.example.com", info.Hostname);
        Assert.Equal("Unix", info.Platform);
    }

    [Fact]
    public async Task GetEnvironmentInfo_ReflectsUpdatedCwd()
    {
        // Initially CWD is "~"
        Assert.Equal("~", (await _context.GetEnvironmentInfoAsync()).Cwd);

        // Execute a command that updates CWD via ps.complete
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        var task = _context.ExecuteAsync("cd /opt", _ => { }, _ => { }, _ => { });
        // deliberate: yield to let ExecuteAsync subscribe to bridge notifications before SimulateNotification fires
        await Task.Delay(50);

        _manager.Bridge.SimulateNotification("ps.complete", new
        {
            sessionId = "test-session",
            exitCode = 0,
            cwd = "/opt"
        });

        await task;

        Assert.Equal("/opt", (await _context.GetEnvironmentInfoAsync()).Cwd);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        _context.Dispose();
        _context.Dispose(); // Second dispose should not throw
    }

    [Fact]
    public async Task Dispose_DoesNotDisposeBridge()
    {
        // Bind the bridge first.
        await _context.GetSessionBridgeAsync();

        _context.Dispose();

        // Bridge should still be usable (not disposed)
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));
        var response = await _manager.Bridge.SendRequestAsync("test");
        Assert.False(response.IsError);
    }
}
