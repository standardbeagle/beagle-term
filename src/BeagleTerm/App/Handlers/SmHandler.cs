using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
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
    private readonly SessionStore? _store;

    /// <summary>
    /// Guards against duplicate in-flight reconnects for the same session manager ID.
    /// Each entry is cancelled and replaced when a new sm:reconnect arrives for the same ID.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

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
        });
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
        register("sm:get-env", HandleSmGetEnvAsync);
        register("sm:reconcile", HandleSmReconcileAsync);
        register("sm:get-history", HandleSmGetHistoryAsync);
        register("sm:list-processes", HandleSmListProcessesAsync);
        register("sm:completions", HandleSmCompletionsAsync);
        register("sm:children", HandleSmChildrenAsync);
        register("sm:reconnect", HandleSmReconnectAsync);
        register("sm:cancel-reconnect", HandleSmCancelReconnectAsync);
        register("sm:list-active", HandleSmListActiveAsync);
    }

    private async Task<ISessionBridge?> GetLocalBridgeAsync()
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
            _sender.Send("sm:error", new { error = $"Session bridge not available: {ex.Message}" });
            return null;
        }
    }

    private async Task<ISessionBridge?> GetBridgeForSessionAsync(string? sessionManagerId)
    {
        if (sessionManagerId != null &&
            _registry.TryGet(sessionManagerId, out var config))
        {
            var manager = _transportResolver.GetBridgeManager(config);
            if (manager != null)
            {
                try
                {
                    var bridge = await manager.GetOrCreateBridgeAsync(config);
                    // DESIGN-1a: pass sessionManagerId so correlation tuple injection fires
                    // if this bridge hasn't been wired yet (e.g., exec before connect completes).
                    WireIfNeeded(bridge, sessionManagerId);
                    return bridge;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[SmHandler] Remote bridge unavailable: {ex}");
                    DiagnosticLog.Log($"[SmHandler] Remote bridge unavailable: {ex}");
                    _sender.Send("sm:error",
                        new { error = $"Remote session bridge not available: {ex.Message}" });
                    return null;
                }
            }
        }

        return await GetLocalBridgeAsync();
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
        var correlationId = payload.TryGetProperty("correlationId", out var cidEl)
            ? cidEl.GetString() : null;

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
            && transportConfig is LocalTransportConfig or null)
        {
            var reason = _transportResolver.TryParse(connectionUri, out _)
                ? $"'{connectionUri}' names a transport with no session server. " +
                  "Use workspace:// (SSH + session server) or wsl:// — ssh:// and docker:// are raw PTY only."
                : $"'{connectionUri}' is not a recognized connection URI.";

            _sender.Send("sm:error", new { correlationId, error = reason });
            DiagnosticLog.Log($"sm:connect refused: {reason}");
            return;
        }

        // Get the appropriate bridge for the connection.
        // Note: do NOT call WireIfNeeded here — we wire after the sm.connect response
        // so we can pass the sessionManagerId for DESIGN-1a correlation tuple injection.
        ISessionBridge? bridge;
        if (transportConfig is LocalTransportConfig)
        {
            try
            {
                bridge = await _localBridgeManager.GetOrCreateBridgeAsync(new LocalTransportConfig());
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[SmHandler] sm:connect local bridge failed: {ex}");
                DiagnosticLog.Log($"[SmHandler] sm:connect local bridge failed: {ex}");
                _sender.Send("sm:error", new { error = $"Session bridge not available: {ex.Message}", correlationId });
                return;
            }
        }
        else
        {
            var manager = _transportResolver.GetBridgeManager(transportConfig);
            if (manager == null)
            {
                _sender.Send("sm:error",
                    new { error = $"No bridge manager available for {connectionKind} connections", correlationId });
                return;
            }

            try
            {
                var progress = correlationId is not null
                    ? new SyncProgress<ConnectionProgress>(p =>
                        _sender.Send("sm:connecting", new { correlationId, stage = p.Stage, message = p.Message }))
                    : (IProgress<ConnectionProgress>?)null;
                bridge = await manager.GetOrCreateBridgeAsync(transportConfig!, progress: progress);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[SmHandler] sm:connect remote bridge failed: {ex}");
                DiagnosticLog.Log($"[SmHandler] sm:connect remote bridge failed: {ex}");
                _sender.Send("sm:error",
                    new { error = $"Session bridge not available: {ex.Message}", correlationId });
                return;
            }
        }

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

        var response = await bridge.SendRequestAsync("sm.connect", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.connect failed", correlationId });
            return;
        }

        if (response.Result is { } result)
        {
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
            if (correlationId is not null)
                merged["correlationId"] = correlationId;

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
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var command = payload.TryGetProperty("command", out var cmdEl)
            ? cmdEl.GetString() : null;
        var executionId = payload.TryGetProperty("executionId", out var eidEl)
            ? eidEl.GetString() : null;
        var cwd = payload.TryGetProperty("cwd", out var cwdEl)
            ? cwdEl.GetString() : null;
        var bashMode = !payload.TryGetProperty("bashMode", out var bashEl)
            || bashEl.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(command))
        {
            _sender.Send("sm:error", new { error = "Missing required 'command' parameter" });
            return;
        }

        // Clearing the screen is a VIEW action, not something to run in the session.
        // TerminalExecutionHandler has an identical branch, but execution moved to this
        // session-manager path, so that one is dead code and `cls` was being executed for
        // real — Clear-Host then reached a PowerShell host with no console and threw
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

        var response = await bridge.SendRequestAsync("sm.exec", rpcParams);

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
            _sender.Send("sm:error", new
            {
                error = response.Error?.Message ?? "sm.exec failed",
                executionId,
                sessionManagerId
            });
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
            _sender.Send("sm:exec:started", started);
        }
    }

    private async Task HandleSmCancelAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var executionId = payload.TryGetProperty("executionId", out var eidEl)
            ? eidEl.GetString() : null;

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

        var response = await bridge.SendRequestAsync("sm.cancel", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.cancel failed" });
            return;
        }

        _sender.Send("sm:cancelled", new { sessionManagerId, executionId });
    }

    private async Task HandleSmGetEnvAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        if (string.IsNullOrEmpty(sessionManagerId))
        {
            _sender.Send("sm:error", new { error = "No session manager available. Call sm:connect first." });
            return;
        }

        var response = await bridge.SendRequestAsync("sm.get-env",
            new { sessionManagerId });

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.get-env failed" });
            return;
        }

        if (response.Result is { } result)
        {
            var serverDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            var envPayload = new Dictionary<string, object?>
            {
                ["sessionManagerId"] = sessionManagerId,
                ["cwd"] = serverDict.GetValueOrDefault("cwd") ?? ""
            };

            var env = new Dictionary<string, object?>();
            if (serverDict.TryGetValue("user", out var user))
                env["user"] = user;
            if (serverDict.TryGetValue("hostname", out var hostname))
                env["hostname"] = hostname;
            if (serverDict.TryGetValue("home", out var home))
                env["home"] = home;
            if (serverDict.TryGetValue("platform", out var platform))
                env["platform"] = platform;

            envPayload["env"] = env;
            _sender.Send("sm:env", envPayload);
        }
    }

    private async Task HandleSmReconcileAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;

        var response = await bridge.SendRequestAsync("sm.reconcile", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.reconcile failed" });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("sm:reconciled", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleSmGetHistoryAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;

        var response = await bridge.SendRequestAsync("sm.getHistory", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.getHistory failed" });
            return;
        }

        if (response.Result is { } result
            && result.TryGetProperty("entries", out var entriesEl))
        {
            // sessionManagerId is echoed so a caller with several hosts open can tell the
            // replies apart — same contract as sm:processes and acp:sessions. The raw daemon
            // result carried no discriminator at all.
            _sender.Send("sm:history", new
            {
                sessionManagerId,
                entries = JsonSerializer.Deserialize<object>(entriesEl.GetRawText())!
            });
        }
    }

    private async Task HandleSmListProcessesAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;

        var response = await bridge.SendRequestAsync("sm.listProcesses", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.listProcesses failed" });
            return;
        }

        if (response.Result is { } result)
        {
            // Stamp the session manager onto the reply. sm.listProcesses returns only
            // { processes }, so two managers listing concurrently produce replies the
            // frontend cannot tell apart — restore reattaches against a specific
            // manager and must not act on another one's process list.
            var processes = result.TryGetProperty("processes", out var procsEl)
                ? JsonSerializer.Deserialize<object>(procsEl.GetRawText())
                : null;
            _sender.Send("sm:processes", new { sessionManagerId, processes });
        }
    }

    private async Task HandleSmDisconnectAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;

        var response = await bridge.SendRequestAsync("sm.disconnect", rpcParams);

        if (response.IsError)
        {
            _sender.Send("sm:error", new { error = response.Error?.Message ?? "sm.disconnect failed" });
            return;
        }

        if (sessionManagerId is not null)
        {
            _registry.Unregister(sessionManagerId);
        }

        _sender.Send("sm:disconnected", new { sessionManagerId });
    }

    private async Task HandleSmCompletionsAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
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

        var response = await bridge.SendRequestAsync("sm.getCompletions", rpcParams);

        if (response.IsError)
        {
            _sender.Send("completions:result", new { requestId, result = (object?)null });
            return;
        }

        if (response.Result is { } result)
        {
            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (requestId is not null) merged["requestId"] = requestId;
            _sender.Send("completions:result", merged);
        }
    }

    private Task HandleSmReconnectAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : null;

        if (string.IsNullOrEmpty(sessionManagerId) ||
            !_registry.TryGet(sessionManagerId, out var config))
        {
            // Unknown session manager — silently ignore (no-op per spec).
            return Task.CompletedTask;
        }

        var connectionKey = SessionTransportRegistry.GetConnectionKey(config);
        if (connectionKey is null)
        {
            // Local transports have no connection key and do not reconnect.
            return Task.CompletedTask;
        }

        // Cancel any existing in-flight reconnect for this session manager.
        if (_reconnectCts.TryRemove(sessionManagerId, out var existing))
        {
            existing.Cancel();
        }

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

        // Fire-and-forget: reconnect runs asynchronously; connection state events
        // emitted by EventBridge will keep the frontend updated thereafter.
        _ = Task.Run(async () =>
        {
            try
            {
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
                _sender.Send("sm:state-changed", new
                {
                    sessionManagerId,
                    state = "failed",
                    failureReason = ex.Message
                });
            }
            finally
            {
                _reconnectCts.TryRemove(sessionManagerId, out _);
                cts.Dispose();
            }
        }, cts.Token);

        return Task.CompletedTask;
    }

    private Task HandleSmCancelReconnectAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : null;

        if (string.IsNullOrEmpty(sessionManagerId))
            return Task.CompletedTask;

        // Cancel any in-flight reconnect task tracked in this handler.
        if (_reconnectCts.TryRemove(sessionManagerId, out var cts))
        {
            cts.Cancel();
        }

        // Also cancel the underlying manager's bootstrap/reconnect loop.
        if (_registry.TryGet(sessionManagerId, out var config))
        {
            var connectionKey = SessionTransportRegistry.GetConnectionKey(config);
            if (connectionKey is not null)
                _transportResolver.CancelConnect(connectionKey);
        }

        return Task.CompletedTask;
    }

    private Task HandleSmListActiveAsync(JsonElement payload)
    {
        var sessions = _registry.GetAll()
            .Select(entry =>
            {
                var (kind, uri) = SessionTransportRegistry.GetKindAndUri(entry.Config);
                return new { sessionManagerId = entry.SessionManagerId, connectionKind = kind, connectionUri = uri };
            })
            .ToArray();

        _sender.Send("sm:active-list", new { sessionManagers = sessions });
        return Task.CompletedTask;
    }

    private async Task HandleSmChildrenAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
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

        var response = await bridge.SendRequestAsync("sm.getChildren", rpcParams);

        if (response.IsError)
        {
            _sender.Send("children:result", new { requestId, path, children = Array.Empty<object>() });
            return;
        }

        if (response.Result is { } result)
        {
            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (requestId is not null) merged["requestId"] = requestId;
            if (path is not null) merged["path"] = path;
            _sender.Send("children:result", merged);
        }
    }

    public void Dispose() => _notificationRouter.Dispose();
}
