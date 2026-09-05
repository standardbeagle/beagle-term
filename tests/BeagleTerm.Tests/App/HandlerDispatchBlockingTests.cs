using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Guards against head-of-line blocking on the transport read thread.
///
/// <see cref="MessageDispatcher"/> invokes handlers fire-and-forget, but an async method
/// runs on its CALLER's thread until its first genuine await — and a handler that returns
/// <c>Task.CompletedTask</c> after a blocking call never has one. Such a handler holds the
/// WebSocket read loop for its entire duration, so no further frontend message (including
/// every queued keystroke) can even be READ until it finishes.
///
/// This is not hypothetical: profiling caught <c>getEnvironment</c> holding that thread for
/// 1.18s against a local session, because <c>ISessionContext.GetEnvironmentInfo()</c> is
/// synchronous over a bridge RPC (<c>...Async().GetAwaiter().GetResult()</c>).
///
/// The property under test is narrow and behavioural: invoking the route must RETURN
/// promptly, leaving the work outstanding on the returned Task. It deliberately does not
/// assert how that is achieved (Task.Run today, a genuinely async ISessionContext later).
/// </summary>
public sealed class HandlerDispatchBlockingTests : IDisposable
{
    /// <summary>
    /// How long the caller may spend inside the route before we call it blocked. The gate
    /// below never completes on its own, so a blocking handler would hang indefinitely —
    /// any small value distinguishes the two. Generous enough to absorb CI scheduling jitter.
    /// </summary>
    private const int MaxSynchronousMs = 2_000;

    private readonly RecordingTransport _transport;
    private readonly MessageDispatcher _dispatcher;
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _bridgeManager;
    private readonly SessionContextManager _contextManager;
    private readonly string _storeDir;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public HandlerDispatchBlockingTests()
    {
        _transport = new RecordingTransport();
        _dispatcher = new MessageDispatcher(_transport);
        _sessionManager = new SessionManager();
        _bridgeManager = new FakeBridgeManager();
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        // The session the probes name explicitly. An absent sessionId means the LOCAL session,
        // which this fixture does not have (no local bridge manager), so every probe names this one.
        _contextManager.RegisterBridgeSession("default", new WslTransportConfig { Distro = "Ubuntu" });

        new EnvironmentHandler(_dispatcher.Sender, _contextManager, _dispatcher.JsonOptions)
            .Register((type, h) => _routes[type] = h);

        // Explicit temp db: SessionStore's parameterless ctor points at the developer's real
        // ~/.config/beagleterm/sessions.db, which a test must never touch.
        _storeDir = Path.Combine(Path.GetTempPath(), $"beagle-dispatch-test-{Guid.NewGuid():N}");
        new HistoryHandler(
                _dispatcher.Sender,
                _contextManager,
                new BeagleTerm.Store.SessionStore(Path.Combine(_storeDir, "sessions.db")))
            .Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        // Release anything still parked on the gate so no test thread is left hanging.
        _bridgeManager.Bridge.RequestGate?.TrySetResult();
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _dispatcher.Dispose();
        try { Directory.Delete(_storeDir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Invokes a route on a dedicated thread while its bridge RPC is held open, and reports
    /// whether that thread got back out of the call.
    ///
    /// A dedicated thread (rather than timing the call inline) is what makes a regression
    /// FAIL instead of HANG: a handler that blocks would never return, since the gate is
    /// deliberately never completed during the measurement. The caller here just stops
    /// waiting, and the sacrificial thread — background, so it cannot keep the process
    /// alive — is released by the gate in <see cref="Dispose"/>.
    /// </summary>
    private (bool Returned, TimeSpan CallerTime, Task? Route) InvokeAndWaitForReturn(
        string route, object payload)
    {
        // Never completed during the measurement: the RPC stays outstanding, so any time
        // the caller spends inside the route is time the read thread would have been stalled.
        _bridgeManager.Bridge.RequestGate = new TaskCompletionSource();

        var element = JsonDocument.Parse(JsonSerializer.Serialize(payload)).RootElement;

        Task? routeTask = null;
        using var returned = new ManualResetEventSlim(false);
        var sw = Stopwatch.StartNew();

        var thread = new Thread(() =>
        {
            try { routeTask = _routes[route](element); }
            finally { returned.Set(); }
        })
        { IsBackground = true, Name = $"dispatch-probe-{route}" };
        thread.Start();

        var completed = returned.Wait(MaxSynchronousMs);
        sw.Stop();

        return (completed, sw.Elapsed, routeTask);
    }

    [Fact]
    public async Task GetEnvironment_DoesNotBlockCallerWhileBridgeRpcIsOutstanding()
    {
        var (returned, callerTime, route) = InvokeAndWaitForReturn("getEnvironment", new { sessionId = "default" });

        Assert.True(returned,
            $"getEnvironment did not return within {MaxSynchronousMs}ms while its bridge RPC " +
            "was outstanding — it is running inline. Dispatched from MessageDispatcher that " +
            "is the transport READ thread, so every queued keystroke waits behind it. " +
            "Offload to the pool (or make the path genuinely async).");

        Assert.True(callerTime.TotalMilliseconds < MaxSynchronousMs);

        // The work must still be outstanding — deferred, not silently skipped.
        Assert.NotNull(route);
        Assert.False(route!.IsCompleted);

        _bridgeManager.Bridge.RequestGate!.TrySetResult();
        await route;
    }

    [Fact]
    public async Task GetHistory_DoesNotBlockCallerWhileBridgeRpcIsOutstanding()
    {
        var (returned, callerTime, route) = InvokeAndWaitForReturn("getHistory", new { sessionId = "default" });

        Assert.True(returned,
            $"getHistory did not return within {MaxSynchronousMs}ms while its bridge RPC was " +
            "outstanding — it is running inline on the transport read thread.");

        Assert.True(callerTime.TotalMilliseconds < MaxSynchronousMs);
        Assert.NotNull(route);
        Assert.False(route!.IsCompleted);

        _bridgeManager.Bridge.RequestGate!.TrySetResult();
        await route;
    }

    // env:list is deliberately NOT covered: GetEnvironmentVariables() delegates to the
    // local env context rather than the bridge, so it cannot block on the gate and the
    // assertion could never fail. It is offloaded in EnvironmentHandler for consistency,
    // not because it is currently a blocking path.

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
#pragma warning disable CS0067 // Required by IMessageTransport
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067

        public void Send(string message)
        {
            lock (Messages) Messages.Add(message);
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
