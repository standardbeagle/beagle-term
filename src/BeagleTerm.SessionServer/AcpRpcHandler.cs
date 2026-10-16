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
/// <para>
/// <b>No request here awaits a turn.</b> Every <c>acp.*</c> request for a session is dispatched
/// on one serial chain (<c>DispatchOrdering.KeyFor</c>), so a handler that held that chain for the
/// length of a <c>session/prompt</c> — which resolves only when the agent finishes, and blocks for
/// as long as a permission prompt goes unanswered — queued the permission reply, the abort and the
/// close behind the very turn they existed to unblock. <c>acp.input</c> now answers when the agent
/// has ACCEPTED the prompt; <c>acp.idle</c> and <c>acp.error</c> say when it ended.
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
    private readonly AgentSessionJournal _journal;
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
    private readonly HashSet<string> _drainingNotifications = [];
    private readonly object _announceLock = new();
    private readonly ConcurrentDictionary<string, byte> _creating = new();
    internal Func<Task>? CreateReservedForTest { get; set; }

    /// <summary>Test seam: runs after the agent is created but before the commit, so a test can
    /// force the post-create failure whose cleanup must still release the reservation.</summary>
    internal Func<Task>? AfterCreateForTest { get; set; }

    /// <summary>
    /// The correlation id of a create still in flight, so an <c>acp.exited</c> raised BEFORE
    /// <c>acp.created</c> (the agent died during the handshake) can still name the chat that is
    /// waiting on it. The chat has no session id at that point and filters on this instead.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _creatingCorrelation = new();

    /// <summary>
    /// One outbound chain per session. Live notifications are raised on the agent's stdout read
    /// loop, which must not wait on a client's socket, so they are written fire-and-forget — but
    /// <c>ServerClient</c>'s write lock is a <c>SemaphoreSlim</c>, which does not release in FIFO
    /// order, and N discarded writes racing for it can land out of sequence. Deltas are ordered
    /// text; chaining each session's writes keeps them in arrival order without blocking the loop.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _sendChains = new();
    private readonly object _sendChainLock = new();
    private int _disposed;

    public AcpRpcHandler(ConcurrentDictionary<string, ServerClient> clients, TranscriptStore? transcripts = null)
    {
        _clients = clients;
        _journal = new AgentSessionJournal("acp", transcripts);
        // Recovery is a courtesy; starting is not. A store that cannot be read must cost the
        // recovered chats, never the daemon (and every live PTY it would otherwise host).
        try { _journal.RecoverFromStore(); }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp transcript recovery", ex); }
        _acp = new AcpService(msg => ServerLog.Log(msg));

        // Gated on acp.created, all of them. Before the created goes out the GUI has no session id
        // to match on and drops whatever arrives — which was invisible while nothing spoke during
        // the handshake, and became a hole the moment session/load did: a resumed agent replays
        // its whole history as deltas BEFORE session/load returns, so every one of them was
        // recorded in the journal (a later attach showed them) and lost to the live chat. After
        // MarkCreated the gate is open and these send straight through, in arrival order.
        Action<string, string> onDelta = (sid, content) =>
            SendGated(sid, "acp.delta", new { sessionId = sid, content });
        Action<string, string> onReasoning = (sid, content) =>
            SendGated(sid, "acp.reasoning", new { sessionId = sid, content });
        Action<string> onIdle = sid =>
            SendGated(sid, "acp.idle", new { sessionId = sid });
        Action<string, string> onError = (sid, error) =>
            SendGated(sid, "acp.error", new { sessionId = sid, error });
        Action<string, string, string, string> onToolStart = (sid, callId, title, args) =>
            SendGated(sid, "acp.toolStart", new { sessionId = sid, toolCallId = callId, toolName = title, args });
        Action<string, string, string, string> onToolComplete = (sid, callId, title, status) =>
            SendGated(sid, "acp.toolComplete", new { sessionId = sid, toolCallId = callId, toolName = title, result = status });
        Action<string, string> onPermission = (sid, request) =>
            SendToOwner(sid, "acp.permissionRequest", new { sessionId = sid, request });
        // The agent is gone, but the SESSION is not forgotten here: a client that was
        // disconnected at this moment must still learn of the exit when it reattaches, so the
        // entry and its transcript linger until the retention sweep or an explicit close.
        Action<string> onExited = OnAgentExited;
        // The agent's own settings (model/mode/effort). Forwarded like any other event so a
        // remote session gets the same model picker a local one does — but never BEFORE
        // acp.created, which is what silently cost remote sessions their picker. See
        // _pendingNotifications.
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

    /// <summary>A detached-but-running agent keeps the daemon alive — see SessionServer.CheckIdle.</summary>
    internal bool HasRunningAgents => _journal.HasRunningSessions();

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

        // Changing another window's model mid-conversation is a mutation of its chat.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;

        try
        {
            await _acp.SetConfigOptionAsync(sessionId, optionId, value, ct);
            await client.WriteResponseAsync(request.Id, new { sessionId, optionId, value }, ct);
        }
        catch (KeyNotFoundException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                _journal.DescribeMissing(sessionId), ct);
        }
        catch (AcpUserFacingException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct);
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

        // Dispatch chains are per client; another client can create the same id concurrently.
        if (!_creating.TryAdd(sessionId, 0))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "ACP session already exists or is being created", ct);
            return;
        }

        AgentSessionEntry? registration = null;
        AgentSessionEntry? previous = null;
        var committed = false;

        // A restart of a recovered chat: resume the agent's own session when the agent can
        // (session/load); the transcript the client already holds is the fallback continuity.
        var resumeAgentSessionId = request.GetStringParam("resumeAgentSessionId");
        var created = false;

        try
        {
            registration = _journal.ReserveCreate(sessionId, client.Id, command, cwd, out previous);
            if (registration is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "ACP session already exists or is being created", ct);
                return;
            }
            ForgetPending(sessionId);
            if (correlationId is not null) _creatingCorrelation[sessionId] = correlationId;
            if (CreateReservedForTest is { } reserved) await reserved();

            // sendInitialPrompt:false — we send acp.created first, then the prompt, so the
            // GUI binds its sessionId before any prompt output streams back.
            await _acp.CreateSessionAsync(initialPrompt, cwd, command, sessionId,
                sendInitialPrompt: false, ct, resumeAgentSessionId: resumeAgentSessionId);
            created = true;
            if (AfterCreateForTest is { } afterCreate) await afterCreate();

            // The agent's own id, kept with the transcript so a recovered entry can be resumed.
            _journal.CommitCreate(registration, _acp.AgentSessionIdOf(sessionId));
            committed = true;

            // Commit, not response delivery, is the lifetime boundary. Even a cancelled reply
            // must finish the created gate so a later attach can replay the full handshake.
            try { await client.WriteResponseAsync(request.Id, new { sessionId, correlationId }, ct); }
            catch (Exception ex)
            {
                _journal.Detach(sessionId, client.Id);
                RpcErrorScrub.LogFault("acp.create response", ex);
            }
            if (client.IsFaulted) _journal.Detach(sessionId, client.Id);
            SendToOwner(sessionId, "acp.created", new { sessionId, correlationId });
            ServerLog.Log($"ACP session created: id={sessionId} owner={client.Id[..Math.Min(8, client.Id.Length)]}");

            // Release anything the agent reported during session/new — its model, mode and
            // effort options — now that the GUI has a session to attach them to.
            MarkCreated(sessionId);

            if (!string.IsNullOrEmpty(initialPrompt))
            {
                try { _ = _acp.StartTurn(sessionId, initialPrompt); }
                catch (Exception ex)
                {
                    // Only a message composed for the user goes out verbatim (as acp.input does);
                    // anything else names internals and is logged, with a fixed public text.
                    string error;
                    if (ex is AcpUserFacingException) error = ex.Message;
                    else
                    {
                        RpcErrorScrub.LogFault("acp.create initialPrompt", ex);
                        error = "Initial prompt could not be sent";
                    }
                    SendToOwner(sessionId, "acp.error", new { sessionId, error });
                }
            }
        }
        catch (Exception ex)
        {
            if (committed)
            {
                RpcErrorScrub.LogFault("acp.create after commit", ex);
                return;
            }
            try
            {
                if (created) await _acp.CloseSessionAsync(sessionId);
            }
            catch (Exception cleanupError)
            {
                // Cleanup must not swallow the failure the user came for, and must not strand
                // the reservation: log the cleanup fault and continue to the rollback.
                RpcErrorScrub.LogFault("acp.create cleanup", cleanupError);
            }
            if (registration is not null)
            {
                // The reservation goes whether or not the stop worked. A stop that failed (or
                // timed out with HasSession still true) leaves a process the user cannot reach —
                // orphaned, so it is recorded as exited and dropped from the service's tracking
                // (a registered orphan would make its id unusable forever) — and a reservation
                // kept forever makes the recovered conversation un-attachable ("still being
                // created") and un-resumable.
                _journal.MarkExited(sessionId);
                if (_acp.HasSession(sessionId)) _acp.ForgetSession(sessionId);
                try
                {
                    _journal.RollbackCreate(registration, previous);
                }
                finally { ForgetPending(sessionId); }
            }

            if (ex is AcpUserFacingException)
            {
                // Composed for the user — the command it typed, the agent's own auth instructions.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct);
                return;
            }
            // The raw message names the agent command, its cwd and whatever the spawn failed on;
            // that goes to the log, and the client gets the allowlisted opaque error.
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.create", ex, ct);
        }
        finally { _creating.TryRemove(sessionId, out _); }
    }

    /// <summary>
    /// Sends a notification, or holds it when the session's <c>acp.created</c> has not gone out yet.
    /// </summary>
    private void SendGated(string sessionId, string method, object payload)
    {
        lock (_announceLock)
        {
            if (!_journal.TryGet(sessionId, out var entry) || entry.Recovered) return;
            _pendingNotifications.GetOrAdd(sessionId, _ => []).Add((method, payload));
            // Process exit can precede the stdout reader's final buffered notifications.
            // Only this entry's exit opens that path; a new reservation starts gated again.
            if ((method != "acp.exited" && !_announced.Contains(sessionId) && !entry.Summarize().Exited)
                || !_drainingNotifications.Add(sessionId)) return;
        }
        DrainNotifications(sessionId);
    }

    /// <summary>
    /// Marks a session announced and starts its single drain. New arrivals queue behind the backlog.
    /// </summary>
    private void MarkCreated(string sessionId)
    {
        lock (_announceLock)
        {
            _announced.Add(sessionId);
            _creatingCorrelation.TryRemove(sessionId, out _);
            if (!_drainingNotifications.Add(sessionId)) return;
        }
        DrainNotifications(sessionId);
    }

    private void DrainNotifications(string sessionId)
    {
        var exited = _journal.TryGet(sessionId, out var entry) && entry.Summarize().Exited;
        while (true)
        {
            List<(string Method, object Payload)>? held;
            lock (_announceLock)
            {
                if (!_pendingNotifications.TryRemove(sessionId, out held))
                {
                    _drainingNotifications.Remove(sessionId);
                    if (exited)
                    {
                        _announced.Remove(sessionId);
                        _creatingCorrelation.TryRemove(sessionId, out _);
                    }
                    break;
                }
            }
            // No lock across journal callbacks or socket writes. Reentrant producers enqueue
            // behind this entire batch, and only this drainer may deliver them.
            foreach (var (method, payload) in held)
            {
                SendToOwner(sessionId, method, payload);
                exited |= method == "acp.exited";
            }
        }
        if (exited) ForgetSendChainWhenComplete(sessionId);
    }

    /// <summary>
    /// The agent process is gone. The SESSION is not forgotten — a client disconnected at this
    /// moment must still learn of the exit when it reattaches — but the created-gate state is.
    ///
    /// <para>
    /// Only <see cref="ForgetPending"/> removed from <c>_announced</c>, and it ran on
    /// create-failure and explicit close alone. A session whose agent EXITED was pruned from the
    /// journal by <see cref="PruneExitedSessions"/> while keeping its <c>_announced</c> entry for
    /// the daemon's life: trivial memory, but it also meant a recycled session id would skip the
    /// created gate and leak its early notifications past the frontend's bind.
    /// </para>
    /// </summary>
    private void OnAgentExited(string sessionId)
    {
        if (!_journal.TryGet(sessionId, out var entry) || entry.Recovered)
        {
            ForgetPending(sessionId);
            return;
        }
        // Exit follows the held batch and anything already queued by its callbacks. A failed
        // handshake has no created notification, so force its drain and retain the correlation id.
        _creatingCorrelation.TryGetValue(sessionId, out var correlationId);
        _journal.MarkExited(sessionId);
        SendGated(sessionId, "acp.exited", new { sessionId, correlationId });
    }

    /// <summary>Test seam: drives the same path the agent's own exit event does.</summary>
    internal void SimulateAgentExitedForTest(string sessionId) => OnAgentExited(sessionId);

    /// <summary>Test seam: whether the created-gate still holds state for this session.</summary>
    internal bool IsAnnouncedForTest(string sessionId)
    {
        lock (_announceLock) return _announced.Contains(sessionId);
    }

    /// <summary>Test seam: marks a session announced, as a successful acp.create does.</summary>
    internal void MarkCreatedForTest(string sessionId) => MarkCreated(sessionId);

    /// <summary>Drops the gate state for a session that failed or closed.</summary>
    private void ForgetPending(string sessionId)
    {
        lock (_announceLock)
        {
            _announced.Remove(sessionId);
            _pendingNotifications.TryRemove(sessionId, out _);
        }
        _creatingCorrelation.TryRemove(sessionId, out _);
        ForgetSendChainWhenComplete(sessionId);
    }

    private void ForgetSendChainWhenComplete(string sessionId)
    {
        if (!_sendChains.TryGetValue(sessionId, out var chain)) return;
        _ = chain.ContinueWith(_ =>
            _sendChains.TryRemove(new KeyValuePair<string, Task>(sessionId, chain)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Starts a turn and answers as soon as the agent has accepted the prompt. The turn's end
    /// arrives as <c>acp.idle</c> (or <c>acp.error</c> then <c>acp.idle</c>) — see the class
    /// remarks for why this must not await it.
    /// </summary>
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

        // Injecting a prompt into a conversation another window is holding is a mutation of that
        // window's transcript, not a read.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;

        try
        {
            _ = _acp.StartTurn(sessionId, content);
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { ok = true }, ct);
        }
        catch (KeyNotFoundException)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    _journal.DescribeMissing(sessionId), ct);
        }
        catch (AcpUserFacingException ex)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, ex.Message, ct);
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

        // Destructive, so it is owner-checked (see OwnershipGuard). A DETACHED session has no
        // holder and stays closable by anyone — that is the reattach contract, not a hole.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;

        try
        {
            await _acp.CloseSessionAsync(sessionId, ct);
            _journal.MarkExited(sessionId);
            try { await _journal.ForgetAsync(sessionId, ct); }
            finally { ForgetPending(sessionId); }
            ServerLog.Log($"ACP session closed: id={sessionId}");
            await client.WriteResponseAsync(request.Id, new { sessionId, closed = true }, ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.close", ex, ct);
        }
    }

    private async Task HandleAbort(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId))
        {
            // Aborting someone else's turn is destructive in the same way closing it is.
            if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
                return;
            _acp.Abort(sessionId);
        }
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { ok = true }, ct);
    }

    private async Task HandlePermissionResponse(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var requestId = request.GetStringParam("requestId");
        var optionId = request.GetStringParam("optionId");
        var cancelled = request.GetParam("cancelled") is { ValueKind: System.Text.Json.JsonValueKind.True };

        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(requestId))
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { ok = true }, ct);
            return;
        }

        // Approving a tool call in a conversation another window holds is that window's decision.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;

        var answered = _acp.RespondPermission(sessionId, requestId, optionId, cancelled);
        if (request.IsNotification) return;

        // A click that answered nothing must not look like one that did: the chat has already
        // dismissed its dialog, and "ok" would leave the agent blocked with no sign of it.
        if (answered)
            await client.WriteResponseAsync(request.Id, new { ok = true }, ct);
        else
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "That permission request is no longer waiting for an answer — it was already answered, released, or belongs to an agent that has exited", ct);
    }

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client,
    /// if any. A detached session keeps buffering: that buffer is what a reconnecting GUI is
    /// replayed on <c>acp.attach</c>, and it is why a VPN drop mid-answer no longer loses the
    /// answer. Live delivery is chained per session — see <see cref="_sendChains"/>.
    /// </summary>
    private void SendToOwner(string sessionId, string method, object payload)
    {
        var notification = JsonRpcProtocol.SerializeNotification(method, payload);
        var ownerId = _journal.RecordAndResolveOwner(sessionId, notification);
        if (ownerId is null || !_clients.TryGetValue(ownerId, out var client)) return;

        // Under a lock, not AddOrUpdate: ConcurrentDictionary may run an AddOrUpdate factory more
        // than once under contention and keep only one result, and both factories here have a
        // side effect — starting a write, or scheduling one as a continuation of the previous
        // chain link. A losing attempt still wrote, so the notification reached the client twice
        // (and, being a continuation, possibly out of order). The lock is held only to link the
        // chain; the write itself runs outside it (a first link starts synchronously but returns
        // at its first await, and never re-enters SendToOwner).
        lock (_sendChainLock)
        {
            _sendChains[sessionId] = _sendChains.TryGetValue(sessionId, out var previous)
                ? previous.ContinueWith(
                    _ => WriteQuietlyAsync(client, notification),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap()
                : WriteQuietlyAsync(client, notification);
        }
    }

    /// <summary>Test seam: routes one notification through the per-session send chain.</summary>
    internal void SendToOwnerForTest(string sessionId, string method, object payload)
        => SendToOwner(sessionId, method, payload);

    /// <summary>Test seam: registers an attached journal entry without spawning an agent.</summary>
    internal void SeedAttachedJournalSessionForTest(string sessionId, string ownerClientId)
        => _journal.Register(sessionId, ownerClientId, command: null, cwd: null);

    private static async Task WriteQuietlyAsync(ServerClient client, string notification)
    {
        try { await client.WriteLineAsync(notification, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"ACP notification write failed: {ex.GetType().Name}: {ex.Message}"); }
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
            recovered = s.Recovered,
            recoveredFromDaemonInstanceId = s.RecoveredFromDaemonInstanceId,
            agentSessionId = s.AgentSessionId,
        }).ToList();

        // See ProcessRpcHandler.HandleProcessList: the id makes "missing from this list" mean
        // one thing instead of two. The agent surfaces had no instance id anywhere in their
        // restore path at all.
        await client.WriteResponseAsync(request.Id,
            new { sessions, daemonInstanceId = SessionServer.InstanceId }, ct);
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
    /// <para>
    /// The replay is history, and history contains things that LOOK live — a permission request
    /// that was answered an hour ago, an idle that ended a turn now in progress. What is actually
    /// live is stated once, after the replay, in <c>acp.attached</c>: whether a turn is in
    /// flight, and which permission requests still await an answer. A chat that treated every
    /// replayed request as a fresh prompt asked the user to approve work already done, and one
    /// that trusted the replayed idle offered a composer to an agent still mid-answer.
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

        var claim = await AgentSessionAttach.ClaimAsync(_journal, _clients, client, request, sessionId, "acp", ct);
        if (claim.HeldBy is not null) return;
        var entry = claim.Entry;
        if (entry is null)
        {
            await client.WriteErrorAsync(request.Id, _journal.MissingCode(sessionId),
                _journal.DescribeMissing(sessionId), ct);
            return;
        }

        // Anything still held by the created-gate belongs to this session's history now.
        // Releasing it here keeps a reattach after a create that raced the disconnect from
        // stranding the agent's model/mode options.
        MarkCreated(sessionId);

        var correlationId = request.GetStringParam("correlationId");
        var summary = entry.Summarize();
        try
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                correlationId,
                command = summary.Command,
                cwd = summary.Cwd,
                exited = summary.Exited,
                recovered = summary.Recovered,
                replayCount = summary.BufferedNotifications,
                droppedNotifications = summary.DroppedNotifications,
            }, ct);

            // A synthesized created, carrying THIS attach's correlation id, ahead of the replay.
            // The GUI binds its sessionId on created and drops notifications for sessions it has
            // not heard of, so the backlog must not overtake it. The transcript's own original
            // created is replayed too, but with the previous correlation id, which the GUI ignores.
            // Every attach is announced and replayed — a retry included: attaches are serialised
            // per (client, session), so no earlier replay is still running (see Entry.Attach).
            await client.WriteLineAsync(
                JsonRpcProtocol.SerializeNotification("acp.created", new { sessionId, correlationId }), ct);

            await AgentSessionAttach.ReplayAsync(entry, client, claim.ReplayWindow, ct);
        }
        finally
        {
            // A failure before the drain must not leave its window open: live sends stay held
            // while one is, and nothing else would ever close it.
            entry.CancelReplay(claim.ReplayWindow);
        }

        // What is live NOW, after the history. Not recorded in the transcript: it describes this
        // moment, and replaying it later would be exactly the stale claim it exists to correct.
        await client.WriteLineAsync(
            JsonRpcProtocol.SerializeNotification("acp.attached", new
            {
                sessionId,
                correlationId,
                // Read after the replay, not from the pre-replay summary: an agent that exited
                // while its backlog drained was reported here as running, and the replayed exit
                // is history the chat ignores.
                exited = entry.Summarize().Exited,
                // Recovered: the transcript came from a previous daemon. The agent is not merely
                // exited, it never ran on this one; the chat renders read-only and says so.
                recovered = summary.Recovered,
                recoveredFromDaemonInstanceId = summary.RecoveredFromDaemonInstanceId,
                // What a restart needs: the agent as launched, where, and the agent's own id.
                command = summary.Command,
                cwd = summary.Cwd,
                agentSessionId = summary.AgentSessionId,
                busy = _acp.IsTurnInFlight(sessionId),
                pendingPermissionIds = _acp.PendingPermissionRequestIds(sessionId),
            }), ct);
        ServerLog.Log($"ACP session attached: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
    }

    /// <summary>Gives up ownership without closing the agent - the explicit half of the detach.</summary>
    private Task HandleDetach(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId)) _journal.Detach(sessionId, client.Id);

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
