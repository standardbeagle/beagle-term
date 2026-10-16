using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Notifications;
using BeagleTerm.Layout;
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
    private readonly ConcurrentDictionary<string, string> _backgroundedExecutions;
    private readonly LayoutService _layout;
    private readonly Action<ISessionBridge>? _wireLocalBridge;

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
        ConcurrentDictionary<string, string> backgroundedExecutions,
        LayoutService layout,
        Action<ISessionBridge>? wireLocalBridge = null)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = sessionContextManager;
        _backgroundManager = backgroundManager;
        _ptySessionManager = ptySessionManager;
        _notificationService = notificationService;
        _backgroundedExecutions = backgroundedExecutions;
        _layout = layout;
        _wireLocalBridge = wireLocalBridge;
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
        // First, before anything: the await on the bridge below completes synchronously once the
        // local bridge is up, so without this everything after it — building the in-process
        // companion Session, a whole PowerShellHost (seconds cold), plus the PATH lookup — ran on
        // the transport read thread. An installed build logged it holding that thread 10.4s.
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

        if (!available)
        {
            _sender.ReplyErrorAs("session:error", ids,
                "Local session server binary not found. Run: dotnet build src/BeagleTerm.SessionServer");
            return;
        }

        if (_sessionContextManager.CurrentLocalBridge is { } bridge)
            _wireLocalBridge?.Invoke(bridge);

        // Replace-on-register: a reload's restore and a rebind both re-create the companion
        // session for a sessionManagerId that is still registered from the previous page.
        // Overwriting the alias used to orphan the previous companion — its in-process
        // runspace and its bridge context leaked for the rest of the backend process's life.
        if (!string.IsNullOrEmpty(sessionManagerId)
            && _sessionContextManager.TryGetAliasedSessionId(sessionManagerId, out var staleSessionId))
        {
            _sessionContextManager.UnregisterSession(staleSessionId);
            if (_sessionManager.GetSession(staleSessionId) is not null)
                _sessionManager.CloseSession(staleSessionId);
        }

        // Create an in-process Session as companion (used by control socket, plugins,
        // and background execution until those are migrated to the bridge).
        var session = _sessionManager.CreateSession(name);

        // All local sessions are routed through the local SessionServer bridge.
        _sessionContextManager.RegisterLocalBridgeSession(session.Id, sessionManagerId);

        _sender.ReplyAs("session:created", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = session.Id, ["name"] = session.Name, ["processId"] = processId,
        });
    }

    private async Task HandleCloseSessionAsync(JsonElement payload)
    {
        // Closing disposes the companion's runspace — not something to do on the read thread.
        await HandlerYield.OffReadThread();
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        _sessionContextManager.UnregisterSession(sessionId);

        // Local bridge sessions also have an in-process Session to close
        if (_sessionManager.GetSession(sessionId) is not null)
            _sessionManager.CloseSession(sessionId);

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
        await Task.WhenAll(_sessionContextManager.GetBoundSessions().Select(async bound =>
        {
            var (sessionManagerId, bridge) = bound;
            try
            {
                await bridge.SendRequestAsync("sm.disconnect",
                    new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId },
                    disconnectBudget.Token);
            }
            catch (Exception ex)
            {
                // A reset must not fail on one unreachable host; the layout clear below still
                // retires the GUI's record of it.
                DiagnosticLog.Log($"[TerminalExecutionHandler] closeAllSessions: sm.disconnect for {sessionManagerId} failed: {ex.Message}");
            }
        }));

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
        _layout.Clear();

        _backgroundedExecutions.Clear();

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
    /// A session this handler does not hold (a remote tab's, whose module loads on its own host)
    /// is an error, not <c>loaded = false</c>: "cannot tell" must not raise a load-failure warning.
    /// </para>
    /// </summary>
    private async Task HandleBashModeStatusAsync(JsonElement payload)
    {
        // With no sessionId this BUILDS the default session (a PowerShellHost) on first use.
        await HandlerYield.OffReadThread();
        const string method = "bashMode:status";
        var ids = RequestIds.From(payload);
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl)
            ? sidEl.GetString()
            : null;

        var session = sessionId != null
            ? _sessionManager.GetSession(sessionId)
            : _sessionManager.GetOrCreateDefaultSession();

        if (session == null)
        {
            _sender.ReplyError(method, ids, "No session available");
            return;
        }

        _sender.Reply(method, ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["loaded"] = session.PsBashModuleLoaded,
            ["error"] = session.PsBashLoadError,
            ["sessionId"] = session.Id
        });
    }
}
