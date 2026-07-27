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

        WireProcessWatcherEvents();
        WirePtySessionEvents();
        WireCopilotEvents();
        WireAcpEvents();
        WireBackgroundManagerEvents();
        WireConnectionEvents();
        WireJobManagerEvents();
        WireNotificationEvents();
        WireLayoutEvents();

        BeagleTrace.Emit(BeagleTrace.Category.Bridge, "wire_all_complete");
    }

    private void WireProcessWatcherEvents()
    {
        Action<ProcessUpdate> onUpdated = update =>
        {
            try
            {
                _sender.Send("process:updated", new
                {
                    pid = update.Pid,
                    processName = update.ProcessName,
                    cpuPercent = update.CpuPercent,
                    workingSet = update.WorkingSet,
                    threadCount = update.ThreadCount,
                    handleCount = update.HandleCount
                });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Failed to send process:updated: {ex.Message}");
            }
        };
        _tracker.Track(
            () => _services.ProcessWatcher.ProcessUpdated += onUpdated,
            () => _services.ProcessWatcher.ProcessUpdated -= onUpdated);

        Action<int> onExited = pid =>
        {
            try { _sender.Send("process:exited", new { pid }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send process:exited: {ex.Message}"); }
        };
        _tracker.Track(
            () => _services.ProcessWatcher.ProcessExited += onExited,
            () => _services.ProcessWatcher.ProcessExited -= onExited);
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
    }

    private void WireAcpEvents()
    {
        var acp = _services.AcpService;

        Action<string, string> onDelta = (sessionId, content) =>
        {
            try { _sender.Send("acp:delta", new { sessionId, content }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:delta: {ex.Message}"); }
        };
        _tracker.Track(() => acp.DeltaReceived += onDelta, () => acp.DeltaReceived -= onDelta);

        Action<string, string> onReasoning = (sessionId, content) =>
        {
            try { _sender.Send("acp:reasoning", new { sessionId, content }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:reasoning: {ex.Message}"); }
        };
        _tracker.Track(() => acp.ReasoningDeltaReceived += onReasoning, () => acp.ReasoningDeltaReceived -= onReasoning);

        Action<string> onIdle = sessionId =>
        {
            try { _sender.Send("acp:idle", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:idle: {ex.Message}"); }
        };
        _tracker.Track(() => acp.SessionIdle += onIdle, () => acp.SessionIdle -= onIdle);

        Action<string, string> onError = (sessionId, error) =>
        {
            try { _sender.Send("acp:error", new { sessionId, error }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:error: {ex.Message}"); }
        };
        _tracker.Track(() => acp.ErrorOccurred += onError, () => acp.ErrorOccurred -= onError);

        Action<string> onExited = sessionId =>
        {
            try { _sender.Send("acp:exited", new { sessionId }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:exited: {ex.Message}"); }
        };
        _tracker.Track(() => acp.SessionExited += onExited, () => acp.SessionExited -= onExited);

        Action<string, string, string, string> onToolStart = (sessionId, toolCallId, title, argsJson) =>
        {
            try { _sender.Send("acp:toolStart", new { sessionId, toolCallId, toolName = title, args = argsJson }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:toolStart: {ex.Message}"); }
        };
        _tracker.Track(() => acp.ToolExecutionStarted += onToolStart, () => acp.ToolExecutionStarted -= onToolStart);

        Action<string, string, string, string> onToolComplete = (sessionId, toolCallId, title, status) =>
        {
            try { _sender.Send("acp:toolComplete", new { sessionId, toolCallId, toolName = title, result = status }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:toolComplete: {ex.Message}"); }
        };
        _tracker.Track(() => acp.ToolExecutionCompleted += onToolComplete, () => acp.ToolExecutionCompleted -= onToolComplete);

        Action<string, string> onPermission = (sessionId, requestJson) =>
        {
            try { _sender.Send("acp:permissionRequest", new { sessionId, request = requestJson }); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send acp:permissionRequest: {ex.Message}"); }
        };
        _tracker.Track(() => acp.PermissionRequested += onPermission, () => acp.PermissionRequested -= onPermission);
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

    private void WireConnectionEvents()
    {
        var cm = WorkspaceConnectionManager.Default;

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
        _tracker.Track(() => cm.ConnectionStateChanged += onState, () => cm.ConnectionStateChanged -= onState);

        // DESIGN-2: wire WSL connection state (parallels WorkspaceConnectionManager) so the
        // Connecting→Failed(Timeout) path surfaces to the UI for wsl:// hosts as well.
        var wslCm = WslConnectionManager.Default;
        EventHandler<ConnectionStateChangedEventArgs> onWslState = (_, e) =>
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
                    failureReason = e.FailureReason?.ToString().ToLowerInvariant(),
                    stage = e.Stage,
                    stageMessage = e.StageMessage
                });
                EmitSmStateChanged(e);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Failed to send connection:stateChanged (wsl) for {e.ConnectionKey}: {ex.Message}");
            }
        };
        _tracker.Track(() => wslCm.ConnectionStateChanged += onWslState, () => wslCm.ConnectionStateChanged -= onWslState);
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

    private void WireLayoutEvents()
    {
        var layout = _services.LayoutService;

        EventHandler<BeagleTerm.Layout.LayoutSnapshot> onLayout = (_, snapshot) =>
        {
            try { _sender.Send("desktop:layout", LayoutWire.ToLayoutPayload(snapshot)); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to send desktop:layout: {ex.Message}"); }
        };
        _tracker.Track(() => layout.LayoutChanged += onLayout, () => layout.LayoutChanged -= onLayout);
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

        Action<PipeRoute, string> onRouted = (route, message) =>
        {
            try
            {
                switch (route.Target)
                {
                    case PtyPipeTarget pty:
                        _services.PtySessionManager.GetSession(pty.SessionId)?.Write(message + "\n");
                        break;
                    case CommandPipeTarget cmd:
                        var cmdLine = cmd.CommandTemplate.Replace("{message}", message);
                        DiagnosticLog.Log($"PipeRoute command: {cmdLine}");
                        break;
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Failed to deliver pipe route message: {ex.Message}");
            }
        };
        _tracker.Track(() => ns.PipeRouter.MessageRouted += onRouted, () => ns.PipeRouter.MessageRouted -= onRouted);
    }
}
