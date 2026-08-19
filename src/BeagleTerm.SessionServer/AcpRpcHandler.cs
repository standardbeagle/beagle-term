using System.Collections.Concurrent;
using BeagleTerm.Acp;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles the <c>acp.*</c> RPC surface: <c>create</c>, <c>input</c>, <c>close</c>,
/// <c>abort</c>, <c>permissionResponse</c>, <c>setConfigOption</c>, and the attach trio
/// <c>list</c> / <c>attach</c> / <c>detach</c>.
///
/// <para>
/// Owns a single <see cref="AcpService"/> (shared Core implementation) that spawns the
/// configured ACP agent on THIS host — so on a WSL/SSH SessionServer the agent runs there, and
/// on the local daemon it runs there. Either way the agent is a child of the session server, not
/// of the GUI, which is what lets it outlive a reload.
/// </para>
/// <para>
/// Events stream back as <c>acp.*</c> notifications addressed to the session's OWNER, never
/// broadcast (per-connection isolation — '每連接各有其態'). A session with no owner is not a
/// session that stops: its notifications accumulate in <see cref="AgentSessionJournal"/> and are
/// replayed on <c>acp.attach</c>. Ownership and lifetime are separate concerns here — see the
/// journal for why they used to be the same field and what that cost.
/// </para>
/// </summary>
internal sealed class AcpRpcHandler : RpcHandlerBase, IAsyncDisposable
{
    private readonly AcpService _acp;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;

    /// <summary>
    /// Ownership, transcript and detach state. Replaced a plain sessionId -> clientId map, which
    /// conflated ownership with LIFETIME: losing the owner meant closing the agent, so a GUI
    /// reload or a VPN blip destroyed a running agent. See <see cref="AgentSessionJournal"/>.
    /// </summary>
    private readonly AgentSessionJournal _journal = new("acp");
    private readonly EventSubscriptionTracker _tracker = new(msg => ServerLog.Log(msg));

    /// <summary>
    /// Notifications raised before a session's <c>acp.created</c> has gone out, held until it has.
    ///
    /// <para>
    /// The frontend binds its sessionId on <c>acp.created</c> and drops messages for sessions it
    /// has not heard of, so anything overtaking it is lost silently. That is not hypothetical: the
    /// agent reports its model/mode options from inside <c>session/new</c>, i.e. before this
    /// handler returns and sends created, and remote sessions therefore had no model picker while
    /// local ones did. A local channel cannot hit this because it forwards straight from the
    /// events, in the order the service raises them.
    /// </para>
    /// <para>
    /// Held generically rather than per-message-type: the session update stream now carries plans,
    /// commands and mode changes too, and any of them can be reported during session/new. A gate
    /// that lists the affected types is a gate that misses the next one.
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, List<(string Method, object Payload)>> _pendingNotifications = new();
    private readonly HashSet<string> _announced = [];
    private readonly object _announceLock = new();
    private int _disposed;

    public AcpRpcHandler(ConcurrentDictionary<string, ServerClient> clients)
    {
        _clients = clients;
        _acp = new AcpService(msg => ServerLog.Log(msg));

        Action<string, string> onDelta = (sid, content) =>
            SendToOwner(sid, "acp.delta", new { sessionId = sid, content });
        Action<string, string> onReasoning = (sid, content) =>
            SendToOwner(sid, "acp.reasoning", new { sessionId = sid, content });
        Action<string> onIdle = sid =>
            SendToOwner(sid, "acp.idle", new { sessionId = sid });
        Action<string, string> onError = (sid, error) =>
            SendToOwner(sid, "acp.error", new { sessionId = sid, error });
        Action<string, string, string, string> onToolStart = (sid, callId, title, args) =>
            SendToOwner(sid, "acp.toolStart", new { sessionId = sid, toolCallId = callId, toolName = title, args });
        Action<string, string, string, string> onToolComplete = (sid, callId, title, status) =>
            SendToOwner(sid, "acp.toolComplete", new { sessionId = sid, toolCallId = callId, toolName = title, result = status });
        Action<string, string> onPermission = (sid, request) =>
            SendToOwner(sid, "acp.permissionRequest", new { sessionId = sid, request });
        // The agent is gone, but the SESSION is not forgotten here: a client that was
        // disconnected at this moment must still learn of the exit when it reattaches, so the
        // entry and its transcript linger until the retention sweep or an explicit close.
        Action<string> onExited = sid =>
        {
            SendToOwner(sid, "acp.exited", new { sessionId = sid });
            _journal.MarkExited(sid);
        };
        // The agent's own settings (model/mode/effort). Forwarded like any other event so a
        // remote session gets the same model picker a local one does — but never BEFORE
        // acp.created, which is what silently cost remote sessions their picker. See
        // _pendingConfigOptions.
        Action<string, IReadOnlyList<AcpConfigOption>> onConfigOptions = (sid, options) =>
            SendGated(sid, "acp.configOptions", new { sessionId = sid, options });

        // Every session/update, forwarded raw so a protocol variant with no case on either side
        // still reaches the renderer.
        Action<string, string, System.Text.Json.JsonElement> onSessionUpdate = (sid, kind, update) =>
            SendGated(sid, "acp.update", new { sessionId = sid, kind, update });

        _tracker.Track(() => _acp.DeltaReceived += onDelta, () => _acp.DeltaReceived -= onDelta);
        _tracker.Track(() => _acp.ReasoningDeltaReceived += onReasoning, () => _acp.ReasoningDeltaReceived -= onReasoning);
        _tracker.Track(() => _acp.SessionIdle += onIdle, () => _acp.SessionIdle -= onIdle);
        _tracker.Track(() => _acp.ErrorOccurred += onError, () => _acp.ErrorOccurred -= onError);
        _tracker.Track(() => _acp.ToolExecutionStarted += onToolStart, () => _acp.ToolExecutionStarted -= onToolStart);
        _tracker.Track(() => _acp.ToolExecutionCompleted += onToolComplete, () => _acp.ToolExecutionCompleted -= onToolComplete);
        _tracker.Track(() => _acp.PermissionRequested += onPermission, () => _acp.PermissionRequested -= onPermission);
        _tracker.Track(() => _acp.SessionExited += onExited, () => _acp.SessionExited -= onExited);
        _tracker.Track(() => _acp.ConfigOptionsReceived += onConfigOptions,
                       () => _acp.ConfigOptionsReceived -= onConfigOptions);
        _tracker.Track(() => _acp.SessionUpdateReceived += onSessionUpdate,
                       () => _acp.SessionUpdateReceived -= onSessionUpdate);

        Register("acp.create", HandleCreate);
        Register("acp.input", HandleInput);
        Register("acp.close", HandleClose);
        Register("acp.abort", HandleAbort);
        Register("acp.permissionResponse", HandlePermissionResponse);
        Register("acp.setConfigOption", HandleSetConfigOption);
        Register("acp.list", HandleList);
        Register("acp.attach", HandleAttach);
        Register("acp.detach", HandleDetach);
    }

    private async Task HandleSetConfigOption(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        var optionId = request.GetStringParam("optionId");
        var value = request.GetStringParam("value");

        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(optionId) || value is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId', 'optionId' and/or 'value' parameter", ct);
            return;
        }

        try
        {
            await _acp.SetConfigOptionAsync(sessionId, optionId, value, ct);
            await client.WriteResponseAsync(request.Id, new { sessionId, optionId, value }, ct);
        }
        catch (KeyNotFoundException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"ACP session '{sessionId}' not found", ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.setConfigOption", ex, ct);
        }
    }

    private async Task HandleCreate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", ct);
            return;
        }

        var correlationId = request.GetStringParam("correlationId");
        var command = request.GetStringParam("command");
        var initialPrompt = request.GetStringParam("initialPrompt");

        // Required, like sessionId. Only the caller knows which session this agent belongs to, so
        // only the caller can name its directory; this daemon's own cwd is whatever launched it,
        // which for a wsl.exe launch is a Windows-mapped path (see SessionRpcHandler). Rejecting
        // here gives the client a named parameter instead of a scrubbed internal error.
        var cwd = request.GetStringParam("cwd");
        if (string.IsNullOrEmpty(cwd))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'cwd' parameter", ct);
            return;
        }

        // Register ownership before launching so streamed events reach this client.
        _journal.Register(sessionId, client.Id, command, cwd);

        try
        {
            // sendInitialPrompt:false — we send acp.created first, then the prompt, so the
            // GUI binds its sessionId before any prompt output streams back.
            await _acp.CreateSessionAsync(initialPrompt, cwd, command, sessionId,
                sendInitialPrompt: false, ct);

            await client.WriteResponseAsync(request.Id, new { sessionId, correlationId }, ct);
            SendToOwner(sessionId, "acp.created", new { sessionId, correlationId });
            ServerLog.Log($"ACP session created: id={sessionId} owner={client.Id[..Math.Min(8, client.Id.Length)]}");

            // Release anything the agent reported during session/new — its model, mode and
            // effort options — now that the GUI has a session to attach them to.
            MarkCreated(sessionId);

            if (!string.IsNullOrEmpty(initialPrompt))
                _ = _acp.SendMessageAsync(sessionId, initialPrompt);
        }
        catch (Exception ex)
        {
            _journal.Forget(sessionId);
            ForgetPending(sessionId);
            ServerLog.Log($"ACP create failed: {ex.Message}");
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct);
        }
    }

    /// <summary>
    /// Sends a notification, or holds it when the session's <c>acp.created</c> has not gone out yet.
    /// </summary>
    private void SendGated(string sessionId, string method, object payload)
    {
        lock (_announceLock)
        {
            if (!_announced.Contains(sessionId))
            {
                _pendingNotifications.GetOrAdd(sessionId, _ => []).Add((method, payload));
                return;
            }
        }
        SendToOwner(sessionId, method, payload);
    }

    /// <summary>
    /// Marks a session announced and flushes anything held, in arrival order. Everything after
    /// this point sends straight through.
    /// </summary>
    private void MarkCreated(string sessionId)
    {
        List<(string Method, object Payload)>? held;
        lock (_announceLock)
        {
            _announced.Add(sessionId);
            _pendingNotifications.TryRemove(sessionId, out held);
        }

        if (held is null) return;
        foreach (var (method, payload) in held)
            SendToOwner(sessionId, method, payload);
    }

    /// <summary>Drops the gate state for a session that failed or closed.</summary>
    private void ForgetPending(string sessionId)
    {
        lock (_announceLock)
        {
            _announced.Remove(sessionId);
            _pendingNotifications.TryRemove(sessionId, out _);
        }
    }

    private async Task HandleInput(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var content = request.GetStringParam("content");

        if (string.IsNullOrEmpty(sessionId) || content is null)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' and/or 'content' parameter", ct);
            return;
        }

        try
        {
            await _acp.SendMessageAsync(sessionId, content);
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { ok = true }, ct);
        }
        catch (KeyNotFoundException)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"ACP session '{sessionId}' not found", ct);
        }
    }

    private async Task HandleClose(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", ct);
            return;
        }

        _acp.CloseSession(sessionId);
        _journal.Forget(sessionId);
        ForgetPending(sessionId);
        ServerLog.Log($"ACP session closed: id={sessionId}");
        await client.WriteResponseAsync(request.Id, new { sessionId, closed = true }, ct);
    }

    private Task HandleAbort(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId))
            _acp.Abort(sessionId);
        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { ok = true }, ct);
    }

    private Task HandlePermissionResponse(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var requestId = request.GetStringParam("requestId");
        var optionId = request.GetStringParam("optionId");
        var cancelled = request.GetParam("cancelled") is { ValueKind: System.Text.Json.JsonValueKind.True };

        if (!string.IsNullOrEmpty(sessionId) && !string.IsNullOrEmpty(requestId))
            _acp.RespondPermission(sessionId, requestId, optionId, cancelled);

        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { ok = true }, ct);
    }

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client,
    /// if any. A detached session keeps buffering: that buffer is what a reconnecting GUI is
    /// replayed on <c>acp.attach</c>, and it is why a VPN drop mid-answer no longer loses the
    /// answer.
    /// </summary>
    private void SendToOwner(string sessionId, string method, object payload)
    {
        var notification = JsonRpcProtocol.SerializeNotification(method, payload);
        var ownerId = _journal.RecordAndResolveOwner(sessionId, notification);
        if (ownerId is not null && _clients.TryGetValue(ownerId, out var client))
            _ = client.WriteLineAsync(notification, CancellationToken.None);
    }

    /// <summary>Lists every ACP session on this host, attached or detached.</summary>
    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessions = _journal.List().Select(s => new
        {
            sessionId = s.SessionId,
            command = s.Command,
            cwd = s.Cwd,
            attached = s.Attached,
            exited = s.Exited,
            created = s.Created,
            lastActivity = s.LastActivity,
            bufferedNotifications = s.BufferedNotifications,
            droppedNotifications = s.DroppedNotifications,
        }).ToList();

        await client.WriteResponseAsync(request.Id, new { sessions }, ct);
    }

    /// <summary>
    /// Reclaims a surviving ACP session for the calling client and replays the transcript it
    /// missed while detached.
    ///
    /// <para>
    /// The response goes out BEFORE the replay, for the same reason <c>acp.created</c> precedes
    /// the initial prompt: the GUI binds its sessionId on the reply and drops notifications for
    /// sessions it has not heard of, so a replay that overtook the reply would be discarded
    /// silently.
    /// </para>
    /// </summary>
    private async Task HandleAttach(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", ct);
            return;
        }

        var entry = _journal.Attach(sessionId, client.Id);
        if (entry is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"ACP session '{sessionId}' not found", ct);
            return;
        }

        // Anything still held by the created-gate belongs to this session's history now.
        // Releasing it here keeps a reattach after a create that raced the disconnect from
        // stranding the agent's model/mode options.
        MarkCreated(sessionId);

        var correlationId = request.GetStringParam("correlationId");
        var summary = entry.Summarize();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionId,
            correlationId,
            command = summary.Command,
            cwd = summary.Cwd,
            exited = summary.Exited,
            replayCount = summary.BufferedNotifications,
            droppedNotifications = summary.DroppedNotifications,
        }, ct);

        // A synthesized created, carrying THIS attach's correlation id, ahead of the replay.
        // The GUI binds its sessionId on created and drops notifications for sessions it has not
        // heard of, so the backlog must not overtake it. The transcript's own original created is
        // replayed too, but with the previous correlation id, which the GUI ignores.
        await client.WriteLineAsync(
            JsonRpcProtocol.SerializeNotification("acp.created", new { sessionId, correlationId }), ct);

        await AgentSessionAttach.ReplayAsync(entry, client, ct);
        ServerLog.Log($"ACP session attached: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
    }

    /// <summary>Gives up ownership without closing the agent - the explicit half of the detach.</summary>
    private Task HandleDetach(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId) && _journal.TryGet(sessionId, out var entry))
            entry.DetachIf(client.Id);

        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { sessionId, detached = true }, ct);
    }

    /// <summary>
    /// Releases the sessions a disconnecting client owned. They stay ALIVE and detached - the
    /// tmux contract (<c>.claude/rules/tmux-architecture.md</c>). This used to close every one of
    /// them, so a GUI reload or a dropped VPN killed a running agent while the PTY sessions next
    /// to it survived.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        var released = _journal.DetachClient(clientId);
        if (released.Count > 0)
            ServerLog.Log($"ACP: detached {released.Count} session(s) from a disconnecting client; the agents keep running");
    }

    /// <summary>Drops sessions whose agent exited longer ago than <paramref name="cutoff"/>.</summary>
    internal int PruneExitedSessions(DateTime cutoff) => _journal.PruneExited(cutoff);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
        await _acp.DisposeAsync();
    }
}
