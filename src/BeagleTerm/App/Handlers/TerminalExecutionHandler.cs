using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.App.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Notifications;
using BeagleTerm.Layout;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles the in-process session lifecycle (<c>createSession</c> / <c>closeSession</c> /
/// <c>closeAllSessions</c>) and <c>bashMode:status</c>.
///
/// <para>
/// The no-colon <c>execute</c> / <c>cancel</c> / <c>getCompletions</c> / <c>getChildren</c>
/// routes and the per-session execution queue behind them are gone: execution moved to the
/// session-manager path (<c>sm:exec</c>, <c>sm:cancel</c>, <c>sm:completions</c>,
/// <c>sm:children</c> in <see cref="SmHandler"/>) and no frontend sent the legacy names.
/// </para>
/// </summary>
internal sealed class TerminalExecutionHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly BackgroundProcessManager _backgroundManager;
    private readonly PtySessionManager _ptySessionManager;
    private readonly NotificationService _notificationService;
    private readonly IDesktopBackend _layout;
    private readonly Action<ISessionBridge>? _wireLocalBridge;
    private readonly Action<string>? _retireManager;
    private readonly Func<IEnumerable<(string SessionManagerId, ISessionBridge? Bridge)>>? _connectedManagers;

    /// <summary>
    /// What <c>closeAllSessions</c> spends, in total, telling daemons to stop their session
    /// managers before it clears the GUI state. All are asked at once; one that has not answered
    /// by then is given up on (its record is retired with the rest).
    /// </summary>
    internal static readonly TimeSpan CloseAllDisconnectBudget = TimeSpan.FromSeconds(10);

    public TerminalExecutionHandler(
        MessageSender sender,
        SessionManager sessionManager,
        SessionContextManager sessionContextManager,
        BackgroundProcessManager backgroundManager,
        PtySessionManager ptySessionManager,
        NotificationService notificationService,
        LayoutService layout,
        Action<ISessionBridge>? wireLocalBridge = null,
        Action<string>? retireManager = null,
        Func<IEnumerable<(string SessionManagerId, ISessionBridge? Bridge)>>? connectedManagers = null)
        : this(sender, sessionManager, sessionContextManager, backgroundManager, ptySessionManager,
            notificationService, new LocalDesktopBackend(layout), wireLocalBridge, retireManager, connectedManagers)
    {
    }

    public TerminalExecutionHandler(
        MessageSender sender,
        SessionManager sessionManager,
        SessionContextManager sessionContextManager,
        BackgroundProcessManager backgroundManager,
        PtySessionManager ptySessionManager,
        NotificationService notificationService,
        IDesktopBackend layout,
        Action<ISessionBridge>? wireLocalBridge = null,
        Action<string>? retireManager = null,
        Func<IEnumerable<(string SessionManagerId, ISessionBridge? Bridge)>>? connectedManagers = null)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = sessionContextManager;
        _backgroundManager = backgroundManager;
        _ptySessionManager = ptySessionManager;
        _notificationService = notificationService;
        _layout = layout;
        _wireLocalBridge = wireLocalBridge;
        _retireManager = retireManager;
        _connectedManagers = connectedManagers;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("createSession", HandleCreateSessionAsync);
        register("closeSession", HandleCloseSessionAsync);
        register("closeAllSessions", HandleCloseAllSessionsAsync);
        register("bashMode:status", HandleBashModeStatusAsync);
    }

    private async Task HandleCreateSessionAsync(JsonElement payload)
    {
        // Measured end to end, first line to reply: this is what every new and every restored
        // local tab waits on, so its cost is a number in the log rather than a guess.
        var started = PerfTrace.Now();

        // First, before anything: the await on the bridge below completes synchronously once the
        // local bridge is up, so without this everything after it ran on the transport read thread.
        await HandlerYield.OffReadThread();

        // Carries processId (and any correlation id) onto session:error / session:created so the
        // frontend can tie the outcome to the process tile that asked.
        var ids = RequestIds.From(payload);
        var name = payload.TryGetProperty("name", out var nameElement)
            ? nameElement.GetString()
            : null;

        var processId = ids.ProcessId;

        // The id the GUI knows this session by. Registered as an alias below so anything that
        // names the session manager — every SessionScope, among others — resolves to this
        // session's context. Remote sessions already converge the two ids; local did not, which
        // is why a scope naming a local session used to resolve to nothing.
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smElement)
            ? smElement.GetString()
            : null;

        // Wait for the local bridge to finish initializing (races with startup).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool available;
        try
        {
            available = await _sessionContextManager.TryInitializeLocalBridgeAsync(cts.Token);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TerminalExecutionHandler] HandleCreateSessionAsync failed: {ex}");
            _sender.ReplyErrorAs("session:error", ids, $"Local session server failed to start: {ErrorSanitizer.ForClient(ex)}");
            return;
        }
        var bridgeMs = PerfTrace.MicrosSince(started) / 1000.0;
        PerfTrace.RecordSince(CreateSessionPerfOp, started, "bridge");

        if (!available)
        {
            _sender.ReplyErrorAs("session:error", ids,
                "Local session server binary not found. Run: dotnet build src/BeagleTerm.SessionServer");
            return;
        }

        if (_sessionContextManager.CurrentLocalBridge is { } bridge)
            _wireLocalBridge?.Invoke(bridge);

        // Replace-on-register: a reload's restore and a rebind both re-create the session for a
        // sessionManagerId that is still registered from the previous page. Overwriting the alias
        // would orphan the previous context — and its bridge subscription — for the rest of the
        // backend process's life.
        if (!string.IsNullOrEmpty(sessionManagerId)
            && _sessionContextManager.TryGetAliasedSessionId(sessionManagerId, out var staleSessionId))
        {
            _sessionContextManager.UnregisterSession(staleSessionId);
        }

        // No PowerShell host here. This used to build an in-process "companion" Session — a whole
        // PowerShellHost with every service, psbash and .psbashrc — and only then reply: 6.6-10.9s
        // per tab in the installed app, more than the daemon's own session build, paid for every
        // tab on every reload. Nothing a tab does ran on it: commands, completions, history,
        // environment, jobs, variables and the PsBash status all go to the session server over
        // the bridge. So the id is minted here; it names this registration, and the daemon is
        // addressed by sessionManagerId.
        var sessionId = Guid.NewGuid().ToString();
        var sessionName = string.IsNullOrEmpty(name) ? $"Session-{sessionId[..8]}" : name;

        // All local sessions are routed through the local SessionServer bridge.
        _sessionContextManager.RegisterLocalBridgeSession(sessionId, sessionManagerId);

        _sender.ReplyAs("session:created", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId, ["name"] = sessionName, ["processId"] = processId,
        });

        PerfTrace.RecordSince(CreateSessionPerfOp, started, "total");
        DiagnosticLog.Log($"[TerminalExecutionHandler] createSession {sessionId} (sm={sessionManagerId ?? "-"}) " +
            $"answered in {PerfTrace.MicrosSince(started) / 1000.0:F1}ms (bridge wait {bridgeMs:F1}ms)");
    }

    /// <summary>
    /// <see cref="PerfTrace"/> op for <c>createSession</c>, keyed <c>bridge</c> (the wait for the
    /// local bridge) and <c>total</c> (request to <c>session:created</c>).
    /// </summary>
    internal const string CreateSessionPerfOp = "session.create";

    private async Task HandleCloseSessionAsync(JsonElement payload)
    {
        // Disposing the context drops its bridge subscription — not something for the read thread.
        await HandlerYield.OffReadThread();
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        _sessionContextManager.UnregisterSession(sessionId);

        _sender.Send("session:closed", new { sessionId });
    }

    private async Task HandleCloseAllSessionsAsync(JsonElement payload)
    {
        // Stop the DAEMON-side session managers before clearing the GUI state below, which is
        // the only record that can still address them. The bridge client belongs to the backend
        // process, not the page, so a page reset never marked those managers disconnected: they
        // were skipped by the abandonment sweep and held their runspaces for the daemon's life.
        // That accumulation is what the E2E batch backend-restarts were compensating for.
        // sm.disconnect is full stop+dispose (the "user's own end" path), correct for a reset.
        //
        // In parallel, and bounded. These used to be awaited one after another, each on the
        // bridge's own 30s silence budget, so a reset with a dozen sessions on a host that had
        // stopped answering took minutes — while the caller (the E2E fixture, which waits a few
        // seconds) had long moved on. The layout clear below then landed in the middle of the
        // NEXT test, and that test started from the previous one's restored desktop instead of an
        // empty one. A reset that cannot reach a host still retires the GUI's record of it.
        using var disconnectBudget = new CancellationTokenSource(CloseAllDisconnectBudget);
        // Every connected manager, not only the contexts that hold a bridge: a terminal tile's manager has no context
        // until something names it, and one that made no request through its context holds none. Both outlived the reset.
        var stopped = _sessionContextManager.GetBoundSessions()
            .Concat((_connectedManagers?.Invoke() ?? []).Where(m => m.Bridge is not null).Select(m => (m.SessionManagerId, Bridge: m.Bridge!)))
            .DistinctBy(m => m.SessionManagerId)
            .ToList();
        await Task.WhenAll(stopped.Select(async bound =>
        {
            var (sessionManagerId, bridge) = bound;
            try
            {
                await bridge.SendRequestAsync("sm.disconnect",
                    // A backend-wide reset owns every process: name them all (SessionManagerStopRule).
                    new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId, ["allProcesses"] = true },
                    disconnectBudget.Token);
            }
            catch (Exception ex)
            {
                // A reset must not fail on one unreachable host; the layout clear below still
                // retires the GUI's record of it.
                DiagnosticLog.Log($"[TerminalExecutionHandler] closeAllSessions: sm.disconnect for {sessionManagerId} failed: {ex.Message}");
            }
        }));

        // A stopped manager is no longer connected, so a late request that names it gets no context of its own again.
        foreach (var (sessionManagerId, _) in stopped) _retireManager?.Invoke(sessionManagerId);
        _sessionContextManager.UnregisterAll();
        _sessionManager.DisposeAll();
        _ptySessionManager.CloseAllSessions();

        // Clear jobs so stale jobs don't re-appear via listJobs on the next page load.
        // Without this, background tests that ran Start-Job leave jobs in the manager,
        // which causes sidebar auto-open in subsequent tests.
        _sessionManager.JobManager.ClearAllJobs();

        // Clear background processes so completed/running processes from prior
        // test runs don't pollute the background:list response and auto-open
        // the sidebar in subsequent tests.
        _backgroundManager.ClearAll();

        // Clear buffered notifications so the notification:list response
        // doesn't return stale notifications from prior test runs, which
        // would show the notification badge and auto-open the sidebar.
        _notificationService.ClearRecentNotifications();

        // Clear desktop layout (memory + store) so the next page load starts
        // fresh with a single default desktop. LayoutService is the authoritative
        // in-memory owner, so clearing only the store would leave stale desktops
        // in memory that restore would still return.
        try { await _layout.ClearAsync(); }
        catch (DesktopHostException ex) { DiagnosticLog.Log($"[TerminalExecutionHandler] closeAllSessions: desktop clear failed: {ex.Message}"); }

        // Force GC to reclaim native PowerShell runspace resources immediately.
        // Without this, rapid create/dispose cycles (E2E tests calling closeAllSessions
        // before each test) exhaust native handles after ~70 iterations because the
        // finalizer thread can't keep up with the allocation rate.
        GC.Collect();
        GC.WaitForPendingFinalizers();

        _sender.Send("sessions:allClosed", new { });
    }

    /// <summary>
    /// Answers <c>bashMode:status:result</c> (or <c>:error</c>), echoing the request's ids. Every
    /// mounted command input — one per desktop — asks for its own session, and the reply used to
    /// be an id-less <c>bashMode:status</c> broadcast that each of them applied: the last session
    /// to answer set (or cleared) the "PsBash failed" warning on every tab.
    /// <para>
    /// The answer is the session MANAGER's (<c>sm.status</c>), on whatever host it runs — the
    /// runspace the tab's commands are transpiled for and run on. It used to be read off the GUI's
    /// in-process companion runspace, which no command ever ran on, and with no session named it
    /// built one (a whole PowerShellHost) just to answer.
    /// </para>
    /// <para>
    /// Anything that cannot tell — an unknown session, an unreachable host, a session server too
    /// old to report the field — is an error, not <c>loaded = false</c>: "cannot tell" must not
    /// raise a load-failure warning.
    /// </para>
    /// </summary>
    private async Task HandleBashModeStatusAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        const string method = "bashMode:status";
        var ids = RequestIds.From(payload);

        BridgeSessionContext context;
        try
        {
            // Null names the local session; an unknown id is answered, never swapped for another.
            if (_sessionContextManager.GetContextForSession(ids.SessionId) is not BridgeSessionContext bridged)
            {
                _sender.ReplyError(method, ids, "No session available");
                return;
            }
            context = bridged;
        }
        catch (UnknownSessionException ex)
        {
            DiagnosticLog.Log($"[TerminalExecutionHandler] {method}: {ex.Message}");
            _sender.ReplyError(method, ids, ErrorSanitizer.ForClient(ex));
            return;
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticLog.Log($"[TerminalExecutionHandler] {method}: local session not available: {ex.Message}");
            _sender.ReplyError(method, ids, HandlerErrors.NoLocalSessionYet);
            return;
        }

        SessionRuntimeResult status;
        try
        {
            var proxy = await SessionRuntimeProxy.ForContextAsync(context);
            status = await proxy.GetStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[TerminalExecutionHandler] {method}: sm.status failed for {context.Id}: {ex}");
            _sender.ReplyError(method, ids, "Session status unavailable");
            return;
        }

        if (status.Value is not { } v
            || !v.TryGetProperty("psBashLoaded", out var loadedEl)
            || loadedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            DiagnosticLog.Log($"[TerminalExecutionHandler] {method}: no PsBash state for {context.Id}: {status.Error ?? "field absent"}");
            _sender.ReplyError(method, ids, "Session status unavailable");
            return;
        }

        _sender.Reply(method, ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["loaded"] = loadedEl.GetBoolean(),
            ["error"] = v.TryGetProperty("psBashError", out var errEl) && errEl.ValueKind == JsonValueKind.String
                ? errEl.GetString()
                : null,
            ["sessionId"] = context.Id
        });
    }
}
