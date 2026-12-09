using BeagleTerm.Utilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Notifications;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

namespace BeagleTerm.App;

/// <summary>
/// Simple event-to-message forwarding with exception guards.
/// No business logic — each lambda is a one-liner send.
/// Subscriptions go through <see cref="EventSubscriptionTracker"/>;
/// <see cref="Dispose"/> tears them all down (Fix-4).
/// </summary>
internal sealed class EventBridge : IDisposable
{
    private readonly MessageSender _sender;
    private readonly ServiceContainer _services;
    private readonly SessionTransportRegistry? _registry;
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private bool _disposed;

    public EventBridge(MessageSender sender, ServiceContainer services,
        SessionTransportRegistry? registry = null)
    {
        _sender = sender;
        _services = services;
        _registry = registry;
    }

    /// <summary>
    /// Tears down every subscription added via <see cref="WireAll"/>. Critical for
    /// the static singletons (<see cref="WorkspaceConnectionManager.Default"/>) which
    /// would otherwise retain dead handlers across MessageRouter recreation. Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        BeagleTrace.Emit(BeagleTrace.Category.Bridge, "event_bridge_dispose");
        _tracker.Dispose();
    }

    public void WireAll()
    {
        // BEAGLE_TRACE=bridge — emit one record per Wire* step so operators can
        // confirm subscription lifecycle when diagnosing event-handler leaks or
        // MessageRouter recreation regressions (Fix-4 scope).
        BeagleTrace.Emit(BeagleTrace.Category.Bridge, "wire_all_start");

        WirePtySessionEvents();
        WireCopilotEvents();
        // ACP events are NOT wired here. LocalAcpChannel owns that forwarding, so that one
        // implementation serves both a local agent and one running inside the session server
        // (see IAcpChannel). Wiring it here as well delivered every acp:delta twice, which
        // rendered as each streamed chunk doubled: "WhichWhich one one would would...".
        WireBackgroundManagerEvents();
        WireConnectionEvents();
        WireLocalHolderEvents();
        WireJobManagerEvents();
        WireNotificationEvents();
        // No layout wiring: the `desktop:layout` broadcast had no consumer (see LayoutService).

        BeagleTrace.Emit(BeagleTrace.Category.Bridge, "wire_all_complete");
    }

    private void WirePtySessionEvents()
    {
        var mgr = _services.PtySessionManager;

        EventHandler<PtyOutputEventArgs> onOutput = (_, e) =>
        {
            try { _sender.Send("pty:output", new { sessionId = e.SessionId, data = e.Data }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:output for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.OutputReceived += onOutput, () => mgr.OutputReceived -= onOutput);

        EventHandler<PtySessionCreatedEventArgs> onCreated = (_, e) =>
        {
            try { _sender.Send("pty:sessionCreated", new { sessionId = e.SessionId, command = e.Command, pid = e.Pid }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:sessionCreated for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.SessionCreated += onCreated, () => mgr.SessionCreated -= onCreated);

        EventHandler<PtySessionDetachedEventArgs> onDetached = (_, e) =>
        {
            try { _sender.Send("pty:detached", new { sessionId = e.SessionId, name = e.Name, pid = e.Pid }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:detached for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.SessionDetached += onDetached, () => mgr.SessionDetached -= onDetached);

        EventHandler<PtyRichOutputEventArgs> onRich = (_, e) =>
        {
            try { _sender.Send("pty:richOutput", new { sessionId = e.SessionId, data = e.Data }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:richOutput for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.RichOutputReceived += onRich, () => mgr.RichOutputReceived -= onRich);

        EventHandler<PtyModeChangedEventArgs> onMode = (_, e) =>
        {
            try
            {
                _sender.Send("pty:modeChanged", new
                {
                    sessionId = e.SessionId,
                    mode = e.Mode.ToString().ToLowerInvariant(),
                    reason = e.Reason.ToString()
                });
            }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:modeChanged for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.ModeChanged += onMode, () => mgr.ModeChanged -= onMode);

        EventHandler<IframeRequestEventArgs> onIframeReq = (_, e) =>
        {
            try
            {
                _sender.Send("pty:iframe:request", new
                {
                    sessionId = e.SessionId,
                    mode = e.Mode,
                    content = e.Content,
                    url = e.Url,
                    title = e.Title
                });
            }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:iframe:request for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.IframeRequested += onIframeReq, () => mgr.IframeRequested -= onIframeReq);

        EventHandler<IframeReleaseEventArgs> onIframeRel = (_, e) =>
        {
            try { _sender.Send("pty:iframe:release", new { sessionId = e.SessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:iframe:release for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.IframeReleased += onIframeRel, () => mgr.IframeReleased -= onIframeRel);

        EventHandler<IframePostMessageEventArgs> onIframeMsg = (_, e) =>
        {
            try { _sender.Send("pty:iframe:message", new { sessionId = e.SessionId, data = e.Data }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send pty:iframe:message for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.IframePostMessageReceived += onIframeMsg, () => mgr.IframePostMessageReceived -= onIframeMsg);

        EventHandler<BackgroundStartRequestEventArgs> onBgStart = (_, e) =>
        {
            try { _services.BackgroundManager.Create(e.RequestId, e.Command, e.SessionId); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to start background process for session {e.SessionId}: {ex.Message}"); }
        };
        _tracker.Track(() => mgr.BackgroundStartRequested += onBgStart, () => mgr.BackgroundStartRequested -= onBgStart);
    }

    private void WireCopilotEvents()
    {
        var cs = _services.CopilotService;

        Action<string, string> onDelta = (sessionId, content) =>
        {
            try { _sender.Send("copilot:delta", new { sessionId, content }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:delta: {ex.Message}"); }
        };
        _tracker.Track(() => cs.DeltaReceived += onDelta, () => cs.DeltaReceived -= onDelta);

        Action<string> onIdle = sessionId =>
        {
            try { _sender.Send("copilot:idle", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:idle: {ex.Message}"); }
        };
        _tracker.Track(() => cs.SessionIdle += onIdle, () => cs.SessionIdle -= onIdle);

        Action<string> onExited = sessionId =>
        {
            try { _sender.Send("copilot:exited", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:exited: {ex.Message}"); }
        };
        _tracker.Track(() => cs.SessionExited += onExited, () => cs.SessionExited -= onExited);

        Action<string, string> onError = (sessionId, error) =>
        {
            try { _sender.Send("copilot:error", new { sessionId, error }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:error: {ex.Message}"); }
        };
        _tracker.Track(() => cs.ErrorOccurred += onError, () => cs.ErrorOccurred -= onError);

        Action<string, string, string, string> onToolStart = (sessionId, toolCallId, toolName, args) =>
        {
            try { _sender.Send("copilot:toolStart", new { sessionId, toolCallId, toolName, args }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:toolStart: {ex.Message}"); }
        };
        _tracker.Track(() => cs.ToolExecutionStarted += onToolStart, () => cs.ToolExecutionStarted -= onToolStart);

        Action<string, string, string, string> onToolComplete = (sessionId, toolCallId, toolName, result) =>
        {
            try { _sender.Send("copilot:toolComplete", new { sessionId, toolCallId, toolName, result }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:toolComplete: {ex.Message}"); }
        };
        _tracker.Track(() => cs.ToolExecutionCompleted += onToolComplete, () => cs.ToolExecutionCompleted -= onToolComplete);

        Action<string, string> onReasoning = (sessionId, content) =>
        {
            try { _sender.Send("copilot:reasoning", new { sessionId, content }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:reasoning: {ex.Message}"); }
        };
        _tracker.Track(() => cs.ReasoningDeltaReceived += onReasoning, () => cs.ReasoningDeltaReceived -= onReasoning);

        Action<string> onCompactStart = sessionId =>
        {
            try { _sender.Send("copilot:compactionStart", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:compactionStart: {ex.Message}"); }
        };
        _tracker.Track(() => cs.CompactionStarted += onCompactStart, () => cs.CompactionStarted -= onCompactStart);

        Action<string> onCompactComplete = sessionId =>
        {
            try { _sender.Send("copilot:compactionComplete", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:compactionComplete: {ex.Message}"); }
        };
        _tracker.Track(() => cs.CompactionCompleted += onCompactComplete, () => cs.CompactionCompleted -= onCompactComplete);

        Action<string, string> onInputReq = (sessionId, question) =>
        {
            try { _sender.Send("copilot:inputRequest", new { sessionId, question }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:inputRequest: {ex.Message}"); }
        };
        _tracker.Track(() => cs.UserInputRequested += onInputReq, () => cs.UserInputRequested -= onInputReq);

        Action<string, BeagleTerm.Acp.AgentPermissionPrompt> onPermissionReq = (sessionId, prompt) =>
        {
            try { _sender.Send("copilot:permissionRequest", BeagleTerm.Acp.AgentPermissionPrompts.ToPayload(sessionId, prompt)); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:permissionRequest: {ex.Message}"); }
        };
        _tracker.Track(() => cs.PermissionRequested += onPermissionReq, () => cs.PermissionRequested -= onPermissionReq);

        Action<string, string, string> onPermissionResolved = (sessionId, requestId, decision) =>
        {
            try { _sender.Send("copilot:permissionResolved", new { sessionId, requestId, decision }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send copilot:permissionResolved: {ex.Message}"); }
        };
        _tracker.Track(() => cs.PermissionResolved += onPermissionResolved, () => cs.PermissionResolved -= onPermissionResolved);
    }

    private void WireBackgroundManagerEvents()
    {
        var bm = _services.BackgroundManager;

        Action<BackgroundProcess> onCompleted = proc =>
        {
            try
            {
                _sender.Send("background:completed", new { processId = proc.Id, exitCode = proc.ExitCode, cancelled = proc.WasCancelled });
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => bm.ProcessCompleted += onCompleted, () => bm.ProcessCompleted -= onCompleted);

        Action<string, TerminalOutput> onOutput = (processId, output) =>
        {
            try
            {
                var outputData = BackgroundExecutionHandler.ConvertTerminalOutput(output);
                _sender.Send("background:output:stream", new { processId, output = outputData });
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => bm.OutputReceived += onOutput, () => bm.OutputReceived -= onOutput);
    }

    /// <summary>
    /// Forwards every bridge manager's connection state as <c>connection:stateChanged</c> plus the
    /// per-session-manager <c>sm:state-changed</c> fan-out. One forwarder for the whole set: SSH,
    /// WSL and the local daemon are each just a manager here.
    ///
    /// <para>
    /// This was three hand-written copies of one payload, one per transport, and the third (local)
    /// existed because nobody had subscribed to the local manager at all: its daemon dying raised
    /// <c>BridgeReconnectFailed("local", …)</c> into the void, the user's local terminals simply
    /// stopped producing output with every indicator still reporting the last known state, and the
    /// next RPC silently spawned a fresh daemon. The local manager now reports its own state in
    /// the shared vocabulary (a drop is <c>reconnecting</c> — without which the frontend's
    /// reconnect tracker read the following <c>connected</c> as a first connect and never ran
    /// <c>rebindAfterReconnect("local")</c>), so a transport added to
    /// <see cref="ServiceContainer.BridgeManagers"/> is forwarded with no change here.
    /// </para>
    /// </summary>
    private void WireConnectionEvents()
    {
        WireReplaceFlowEvents();
        foreach (var manager in _services.BridgeManagers)
        {
            EventHandler<ConnectionStateChangedEventArgs> onState = (_, e) =>
            {
                try
                {
                    _sender.Send("connection:stateChanged", new
                    {
                        connectionKey = e.ConnectionKey,
                        state = e.State.ToString().ToLowerInvariant(),
                        attempt = e.Attempt,
                        maxAttempts = e.MaxAttempts,
                        error = e.Error,
                        // DESIGN-2: specific reason the UI can switch on to render a
                        // tailored Failed state (timeout, auth failed, host unreachable...).
                        failureReason = e.FailureReason?.ToString().ToLowerInvariant(),
                        stage = e.Stage,
                        stageMessage = e.StageMessage
                    });
                    EmitSmStateChanged(e);
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"Failed to send connection:stateChanged for {e.ConnectionKey}: {ex.Message}");
                }
            };
            _tracker.Track(
                () => manager.ConnectionStateChanged += onState,
                () => manager.ConnectionStateChanged -= onState);

            // A connection that kept an older session server (nobody approved replacing it). The
            // tab shows it until the key's next state change, with a "replace now" that sends
            // connection:replaceServer — see RemoteConnectionBase.ConfirmDeploymentAsync.
            EventHandler<OlderServerAttachedEventArgs> onOlder = (_, e) =>
            {
                try
                {
                    _sender.Send("connection:olderServerAttached", new
                    {
                        connectionKey = e.ConnectionKey,
                        localVersion = e.Notice.LocalVersion,
                        remoteVersion = e.Notice.RemoteVersion,
                        reason = e.Notice.UpgradeFailure is not null ? "upgrade-failed"
                            : e.Notice.Answer == ServerReplacementAnswer.Unanswered ? "unanswered" : "declined",
                        detail = e.Notice.UpgradeFailure,
                    });
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"Failed to send connection:olderServerAttached for {e.ConnectionKey}: {ex.Message}");
                }
            };
            _tracker.Track(
                () => manager.OlderServerAttached += onOlder,
                () => manager.OlderServerAttached -= onOlder);

            // A replace stopped waiting and started (the daemon's grace ran out, every terminal went idle, or the
            // user said now): the window turns "replaces when idle" into progress.
            EventHandler<OlderServerAttachedEventArgs> onReplacing = (_, e) =>
            {
                try { _sender.Send("connection:replaceStarted", new { connectionKey = e.ConnectionKey }); }
                catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:replaceStarted for {e.ConnectionKey}: {ex.Message}"); }
            };
            _tracker.Track(
                () => manager.OlderServerReplacing += onReplacing,
                () => manager.OlderServerReplacing -= onReplacing);

            // An automatic live upgrade (nothing cut off): a STATUS for the host's badge — upgrading, upgraded, or did
            // not happen — never a toast, a notice or an inbox entry. A failure's words travel its own error path.
            EventHandler<LiveUpgradeStatusEventArgs> onLiveUpgrade = (_, e) =>
            {
                try
                {
                    _sender.Send("connection:liveUpgrade", new
                    {
                        connectionKey = e.ConnectionKey,
                        phase = e.PhaseWord,
                        fromVersion = e.FromVersion,
                        toVersion = e.ToVersion,
                        detail = e.Detail,
                    });
                }
                catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:liveUpgrade for {e.ConnectionKey}: {ex.Message}"); }
            };
            _tracker.Track(
                () => manager.LiveUpgradeStatusChanged += onLiveUpgrade,
                () => manager.LiveUpgradeStatusChanged -= onLiveUpgrade);

            // Which daemon answers on the bridge that came back. A different one than before
            // means every session on the host died with the old daemon — a fact about the HOST,
            // said once here, instead of being rediscovered by each process's re-verify.
            // The daemon that answered BEFORE is read now, synchronously: the frontend's rebind
            // sends sm:connect on the Connected raised just before this event, and that connect
            // records the new daemon in the same ledger — read after the health round trip, the
            // "before" could already be the "after".
            var owner = manager;
            EventHandler<SessionBridgeReconnectedEventArgs> onReconnected = (_, e) =>
                _ = ReportDaemonOnReconnectAsync(e.Key, e.NewBridge, _registry?.Daemons.For(e.Key),
                    _registry?.BridgeClients.For(e.Key), owner);
            _tracker.Track(
                () => manager.BridgeReconnected += onReconnected,
                () => manager.BridgeReconnected -= onReconnected);
        }
    }

    /// <summary>
    /// Asks the reconnected bridge's daemon who it is and, when it is not the daemon that last
    /// answered for this host, sends <c>connection:daemonRestarted</c>. Best effort: a health
    /// call that fails proves nothing, and the per-session verdicts still decide every pane.
    /// </summary>
    private async Task ReportDaemonOnReconnectAsync(string connectionKey, ISessionBridge bridge, string? before,
        string? previousClient = null, ISessionBridgeManager? manager = null)
    {
        if (_registry is null || _disposed) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await bridge.SendRequestAsync("health", null, cts.Token).ConfigureAwait(false);
            if (response.IsError || response.Result is not { ValueKind: System.Text.Json.JsonValueKind.Object } result) return;
            var currentClient = result.TryGetProperty("clientId", out var clientEl)
                && clientEl.ValueKind == System.Text.Json.JsonValueKind.String ? clientEl.GetString() : bridge.ClientId;
            await SupersedePreviousConnectionAsync(connectionKey, bridge, previousClient, currentClient, cts.Token)
                .ConfigureAwait(false);
            if (!result.TryGetProperty("instanceId", out var idEl)
                || idEl.ValueKind != System.Text.Json.JsonValueKind.String) return;
            var instanceId = idEl.GetString();
            _registry.Lineage.NoteFrom(result);
            _registry.Daemons.Note(connectionKey, instanceId);
            // Unknown on either side proves nothing (the reconcile rule): only two known, different
            // daemons are a restart — and not even then when the new one took the old one's terminals
            // over by live upgrade (DaemonLineage).
            var change = SessionReconciler.ChangeSince(before, instanceId, _registry.Lineage);
            if (change is DaemonChange.Unknown or DaemonChange.Same || _disposed) return;
            var previous = before;
            if (change == DaemonChange.Upgraded)
            {
                // Every terminal it carried is still running; the reconnect's rebind reattaches each one. A quiet
                // note, never the restart warning: nothing was lost that the panes' own verdicts do not report.
                // `quiet`: an automatic upgrade that cut nothing off. Its streams still reattach (the page acts on this
                // message), but the "Session server upgraded" note is not posted: the badge's status is all it says.
                var quiet = manager?.TakeQuietUpgrade(connectionKey) == true;
                DiagnosticLog.Log($"[EventBridge] Daemon on {connectionKey} upgraded live ({previous} -> {instanceId}){(quiet ? " — quietly" : "")}");
                _sender.Send("connection:daemonUpgraded", new
                {
                    connectionKey,
                    daemonInstanceId = instanceId,
                    previousDaemonInstanceId = previous,
                    quiet,
                });
                return;
            }
            DiagnosticLog.Log($"[EventBridge] Daemon on {connectionKey} restarted ({previous} -> {instanceId})");
            _sender.Send("connection:daemonRestarted", new
            {
                connectionKey,
                daemonInstanceId = instanceId,
                previousDaemonInstanceId = previous,
                sessionManagers = _registry.GetSessionManagerIdsForConnectionKey(connectionKey).Count
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[EventBridge] Could not ask {connectionKey}'s daemon who it is: {ex.Message}");
        }
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    /// <summary>
    /// Tells a host whose link came back that this window's PREVIOUS connection to it is dead
    /// (<c>client.supersede</c>), so everything it held is released at once.
    ///
    /// <para>
    /// The host often does not know: the tablet's SSH link dropped and was back in a minute, while the
    /// hub kept the old relay half-open for six more, and with it the old connection as the live
    /// holder of every terminal. This window's new connection was refused as "held by another
    /// window" — by itself — and each pane had to be taken over by hand before it took a key. Then
    /// <c>connection:holderReleased</c> lets the page reattach the panes it was refused, with no
    /// takeover to ask for.
    /// </para>
    /// </summary>
    internal async Task SupersedePreviousConnectionAsync(string connectionKey, ISessionBridge bridge,
        string? previousClient, string? currentClient, CancellationToken ct)
    {
        if (_registry is null) return;
        if (!string.IsNullOrEmpty(currentClient)) _registry.BridgeClients.Note(connectionKey, currentClient);
        if (string.IsNullOrEmpty(previousClient) || string.Equals(previousClient, currentClient, StringComparison.Ordinal))
            return;
        try
        {
            var args = Window.Params();
            args["clientIds"] = new[] { previousClient };
            var reply = await bridge.SendRequestAsync("client.supersede", args, ct).ConfigureAwait(false);
            // An older daemon has no such method: nothing changes, and a takeover still works.
            if (reply.IsError || reply.Result is not { ValueKind: System.Text.Json.JsonValueKind.Object } r
                || !r.TryGetProperty("superseded", out var list) || list.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;
            var released = list.EnumerateArray()
                .Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
                .Select(x => x.GetString()!)
                .ToArray();
            if (released.Length == 0 || _disposed) return;
            DiagnosticLog.Log($"[EventBridge] {connectionKey}: ended this window's earlier connection {string.Join(", ", released)}");
            _sender.Send("connection:holderReleased", new { connectionKey, clientIds = released });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[EventBridge] Could not tell {connectionKey} our earlier connection is gone: {ex.Message}");
        }
    }

    /// <summary>
    /// Fans out sm:state-changed to every sessionManagerId registered against
    /// the connection key in <paramref name="e"/>. No-op when no registry is wired
    /// or no session managers are on that connection.
    /// </summary>
    private void EmitSmStateChanged(ConnectionStateChangedEventArgs e)
    {
        if (_registry is null) return;

        var smIds = _registry.GetSessionManagerIdsForConnectionKey(e.ConnectionKey);
        if (smIds.Count == 0) return;

        var smState = e.State switch
        {
            ConnectionStateKind.Connected => "connected",
            ConnectionStateKind.Connecting => "reconnecting",
            ConnectionStateKind.Reconnecting => "reconnecting",
            ConnectionStateKind.Failed => "failed",
            _ => "disconnected"
        };
        var failureReason = e.FailureReason?.ToString().ToLowerInvariant();

        foreach (var smId in smIds)
        {
            try
            {
                _sender.Send("sm:state-changed", new
                {
                    sessionManagerId = smId,
                    state = smState,
                    failureReason
                });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Failed to send sm:state-changed for {smId}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The Drain → Replace → Continue flows (<see cref="ReplaceFlows"/>): each flow's phase and counts as
    /// <c>connection:replaceFlow</c>, each held request as <c>process:drainHeld</c> (keyed by the spawn's correlation id, like
    /// <c>process:slotWaiting</c>), each released hold as <c>process:drainReleased</c>. The flows are process-wide and
    /// outlive this bridge (a page reload builds a new one), so the window also reads them whole with
    /// <c>connection:replaceFlows</c>.
    /// </summary>
    /// <summary>
    /// The local socket is held by a daemon this window will not use (elevated, or unidentifiable): the window's banner
    /// (<c>LocalHolderBar.svelte</c>) shows it, with "Stop it and start fresh". Sent once per change, and once with
    /// <c>held: false</c> when a connect succeeds. <c>connection:getLocalHolder</c> answers the same for a page that
    /// loaded after it was raised.
    /// </summary>
    private void WireLocalHolderEvents()
    {
        var local = _services.LocalBridgeManager;
        EventHandler<Pty.Transport.LocalDaemonHolder?> onHolder = (_, holder) =>
        {
            try { _sender.Send("connection:localHolder", Handlers.LocalHolderHandler.Payload(holder)); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:localHolder: {ex.Message}"); }
        };
        _tracker.Track(() => local.RefusedHolderChanged += onHolder, () => local.RefusedHolderChanged -= onHolder);
    }

    private void WireReplaceFlowEvents()
    {
        var flows = ReplaceFlows.Default;
        EventHandler<ReplaceFlowChange> onChange = (_, change) =>
        {
            try
            {
                if (change.Flow is { } flow) _sender.Send("connection:replaceFlow", flow.Wire());
                if (change.Held is { } held)
                {
                    if (change.Released is { } outcome)
                        _sender.Send("process:drainReleased", new
                        {
                            heldId = held.Id,
                            correlationId = held.Request.CorrelationId,
                            connectionKey = held.Key,
                            outcome = ReplaceFlows.OutcomeWord(outcome),
                        });
                    else _sender.Send("process:drainHeld", ReplaceFlows.HeldWire(held, change.Flow));
                }
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] replace flow forward failed: {ex.Message}"); }
        };
        _tracker.Track(() => flows.Changed += onChange, () => flows.Changed -= onChange);
    }

    private void WireJobManagerEvents()
    {
        var jobManager = _services.SessionManager.JobManager;

        Action<BeagleJob> onCreated = job =>
        {
            try
            {
                _sender.Send("job:discovered", new
                {
                    id = job.Id,
                    instanceId = job.InstanceId.ToString(),
                    name = job.Name,
                    state = job.State.ToString(),
                    hasMoreData = job.HasMoreData,
                    command = job.Command,
                    startTime = job.StartTime,
                    endTime = job.EndTime
                });
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => jobManager.JobCreated += onCreated, () => jobManager.JobCreated -= onCreated);

        Action<BeagleJob> onStateChanged = job =>
        {
            try
            {
                _sender.Send("job:stateChanged", new
                {
                    instanceId = job.InstanceId.ToString(),
                    state = job.State.ToString(),
                    hasMoreData = job.HasMoreData,
                    endTime = job.EndTime
                });
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => jobManager.JobStateChanged += onStateChanged, () => jobManager.JobStateChanged -= onStateChanged);

        Action<Guid> onRemoved = instanceId =>
        {
            try { _sender.Send("job:removed", new { instanceId = instanceId.ToString() }); }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => jobManager.JobRemoved += onRemoved, () => jobManager.JobRemoved -= onRemoved);

        Action<int, Guid> onOutput = (jobId, instanceId) =>
        {
            try
            {
                _sender.Send("job:outputAvailable", new
                {
                    id = jobId,
                    instanceId = instanceId.ToString()
                });
            }
            catch (Exception ex) { DiagnosticLog.Log($"[EventBridge] Event handler error: {ex}"); }
        };
        _tracker.Track(() => jobManager.JobOutputAvailable += onOutput, () => jobManager.JobOutputAvailable -= onOutput);
    }

    private void WireNotificationEvents()
    {
        var ns = _services.NotificationService;

        Action<Notification> onNotif = notification =>
        {
            try { _sender.Send("notification:new", notification); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send notification: {ex.Message}"); }
        };
        _tracker.Track(() => ns.NotificationEmitted += onNotif, () => ns.NotificationEmitted -= onNotif);
    }
}
