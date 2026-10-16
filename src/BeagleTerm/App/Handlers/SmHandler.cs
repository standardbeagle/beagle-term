using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Routes sm:* frontend messages through the session bridge to the SessionServer.
/// Each sm:* message maps to the corresponding sm.* JSON-RPC method on the server.
/// Notifications from the server (sm.output, sm.object, sm.error, sm.complete)
/// are forwarded back to the frontend as sm:output, sm:object, sm:error, sm:complete.
///
/// For non-local connections (WSL, SSH), sm:* messages are routed through the
/// appropriate remote bridge. A sessionManagerId -&gt; TransportConfig map is
/// maintained, populated on sm:connect, and used for all subsequent operations.
/// </summary>
internal sealed class SmHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly ISessionBridgeManager _localBridgeManager;
    private readonly ITransportResolver _transportResolver;
    private readonly SessionTransportRegistry _registry;
    private readonly SessionManagerBridgeResolver _routes;
    private readonly SessionStore? _store;

    /// <summary>
    /// Guards against duplicate in-flight reconnects for the same session manager ID.
    /// Each entry is cancelled and replaced when a new sm:reconnect arrives for the same ID.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    /// <summary>
    /// Test seam: the CTS currently tracked for a session manager, or null. Exposed because the
    /// defect it guards — a superseded attempt evicting its successor's entry — is invisible from
    /// outside until a later <c>sm:cancel-reconnect</c> silently does nothing.
    /// </summary>
    internal CancellationTokenSource? TrackedReconnect(string sessionManagerId)
        => _reconnectCts.TryGetValue(sessionManagerId, out var cts) ? cts : null;

    /// <summary>
    /// Forwards server-side sm.* notifications to frontend sm:* messages.
    /// </summary>
    private readonly BridgeNotificationRouter _notificationRouter;

    public SmHandler(MessageSender sender, ISessionBridgeManager localBridgeManager,
        ITransportResolver transportResolver, SessionTransportRegistry? registry = null,
        SessionStore? store = null)
    {
        _sender = sender;
        _localBridgeManager = localBridgeManager;
        _transportResolver = transportResolver;
        _registry = registry ?? new SessionTransportRegistry();
        _routes = new SessionManagerBridgeResolver(localBridgeManager, transportResolver, _registry);
        _store = store;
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
    }

    /// <summary>
    /// The default session manager ID, available after the first sm:connect succeeds.
    /// Null until a connection has been established.
    /// </summary>
    public string? DefaultSessionManagerId => _registry.DefaultSessionManagerId;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("sm:connect", HandleSmConnectAsync);
        register("sm:exec", HandleSmExecAsync);
        register("sm:cancel", HandleSmCancelAsync);
        register("sm:disconnect", HandleSmDisconnectAsync);
        // sm:get-env and sm:reconcile are gone: no frontend sent either, only their own unit
        // tests did (.claude/rules/message-naming.md, dead messages). The daemon-side
        // sm.get-env / sm.reconcile RPCs are untouched — this removes the GUI relay, not the
        // capability.
        register("sm:get-history", HandleSmGetHistoryAsync);
        register("sm:clear-history", HandleSmClearHistoryAsync);
        register("sm:list-processes", HandleSmListProcessesAsync);
        register("sm:completions", HandleSmCompletionsAsync);
        register("sm:children", HandleSmChildrenAsync);
        register("sm:reconnect", HandleSmReconnectAsync);
        register("sm:cancel-reconnect", HandleSmCancelReconnectAsync);
        register("sm:list-active", HandleSmListActiveAsync);
    }

    /// <summary>
    /// Fails an sm:* request on <c>sm:error</c>, echoing every id it carried plus the session
    /// manager it addressed, so the frontend settles the right pending request instead of the
    /// broadcast it used to get.
    /// </summary>
    private void SendSmError(RequestIds ids, string? sessionManagerId, string error)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        // Absent, not null, when unknown: a null id would compare equal to another null on the
        // frontend (the correlation-ids rule).
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        ids.MergeInto(fields);
        _sender.Send("sm:error", fields);
    }

    /// <summary>
    /// Fails an <c>sm:exec</c> request on <c>sm:exec:error</c> — the event the pending execution
    /// listens on, and the one the daemon's own <c>sm.error</c> notification maps to — with the
    /// same <c>{ executionId, sessionId, error }</c> shape. It used to go out as <c>sm:error</c>
    /// with no correlation id, which nothing was listening for: the execution spun forever.
    /// </summary>
    private void SendExecError(RequestIds ids, string? sessionManagerId, string error, string? code = null)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        if (code is not null) fields["code"] = code;
        if (ids.ExecutionId is not null) fields["executionId"] = ids.ExecutionId;
        // `sessionId` here IS the session-manager id — the historical spelling the execution
        // store keys on (it matches the daemon's own sm.error notification, which carries the
        // manager id as `sessionId`). This is the ambiguity RequestIds.RoutingSessionId exists to
        // absorb; keep the field for the consumer, and treat it as a manager id when reading.
        if (sessionManagerId is not null) fields["sessionId"] = sessionManagerId;
        ids.MergeInto(fields);
        _sender.Send("sm:exec:error", fields);
    }

    /// <summary>
    /// Fails a request on the channel its caller is actually waiting on. <c>sm:exec</c> has its
    /// own (<see cref="SendExecError"/>); a request issued through the frontend's
    /// <c>tryRequest</c> awaits <c>{method}:error</c> (<c>sm:completions:error</c>,
    /// <c>sm:children:error</c>) and nothing else — those used to fail onto <c>sm:error</c>,
    /// which only <c>sm:connect</c> listens on, so tab completion and tree expansion sat for
    /// the full silence timeout when the bridge was down. Everything else keeps <c>sm:error</c>.
    /// </summary>
    private void SendRequestError(RequestIds ids, string? sessionManagerId, string error, bool forExec,
        string? method = null)
    {
        if (forExec) SendExecError(ids, sessionManagerId, error);
        else if (method is not null) SendMethodError(method, ids, sessionManagerId, error);
        else SendSmError(ids, sessionManagerId, error);
    }

    /// <summary>
    /// The allowlisted text for "the RPC succeeded and carried no result". A daemon of a slightly
    /// different build answers <c>result: null</c>, which is not <c>IsError</c>: every route used
    /// to skip its success path and send NOTHING, which the caller cannot tell from a lost reply.
    /// The method name is ours, not the exception's — no internals leak.
    /// </summary>
    internal static string NoResult(string rpcMethod) => $"The host returned no result for {rpcMethod}";

    /// <summary>The <c>code</c> a refusal carries when the daemon no longer knows the manager.</summary>
    internal const string SessionManagerGoneCode = "session-manager-gone";

    /// <summary>
    /// True when a daemon refusal is its structured "session manager not found": the manager it
    /// does not know named together with its own instance id (<c>SmRpcHandler.HandleSmExec</c>,
    /// <c>ProcessRpcHandler.HandleProcessSpawn</c>). That pair is what separates "the daemon
    /// restarted under this page" from any other refusal, and it is the one case where the frontend
    /// can recover by itself: rebind the process under its key and resend — nothing ran. Text is
    /// never matched; a refusal without the data is not this case.
    /// </summary>
    internal static bool IsSessionManagerGone(JsonRpcError? error)
        => error?.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("daemonInstanceId", out _)
            && data.TryGetProperty("sessionManagerId", out _);

    private void SendMethodError(string method, RequestIds ids, string? sessionManagerId, string error)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        ids.MergeInto(fields);
        _sender.Send(MessageSenderReplyExtensions.ErrorType(method), fields);
    }

    /// <summary>
    /// Sends one RPC on a bridge that may be dying, and answers the request itself when the
    /// bridge throws. A bridge whose daemon was just killed is still handed out until the watchdog
    /// notices, and a request on it throws ("Session bridge disconnected", or a timeout) rather
    /// than returning an error reply. Left to the dispatcher's catch-all that becomes a generic
    /// <c>error</c>, which only a request issued through <c>rpc.ts</c> can match: an
    /// <c>sm:exec</c> sent with an executionId and no correlation id heard nothing and its
    /// execution sat at "Running…" forever. Returns null after replying on the same channel the
    /// route's own IsError branch uses.
    /// </summary>
    private async Task<JsonRpcResponse?> TryBridgeCallAsync(ISessionBridge bridge, string rpcMethod,
        object? rpcParams, RequestIds ids, string? sessionManagerId, bool forExec = false,
        string? method = null)
    {
        try
        {
            return await bridge.SendRequestAsync(rpcMethod, rpcParams);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SmHandler] {rpcMethod} failed on the bridge: {ex}");
            SendRequestError(ids, sessionManagerId,
                $"The session server did not answer {rpcMethod}: {ErrorSanitizer.ForClient(ex)}", forExec, method);
            return null;
        }
    }

    private async Task<ISessionBridge?> GetLocalBridgeAsync(RequestIds ids, bool forExec, string? method = null)
    {
        try
        {
            var bridge = await _localBridgeManager.GetOrCreateBridgeAsync(
                new LocalTransportConfig());
            WireIfNeeded(bridge);
            return bridge;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SmHandler] Local bridge unavailable: {ex}");
            DiagnosticLog.Log($"[SmHandler] Local bridge unavailable: {ex}");
            SendRequestError(ids, null, $"Session bridge not available: {ErrorSanitizer.ForClient(ex)}", forExec, method);
            return null;
        }
    }

    /// <summary>
    /// Resolves the bridge for a session manager, along the route
    /// <see cref="SessionManagerBridgeResolver.RouteFor"/> gives it. An unregistered id takes the
    /// local route on purpose: the local daemon is the judge of whether it holds that manager, and
    /// its "Session manager not found" is what starts the frontend's rebind.
    /// </summary>
    /// <param name="ids">
    /// The request being served, echoed on any error emitted here. A bridge that will not
    /// connect is the common failure on WSL/SSH, and an unstamped error settles nothing.
    /// </param>
    /// <param name="forExec">
    /// True for <c>sm:exec</c>, whose failures must reach the pending execution on
    /// <c>sm:exec:error</c> rather than the generic <c>sm:error</c>.
    /// </param>
    /// <param name="method">
    /// The request method when its caller awaits <c>{method}:error</c> (the frontend
    /// <c>tryRequest</c> contract); null keeps the historical <c>sm:error</c> channel.
    /// </param>
    private async Task<ISessionBridge?> GetBridgeForSessionAsync(string? sessionManagerId, RequestIds ids,
        bool forExec = false, string? method = null)
    {
        var route = _routes.RouteFor(sessionManagerId);
        if (route.IsLocal) return await GetLocalBridgeAsync(ids, forExec, method);

        try
        {
            var bridge = await route.Manager.GetOrCreateBridgeAsync(route.Config);
            // DESIGN-1a: pass sessionManagerId so correlation tuple injection fires
            // if this bridge hasn't been wired yet (e.g., exec before connect completes).
            WireIfNeeded(bridge, sessionManagerId);
            return bridge;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SmHandler] Remote bridge unavailable: {ex}");
            DiagnosticLog.Log($"[SmHandler] Remote bridge unavailable: {ex}");
            SendRequestError(ids, sessionManagerId,
                $"Remote session bridge not available: {ErrorSanitizer.ForClient(ex)}", forExec, method);
            return null;
        }
    }

    /// <summary>
    /// The session manager a request addresses: the one it names, else the default. Accepts the
    /// historical <c>sessionId</c> spelling through <see cref="RequestIds.RoutingSessionId"/>, as
    /// <c>docs/api/messages.md</c> promises — reading only <c>sessionManagerId</c> silently ran
    /// a request that named its session against the default manager.
    /// </summary>
    private string? ResolveSessionManagerId(RequestIds ids)
        => ids.RoutingSessionId ?? _registry.DefaultSessionManagerId;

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

    /// <summary>
    /// Reads the user's default-.psbashrc setting from the store and resolves its content on
    /// this (GUI) host. Returns null when no store is wired or no default is configured.
    /// </summary>
    private string? ResolveDefaultPsBashRc()
    {
        if (_store is null) return null;
        var mode = _store.GetUiPreference(PsBashRcDefaults.ModeKey);
        var path = _store.GetUiPreference(PsBashRcDefaults.PathKey);
        return PsBashRcDefaults.ResolveContent(mode, path);
    }

    private async Task HandleSmConnectAsync(JsonElement payload)
    {
        var connectionKind = payload.TryGetProperty("connectionKind", out var ckEl)
            ? ckEl.GetString() : null;
        var connectionUri = payload.TryGetProperty("connectionUri", out var cuEl)
            ? cuEl.GetString() : null;
        var requestedCwd = payload.TryGetProperty("requestedCwd", out var cwdEl)
            ? cwdEl.GetString() : null;
        var sessionKey = payload.TryGetProperty("sessionKey", out var skEl)
            ? skEl.GetString() : null;
        // One parse, one echo policy: every sm:connect failure below goes out through SendSmError
        // with the same id set as every other sm:* route, instead of a hand-composed
        // { correlationId, error } that echoed a different subset than its siblings.
        var ids = RequestIds.From(payload);
        var correlationId = ids.CorrelationId;

        // Determine the transport config for this connection kind
        TransportConfig? transportConfig = connectionKind?.ToLowerInvariant() switch
        {
            "local" => new LocalTransportConfig(),
            _ when !string.IsNullOrEmpty(connectionUri) &&
                   _transportResolver.TryParse(connectionUri, out var parsedConfig)
                => parsedConfig,
            _ => new LocalTransportConfig()
        };

        // A URI that explicitly names a remote host must never end up local. Two ways it used
        // to: the URI failed to parse and fell through to the LocalTransportConfig default
        // above, or it parsed to a transport with no bridge manager (SshTransportConfig — the
        // `ssh://` scheme is raw-PTY-only, unlike `workspace://`). Either way the user asked
        // for another machine and silently got their own, with the UI still showing connected.
        // Everything downstream then runs in the wrong place: /acp and /claude spawn agents
        // locally, tool calls touch the local filesystem.
        if (!string.IsNullOrEmpty(connectionUri)
            && !connectionUri.StartsWith("local", StringComparison.OrdinalIgnoreCase)
            && (transportConfig is LocalTransportConfig or null
                || _routes.ManagerFor(transportConfig) is null))
        {
            var reason = _transportResolver.TryParse(connectionUri, out _)
                ? $"'{connectionUri}' names a transport with no session server. " +
                  "Use workspace:// (SSH + session server) or wsl:// — ssh:// and docker:// are raw PTY only."
                : $"'{connectionUri}' is not a recognized connection URI.";

            SendSmError(ids, null, reason);
            DiagnosticLog.Log($"sm:connect refused: {reason}");
            return;
        }

        // Get the appropriate bridge for the connection.
        // Note: do NOT call WireIfNeeded here — we wire after the sm.connect response
        // so we can pass the sessionManagerId for DESIGN-1a correlation tuple injection.
        //
        // A local function, because it may have to run TWICE. The bridge a shared connection
        // hands out can be dying: another client's daemon was just killed (a redeploy, a
        // `--stop-local`, a reset), and for the ~10s until the health watchdog notices, the
        // manager still answers with the old connection. A connect that arrived in that window
        // got its `sm.connect` failed with "Session bridge disconnected" — and the dispatcher's
        // catch-all answered on a channel the connect request does not listen on, so the tab
        // sat out its whole silence deadline and then reported a failure that the very next
        // attempt would not have had. Re-acquiring goes through the manager's connect lock,
        // which the reconnect loop holds, so the retry lands on the NEW daemon.
        ISessionBridgeManager? managerUsed = null;
        async Task<ISessionBridge?> AcquireBridgeAsync()
        {
            // One path for every transport: the config names its manager, and the manager reports
            // whatever progress its connect has (the local one has none to report).
            var manager = transportConfig is null ? null : _routes.ManagerFor(transportConfig);
            if (manager == null)
            {
                SendSmError(ids, null, $"No bridge manager available for {connectionKind} connections");
                return null;
            }

            try
            {
                var progress = correlationId is not null
                    ? new SyncProgress<ConnectionProgress>(p =>
                        _sender.Send("sm:connecting", new { correlationId, stage = p.Stage, message = p.Message }))
                    : (IProgress<ConnectionProgress>?)null;
                managerUsed = manager;
                return await manager.GetOrCreateBridgeAsync(transportConfig!, progress: progress);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[SmHandler] sm:connect bridge failed ({transportConfig!.Kind}): {ex}");
                DiagnosticLog.Log($"[SmHandler] sm:connect bridge failed ({transportConfig.Kind}): {ex}");
                // A cancellation is a connect that did not finish — an inner stage deadline (SSH
                // connect), this request's budget, or the user's cancel — and this handler cannot
                // tell which (see the same reasoning in WorkspaceMessageHandler). Say that, with
                // the host: the generic text read "Session bridge not available: The request was
                // cancelled or timed out", which named neither the host nor what was being done,
                // while connection:stateChanged carried the precise cause for the same failure.
                SendSmError(ids, null, ex is OperationCanceledException
                    ? $"Connection to {transportConfig.HostLabel} was cancelled or timed out while connecting"
                    : $"Session bridge not available: {ErrorSanitizer.ForClient(ex)}");
                return null;
            }
        }

        var bridge = await AcquireBridgeAsync();
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        // When routing through a remote bridge (workspace/WSL), the bridge itself
        // is the remote connection. Ask the remote session server for a local session.
        if (_transportResolver.IsRemoteDaemon(transportConfig))
        {
            rpcParams["connectionKind"] = "local";
        }
        else
        {
            if (connectionKind is not null) rpcParams["connectionKind"] = connectionKind;
            if (connectionUri is not null) rpcParams["connectionUri"] = connectionUri;
        }
        if (requestedCwd is not null) rpcParams["requestedCwd"] = requestedCwd;
        // Per-desktop local isolation: a unique sessionKey makes the server create
        // a fresh runspace instead of reattaching to the shared local://localhost one.
        if (sessionKey is not null) rpcParams["sessionKey"] = sessionKey;

        // Push the configured default .psbashrc content so a session opened on a machine that
        // has no ~/.psbashrc of its own still gets the user's default. Resolved here on the GUI
        // host (the only place the config + the source file live); the target machine's own
        // file always wins on the far side. Null when no default is configured.
        var defaultRc = ResolveDefaultPsBashRc();
        if (defaultRc is not null) rpcParams["defaultPsBashRc"] = defaultRc;

        JsonRpcResponse response;
        try
        {
            response = await bridge.SendRequestAsync("sm.connect", rpcParams);
        }
        catch (IOException ex)
        {
            // The bridge died under us — see AcquireBridgeAsync. Ride the manager's reconnect
            // rather than re-acquiring at once: the read loop reports the death a few
            // milliseconds before the manager has processed it, and an immediate re-acquire
            // (measured: 40ms later) was handed the SAME dead connection. Then the request is
            // answered on the connect's own error channel either way; never left to the
            // dispatcher's catch-all, which the frontend cannot match to this request.
            DiagnosticLog.Log($"[SmHandler] sm.connect hit a dead bridge; riding the reconnect: {ex.Message}");
            _sender.Send("sm:connecting", new { correlationId, stage = "bridge:reacquire", message = "The session server went away; reconnecting" });
            bridge = await WaitForReplacementBridgeAsync(managerUsed, transportConfig!, bridge) ?? await AcquireBridgeAsync();
            if (bridge is null) return;
            try
            {
                response = await bridge.SendRequestAsync("sm.connect", rpcParams);
            }
            catch (IOException retryEx)
            {
                DiagnosticLog.Log($"[SmHandler] sm.connect failed again after re-acquire: {retryEx}");
                SendSmError(ids, null, "The session server went away while connecting; try again");
                return;
            }
        }

        if (response.IsError)
        {
            SendSmError(ids, null, response.Error?.Message ?? "sm.connect failed");
            return;
        }

        if (response.Result is not { } result)
        {
            // A shape the handler did not anticipate must not be indistinguishable from silence:
            // sending nothing left the caller waiting out its silence deadline and reporting a
            // connect failure that never happened. See NoResult.
            SendSmError(ids, null, NoResult("sm.connect"));
            return;
        }

        // Track default session manager ID for backward-compat routing.
        // Wire the bridge with the sessionManagerId so DESIGN-1a correlation
        // tuple injection fires on all subsequent sm.output / sm.object notifications.
        string? connectedSmId = null;
        if (result.TryGetProperty("sessionManagerId", out var smIdEl))
        {
            connectedSmId = smIdEl.GetString();
            if (connectedSmId is not null)
            {
                _registry.Register(connectedSmId, transportConfig ?? new LocalTransportConfig());
                // DESIGN-1a: wire with session ID so every forwarded notification carries it.
                WireIfNeeded(bridge, connectedSmId);
            }
        }

        // Merge correlationId from the original request so the frontend can match responses
        var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
        ids.MergeInto(merged);
        // The config's own answers. The page used to re-derive both from the URI it had sent,
        // which cannot know what the backend filled in: a default-distro wsl:// keyed as local,
        // and a workspace URI without a port or user never matched its connection's state.
        var connectedConfig = transportConfig ?? new LocalTransportConfig();
        merged["connectionKey"] = connectedConfig.ConnectionKey;
        merged["hostLabel"] = connectedConfig.HostLabel;

        _sender.Send("sm:connected", merged);

        // Capability plane: on connect success the GUI negotiates the host's advertised
        // set so feature UI can enable/disable per session (tmux-style, survives reconnect).
        // NegotiateCapabilitiesAsync rethrows OperationCanceledException so the reconnect
        // loop (HandleSmReconnect) can observe cancellation; the initial connect path has no
        // such loop, so catch it here to avoid an unobserved task exception if the connect is
        // cancelled mid-negotiation (consistent with the logged-not-fatal policy above).
        try
        {
            await NegotiateCapabilitiesAsync(bridge, connectedSmId);
        }
        catch (OperationCanceledException)
        {
            DiagnosticLog.Log($"[SmHandler] capability negotiation cancelled for {connectedSmId}");
        }
    }

    /// <summary>
    /// Negotiates the capability plane for a session and forwards the advertised set to the
    /// frontend as <c>capabilities:listed</c>. Failures are logged, not fatal — a session
    /// with no negotiated capabilities simply greys every plane feature.
    /// </summary>
    private async Task NegotiateCapabilitiesAsync(ISessionBridge bridge, string? sessionManagerId)
    {
        if (sessionManagerId is null) return;

        try
        {
            var caps = await new CapabilityProxy(bridge).ListAsync();
            _sender.Send("capabilities:listed", new
            {
                sessionManagerId,
                capabilities = caps.Capabilities
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SmHandler] capability negotiation failed for {sessionManagerId}: {ex.Message}");
        }
    }

    private async Task HandleSmExecAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids, forExec: true);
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
            SendRequestError(ids, sessionManagerId, "Missing required 'command' parameter",
                forExec: executionId is not null);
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

        var response = await TryBridgeCallAsync(bridge, "sm.exec", rpcParams, ids, sessionManagerId, forExec: true);
        if (response is null) return;

        if (response.IsError)
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_result", new
                {
                    sessionId = sessionManagerId,
                    executionId,
                    isError = true,
                    errorMessage = response.Error?.Message,
                });
            }
            // See IsSessionManagerGone: the one refusal the frontend recovers from by itself.
            SendExecError(ids, sessionManagerId, response.Error?.Message ?? "sm.exec failed",
                IsSessionManagerGone(response.Error) ? SessionManagerGoneCode : null);
            return;
        }

        if (response.Result is { } result)
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_result", new
                {
                    sessionId = sessionManagerId,
                    executionId,
                    isError = false,
                });
            }
            // Server returns { sessionId, executionId } then streams notifications.
            // Inject the client-assigned pending id so the frontend can route output
            // to the correct process even when multiple tabs share the same session manager.
            var started = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (executionId is not null)
                started["clientExecutionId"] = executionId;
            // The daemon's own sessionId/executionId stay (MergeInto never overwrites); this adds
            // the request's correlation id so a correlated sm:exec settles on its start.
            ids.MergeInto(started);
            _sender.Send("sm:exec:started", started);
        }
        else
        {
            // The pending execution would otherwise spin forever. See NoResult.
            SendExecError(ids, sessionManagerId, NoResult("sm.exec"));
        }
    }

    /// <summary>
    /// Cancel is how a user gets out of a stuck command, so it is a request with an answer on
    /// every path: <c>sm:cancel:result</c> carrying the daemon's whole answer — <c>cancelled</c>,
    /// <c>executionId</c>, <c>state</c> (<c>queued</c> / <c>running</c> / <c>completed</c> /
    /// <c>not-found</c> / <c>idle</c>), <c>exitCode</c>, and <c>daemonInstanceId</c> on not-found —
    /// plus <c>sessionManagerId</c> and the request's ids, or
    /// <c>sm:cancel:error</c> — an unreachable host, a dead bridge, a refusal, or no result —
    /// both echoing every id the request carried. It used to answer success on
    /// <c>sm:cancelled</c>, which nothing subscribed to, and failure on the generic
    /// <c>sm:error</c>, so nothing could tell whether a cancel had landed. The execution id is
    /// forwarded as sent, whatever state the execution is in: the daemon owns the distinction
    /// between a running and a queued execution, not this hop.
    /// </summary>
    private async Task HandleSmCancelAsync(JsonElement payload)
    {
        const string method = "sm:cancel";
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids, method: method);
        if (bridge is null) return;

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

        var response = await TryBridgeCallAsync(bridge, "sm.cancel", rpcParams, ids, sessionManagerId,
            method: method);
        if (response is null) return;

        if (response.IsError)
        {
            SendMethodError(method, ids, sessionManagerId, response.Error?.Message ?? "sm.cancel failed");
            return;
        }

        if (response.Result is not { } result)
        {
            SendMethodError(method, ids, sessionManagerId, NoResult("sm.cancel"));
            return;
        }

        // Forwarded whole: the state is what tells the frontend whether an sm.complete follows.
        var fields = MessageSenderReplyExtensions.Flatten(result);
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        if (executionId is not null && fields.GetValueOrDefault("executionId") is null or JsonElement { ValueKind: JsonValueKind.Null })
            fields["executionId"] = executionId;
        _sender.Reply(method, ids, fields);
    }

    private async Task HandleSmGetHistoryAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;

        var response = await TryBridgeCallAsync(bridge, "sm.getHistory", rpcParams, ids, sessionManagerId);
        if (response is null) return;

        if (response.IsError)
        {
            SendSmError(ids, sessionManagerId, response.Error?.Message ?? "sm.getHistory failed");
            return;
        }

        if (response.Result is not { } result)
        {
            // The transcript restore subscriber has no timeout by design, so sending nothing left
            // a tab with a blank scrollback and no explanation, forever. See NoResult.
            SendSmError(ids, sessionManagerId, NoResult("sm.getHistory"));
            return;
        }

        // sessionManagerId is echoed so a caller with several hosts open can tell the
        // replies apart — same contract as sm:processes and acp:sessions. The raw daemon
        // result carried no discriminator at all.
        //
        // A result without `entries` settles the subscriber with an empty transcript rather than
        // with silence: "this host has no history for you" is an answer; nothing is not.
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["entries"] = result.TryGetProperty("entries", out var entriesEl)
                ? JsonSerializer.Deserialize<object>(entriesEl.GetRawText())!
                : Array.Empty<object>(),
            // Present only when the daemon seeded this timeline from a previous daemon's
            // transcript: names the cut (throughSeq) so the frontend can mark what came back.
            ["recovered"] = result.TryGetProperty("recovered", out var recoveredEl)
                && recoveredEl.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<object>(recoveredEl.GetRawText())
                : null,
        };
        // Echo the request's ids so the frontend's correlated request settles on the answer
        // rather than on its silence deadline.
        ids.MergeInto(fields);
        _sender.Send("sm:history", fields);
    }

    /// <summary>
    /// "Clear" that holds across a reload. The frontend's clear only emptied the view, and
    /// <c>sm:get-history</c> rebuilds the view from the daemon's console timeline — so everything
    /// the user cleared came back on the next reload. This forwards the cut to the owner of that
    /// timeline. Answers <c>sm:clear-history:result { throughSeq }</c>: entries at or below it
    /// that belong to no still-running execution are gone on the host.
    /// </summary>
    private async Task HandleSmClearHistoryAsync(JsonElement payload)
    {
        const string method = "sm:clear-history";
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids, method: method);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;

        var response = await TryBridgeCallAsync(bridge, "sm.clearHistory", rpcParams, ids, sessionManagerId,
            method: method);
        if (response is null) return;

        if (response.IsError)
        {
            SendMethodError(method, ids, sessionManagerId, response.Error?.Message ?? "sm.clearHistory failed");
            return;
        }

        if (response.Result is not { } result
            || !result.TryGetProperty("throughSeq", out var throughEl)
            || throughEl.ValueKind != JsonValueKind.Number
            || !throughEl.TryGetInt64(out var throughSeq))
        {
            // Not a silent success: without throughSeq the caller cannot know what was cut.
            SendMethodError(method, ids, sessionManagerId, NoResult("sm.clearHistory"));
            return;
        }

        _sender.Reply(method, ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["throughSeq"] = throughSeq,
        });
    }

    private async Task HandleSmListProcessesAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;

        var response = await TryBridgeCallAsync(bridge, "sm.listProcesses", rpcParams, ids, sessionManagerId);
        if (response is null) return;

        if (response.IsError)
        {
            SendSmError(ids, sessionManagerId, response.Error?.Message ?? "sm.listProcesses failed");
            return;
        }

        if (response.Result is not { } result)
        {
            // Restore waits on this list; nothing at all is indistinguishable from a lost reply,
            // and the frontend must not read "could not verify" as "gone". See NoResult.
            SendSmError(ids, sessionManagerId, NoResult("sm.listProcesses"));
            return;
        }

        // Stamp the session manager onto the reply. sm.listProcesses returns only
        // { processes }, so two managers listing concurrently produce replies the
        // frontend cannot tell apart — restore reattaches against a specific
        // manager and must not act on another one's process list.
        var processes = result.TryGetProperty("processes", out var procsEl)
            ? JsonSerializer.Deserialize<object>(procsEl.GetRawText())
            : null;

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["processes"] = processes,
        };
        // Forwarded verbatim when the host sends it, ABSENT when it does not (an older daemon).
        // A recorded attachment missing from this list is only forgotten when the list proves it
        // came from the same daemon that recorded it; unknown on either side keeps the old
        // behaviour rather than inventing proof of a restart.
        var daemonInstanceId = DaemonInstanceId(result);
        if (daemonInstanceId is not null) fields["daemonInstanceId"] = daemonInstanceId;

        // The request's ids, as sm:history does. Without them the correlated request never
        // matched: it settled through a fallback keyed on sessionManagerId, so two concurrent
        // lists of one manager both took the first reply.
        ids.MergeInto(fields);
        _sender.Send("sm:processes", fields);
    }

    /// <summary>
    /// The daemon's per-process instance id off an RPC result, read defensively: absent, a
    /// non-string, or blank all mean "unknown", which callers must treat as "cannot prove a
    /// restart" rather than as a mismatch.
    /// </summary>
    internal static string? DaemonInstanceId(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        if (!result.TryGetProperty("daemonInstanceId", out var el)) return null;
        if (el.ValueKind != JsonValueKind.String) return null;
        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private async Task HandleSmDisconnectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        // Never the default: a disconnect tears a session down, and an unnamed one used to tear
        // down whichever manager happened to register first — some other tab's work.
        var sessionManagerId = ids.RoutingSessionId;
        if (sessionManagerId is null)
        {
            SendSmError(ids, null, "sm:disconnect must name the session manager to disconnect");
            return;
        }
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId };

        var response = await TryBridgeCallAsync(bridge, "sm.disconnect", rpcParams, ids, sessionManagerId);
        if (response is null) return;

        if (response.IsError)
        {
            SendSmError(ids, sessionManagerId, response.Error?.Message ?? "sm.disconnect failed");
            return;
        }

        // Success includes { found: false }: the daemon no longer knows the manager (it restarted,
        // or the manager was already stopped). That is the end state a disconnect asks for, so the
        // id is unregistered either way — kept, it stayed listed and emitting state forever.
        _registry.Unregister(sessionManagerId);

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        if (response.Result is { ValueKind: JsonValueKind.Object } result
            && result.TryGetProperty("found", out var foundEl)
            && foundEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            fields["found"] = foundEl.GetBoolean();
        _sender.ReplyAs("sm:disconnected", ids, fields);
    }

    private async Task HandleSmCompletionsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids, method: "sm:completions");
        if (bridge is null) return;

        var input = payload.TryGetProperty("input", out var inEl)
            ? inEl.GetString() : null;
        var cursorPosition = payload.TryGetProperty("cursorPosition", out var cpEl)
            ? cpEl.GetInt32() : 0;
        var requestId = payload.TryGetProperty("requestId", out var ridEl)
            ? ridEl.GetString() : null;

        var rpcParams = new Dictionary<string, object?>
        {
            ["input"] = input,
            ["cursorPosition"] = cursorPosition
        };
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;
        if (requestId is not null) rpcParams["requestId"] = requestId;

        var response = await TryBridgeCallAsync(bridge, "sm.getCompletions", rpcParams, ids, sessionManagerId,
            method: "sm:completions");
        if (response is null) return;

        if (response.IsError)
        {
            SendMethodError("sm:completions", ids, sessionManagerId,
                response.Error?.Message ?? "sm.getCompletions failed");
            return;
        }

        if (response.Result is { } result)
        {
            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (requestId is not null) merged["requestId"] = requestId;
            ids.MergeInto(merged);
            _sender.Send("completions:result", merged);
        }
        else
        {
            SendMethodError("sm:completions", ids, sessionManagerId, NoResult("sm.getCompletions"));
        }
    }

    private Task HandleSmReconnectAsync(JsonElement payload)
    {
        const string method = "sm:reconnect";
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.SessionManagerId;

        // Every refusal is answered (it used to be a silent no-op): a caller that asked for a
        // reconnect must be able to tell "nothing to reconnect" from a lost request.
        if (sessionManagerId is null || !_registry.TryGet(sessionManagerId, out var config))
        {
            _sender.ReplyError(method, ids, "Unknown session manager; nothing to reconnect");
            return Task.CompletedTask;
        }

        var connectionKey = SessionTransportRegistry.GetConnectionKey(config);
        if (connectionKey is null)
        {
            // Local transports have no connection key and do not reconnect.
            _sender.ReplyError(method, ids, "A local session does not reconnect");
            return Task.CompletedTask;
        }

        // Cancel any existing in-flight reconnect for this session manager.
        // The superseded attempt may already be in its finally, disposing this very CTS.
        if (_reconnectCts.TryRemove(sessionManagerId, out var existing))
            CancelQuietly(existing);

        var cts = new CancellationTokenSource();
        _reconnectCts[sessionManagerId] = cts;

        // Emit immediate reconnecting state so the frontend updates without waiting
        // for the connection manager to fire its first state transition.
        _sender.Send("sm:state-changed", new
        {
            sessionManagerId,
            state = "reconnecting",
            failureReason = (string?)null
        });
        // The request is answered once the attempt is started; its outcome arrives as state.
        _sender.Reply(method, ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["state"] = "reconnecting",
        });

        // Fire-and-forget: reconnect runs asynchronously; connection state events
        // emitted by EventBridge will keep the frontend updated thereafter.
        //
        // NOT Task.Run(..., cts.Token): a token cancelled before the delegate is scheduled (a
        // second sm:reconnect or sm:cancel-reconnect arriving at once) makes Task.Run skip the
        // delegate entirely — and with it the finally below, leaking the registry entry and the
        // CTS. The delegate observes the token itself.
        _ = Task.Run(async () =>
        {
            try
            {
                cts.Token.ThrowIfCancellationRequested();

                if (_transportResolver.TriggerReconnect(connectionKey))
                    return;

                // TriggerReconnect returned false (e.g., WSL — no config cached).
                // Fall back to GetOrCreateBridgeAsync so the manager bootstraps fresh.
                var manager = _transportResolver.GetBridgeManager(config);
                if (manager is not null)
                {
                    var reconnectProgress = new SyncProgress<ConnectionProgress>(p =>
                        _sender.Send("sm:connecting", new { sessionManagerId, stage = p.Stage, message = p.Message }));
                    var bridge = await manager.GetOrCreateBridgeAsync(config, cts.Token, reconnectProgress)
                        .ConfigureAwait(false);
                    WireIfNeeded(bridge, sessionManagerId);
                    // Re-negotiate capabilities on reconnect (tmux detach/reattach).
                    await NegotiateCapabilitiesAsync(bridge, sessionManagerId).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // sm:cancel-reconnect fired — no state update needed.
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[SmHandler] HandleSmReconnectAsync failed: {ex}");
                _sender.Send("sm:state-changed", new
                {
                    sessionManagerId,
                    state = "failed",
                    failureReason = ErrorSanitizer.ForClient(ex)
                });
            }
            finally
            {
                // Remove THIS entry only. A by-key removal evicts whatever is registered under the
                // id now — which, after a second sm:reconnect superseded this one, is the
                // SUCCESSOR's CTS: it then runs untracked, sm:cancel-reconnect finds nothing to
                // cancel, and a third reconnect races it. Same reasoning, same shape, as
                // RemoteConnectionManagerBase.StartReconnect.
                ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
                    .Remove(new KeyValuePair<string, CancellationTokenSource>(sessionManagerId, cts));
                cts.Dispose();
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Cancels a reconnect's CTS that its own task may be disposing concurrently (the task's
    /// finally disposes it). A disposed CTS means that attempt has already ended — nothing to do.
    /// </summary>
    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* the attempt already finished */ }
    }

    /// <summary>
    /// Stops a reconnect or connect in flight for a session manager — the user's way out of a
    /// connect that will not finish. Answers <c>sm:cancel-reconnect:result { sessionManagerId,
    /// cancelled }</c> (whether anything was in flight to cancel) on every path but a missing id,
    /// which is <c>sm:cancel-reconnect:error</c>.
    /// </summary>
    private Task HandleSmCancelReconnectAsync(JsonElement payload)
    {
        const string method = "sm:cancel-reconnect";
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.SessionManagerId;

        if (sessionManagerId is null)
        {
            _sender.ReplyError(method, ids, "sm:cancel-reconnect must name a session manager");
            return Task.CompletedTask;
        }

        var cancelled = false;
        // Cancel any in-flight reconnect task tracked in this handler.
        if (_reconnectCts.TryRemove(sessionManagerId, out var cts))
        {
            CancelQuietly(cts);
            cancelled = true;
            // This handler announced that attempt as `reconnecting`, and the attempt's own catch
            // swallows the cancellation, so nothing else will ever say it ended: the banner sat on
            // "Reconnecting..." after Cancel until the frontend gave up on a confirmation. Say it
            // here, where a cancel is known to be the user's (a superseding sm:reconnect removes
            // the entry itself and never reaches this).
            _sender.Send("sm:state-changed", new
            {
                sessionManagerId,
                state = "disconnected",
                failureReason = "cancelled"
            });
        }

        // Also cancel the underlying manager's bootstrap AND its reconnect loop. The comment said
        // both and the code did only the first: CancelConnect reaches an initial connect, never
        // the manager's own reconnect loop, so the "Cancel reconnection" button (StatusBar,
        // OverlayStack) left a dropped host retrying for up to 30 attempts (~13 minutes) with
        // nothing the user could do to stop it.
        if (_registry.TryGet(sessionManagerId, out var config))
        {
            var connectionKey = SessionTransportRegistry.GetConnectionKey(config);
            if (connectionKey is not null)
            {
                if (_transportResolver.CancelConnect(connectionKey))
                    cancelled = true;
                // Reports nothing back: `cancelled` covers connects only, a stopped reconnect loop
                // is observed through the connection state it publishes.
                _transportResolver.CancelReconnect(connectionKey);
            }
        }

        _sender.Reply(method, ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["cancelled"] = cancelled,
        });
        return Task.CompletedTask;
    }

    private Task HandleSmListActiveAsync(JsonElement payload)
    {
        var sessions = _registry.GetAll()
            .Select(entry =>
            {
                var (kind, uri) = SessionTransportRegistry.GetKindAndUri(entry.Config);
                return new
                {
                    sessionManagerId = entry.SessionManagerId,
                    connectionKind = kind,
                    connectionUri = uri,
                    connectionKey = entry.Config.ConnectionKey,
                    hostLabel = entry.Config.HostLabel,
                };
            })
            .ToArray();

        _sender.ReplyAs("sm:active-list", RequestIds.From(payload),
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagers"] = sessions });
        return Task.CompletedTask;
    }

    private async Task HandleSmChildrenAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, ids, method: "sm:children");
        if (bridge is null) return;

        var path = payload.TryGetProperty("path", out var pathEl)
            ? pathEl.GetString() : null;
        var requestId = payload.TryGetProperty("requestId", out var ridEl)
            ? ridEl.GetString() : null;

        var rpcParams = new Dictionary<string, object?>
        {
            ["path"] = path
        };
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;
        if (requestId is not null) rpcParams["requestId"] = requestId;

        var response = await TryBridgeCallAsync(bridge, "sm.getChildren", rpcParams, ids, sessionManagerId,
            method: "sm:children");
        if (response is null) return;

        if (response.IsError)
        {
            SendMethodError("sm:children", ids, sessionManagerId,
                response.Error?.Message ?? "sm.getChildren failed");
            return;
        }

        if (response.Result is { } result)
        {
            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (requestId is not null) merged["requestId"] = requestId;
            if (path is not null) merged["path"] = path;
            ids.MergeInto(merged);
            _sender.Send("children:result", merged);
        }
        else
        {
            SendMethodError("sm:children", ids, sessionManagerId, NoResult("sm.getChildren"));
        }
    }

    /// <summary>
    /// How long a connect that landed on a dying bridge waits for the manager to reconnect it
    /// before re-acquiring on its own. Generous: a WSL redeploy is measured at ~10s and the
    /// reconnect loop backs off between attempts; the request's own heartbeat keeps the
    /// frontend's silence deadline alive throughout. Internal so tests can shorten it.
    /// </summary>
    internal TimeSpan DeadBridgeReconnectWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Waits for <paramref name="manager"/> to announce a replacement for <paramref name="dead"/>
    /// (matched by host), or for it to give up. Returns null on give-up or timeout so the caller
    /// falls back to a plain re-acquire — the reconnect may also have finished before this
    /// subscribed, which the probe after subscribing catches: without it, a reconnect that landed
    /// in the window between the IOException and the subscription stalled the connect for the
    /// whole <see cref="DeadBridgeReconnectWait"/>.
    /// </summary>
    private async Task<ISessionBridge?> WaitForReplacementBridgeAsync(
        ISessionBridgeManager? manager, TransportConfig config, ISessionBridge dead)
    {
        if (manager is null) return null;

        var replaced = new TaskCompletionSource<ISessionBridge?>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<SessionBridgeReconnectedEventArgs> onReconnected = (_, e) =>
        {
            if (string.Equals(e.NewBridge.Host, dead.Host, StringComparison.Ordinal))
                replaced.TrySetResult(e.NewBridge);
        };
        EventHandler<SessionBridgeReconnectFailedEventArgs> onFailed = (_, _) => replaced.TrySetResult(null);

        using var tracker = new EventSubscriptionTracker();
        tracker.Track(() => manager.BridgeReconnected += onReconnected, () => manager.BridgeReconnected -= onReconnected);
        tracker.Track(() => manager.BridgeReconnectFailed += onFailed, () => manager.BridgeReconnectFailed -= onFailed);

        // The probe — AFTER subscribing, so a reconnect cannot slip between the two: either it
        // published before this line (the probe sees it) or after the subscription (the event
        // does). Never initiates a connect; a manager that cannot answer returns null.
        if (manager.TryGetConnectedBridge(config) is { } live
            && !ReferenceEquals(live, dead)
            && string.Equals(live.Host, dead.Host, StringComparison.Ordinal))
            return live;

        var completed = await Task.WhenAny(replaced.Task, Task.Delay(DeadBridgeReconnectWait));
        if (completed == replaced.Task) return await replaced.Task;

        DiagnosticLog.Log($"[SmHandler] no reconnect announced for {dead.Host} within {DeadBridgeReconnectWait.TotalSeconds:F0}s; re-acquiring");
        return null;
    }

    public void Dispose() => _notificationRouter.Dispose();
}
