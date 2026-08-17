using System.Collections.Concurrent;
using BeagleTerm.Acp;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all acp.* RPC methods: create, input, close, abort, permissionResponse.
/// Owns a single <see cref="AcpService"/> (shared Core implementation) that spawns the
/// configured ACP agent on THIS host — so on a WSL/SSH SessionServer the agent runs
/// remotely, matching Claude/Copilot. Streams ACP events back as acp.* notifications,
/// scoped to the owning client (per-connection isolation — '每連接各有其態').
/// </summary>
internal sealed class AcpRpcHandler : RpcHandlerBase, IAsyncDisposable
{
    private readonly AcpService _acp;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private readonly ConcurrentDictionary<string, string> _sessionOwners = new();
    private readonly EventSubscriptionTracker _tracker = new(msg => ServerLog.Log(msg));

    /// <summary>
    /// Sessions whose <c>acp.created</c> has gone out, and the options that arrived before it.
    ///
    /// <para>
    /// <see cref="AcpService"/> raises SessionCreated and then ConfigOptionsReceived, in that
    /// order and for a stated reason — the GUI binds its sessionId on the first and would drop
    /// the second otherwise. A local channel forwards both in that order because it is wired
    /// straight to the events. This handler is not: it sends <c>acp.created</c> only after
    /// <c>CreateSessionAsync</c> RETURNS, while the options are raised from inside that call, so
    /// on the wire they overtook it. The result was the reported asymmetry — a local opencode
    /// session had model/mode dropdowns and the same session over SSH had none, because the one
    /// message carrying them arrived for a session the frontend had not heard of yet.
    /// </para>
    /// <para>
    /// Value null means "created not yet sent, nothing held"; a non-null value is the pending
    /// options. Both are flushed and the entry marked announced by <see cref="MarkCreated"/>.
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, object?> _pendingConfigOptions = new();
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
        Action<string> onExited = sid =>
        {
            SendToOwner(sid, "acp.exited", new { sessionId = sid });
            _sessionOwners.TryRemove(sid, out _);
            ForgetPending(sid);
        };
        // The agent's own settings (model/mode/effort). Forwarded like any other event so a
        // remote session gets the same model picker a local one does — but never BEFORE
        // acp.created, which is what silently cost remote sessions their picker. See
        // _pendingConfigOptions.
        Action<string, IReadOnlyList<AcpConfigOption>> onConfigOptions = (sid, options) =>
        {
            var payload = new { sessionId = sid, options };
            lock (_announceLock)
            {
                if (!_announced.Contains(sid))
                {
                    // Held, not dropped: these are the options from session/new, the only place
                    // an agent reports them. Losing them means no picker for the session's life.
                    _pendingConfigOptions[sid] = payload;
                    return;
                }
            }
            SendToOwner(sid, "acp.configOptions", payload);
        };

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

        Register("acp.create", HandleCreate);
        Register("acp.input", HandleInput);
        Register("acp.close", HandleClose);
        Register("acp.abort", HandleAbort);
        Register("acp.permissionResponse", HandlePermissionResponse);
        Register("acp.setConfigOption", HandleSetConfigOption);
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
        _sessionOwners[sessionId] = client.Id;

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
            _sessionOwners.TryRemove(sessionId, out _);
            ForgetPending(sessionId);
            ServerLog.Log($"ACP create failed: {ex.Message}");
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct);
        }
    }

    /// <summary>
    /// Marks a session announced and flushes any config options that arrived first. Everything
    /// after this point sends straight through.
    /// </summary>
    private void MarkCreated(string sessionId)
    {
        object? held;
        lock (_announceLock)
        {
            _announced.Add(sessionId);
            _pendingConfigOptions.TryRemove(sessionId, out held);
        }

        if (held is not null)
            SendToOwner(sessionId, "acp.configOptions", held);
    }

    /// <summary>Drops the gate state for a session that failed or closed.</summary>
    private void ForgetPending(string sessionId)
    {
        lock (_announceLock)
        {
            _announced.Remove(sessionId);
            _pendingConfigOptions.TryRemove(sessionId, out _);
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
        _sessionOwners.TryRemove(sessionId, out _);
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

    private void SendToOwner(string sessionId, string method, object payload)
    {
        var notification = JsonRpcProtocol.SerializeNotification(method, payload);
        if (_sessionOwners.TryGetValue(sessionId, out var ownerId)
            && _clients.TryGetValue(ownerId, out var client))
        {
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        }
    }

    /// <summary>Closes every ACP session owned by a disconnecting client.</summary>
    public void CleanupClient(string clientId)
    {
        foreach (var (sessionId, ownerId) in _sessionOwners)
        {
            if (ownerId != clientId) continue;
            if (_sessionOwners.TryRemove(sessionId, out _))
            {
                ForgetPending(sessionId);
                try { _acp.CloseSession(sessionId); }
                catch (Exception ex) { ServerLog.Log($"ACP CleanupClient: close {sessionId} threw: {ex.Message}"); }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
        await _acp.DisposeAsync();
    }
}
