using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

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
    private readonly SessionTransportRegistry _registry;
    private readonly SessionManagerBridgeResolver _routes;
    private readonly BridgeNotificationRouter _notificationRouter;

    public ProcessHandler(
        MessageSender sender,
        ISessionBridgeManager localBridgeManager,
        SessionTransportRegistry registry,
        ITransportResolver? transportResolver = null)
    {
        _sender = sender;
        _localBridgeManager = localBridgeManager;
        _registry = registry;
        _routes = new SessionManagerBridgeResolver(localBridgeManager, transportResolver, registry);
        _notificationRouter = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["process.output"] = "process:output",
            ["process.exited"] = "process:exited",
            // The daemon telling THIS bridge that another client took a process it held. This is
            // the only way a client learns it was displaced — the GUI has no detach command of
            // its own (process:detach was a dead message and is gone); a disconnect detaches.
            ["process.displaced"] = "process:displaced",
        }, registry: registry);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("process:spawn", HandleProcessSpawnAsync);
        register("process:input", HandleProcessInputAsync);
        register("process:resize", HandleProcessResizeAsync);
        register("process:kill", HandleProcessKillAsync);
        register("process:background", HandleProcessBackgroundAsync);
        register("process:foreground", HandleProcessForegroundAsync);
        // process:detach and process:list are gone: no frontend sent either
        // (.claude/rules/message-naming.md, dead messages). A client disconnect is what detaches,
        // and the process inventory comes from sm:list-processes. The daemon-side process.detach /
        // process.list RPCs are untouched — this removes the GUI relay, not the capability.
        register("process:attach", HandleProcessAttachAsync);
        register("process:transcript", HandleProcessTranscriptAsync);
    }

    /// <summary>
    /// Sends <c>process:error</c> carrying only the ids that are KNOWN. Absent, not null: a null
    /// id on the wire compares equal to a caller that minted none, and a serializer that writes
    /// nulls would turn every unstamped failure into one that matches them all
    /// (.claude/rules/correlation-ids.md).
    /// </summary>
    /// <param name="processId">
    /// Only where the caller matches on it. A chat treats a process:error naming its attach target
    /// as "the reattach failed", so a failed keystroke, resize or state change that could not even
    /// reach the daemon must not name the process — see <see cref="GetConnectedBridgeForInputAsync"/>.
    /// </param>
    private void SendProcessError(string error, string? correlationId = null,
        string? sessionManagerId = null, string? processId = null, string? code = null)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        if (!string.IsNullOrEmpty(sessionManagerId)) fields["sessionManagerId"] = sessionManagerId;
        if (!string.IsNullOrEmpty(correlationId)) fields["correlationId"] = correlationId;
        if (!string.IsNullOrEmpty(processId)) fields["processId"] = processId;
        if (!string.IsNullOrEmpty(code)) fields["code"] = code;
        _sender.Send("process:error", fields);
    }

    /// <summary>
    /// The session manager a <c>process:*</c> request addresses: the one it names, else the
    /// (always local) default. Read through <see cref="RequestIds"/>, so a JSON <c>null</c> or a
    /// blank id is "none named", exactly as an absent field is — it used to read as a null id that
    /// skipped the default and reached the daemon naming no manager at all.
    /// </summary>
    private string? SessionManagerIdOf(JsonElement payload)
        => RequestIds.From(payload).SessionManagerId ?? _registry.DefaultSessionManagerId;

    private async Task<ISessionBridge?> GetLocalBridgeAsync(string? correlationId = null,
        string? attachProcessId = null)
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
            DiagnosticLog.Log($"[ProcessHandler] GetLocalBridgeAsync failed: {ex}");
            SendProcessError($"Session bridge not available: {ErrorSanitizer.ForClient(ex)}",
                correlationId, processId: attachProcessId);
            return null;
        }
    }

    /// <summary>
    /// Resolves the bridge for a given session, along the route
    /// <see cref="SessionManagerBridgeResolver.RouteFor"/> gives it.
    /// </summary>
    /// <param name="correlationId">
    /// Correlation id of the request being served, echoed on any process:error emitted here.
    /// A bridge that will not connect is the most common spawn failure on WSL/SSH, and the
    /// components that wait for process:spawned filter process:error on correlationId — so an
    /// unstamped failure is invisible to them and the caller hangs on its loading state forever.
    /// </param>
    /// <param name="attachProcessId">
    /// Stamped as <c>processId</c> ONLY for <c>process:attach</c>, whose caller matches its failure
    /// on it — the same rule, for the same reason, as <see cref="TryBridgeCallAsync"/>. An attach
    /// that could not reach the host at all used to be answered with an error naming nothing, so
    /// the reattaching chat sat on "Reattached" until its silence deadline.
    /// </param>
    private async Task<ISessionBridge?> GetBridgeForSessionAsync(
        string? sessionManagerId, string? correlationId = null, string? attachProcessId = null)
    {
        var route = _routes.RouteFor(sessionManagerId);
        if (route.IsLocal) return await GetLocalBridgeAsync(correlationId, attachProcessId);

        try
        {
            var bridge = await route.Manager.GetOrCreateBridgeAsync(route.Config);
            // DESIGN-1a: pass sessionManagerId for correlation tuple injection.
            WireIfNeeded(bridge, sessionManagerId);
            return bridge;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProcessHandler] GetBridgeForSessionAsync failed: {ex}");
            SendProcessError($"Remote session bridge not available: {ErrorSanitizer.ForClient(ex)}",
                correlationId, sessionManagerId, attachProcessId);
            return null;
        }
    }

    /// <summary>
    /// The bridge for a keystroke or resize: the CONNECTED one, never a new connect. While a host
    /// is down, going through <see cref="GetBridgeForSessionAsync"/> made every queued keystroke
    /// run a full bootstrap (up to the transport's connect deadline, 180s on WSL) one after
    /// another — the reconnect loop owns bringing the bridge back, and input typed into a dead
    /// terminal has nowhere meaningful to go. Returns null (after reporting "not connected")
    /// when there is no live bridge. A manager that cannot answer the question (test doubles)
    /// keeps the historical get-or-create path.
    /// </summary>
    private async Task<ISessionBridge?> GetConnectedBridgeForInputAsync(string? sessionManagerId, string? processId)
    {
        // A NAMED manager this backend does not know is refused, never defaulted: falling through
        // to the local bridge would deliver a remote chat's prompt or permission answer to the
        // wrong daemon (a stale id after a backend restart looks exactly like this).
        var route = _routes.RouteFor(sessionManagerId);
        if (!route.IsKnown)
        {
            DiagnosticLog.Log($"[ProcessHandler] refused input/resize for {processId}: unknown session manager {sessionManagerId}");
            _sender.Send("process:error", new
            {
                error = "Unknown session server; input was not delivered",
                code = "unknown-session-manager",
                sessionManagerId
            });
            return null;
        }

        if (!route.Manager.CanReportConnectedBridge)
            return await GetBridgeForSessionAsync(sessionManagerId);

        var bridge = route.Manager.TryGetConnectedBridge(route.Config);
        if (bridge is null)
        {
            // Deliberately NOT stamped with processId: ClaudeChat treats a process:error naming its
            // attach target as "the reattach failed" and forgets the desktop linkage — a dropped
            // keystroke during a reconnect must never erase state. The connection state itself
            // reaches the UI through sm:state-changed.
            DiagnosticLog.Log($"[ProcessHandler] dropped input/resize for {processId}: no live bridge for {sessionManagerId ?? "local"}");
            _sender.Send("process:error", new
            {
                error = "Not connected to the session server; input was not delivered",
                code = "not-connected",
                sessionManagerId
            });
            return null;
        }

        if (route.IsLocal) WireIfNeeded(bridge);
        else WireIfNeeded(bridge, sessionManagerId);
        return bridge;
    }

    /// <summary>
    /// Sends one RPC on a bridge that may be dying, and answers on <c>process:error</c> when the
    /// bridge throws (disconnected, timed out) instead of returning an error reply. Left to the
    /// dispatcher's catch-all that is a generic <c>error</c>, which no process:* caller listens
    /// for: a spawn sat blank waiting for a <c>process:spawned</c> that would never come.
    /// Returns null after replying.
    /// </summary>
    /// <param name="attachProcessId">
    /// Stamped as <c>processId</c> ONLY for <c>process:attach</c>, whose caller matches its failure
    /// on it. Never for input, resize or the state changes: a chat treats a process:error naming
    /// its attach target as "the reattach failed" (see <see cref="GetConnectedBridgeForInputAsync"/>).
    /// No <c>code</c> either way — a bridge fault is "could not verify", never "not-found".
    /// </param>
    private async Task<JsonRpcResponse?> TryBridgeCallAsync(ISessionBridge bridge,
        string rpcMethod, object? rpcParams, string? sessionManagerId,
        string? correlationId = null, string? attachProcessId = null)
    {
        try
        {
            return await bridge.SendRequestAsync(rpcMethod, rpcParams);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProcessHandler] {rpcMethod} failed on the bridge: {ex}");
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["error"] = $"The session server did not answer {rpcMethod}: {ErrorSanitizer.ForClient(ex)}",
            };
            // Absent, not null, when unknown (the correlation-ids rule).
            if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
            if (correlationId is not null) fields["correlationId"] = correlationId;
            if (attachProcessId is not null) fields["processId"] = attachProcessId;
            _sender.Send("process:error", fields);
            return null;
        }
    }

    private async Task HandleProcessSpawnAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        // Read correlationId before acquiring the bridge: a bridge failure emits process:error
        // and the caller can only recognize it as its own if that error is stamped.
        var correlationId = RequestCorrelation.From(payload);

        // A NAMED manager this backend does not know is refused, as input and resize already
        // were: falling through to the local route started a stale remote id's program on the
        // wrong machine (or had the local daemon answer "not found" about a host it is not).
        if (!_routes.RouteFor(sessionManagerId).IsKnown)
        {
            DiagnosticLog.Log($"[ProcessHandler] refused spawn: unknown session manager {sessionManagerId}");
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["error"] = "Unknown session server; the process was not started",
                ["code"] = "unknown-session-manager",
                ["sessionManagerId"] = sessionManagerId,
            };
            if (correlationId is not null) fields["correlationId"] = correlationId;
            _sender.Send("process:error", fields);
            return;
        }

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

        var response = await TryBridgeCallAsync(bridge, "process.spawn", rpcParams, sessionManagerId, correlationId);
        if (response is null) return;

        if (response.IsError)
        {
            // Carry correlationId so the requesting component can match this failure to
            // its own spawn. Without it the inline PTY that asked for this process has no
            // way to tell the failure is its own, and sits blank waiting for a
            // process:spawned that will never arrive.
            // A daemon that no longer knows the manager (it restarted under this page) is the one
            // refusal the spawner recovers from by itself, exactly as sm:exec's: rebind the owning
            // process and resend — nothing was started. SmHandler.IsSessionManagerGone owns the test.
            SendProcessError(response.Error?.Message ?? "process.spawn failed", correlationId, sessionManagerId,
                code: SmHandler.IsSessionManagerGone(response.Error) ? SmHandler.SessionManagerGoneCode : null);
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
        else
        {
            // A result-less success used to send NOTHING, and the spawning tile sat blank until
            // its silence deadline. See SmHandler.NoResult.
            SendProcessError(SmHandler.NoResult("process.spawn"), correlationId, sessionManagerId);
        }
    }

    private async Task HandleProcessInputAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId);
        if (bridge is null) return;

        var data =payload.TryGetProperty("data", out var dataEl)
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

        var response = await TryBridgeCallAsync(bridge, "process.input",
            new { processId, data }, sessionManagerId);
        if (response is null) return;

        if (response.IsError)
        {
            _sender.Send("process:error", new { error = response.Error?.Message ?? "process.input failed", processId });
        }
    }

    private async Task HandleProcessResizeAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId);
        if (bridge is null) return;

        var cols = payload.TryGetProperty("cols", out var colsEl) && colsEl.ValueKind == JsonValueKind.Number
            ? colsEl.GetInt32() : (int?)null;
        var rows = payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number
            ? rowsEl.GetInt32() : (int?)null;

        if (string.IsNullOrEmpty(processId) || cols is null || rows is null)
        {
            _sender.Send("process:error", new { error = "Missing required 'processId', 'cols', or 'rows' parameter" });
            return;
        }

        var response = await TryBridgeCallAsync(bridge, "process.resize",
            new { processId, cols, rows }, sessionManagerId);
        if (response is null) return;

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
        var sessionManagerId = SessionManagerIdOf(payload);
        // Read before acquiring the bridge, as spawn does: every failure below is answered on
        // process:error, and one that does not echo the request's id cannot be told from any
        // other process's failure — a caller awaiting this kill waits out its silence deadline.
        var correlationId = RequestCorrelation.From(payload);
        // As for attach: only the host the request named may say the process is gone.
        var answeredByNamedHost = _routes.RouteFor(sessionManagerId).IsKnown;
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, correlationId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            SendProcessError("Missing required 'processId' parameter", correlationId);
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

        var response = await TryBridgeCallAsync(bridge, "process.kill", new { processId }, sessionManagerId,
            correlationId);
        if (response is null) return;

        if (response.IsError)
        {
            if (response.Error?.Message == $"Process '{processId}' not found" && answeredByNamedHost)
            {
                // The owning daemon has no such process: it already ended (a CLI that exited while
                // no window watched, or a kill that landed before a retry). The caller wanted it
                // stopped, and it is — tagged so a Close can settle instead of failing for good.
                var gone = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["error"] = response.Error.Message,
                    ["processId"] = processId,
                    ["code"] = "not-found",
                };
                if (correlationId is not null) gone["correlationId"] = correlationId;
                _sender.Send("process:error", gone);
                return;
            }
            SendProcessError(response.Error?.Message ?? "process.kill failed", correlationId, processId: processId);
            return;
        }

        var killed =new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId };
        if (correlationId is not null) killed["correlationId"] = correlationId;
        _sender.Send("process:killed", killed);
    }

    private async Task HandleProcessBackgroundAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        // See HandleProcessKillAsync: the id is read first so every failure can echo it.
        var correlationId = RequestCorrelation.From(payload);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, correlationId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            SendProcessError("Missing required 'processId' parameter", correlationId);
            return;
        }

        var response = await TryBridgeCallAsync(bridge, "process.background", new { processId }, sessionManagerId,
            correlationId);
        if (response is null) return;

        if (response.IsError)
        {
            SendProcessError(response.Error?.Message ?? "process.background failed", correlationId, processId: processId);
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:backgrounded", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
        else
        {
            SendProcessError(SmHandler.NoResult("process.background"), correlationId);
        }
    }

    private async Task HandleProcessForegroundAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        // See HandleProcessKillAsync: the id is read first so every failure can echo it.
        var correlationId = RequestCorrelation.From(payload);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId, correlationId);
        if (bridge is null) return;

        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            SendProcessError("Missing required 'processId' parameter", correlationId);
            return;
        }

        var response = await TryBridgeCallAsync(bridge, "process.foreground", new { processId }, sessionManagerId,
            correlationId);
        if (response is null) return;

        if (response.IsError)
        {
            SendProcessError(response.Error?.Message ?? "process.foreground failed", correlationId, processId: processId);
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:foregrounded", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
        else
        {
            SendProcessError(SmHandler.NoResult("process.foreground"), correlationId);
        }
    }

    private async Task HandleProcessAttachAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(payload);
        // GetBridgeForSessionAsync answers a manager id this backend never registered from the
        // LOCAL bridge. That keeps a local process reachable across a backend restart, but it also
        // means a stale REMOTE id is asked of the wrong daemon — whose "not found" is true of
        // itself and says nothing about the host the process lives on. Only an answer from the
        // host the request named may be passed on as proof (see the not-found branch below).
        var answeredByNamedHost = _routes.RouteFor(sessionManagerId).IsKnown;
        // Both ids are read BEFORE the bridge is acquired. A host that will not connect is the
        // most likely way a reattach fails, and that failure used to name neither: the chat
        // matches its attach failure on processId and budgets silence on correlationId, so it
        // learned nothing and waited out the whole deadline.
        var correlationId = RequestCorrelation.From(payload);
        var processId = payload.TryGetProperty("processId", out var pidEl)
            ? pidEl.GetString() : null;

        if (string.IsNullOrEmpty(processId))
        {
            SendProcessError("Missing required 'processId' parameter", correlationId);
            return;
        }

        var bridge = await GetBridgeForSessionAsync(sessionManagerId, correlationId, attachProcessId: processId);
        if (bridge is null) return;

        var cols = payload.TryGetProperty("cols", out var colsEl) && colsEl.ValueKind == JsonValueKind.Number
            ? colsEl.GetInt32() : (int?)null;
        var rows = payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Number
            ? rowsEl.GetInt32() : (int?)null;

        var rpcParams = new Dictionary<string, object?> { ["processId"] = processId };
        if (cols is not null) rpcParams["cols"] = cols;
        if (rows is not null) rpcParams["rows"] = rows;
        // Forwarded only as a STRING naming the holder to displace (see the daemon's
        // AttachTakeover): the daemon ignores a bare `true`, and the frontend no longer sends one —
        // a reload re-attaches through this same bridge client, so no takeover is needed, and a
        // foreign live holder is meant to be refused, not stolen from.
        if (payload.TryGetProperty("takeover", out var takeoverEl) && takeoverEl.ValueKind == JsonValueKind.String
            && takeoverEl.GetString() is { Length: > 0 } takeoverHolder)
            rpcParams["takeover"] = takeoverHolder;

        var response = await TryBridgeCallAsync(bridge, "process.attach", rpcParams, sessionManagerId,
            correlationId, attachProcessId: processId);
        if (response is null) return;

        if (response.IsError)
        {
            // A refusal names the live holder in `data.holderClientId`. Surface it as its own
            // code so the frontend can tell "held by another window" (the process is alive, keep
            // the block and say so) from "gone" (forget the linkage).
            var holder = response.Error?.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("holderClientId", out var holderEl)
                && holderEl.ValueKind == JsonValueKind.String
                ? holderEl.GetString() : null;
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["error"] = response.Error?.Message ?? "process.attach failed",
                ["processId"] = processId,
            };
            if (holder is not null)
            {
                fields["code"] = "held-elsewhere";
                fields["holderClientId"] = holder;
            }
            else if (response.Error?.Message == $"Process '{processId}' not found" && answeredByNamedHost)
            {
                // The only answer that proves the process is gone. Anything else (busy, a
                // transient bridge fault) must not make the frontend forget the linkage.
                fields["code"] = "not-found";
            }
            // The daemon's refusal is the answer to THIS attach: echo its id so a caller that
            // minted one can tell its own refusal from another window's. Absent when the request
            // carried none.
            if (correlationId is not null) fields["correlationId"] = correlationId;
            _sender.Send("process:error", fields);
            return;
        }

        if (response.Result is { } result)
        {
            _sender.Send("process:attached", JsonSerializer.Deserialize<object>(result.GetRawText())!);
        }
        else
        {
            // Not "not-found": a result-less answer proves nothing about the process.
            SendProcessError(SmHandler.NoResult("process.attach"), correlationId, sessionManagerId, processId);
        }
    }

    /// <summary>
    /// The persisted stream of a pipes process the daemon no longer runs (a /claude chat that
    /// died with a previous daemon), or — with <c>forget: true</c> — its deletion. A request /
    /// reply pair: the frontend awaits <c>process:transcript:result</c> / <c>:error</c> through
    /// <c>rpc.ts</c>, so every id the request carried is echoed.
    /// </summary>
    private async Task HandleProcessTranscriptAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(payload);
        var bridge = await GetBridgeForSessionAsync(sessionManagerId);
        if (bridge is null)
        {
            _sender.ReplyError("process:transcript", ids, "Session bridge is not available");
            return;
        }

        var processId = payload.TryGetProperty("processId", out var pidEl) ? pidEl.GetString() : null;
        if (string.IsNullOrEmpty(processId))
        {
            _sender.ReplyError("process:transcript", ids, "Missing required 'processId' parameter");
            return;
        }

        var rpcParams = new Dictionary<string, object?> { ["processId"] = processId };
        if (payload.TryGetProperty("forget", out var forgetEl) && forgetEl.ValueKind == JsonValueKind.True)
            rpcParams["forget"] = true;

        var response = await bridge.SendRequestAsync("process.transcript", rpcParams);
        if (response.IsError)
        {
            _sender.ReplyError("process:transcript", ids, response.Error?.Message ?? "process.transcript failed");
            return;
        }
        if (response.Result is not { } result)
        {
            _sender.ReplyError("process:transcript", ids, "process.transcript returned no result");
            return;
        }

        _sender.Reply("process:transcript", ids, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["result"] = JsonSerializer.Deserialize<object>(result.GetRawText())!
        });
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
