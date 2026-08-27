using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Routes process:* frontend messages through the session bridge to the SessionServer.
/// Each process:* message maps to the corresponding process.* JSON-RPC method on the server.
/// Notifications from the server (process.output, process.exited) are forwarded back
/// to the frontend as process:output, process:exited.
/// </summary>
internal sealed class ProcessHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly ISessionBridgeManager _localBridgeManager;
    private readonly ITransportResolver? _transportResolver;
    private readonly SessionTransportRegistry _registry;
    private readonly BridgeNotificationRouter _notificationRouter;

    public ProcessHandler(
        MessageSender sender,
        ISessionBridgeManager localBridgeManager,
        SessionTransportRegistry registry,
        ITransportResolver? transportResolver = null)
    {
        _sender = sender;
        _localBridgeManager = localBridgeManager;
        _transportResolver = transportResolver;
        _registry = registry;
        _notificationRouter = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["process.output"] = "process:output",
            ["process.exited"] = "process:exited",
        });
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("process:spawn", HandleProcessSpawnAsync);
        register("process:input", HandleProcessInputAsync);
        register("process:resize", HandleProcessResizeAsync);
        register("process:kill", HandleProcessKillAsync);
        register("process:background", HandleProcessBackgroundAsync);
        register("process:foreground", HandleProcessForegroundAsync);
        register("process:detach", HandleProcessDetachAsync);
        register("process:attach", HandleProcessAttachAsync);
        register("process:list", HandleProcessListAsync);
    }

    private async Task<ISessionBridge?> GetLocalBridgeAsync(string? correlationId = null)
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
            _sender.Send("process:error", new
            {
                error = $"Session bridge not available: {ex.Message}",
                correlationId
            });
            return null;
        }
    }

    /// <summary>
    /// Resolves the bridge for a given session. If the session is registered with a
    /// non-local TransportConfig (WSL/SSH/Workspace), routes through the appropriate
    /// remote bridge manager. Falls back to the local bridge otherwise.
    /// Mirrors <see cref="SmHandler.GetBridgeForSessionAsync"/>.
    /// </summary>
    /// <param name="correlationId">
    /// Correlation id of the request being served, echoed on any process:error emitted here.
    /// A bridge that will not connect is the most common spawn failure on WSL/SSH, and the
    /// components that wait for process:spawned filter process:error on correlationId — so an
    /// unstamped failure is invisible to them and the caller hangs on its loading state forever.
    /// </param>
    private async Task<ISessionBridge?> GetBridgeForSessionAsync(
        string? sessionManagerId, string? correlationId = null)
    {
        if (sessionManagerId != null &&
            _registry.TryGet(sessionManagerId, out var config) &&
            config is not LocalTransportConfig &&
            _transportResolver is not null)
        {
            var manager = _transportResolver.GetBridgeManager(config);
            if (manager != null)
            {
                try
                {
                    var bridge = await manager.GetOrCreateBridgeAsync(config);
                    // DESIGN-1a: pass sessionManagerId for correlation tuple injection.
                    WireIfNeeded(bridge, sessionManagerId);
                    return bridge;
                }
                catch (Exception ex)
                {
                    _sender.Send("process:error", new
                    {
                        error = $"Remote session bridge not available: {ex.Message}",
                        sessionManagerId,
                        correlationId
                    });
                    return null;
                }
            }
        }

        return await GetLocalBridgeAsync(correlationId);
    }

    private async Task HandleProcessSpawnAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        // Read correlationId before acquiring the bridge: a bridge failure emits process:error
        // and the caller can only recognize it as its own if that error is stamped.
        var correlationId = payload.TryGetProperty("correlationId", out var cidEl)
            ? cidEl.GetString() : null;

        var bridge = await GetBridgeForSessionAsync(sessionManagerId, correlationId);
        if (bridge is null) return;
        var command = payload.TryGetProperty("command", out var cmdEl)
            ? cmdEl.GetString() : null;
        var cols = payload.TryGetProperty("cols", out var colsEl) && colsEl.ValueKind == JsonValueKind.Number
            ? colsEl.GetInt32() : 80;
        var rows = payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number
            ? rowsEl.GetInt32() : 24;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_spawn", new
            {
                sessionId = sessionManagerId,
                correlationId,
                commandLength = command?.Length ?? 0,
                cols,
                rows,
            });
        }

        var rpcParams = new Dictionary<string, object?>
        {
            ["command"] = command,
            ["cols"] = cols,
            ["rows"] = rows
        };
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;

        // usePty must survive this hop. The frontend sends it and the daemon reads it, but this
        // proxy silently dropped it, so the daemon's default (true) always won and /claude —
        // which asks for PIPES — still ran under a pseudoconsole. Under one, its "\n"-terminated
        // JSONL input sits in the line discipline undelivered (a PTY completes lines on CR), so
        // the CLI never saw a message and every chat hung on "Waiting for response...".
        if (payload.TryGetProperty("usePty", out var ptyEl)
            && ptyEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            rpcParams["usePty"] = ptyEl.ValueKind == JsonValueKind.True;
        }

        if (payload.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            var args = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
            rpcParams["args"] = args;
        }

        var response = await bridge.SendRequestAsync("process.spawn", rpcParams);

        if (response.IsError)
        {
            // Carry correlationId so the requesting component can match this failure to
            // its own spawn. Without it the inline PTY that asked for this process has no
            // way to tell the failure is its own, and sits blank waiting for a
            // process:spawned that will never arrive.
            _sender.Send("process:error", new
            {
                error = response.Error?.Message ?? "process.spawn failed",
                sessionManagerId,
                correlationId
            });
            return;
        }

        if (response.Result is { } result)
        {
            // Merge correlationId from the original request so the frontend can match responses
            var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(result.GetRawText())!;
            if (correlationId is not null)
                merged["correlationId"] = correlationId;

            _sender.Send("process:spawned", merged);
        }
    }

    private async Task HandleProcessInputAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;
        var data = payload.TryGetProperty("data", out var dataEl)
            ? dataEl.GetString() : null;

        if (string.IsNullOrEmpty(processId) || data is null)
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' and/or 'data' parameter" });
            return;
        }

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_input", new
            {
                sessionId = sessionManagerId,
                processId,
                dataLength = data.Length,
            });
        }

        var response = await bridge.SendRequestAsync("process.input",
            new { processId, data });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.input failed", processId });
        }
    }

    private async Task HandleProcessResizeAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;
        var cols = payload.TryGetProperty("cols", out var colsEl) && colsEl.ValueKind == JsonValueKind.Number
            ? colsEl.GetInt32() : (int?)null;
        var rows = payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number
            ? rowsEl.GetInt32() : (int?)null;

        if (string.IsNullOrEmpty(processId) || cols is null || rows is null)
        {
            _sender.Send("process:error", new { error = "Missing required 'processId', 'cols', or 'rows' parameter" });
            return;
        }

        var response = await bridge.SendRequestAsync("process.resize",
            new { processId, cols, rows });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.resize failed", processId });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:resized", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleProcessKillAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' parameter" });
            return;
        }

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_signal", new
            {
                sessionId = sessionManagerId,
                processId,
                signal = "kill",
            });
        }

        var response = await bridge.SendRequestAsync("process.kill", new { processId });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.kill failed", processId });
            return;
        }

        _sender.Send("process:killed", new { processId });
    }

    private async Task HandleProcessBackgroundAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' parameter" });
            return;
        }

        var response = await bridge.SendRequestAsync("process.background", new { processId });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.background failed", processId });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:backgrounded", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleProcessForegroundAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' parameter" });
            return;
        }

        var response = await bridge.SendRequestAsync("process.foreground", new { processId });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.foreground failed", processId });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:foregrounded", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleProcessDetachAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' parameter" });
            return;
        }

        var response = await bridge.SendRequestAsync("process.detach", new { processId });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.detach failed", processId });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:detached", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleProcessAttachAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;
        var cols = payload.TryGetProperty("cols", out var colsEl) && colsEl.ValueKind == JsonValueKind.Number
            ? colsEl.GetInt32() : (int?)null;
        var rows = payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number
            ? rowsEl.GetInt32() : (int?)null;

        if (string.IsNullOrEmpty(processId))
        {
            _sender.Send("process:error", new { error = "Missing required 'processId' parameter" });
            return;
        }

        var rpcParams = new Dictionary<string, object?> { ["processId"] = processId };
        if (cols is not null) rpcParams["cols"] = cols;
        if (rows is not null) rpcParams["rows"] = rows;

        var response = await bridge.SendRequestAsync("process.attach", rpcParams);

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.attach failed", processId });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:attached", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    private async Task HandleProcessListAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString() : _registry.DefaultSessionManagerId;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null) return;

        if (string.IsNullOrEmpty(sessionManagerId))
        {
            _sender.Send("process:error", new { error = "No session manager available. Call sm:connect first." });
            return;
        }

        var response = await bridge.SendRequestAsync("process.list",
            new { sessionManagerId });

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.list failed" });
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:listed", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
    }

    /// <summary>
    /// Wires bridge notification forwarding. Called once after the bridge is available.
    /// Translates server-side process.* notifications to frontend process:* messages.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => _notificationRouter.WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>
    /// Wires bridge notification forwarding with an associated <paramref name="sessionManagerId"/>
    /// for DESIGN-1a correlation tuple injection. Every process:output / process:exited
    /// forwarded from this bridge will carry <c>sessionId = sessionManagerId</c>.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId) =>
        _notificationRouter.WireIfNeeded(bridge, sessionManagerId);

    public void Dispose() => _notificationRouter.Dispose();
}
