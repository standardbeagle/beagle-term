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

    private void WireBackgroundManagerEvents()
    {
        var bm = _services.BackgroundManager;

        Action<BackgroundProcess> onCompleted = proc =>
        {
            try
            {
                _sender.Send("background:completed", new { processId = proc.Id, exitCode = proc.ExitCode, cancelled = proc.WasCancelled, outcome = proc.Outcome?.Wire() });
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
                        stageMessage = e.StageMessage,
                        // What the host lacks and the command that fixes it (failureReason hostsetupneeded).
                        setup = e.Setup?.ForClient(),
                        // The host outlasted the reconnect ramp and is probed until it is back: shown calmly, with
                        // when it was last there, never as a failure.
                        away = e.Away,
                        lastSeen = e.LastSeen?.ToUnixTimeMilliseconds(),
                        // Which disconnect of the user's this is: an open pressed after it names it (UserOpen).
                        disconnectId = e.DisconnectId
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

            // What the host lacked is there: the window connects again, as Try again would.
            EventHandler<string> onSetup = (_, key) =>
            {
                try { _sender.Send("connection:setupResolved", new { connectionKey = key }); }
                catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:setupResolved for {key}: {ex.Message}"); }
            };
            _tracker.Track(
                () => manager.HostSetupResolved += onSetup,
                () => manager.HostSetupResolved -= onSetup);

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

            // A host that keeps an early build for now: a STATUS for its tag (which build, until when), never a message.
            EventHandler<EarlyBuildAttachedEventArgs> onEarly = (_, e) =>
            {
                try
                {
                    _sender.Send("connection:earlyBuildAttached", new
                    {
                        connectionKey = e.ConnectionKey,
                        build = e.Mark.Build,
                        until = e.Mark.Until.ToUnixTimeMilliseconds(),
                    });
                }
                catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:earlyBuildAttached for {e.ConnectionKey}: {ex.Message}"); }
            };
            _tracker.Track(
                () => manager.EarlyBuildAttached += onEarly,
                () => manager.EarlyBuildAttached -= onEarly);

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
            EventHandler<SessionBridgeReconnectedEventArgs> onReconnected = (_, e) =>
                _ = ReportDaemonOnReconnectAsync(e.Key, e.NewBridge, _registry?.Daemons.For(e.Key));
            _tracker.Track(
                () => manager.BridgeReconnected += onReconnected,
                () => manager.BridgeReconnected -= onReconnected);

            // However it was made: a reconnect, or a connect after the user disconnected a host whose link had
            // dropped. The host may still hold the connection before it. Which one that was is read now, for the
            // same reason as the daemon above.
            EventHandler<SessionBridgeConnectedEventArgs> onConnected = (_, e) =>
            {
                if (e.Config.ConnectionKey is { } key)
                    _ = EndPreviousConnectionAsync(key, e.Bridge, _registry?.BridgeClients.For(key));
            };
            _tracker.Track(
                () => manager.BridgeConnected += onConnected,
                () => manager.BridgeConnected -= onConnected);
        }
    }

    /// <summary>
    /// Asks the reconnected bridge's daemon who it is and, when it is not the daemon that last
    /// answered for this host, sends <c>connection:daemonRestarted</c>. Best effort: a health
    /// call that fails proves nothing, and the per-session verdicts still decide every pane.
    /// </summary>
    private async Task ReportDaemonOnReconnectAsync(string connectionKey, ISessionBridge bridge, string? before)
    {
        if (_registry is null || _disposed) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var response = await bridge.SendRequestAsync("health", null, cts.Token).ConfigureAwait(false);
            if (response.IsError || response.Result is not { ValueKind: System.Text.Json.JsonValueKind.Object } result) return;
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
                DiagnosticLog.Log($"[EventBridge] Daemon on {connectionKey} upgraded live ({previous} -> {instanceId})");
                _sender.Send("connection:daemonUpgraded", new
                {
                    connectionKey,
                    daemonInstanceId = instanceId,
                    previousDaemonInstanceId = previous,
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

    private async Task EndPreviousConnectionAsync(string connectionKey, ISessionBridge bridge, string? previousClient)
    {
        if (string.IsNullOrEmpty(previousClient) || _disposed) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await SupersedePreviousConnectionAsync(connectionKey, bridge, previousClient, bridge.ClientId, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { DiagnosticLog.Log($"[EventBridge] {connectionKey} did not answer about our earlier connection"); }
    }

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

        // This computer's server is being started, stopped answering, or is well again: LocalServerBar.svelte.
        var start = local.ServerStart;
        void SendServer()
        {
            try { _sender.Send("connection:localServer", Handlers.LocalHolderHandler.ServerPayload(local)); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send connection:localServer: {ex.Message}"); }
        }
        EventHandler onStart = (_, _) => SendServer();
        EventHandler<Pty.Transport.LocalSessionBridgeManager.Silent?> onAnswering = (_, _) => SendServer();
        _tracker.Track(() => start.Changed += onStart, () => start.Changed -= onStart);
        _tracker.Track(() => local.NotAnsweringChanged += onAnswering, () => local.NotAnsweringChanged -= onAnswering);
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
