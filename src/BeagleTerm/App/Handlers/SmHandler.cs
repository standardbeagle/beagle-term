using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Routes sm:* frontend messages through the session bridge to the SessionServer.
/// Each sm:* message maps to the corresponding sm.* JSON-RPC method on the server.
/// Notifications from the server (sm.output, sm.object, sm.error, sm.complete)
/// are forwarded back to the frontend as sm:output, sm:object, sm:error, sm:complete.
///
/// <para>
/// This class owns what is shared — the session-manager registry, the notification router, the
/// <see cref="BridgeRequestPipeline"/> — and the execution routes (<c>sm:exec</c>,
/// <c>sm:cancel</c>, <c>sm:disconnect</c>). The connect path (<see cref="SmConnectHandler"/>),
/// the reconnect controls (<see cref="SmReconnectHandler"/>) and the read-only relays
/// (<see cref="SmQueryRelay"/>) are their own classes, registered through this one so the
/// composition root and its tests see one sm:* handler.
/// </para>
/// </summary>
internal sealed class SmHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly SessionTransportRegistry _registry;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly SmConnectHandler _connect;
    private readonly SmReconnectHandler _reconnect;
    private readonly SmQueryRelay _queries;

    /// <summary>
    /// Forwards server-side sm.* notifications to frontend sm:* messages.
    /// </summary>
    private readonly BridgeNotificationRouter _notificationRouter;

    public SmHandler(MessageSender sender, ISessionBridgeManager localBridgeManager,
        ITransportResolver transportResolver, SessionTransportRegistry? registry = null,
        SessionStore? store = null)
    {
        _sender = sender;
        _registry = registry ?? new SessionTransportRegistry();
        var routes = new SessionManagerBridgeResolver(localBridgeManager, transportResolver, _registry);
        _notificationRouter = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["sm.output"] = "sm:output",
            ["sm.object"] = "sm:object",
            ["sm.error"] = "sm:exec:error",
            ["sm.complete"] = "sm:complete",
            ["job.discovered"] = "job:discovered",
            ["job.stateChanged"] = "job:stateChanged",
            ["job.removed"] = "job:removed",
            ["job.outputAvailable"] = "job:outputAvailable",
            ["filetree.event"] = "filetree:event",
            // The daemon announcing its own deliberate stop (`server.shutdown` → a
            // `server.shuttingDown` broadcast to every attached client, carrying
            // { reason, instanceId, pid }). Nothing consumed it before, so a `tman stop-daemon`,
            // an install or an explicit replace surfaced only as a health-watchdog timeout —
            // a generic disconnect with no cause, indistinguishable from a crash or a dropped
            // network. Routed on this path deliberately: BridgeNotificationRouter injects the
            // bridge's sessionManagerId as `sessionId` (DESIGN-1a), which is what makes the
            // notice attributable when a GUI is attached to two hosts. A daemon that stopped
            // because it was told to is NOT something a retry fixes, so the frontend renders it
            // distinctly from a restart casualty (lib/stores/interruptions.svelte.ts).
            ["server.shuttingDown"] = "sm:daemon-stopped",
            // The daemon refused a NOTIFICATION for lack of room (its request answer for a
            // refused request is an error reply; a notification has no id to answer). The
            // payload names the method that was dropped, so the toast can say what was lost
            // instead of the loss passing in silence.
            ["server.busy"] = "sm:server-busy",
        },
        // About the host, so every tab on it is told — not whichever connected first.
        hostWideMethods: new HashSet<string> { "server.shuttingDown" },
        isLive: id => _registry.TryGet(id, out _),
        registry: _registry);

        Action<ISessionBridge, string?> wire = (bridge, sessionManagerId) => WireIfNeeded(bridge, sessionManagerId);
        _pipeline = new BridgeRequestPipeline(routes, wire, nameof(SmHandler));
        _connect = new SmConnectHandler(sender, transportResolver, _registry, routes, store, wire);
        _reconnect = new SmReconnectHandler(sender, transportResolver, _registry, wire);
        _queries = new SmQueryRelay(sender, _registry, _pipeline);
    }

    /// <summary>
    /// The default session manager ID, available after the first sm:connect succeeds.
    /// Null until a connection has been established.
    /// </summary>
    public string? DefaultSessionManagerId => _registry.DefaultSessionManagerId;

    /// <summary>Test seam: see <see cref="SmReconnectHandler.TrackedReconnect"/>.</summary>
    internal CancellationTokenSource? TrackedReconnect(string sessionManagerId)
        => _reconnect.TrackedReconnect(sessionManagerId);

    /// <summary>See <see cref="SmConnectHandler.DeadBridgeReconnectWait"/>.</summary>
    internal TimeSpan DeadBridgeReconnectWait
    {
        get => _connect.DeadBridgeReconnectWait;
        set => _connect.DeadBridgeReconnectWait = value;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        _connect.Register(register);
        register("sm:exec", HandleSmExecAsync);
        register("sm:cancel", HandleSmCancelAsync);
        register("sm:disconnect", HandleSmDisconnectAsync);
        // sm:get-env and sm:reconcile are gone: no frontend sent either, only their own unit
        // tests did (.claude/rules/message-naming.md, dead messages). The daemon-side
        // sm.get-env / sm.reconcile RPCs are untouched — this removes the GUI relay, not the
        // capability.
        _queries.Register(register);
        _reconnect.Register(register);
    }

    // Kept as SmHandler members for their callers outside this split; BridgeRefusals owns them.
    internal static string NoResult(string rpcMethod) => BridgeRefusals.NoResult(rpcMethod);
    internal const string SessionManagerGoneCode = BridgeRefusals.SessionManagerGoneCode;
    internal static bool IsSessionManagerGone(JsonRpcError? error) => BridgeRefusals.IsSessionManagerGone(error);
    internal static string? DaemonInstanceId(JsonElement result) => BridgeRefusals.DaemonInstanceId(result);

    /// <summary>
    /// The session manager a request addresses: the one it names, else the default. Accepts the
    /// historical <c>sessionId</c> spelling through <see cref="RequestIds.RoutingSessionId"/>, as
    /// <c>docs/api/messages.md</c> promises — reading only <c>sessionManagerId</c> silently ran
    /// a request that named its session against the default manager.
    /// </summary>
    private string? ResolveSessionManagerId(RequestIds ids)
        => ids.RoutingSessionId ?? _registry.DefaultSessionManagerId;

    /// <summary>
    /// An <c>sm:exec</c>'s failures go to <c>sm:exec:error</c> — the event the pending execution
    /// listens on, and the one the daemon's own <c>sm.error</c> notification maps to — with its
    /// <c>{ executionId, sessionId, error }</c> shape (<c>sessionId</c> here IS the session-manager
    /// id: the historical spelling the execution store keys on). Without an execution id there is
    /// no pending execution to fail, and the request falls back to <c>sm:error</c>.
    /// </summary>
    private ReplyScope ExecScope(RequestIds ids, string? sessionManagerId)
        => ids.ExecutionId is not null
            ? ReplyScope.On(_sender, "sm:exec:error", ids).WithErrorContext("sessionId", sessionManagerId)
            : ReplyScope.On(_sender, "sm:error", ids).WithErrorContext("sessionManagerId", sessionManagerId);

    private async Task HandleSmExecAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        // Bridge failures before the request is even validated still reach the pending execution.
        var scope = ReplyScope.On(_sender, "sm:exec:error", ids).WithErrorContext("sessionId", sessionManagerId);
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;

        var command = payload.TryGetProperty("command", out var cmdEl)
            ? cmdEl.GetString() : null;
        var executionId = ids.ExecutionId;
        var cwd = payload.TryGetProperty("cwd", out var cwdEl)
            ? cwdEl.GetString() : null;
        var bashMode = !payload.TryGetProperty("bashMode", out var bashEl)
            || bashEl.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(command))
        {
            // Without an executionId there is no pending execution to fail, so the request
            // itself is what gets the answer.
            ExecScope(ids, sessionManagerId).Error("Missing required 'command' parameter");
            return;
        }

        // Clearing the screen is a VIEW action, not something to run in the session.
        // TerminalExecutionHandler's legacy `execute` route had an identical branch, but
        // execution moved to this session-manager path (that route is gone now), so `cls`
        // was being executed for real — Clear-Host then reached a PowerShell host with no
        // console and threw
        // "Exception setting CursorPosition: ... does not support user interaction",
        // leaving the error on screen and clearing nothing.
        var trimmed = command.Trim().ToLowerInvariant();
        if (trimmed is "clear" or "cls" or "clear-host")
        {
            _sender.Send("terminal:clear", new { sessionId = sessionManagerId });
            if (executionId is not null)
            {
                // Close out the pending execution the frontend optimistically created, or the
                // input stays spinning forever waiting for a completion that never comes.
                _sender.Send("sm:exec:complete", new { sessionId = sessionManagerId, executionId, exitCode = 0 });
            }
            return;
        }

        // Trace execution start (before RPC dispatch). Zero-cost when routing disabled.
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_start", new
            {
                sessionId = sessionManagerId,
                executionId,
                commandLength = command.Length,
            });
        }

        var rpcParams = new Dictionary<string, object?> { ["command"] = command };
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;
        if (cwd is not null) rpcParams["cwd"] = cwd;
        rpcParams["bashMode"] = bashMode;

        var reply = await _pipeline.CallAsync(bridge, "sm.exec", rpcParams, scope);
        if (reply.Answered) return;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_result", new
            {
                sessionId = sessionManagerId,
                executionId,
                isError = reply.IsRefused,
                errorMessage = reply.Refusal?.Message,
            });
        }

        if (reply.IsRefused)
        {
            // See BridgeRefusals.IsSessionManagerGone: the one refusal the frontend recovers from
            // by itself.
            scope.Error(reply.Refusal!.Message ?? "sm.exec failed",
                BridgeRefusals.IsSessionManagerGone(reply.Refusal) ? BridgeRefusals.SessionManagerGoneCode : null);
            return;
        }

        if (!reply.TryGetResult(out var result))
        {
            // The pending execution would otherwise spin forever.
            scope.Error(BridgeRefusals.NoResult("sm.exec"));
            return;
        }

        // Server returns { sessionId, executionId } then streams notifications.
        // Inject the client-assigned pending id so the frontend can route output
        // to the correct process even when multiple tabs share the same session manager.
        // The daemon's own sessionId/executionId stay (MergeInto never overwrites); the
        // request's correlation id is added so a correlated sm:exec settles on its start.
        var started = MessageSenderReplyExtensions.Flatten(result);
        if (executionId is not null)
            started["clientExecutionId"] = executionId;
        scope.ResultAs("sm:exec:started", started);
    }

    /// <summary>
    /// Cancel is how a user gets out of a stuck command, so it is a request with an answer on
    /// every path: <c>sm:cancel:result</c> carrying the daemon's whole answer — <c>cancelled</c>,
    /// <c>executionId</c>, <c>state</c> (<c>queued</c> / <c>running</c> / <c>completed</c> /
    /// <c>not-found</c> / <c>idle</c>), <c>exitCode</c>, and <c>daemonInstanceId</c> on not-found —
    /// plus <c>sessionManagerId</c> and the request's ids, or
    /// <c>sm:cancel:error</c> — an unreachable host, a dead bridge, a refusal, or no result —
    /// both echoing every id the request carried. The execution id is forwarded as sent, whatever
    /// state the execution is in: the daemon owns the distinction between a running and a queued
    /// execution, not this hop.
    /// </summary>
    private async Task HandleSmCancelAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = ReplyScope.ForMethod(_sender, "sm:cancel", ids).WithErrorContext("sessionManagerId", sessionManagerId);
        var executionId = ids.ExecutionId;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_cancel", new
            {
                sessionId = sessionManagerId,
                executionId,
            });
        }

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;
        if (executionId is not null) rpcParams["executionId"] = executionId;
        if (payload.TryGetProperty("force", out var forceEl) && forceEl.ValueKind is JsonValueKind.True)
            rpcParams["force"] = true;

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.cancel", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.cancel failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.cancel"));
            return;
        }

        // Forwarded whole: the state is what tells the frontend whether an sm.complete follows.
        var fields = MessageSenderReplyExtensions.Flatten(result);
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        if (executionId is not null && fields.GetValueOrDefault("executionId") is null or JsonElement { ValueKind: JsonValueKind.Null })
            fields["executionId"] = executionId;
        scope.Result(fields);
    }

    private async Task HandleSmDisconnectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        // Never the default: a disconnect tears a session down, and an unnamed one used to tear
        // down whichever manager happened to register first — some other tab's work.
        var sessionManagerId = ids.RoutingSessionId;
        var scope = ReplyScope.On(_sender, "sm:error", ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (sessionManagerId is null)
        {
            scope.Error("sm:disconnect must name the session manager to disconnect");
            return;
        }

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.disconnect",
            new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.disconnect failed");
            return;
        }

        // Success includes { found: false }: the daemon no longer knows the manager (it restarted,
        // or the manager was already stopped). That is the end state a disconnect asks for, so the
        // id is unregistered either way — kept, it stayed listed and emitting state forever.
        _registry.Unregister(sessionManagerId);

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        if (reply.TryGetResult(out var result)
            && result.ValueKind is JsonValueKind.Object
            && result.TryGetProperty("found", out var foundEl)
            && foundEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            fields["found"] = foundEl.GetBoolean();
        scope.ResultAs("sm:disconnected", fields);
    }

    /// <summary>
    /// Wires notification forwarding for a bridge without a session manager context.
    /// Prefer <see cref="WireIfNeeded(ISessionBridge,string?)"/> when the session manager ID
    /// is known so that DESIGN-1a correlation tuple injection fires on every notification.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => _notificationRouter.WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>
    /// Wires notification forwarding with an associated <paramref name="sessionManagerId"/>.
    /// Every sm:output / sm:object / sm:error / sm:complete forwarded from this bridge will
    /// carry <c>sessionId = sessionManagerId</c> (DESIGN-1a correlation tuple).
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId) =>
        _notificationRouter.WireIfNeeded(bridge, sessionManagerId);

    public void Dispose() => _notificationRouter.Dispose();
}
