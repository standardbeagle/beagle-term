using BeagleTerm.Agents;
using BeagleTerm.Agents.Turns;
using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles the <c>acp.*</c> RPC surface: <c>create</c>, <c>input</c>, <c>close</c>,
/// <c>abort</c>, <c>permissionResponse</c>, <c>setConfigOption</c>, <c>queue</c> (the prompt queue,
/// <see cref="ChatQueueService"/>), and the attach trio <c>list</c> / <c>attach</c> / <c>detach</c>.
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
internal sealed partial class AcpRpcHandler : RpcHandlerBase, IHandoverParticipant, IAsyncDisposable
{
    private readonly AcpService _acp;

    /// <summary>
    /// Ownership, transcript and detach state. Replaced a plain sessionId -> clientId map, which
    /// conflated ownership with LIFETIME: losing the owner meant closing the agent, so a GUI
    /// reload or a VPN blip destroyed a running agent. See <see cref="AgentSessionJournal"/>.
    /// </summary>
    private readonly AgentSessionJournal _journal;
    private readonly EventSubscriptionTracker _tracker = new(msg => ServerLog.Log(msg));

    /// <summary>
    /// The send chain, the created-gate and the attach sequence. See
    /// <see cref="AgentSurface"/>. Notably the gate: the agent reports its model/mode options from
    /// inside <c>session/new</c>, before <c>acp.created</c> goes out, and remote sessions had no
    /// model picker until those were held for it.
    /// </summary>
    private readonly AgentSurface _surface;
    private readonly ConcurrentDictionary<string, byte> _creating = new();

    /// <summary>The sender's id for the prompt being handed to the agent on this flow of control; null for any other prompt.</summary>
    private readonly AsyncLocal<string?> _sendingPromptId = new();

    /// <summary>
    /// The queue item whose prompt is about to be raised as sent: set by <see cref="PublishQueue"/>, read by
    /// onPromptSent, which <c>StartTurn</c> raises right after it on the same thread.
    /// </summary>
    private readonly AsyncLocal<string?> _sentQueueItem = new();

    /// <summary>
    /// The daemon-owned prompt queue (design §6.1): what is typed while the agent is mid-turn, sent one per
    /// turn end. Fed the agent's facts from the events below; told the user's ops by <c>acp.queue</c>.
    /// </summary>
    private readonly ChatQueueService _queue;

    /// <summary>
    /// Each chat's running turn reduced to its work fold (design §4.6): <c>acp.turnFold</c>. A running
    /// turn's folds are statements about this moment (unjournaled; an attach states the current one); the
    /// final one is recorded, so a replay — and a recovered chat's transcript — renders its turns folded.
    /// </summary>
    private readonly AcpTurnTracker _turns;

    /// <summary>
    /// chat id -> the session manager it was opened from (<c>acp.create {sessionManagerId}</c>): where its
    /// agent's terminals run while that manager is live (<see cref="AcpTerminalHost"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _chatSessionManagers = new(StringComparer.Ordinal);

    /// <summary>The agent terminals of this daemon's chats, once wired (<see cref="UseProcesses"/>).</summary>
    private AcpTerminalHost? _terminals;

    /// <summary>
    /// Gives this daemon's chats the ACP client terminal capability: an agent's commands run as PTY
    /// processes of <paramref name="processes"/>. Called once, before any chat is created.
    /// </summary>
    internal void UseProcesses(ProcessRpcHandler processes)
    {
        _terminals = new AcpTerminalHost(processes,
            chatId => _chatSessionManagers.TryGetValue(chatId, out var sm) ? sm : null,
            (chatId, payload) => _surface.SendGated(chatId, "acp.terminal", payload));
        _acp.Terminals = _terminals;
    }

    /// <summary>The terminal host, for tests.</summary>
    internal AcpTerminalHost? TerminalsForTest => _terminals;
    internal Func<Task>? CreateReservedForTest { get; set; }

    /// <summary>Test seam: runs after the agent is created but before the commit, so a test can
    /// force the post-create failure whose cleanup must still release the reservation.</summary>
    internal Func<Task>? AfterCreateForTest { get; set; }

    private int _disposed;

    /// <summary>Test seam: the environment the agent's is built from (default: the daemon's own).</summary>
    internal System.Collections.IDictionary? ParentEnvironmentForTest { get; set; }

    public AcpRpcHandler(ConcurrentDictionary<string, ServerClient> clients, TranscriptStore? transcripts = null)
    {
        _clients = clients;
        _journal = new AgentSessionJournal(ChatRecord.AcpKind, transcripts);
        _surface = new AgentSurface("acp", _journal, clients);
        // Recovery is a courtesy; starting is not. A store that cannot be read must cost the
        // recovered chats, never the daemon (and every live PTY it would otherwise host).
        try { _journal.RecoverFromStore(); }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp transcript recovery", ex); }
        // Redacted: the agent's stderr and its error texts reach this log, and an agent can print its own token.
        _acp = new AcpService(msg => ServerLog.Log(ProcessTokens.Redact(msg)))
        {
            // D7: the terminal environment without `auto` secrets and, when the chat has one, its identity.
            LaunchEnvironment = request => AcpAgentEnvironment.Build(request, parent: ParentEnvironmentForTest),
            OutputRoom = transcripts is null ? null : transcripts.RoomAsync,
        };
        // Before every handler below subscribes: the final fold then goes out ahead of acp.idle.
        _turns = new AcpTurnTracker(_acp);
        Action<string, ChatTurnFoldSnapshot> onTurnFold = (sid, fold) =>
        {
            var payload = new { sessionId = sid, fold = fold.ToWire() };
            if (fold.Final) _surface.SendGated(sid, "acp.turnFold", payload);
            else _surface.SendUnjournaled(sid, "acp.turnFold", payload);
        };
        _tracker.Track(() => _turns.Changed += onTurnFold, () => _turns.Changed -= onTurnFold);
        // What a call brought, once and in the record: the fold names the call, this is what stands under it.
        Action<string, ChatCallResult> onCallResult = (sid, result) => _surface.SendGated(sid, "acp.callResult", result.ToWire(sid));
        _tracker.Track(() => _turns.CallReported += onCallResult, () => _turns.CallReported -= onCallResult);
        _queue = new ChatQueueService(new AcpChatQueueAgent(_acp, id => _journal.TryGet(id, out var chat) ? chat.Saved : Task.CompletedTask),
            transcripts is null ? null : new ChatQueueStore(transcripts), PublishQueue, log: msg => ServerLog.Log(msg));
        // As with the transcripts: a queue file that cannot be read costs that queue, never the daemon.
        try { _queue.LoadRecovered(); }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp queue recovery", ex); }

        // Gated on acp.created, all of them. Before the created goes out the GUI has no session id
        // to match on and drops whatever arrives — which was invisible while nothing spoke during
        // the handshake, and became a hole the moment session/load did: a resumed agent replays
        // its whole history as deltas BEFORE session/load returns, so every one of them was
        // recorded in the journal (a later attach showed them) and lost to the live chat. After
        // MarkCreated the gate is open and these send straight through, in arrival order.
        // segKey: the turn's text segment this prose belongs to, which the fold names when it folds it.
        Action<string, string> onDelta = (sid, content) =>
            _surface.SendGated(sid, "acp.delta", new { sessionId = sid, content, segKey = _turns.SegmentKeyOf(sid) });
        Action<string, string> onReasoning = (sid, content) =>
            _surface.SendGated(sid, "acp.reasoning", new { sessionId = sid, content });
        // B11: the idle carries the turn state End produced; turnBegan announces a beginning. Both
        // are raised by AcpService OUTSIDE its turn-state lock and in state-version order, and
        // only queue onto the session's ordered chain here.
        Action<string, AgentTurnSnapshot> onIdle = (sid, state) =>
        {
            // Stopped in the middle of a wait: the agent let go of the call, whose connection (its MCP server's) stays.
            EndUserWaits(sid, _ => true);
            _surface.SendGated(sid, "acp.idle", new { sessionId = sid, turnState = state.ToWire() });
        };
        Action<string, AgentTurnSnapshot> onTurnBegan = (sid, state) =>
            _surface.SendGated(sid, "acp.turnBegan", new { sessionId = sid, turnState = state.ToWire() });
        Action<string, string> onError = (sid, error) =>
            _surface.SendGated(sid, "acp.error", new { sessionId = sid, error });
        Action<string, string, string, string> onToolStart = (sid, callId, title, args) =>
            _surface.SendGated(sid, "acp.toolStart", new { sessionId = sid, toolCallId = callId, toolName = title, args });
        Action<string, string, string, string> onToolComplete = (sid, callId, title, status) =>
            _surface.SendGated(sid, "acp.toolComplete", new { sessionId = sid, toolCallId = callId, toolName = title, result = status });
        // Gated like the rest: the agent asks about the tool call it just announced, and must not
        // overtake it during the gate's drain or reach a chat that has not bound the session.
        Action<string, string> onPermission = (sid, request) =>
            _surface.SendGated(sid, "acp.permissionRequest", new { sessionId = sid, request });
        // A request BeagleTerm approved at the chat's level. Journaled like the request it replaces, so the transcript
        // — live, replayed on attach, or recovered after a restart — says what was approved without the user.
        Action<string, AcpAutoApproval> onAutoApproved = (sid, approval) =>
            _surface.SendGated(sid, "acp.permissionAutoApproved", approval.Wire(sid));
        // Its call is over without the user's answer. Told like an answer given elsewhere: every window puts the question away.
        Action<string, string> onPermissionSettled = (sid, requestId) =>
            _surface.SendGated(sid, "acp.permissionResolved", new { sessionId = sid, requestId, cancelled = true });
        // The agent is gone, but the SESSION is not forgotten here: a client that was
        // disconnected at this moment must still learn of the exit when it reattaches, so the
        // entry lingers until the exited TTL or an explicit close; its transcript until the close.
        Action<string, int?> onExited = OnAgentExited;
        // The agent's own settings (model/mode/effort). Forwarded like any other event so a
        // remote session gets the same model picker a local one does — but never BEFORE
        // acp.created, which is what silently cost remote sessions their picker. See
        // _pendingNotifications.
        Action<string, IReadOnlyList<AcpConfigOption>> onConfigOptions = SendConfigOptions;

        // Every session/update, forwarded raw so a protocol variant with no case on either side
        // still reaches the renderer.
        Action<string, string, System.Text.Json.JsonElement> onSessionUpdate = (sid, kind, update) =>
            _surface.SendGated(sid, "acp.update", new { sessionId = sid, kind, update });

        // The user's own prompt: in the transcript where it was asked, so a reattach or a recovered chat shows both
        // sides of the conversation (the shape is the one a session/load replay uses, so the chat renders both the
        // same way), and told to every window showing the chat, so a phone's prompt appears on the desktop and the
        // other way round. One delivery, raised before the agent is handed the prompt: a window hears it exactly once,
        // ahead of anything the agent says in answer.
        Action<string, string> onPromptSent = (sid, text) =>
        {
            var queuedId = _sentQueueItem.Value;
            _sentQueueItem.Value = null;
            // The end of a turn drains the queue, in the context that turn was started in: the id there is the prompt's
            // that started it, not this one's.
            var promptId = queuedId is null ? _sendingPromptId.Value : null;
            _surface.SendGated(sid, "acp.update", new
            {
                sessionId = sid,
                kind = "user_message_chunk",
                update = new { sessionUpdate = "user_message_chunk", content = new { type = "text", text } },
                // So a phone whose link dropped before the reply reads here that its prompt arrived.
                promptId,
            }, "acp.prompted", new { sessionId = sid, content = text, promptId, queuedId },
                // The chat passes over a prompt without an id as one it sent itself, which a window still attaching did not.
                behindAttach: promptId is not null || queuedId is not null);
        };

        _tracker.Track(() => _acp.PromptSent += onPromptSent, () => _acp.PromptSent -= onPromptSent);
        _tracker.Track(() => _acp.DeltaReceived += onDelta, () => _acp.DeltaReceived -= onDelta);
        _tracker.Track(() => _acp.ReasoningDeltaReceived += onReasoning, () => _acp.ReasoningDeltaReceived -= onReasoning);
        _tracker.Track(() => _acp.SessionIdle += onIdle, () => _acp.SessionIdle -= onIdle);
        _tracker.Track(() => _acp.TurnBegan += onTurnBegan, () => _acp.TurnBegan -= onTurnBegan);
        _tracker.Track(() => _acp.ErrorOccurred += onError, () => _acp.ErrorOccurred -= onError);
        _tracker.Track(() => _acp.ToolExecutionStarted += onToolStart, () => _acp.ToolExecutionStarted -= onToolStart);
        _tracker.Track(() => _acp.ToolExecutionCompleted += onToolComplete, () => _acp.ToolExecutionCompleted -= onToolComplete);
        _tracker.Track(() => _acp.PermissionRequested += onPermission, () => _acp.PermissionRequested -= onPermission);
        _tracker.Track(() => _acp.PermissionAutoAnswered += onAutoApproved, () => _acp.PermissionAutoAnswered -= onAutoApproved);
        // What the agent said and nobody could take: the chat shows where.
        Action<string> onOutputLost = sid => _surface.SendGated(sid, "acp.gap", new { sessionId = sid, lost = 1 });
        _tracker.Track(() => _acp.OutputLost += onOutputLost, () => _acp.OutputLost -= onOutputLost);
        _tracker.Track(() => _acp.PermissionSettled += onPermissionSettled, () => _acp.PermissionSettled -= onPermissionSettled);
        _tracker.Track(() => _acp.SessionExited += onExited, () => _acp.SessionExited -= onExited);
        // D9: the agent is signed out. Gated (it is raised inside the handshake, before acp.created) and
        // recorded like every other notification, so a reattach replays the card along with the chat.
        Action<string, AcpSignInRequired> onSignInRequired = (sid, signIn) =>
            _surface.SendGated(sid, "acp.signedOut", signIn.ToWire(sid));
        _tracker.Track(() => _acp.SignInRequired += onSignInRequired, () => _acp.SignInRequired -= onSignInRequired);
        _tracker.Track(() => _acp.ConfigOptionsReceived += onConfigOptions,
                       () => _acp.ConfigOptionsReceived -= onConfigOptions);
        _tracker.Track(() => _acp.SessionUpdateReceived += onSessionUpdate,
                       () => _acp.SessionUpdateReceived -= onSessionUpdate);

        // The queue hears the same facts, AFTER the chat's own notification for each was queued (subscribed
        // later, raised in order): a window sees the idle before the next prompt the queue sends.
        Action<string, AgentTurnSnapshot> queueOnIdle = (sid, state) =>
        {
            // The outcome of the turn this idle ended; an idle that ended none (a resumed load) has none.
            var outcome = state.LastOutcome is { } last && last.Ordinal == state.CompletedOrdinal ? last.Outcome : null;
            OnRestartTurnEnded(sid, outcome);
            _queue.Post(q => q.OnTurnEndedAsync(sid, state.CompletedOrdinal, outcome));
        };
        Action<string, string> queueOnPermission = (sid, _) => _queue.Post(q => q.OnPermissionRequestedAsync(sid));
        Action<string, int?> queueOnExited = (sid, _) => _queue.Post(q => q.OnAgentExitedAsync(sid));
        _tracker.Track(() => _acp.SessionIdle += queueOnIdle, () => _acp.SessionIdle -= queueOnIdle);
        _tracker.Track(() => _acp.PermissionRequested += queueOnPermission, () => _acp.PermissionRequested -= queueOnPermission);
        _tracker.Track(() => _acp.SessionExited += queueOnExited, () => _acp.SessionExited -= queueOnExited);

        Register("acp.create", RpcWork.NewWork, HandleCreate);
        Register("acp.input", RpcWork.Plumbing, HandleInput);
        Register("acp.close", RpcWork.Plumbing, HandleClose);
        Register("acp.abort", RpcWork.Plumbing, HandleAbort);
        Register("acp.permissionResponse", RpcWork.Plumbing, HandlePermissionResponse);
        Register("acp.setConfigOption", RpcWork.Plumbing, HandleSetConfigOption);
        Register("acp.setPermission", RpcWork.Plumbing, HandleSetPermission);
        Register("acp.reviewRule", RpcWork.Plumbing, HandleReviewRule);
        Register("acp.reviewRules", RpcWork.Plumbing, HandleReviewRules);
        Register("acp.removeReviewRule", RpcWork.Plumbing, HandleRemoveReviewRule);
        Register("acp.queue", RpcWork.Plumbing, HandleQueue);
        Register("acp.list", RpcWork.Plumbing, HandleList);
        Register("acp.attach", RpcWork.Plumbing, HandleAttach);
        Register("acp.detach", RpcWork.Plumbing, (c, r, ct) => AgentSessionAttach.DetachAsync(_journal, c, r, ct));
        Register("acp.agents", RpcWork.Plumbing, HandleAgents);
        TrackReplies();
        RegisterTerminals();
        RegisterPlace();
        RegisterConversations();
        RegisterWatch();
    }

    /// <summary>The daemon's store of attached files, for the pictures in a prompt and the reads that need no question.</summary>
    internal Func<string, bool, CancellationToken, Task<AcpAttachedFile?>>? FindAttached { set => _acp.FindAttached = value; }

    /// <summary>
    /// The agent each project last started on this host (D10). Null keeps nothing (a test handler that does not wire
    /// it); the daemon gives it <c>acp-agents.db</c> beside <c>projects.db</c>.
    /// </summary>
    internal AcpLastAgentStore? LastAgents { get; set; }

    /// <summary>
    /// The project key a directory on this host is in (the project registry's key), or null when it cannot be read.
    /// Wired by the daemon to its repository identity cache; null in a test handler that does not need it.
    /// </summary>
    internal Func<string?, string?>? ProjectKeyOf { get; set; }

    private string? ProjectKeyFor(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || ProjectKeyOf is not { } keyOf) return null;
        try { return keyOf(cwd); }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("acp project key", ex);
            return null;
        }
    }

    /// <summary>
    /// Remembers the agent a chat that has just started is, as its project's last agent. A CLI the registry does not
    /// know is not recorded (a picker cannot offer it). Never fails the create: a lost record costs one keypress.
    /// </summary>
    internal void RecordLastAgent(string cwd, string? command)
    {
        if (LastAgents is not { } store) return;
        try
        {
            if (AcpAgentChoice.RecordableId(command) is { } id) store.Record(ProjectKeyFor(cwd), id);
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp last agent", ex); }
    }

    /// <summary>What the agent said it takes, for a picker that is shown before it runs again.</summary>
    private void RecordSettings(string sessionId, string? command)
    {
        try
        {
            if (AcpAgentChoice.RecordableId(command) is { } id) LastAgents?.RecordSettings(id, AcpAgentSettings.From(_acp.ConfigOptionsOf(sessionId)));
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp agent settings", ex); }
    }

    /// <summary>How long an agent has to take a model or effort before its chat goes on without.</summary>
    internal TimeSpan SettingWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Puts a new chat's agent on the model or effort it was started with. One it does not take is said in the chat, which goes on.</summary>
    private async Task ApplyChosenAsync(string sessionId, string category, string? value, CancellationToken ct)
    {
        if (value is not { Length: > 0 and <= AcpAgentSettings.MaxValueChars } || _acp.SignInOf(sessionId) is not null) return;
        string? error = null;
        // The chat's other requests wait behind its create, Stop and Close too: an agent that never answers must not hold them.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SettingWait);
        try
        {
            if (AcpAgentSettings.IdOf(_acp.ConfigOptionsOf(sessionId), category) is { } id) await _acp.SetConfigOptionAsync(sessionId, id, value, limit.Token);
            else error = "The agent takes no choice of model or effort here; it uses its own setting";
        }
        catch (AcpUserFacingException ex) { error = ex.Message; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            RpcErrorScrub.LogFault("acp.create setting", ex);
            error = "The chosen model or effort could not be set; the agent uses its own setting";
        }
        if (error is not null) _surface.Send(sessionId, "acp.error", new { sessionId, error });
    }

    /// <summary>The agent the project <paramref name="cwd"/> is in last started here, or null.</summary>
    internal string? LastAgentFor(string? cwd) => LastAgents?.Get(ProjectKeyFor(cwd));

    /// <summary>
    /// <c>acp.agents {cwd}</c>: what bare <c>/acp</c> does in <paramref name="cwd"/>'s project on this host — start
    /// <c>BEAGLE_ACP_COMMAND</c> (<c>useEnvCommand</c>), or offer the registry's agents with the project's last one
    /// preselected (<see cref="AcpAgentChoice.Menu"/>). A read of the registry and the store; no stream, no chain.
    /// </summary>
    private async Task HandleAgents(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var cwd = request.GetStringParam("cwd");
        var menu = AcpAgentChoice.Menu(LastAgentFor(cwd), AcpAgentChoice.EnvCommand());
        await client.WriteResponseAsync(request.Id, new
        {
            agents = menu.Agents.Select(a => new { id = a.Id, displayName = a.DisplayName, installHint = a.InstallHint }),
            lastAgentId = menu.LastAgentId,
            preselect = menu.Preselect,
            useEnvCommand = menu.UseEnvCommand,
        }, ct);
    }

    /// <summary>What a stop or replace cuts off, kept for the daemon that comes next (<see cref="Shutdown.ShutdownLedger"/>).</summary>
    internal Shutdown.ShutdownLedger? Ledger { get; set; }

    /// <summary>
    /// A shutdown or upgrade plan is in force: the prompt queue holds at turn end rather than start another
    /// turn, and drains once the plan is gone (<see cref="ChatQueueService"/>).
    /// </summary>
    internal Func<bool> UpgradeHolds
    {
        get => _queue.UpgradeHolds;
        set => _queue.UpgradeHolds = value;
    }

    /// <summary>The prompt queue, for tests.</summary>
    internal ChatQueueService QueueForTest => _queue;

    /// <summary>Every change to a chat's queue, to its window: unjournaled, on the chat's chain.</summary>
    private void PublishQueue(string sessionId, ChatQueueSnapshot queue, ChatQueueItem? sent)
    {
        if (sent is not null) _sentQueueItem.Value = sent.Id;
        _surface.SendUnjournaled(sessionId, "acp.queue", new
        {
            sessionId,
            queue = queue.ToWire(),
            // The prompt the daemon just handed to the agent: the window shows it as the user's message. Whoever follows
            // the chat without holding it (a phone, acp.watch) hears of it as of any prompt, from onPromptSent — which
            // carries this item's id for this one, so the holder, having shown `sent`, passes over it.
            sent = sent?.ToWire(),
        });
    }

    /// <summary>
    /// The user's op on a chat's prompt queue: <c>add</c> (Enter while a turn runs), <c>interrupt</c>
    /// (Ctrl+Enter), <c>sendNow</c>, <c>remove</c>, <c>edit</c>, <c>resume</c>, <c>resend</c>, <c>discard</c>.
    /// The window passes the fact; the daemon decides what is sent and when. Answers with the queue.
    /// </summary>
    private async Task HandleQueue(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var op = request.GetStringParam("op");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(op))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'op' parameter", ct);
            return;
        }
        if (!_journal.TryGet(sessionId, out _))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, _journal.DescribeMissing(sessionId), ct);
            return;
        }
        // What is sent into a conversation is the holding window's to decide, as acp.input is.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;
        ForgetRestartsOf(sessionId);

        try
        {
            var queue = await _queue.ApplyAsync(sessionId, op, request.GetStringParam("text"), request.GetStringParam("itemId"));
            await client.ReplyAsync(request, new { sessionId, queue = queue.ToWire() }, ct);
        }
        catch (ChatQueueRefusedException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.queue", ex, ct);
        }
    }

    /// <summary>
    /// The live chats as the ledger records them at a stop or replace: waiting on the user (a permission prompt, a
    /// question on a card), which outranks the turn it holds up as everywhere, working (a turn in flight), or idle — and the agent's conversation, which the resume names.
    /// </summary>
    internal IReadOnlyList<Shutdown.LedgerTerminal> LiveChats()
    {
        var rows = new List<Shutdown.LedgerTerminal>();
        foreach (var s in _journal.List())
        {
            if (s.Exited || s.Recovered) continue;
            // A command the agent left running in a terminal is the chat working, turn or no turn, and also while the
            // agent waits on the user: a shutdown "when idle" must not cut it off.
            var state = _acp.HasRunningTerminals(s.SessionId) ? ActivityClassifier.Working
                : NeedsUser(s.SessionId) ? ActivityClassifier.NeedsInput
                : _acp.IsTurnInFlight(s.SessionId) ? ActivityClassifier.Working
                : ActivityClassifier.Idle;
            var conversation = s.AgentSessionId ?? _acp.AgentSessionIdOf(s.SessionId);
            rows.Add(new Shutdown.LedgerTerminal(Shutdown.LedgerKinds.ChatId(Shutdown.LedgerKinds.Acp, s.SessionId), state,
                Shutdown.LedgerKinds.Acp, null)
            {
                Kind = Shutdown.LedgerKinds.Acp,
                ConversationKey = conversation is null ? null : Shutdown.LedgerKinds.Conversation(Shutdown.LedgerKinds.Acp, conversation),
                Chat = true,
                Folder = s.Cwd,
                // Only an agent that can load its session by id resumes it; any other starts over (session/new).
                Resumable = conversation is not null && _acp.CanLoadSessionOf(s.SessionId),
            });
        }
        return rows;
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
        if (await RefuseIfForeignAsync(client, request, sessionId, ct))
            return;

        // An agent's own "bypass" or "auto" mode does what Allow all does, with no record: only the user at the computer
        // puts an agent in one (a phone chooses Allow all, which needs Full terminal and is recorded). "Accept edits" is
        // any window's, as the level is.
        if (!client.IsLocalWindow && _acp.ConfigOptionsOf(sessionId) is { } options
            && AcpPermissionPolicy.IsSkippingMode(options, optionId, value, _acp.AgentOf(sessionId), bypassOnly: client.IsWindow))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                client.IsWindow ? AcpPermissionAuthority.ModeFromAPhoneMessage : AcpPermissionAuthority.UserOnlyMessage, new { reason = "user-only" }, ct);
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

    private void SendConfigOptions(string sid, IReadOnlyList<AcpConfigOption> options) => _surface.SendGated(sid, "acp.configOptions", new
    {
        sessionId = sid, options,
        // Set when the agent's own mode skips questions the chat's level promises.
        skipsQuestions = _acp.SkipsQuestionsOf(sid, options),
    });

    /// <summary>The remembered levels (<see cref="AcpPermissionMemory"/>); null in a test handler, which remembers nothing.</summary>
    internal AcpPermissionMemory? PermissionMemory { get; set; }

    /// <summary>Each conversation's own level, by the agent's session id: what a resume continues at, so a restart never
    /// raises a chat back to the flag it was typed with.</summary>
    internal AcpPermissionMemory? ChatLevels { get; set; }

    /// <summary>The user's standing review answers; null in a test handler.</summary>
    internal ReviewRuleStore? ReviewRules
    {
        get => _reviewRules;
        set { _reviewRules = value; _acp.ReviewRuleFor = value is null ? null : value.For; }
    }
    private ReviewRuleStore? _reviewRules;

    /// <summary>
    /// <c>acp.reviewRule {sessionId, permissionId, answer: "allow" | "ask"}</c>: the user's standing answer for one request
    /// the reviewer saw in this chat, for this project. The rule is made from the request the daemon holds.
    /// </summary>
    private async Task HandleReviewRule(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefuseUnlessUserAsync(client, request, ct)) return;
        var sessionId = request.GetStringParam("sessionId");
        var requestId = request.GetStringParam("permissionId");
        BeagleTerm.Review.ReviewRuleAnswer? answer = request.GetStringParam("answer") switch
        {
            "allow" => BeagleTerm.Review.ReviewRuleAnswer.Allow, "ask" => BeagleTerm.Review.ReviewRuleAnswer.Ask, _ => null,
        };
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(requestId) || answer is null || ReviewRules is not { } rules)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "acp.reviewRule needs a 'sessionId', a 'permissionId' and an 'answer' of allow or ask", ct);
            return;
        }
        if (_acp.ReviewOf(sessionId, requestId) is not { } verdict || _acp.CwdOf(sessionId) is not { } cwd)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "BeagleTerm no longer holds that request, so it can't be remembered", ct);
            return;
        }
        var (kept, problem) = rules.Add(cwd, verdict, answer.Value);
        if (kept is null) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, problem!, ct); return; }
        ServerLog.Log($"review rule: {kept.Answer} {kept.Key.Split('|')[0]} in {kept.Project}");
        await client.ReplyAsync(request, new { id = kept.Id, answer = kept.Answer, subject = kept.Subject }, ct);
    }

    private async Task HandleReviewRules(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefuseUnlessUserAsync(client, request, ct)) return;
        await client.ReplyAsync(request, new
        {
            rules = (ReviewRules?.All ?? []).Select(r => new { id = r.Id, project = r.Project, subject = r.Subject, answer = r.Answer, at = r.At }).ToArray(),
        }, ct);
    }

    private async Task HandleRemoveReviewRule(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefuseUnlessUserAsync(client, request, ct)) return;
        var removed = request.GetStringParam("id") is { Length: > 0 } id && ReviewRules?.Remove(id) == true;
        if (removed) await client.ReplyAsync(request, new { removed }, ct);
        else await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That answer could not be removed", ct);
    }

    /// <summary>The review rules are the user's: only a window reads or changes them.</summary>
    private static async Task<bool> RefuseUnlessUserAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (client.IsLocalWindow) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Review answers are the user's, in the BeagleTerm window", new { reason = "user-only" }, ct);
        return true;
    }

    /// <summary>The memory key for an agent in a directory: the directory's project where the daemon knows it.</summary>
    private string? PermissionKeyOf(string? command, string? cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return null;
        string? project = null;
        try { project = Places?.Peek(cwd)?.ProjectKey; }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp permission project", ex); }
        return AcpPermissionMemory.KeyOf(project ?? cwd, command);
    }

    /// <summary>
    /// <c>acp.setPermission {sessionId, level}</c> → <c>{sessionId, level, answered}</c>. A window — the user, on the
    /// desktop or on a paired phone through the web host — may set any level on any chat, held by whichever window;
    /// another client may lower a chat it may change, and is refused Allow all (<see cref="AcpPermissionAuthority"/>).
    /// The change is announced in the chat (<c>acp.permissionLevel</c>, journaled), requests it approves that were
    /// waiting are answered, and the user's own choice is remembered for this agent in this project.
    /// </summary>
    private async Task HandleSetPermission(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var level = AcpPermissionPolicy.Parse(request.GetStringParam("level"));
        if (string.IsNullOrEmpty(sessionId) || level is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "acp.setPermission needs a 'sessionId' and a 'level' of ask, accept-edits, review or allow-all", ct);
            return;
        }
        client.TryDeclareWindow(request);
        var isWindow = client.IsWindow;
        if (AcpPermissionAuthority.RefuseSet(isWindow, level.Value) is { } refusal)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal, new { reason = "user-only" }, ct);
            return;
        }
        // A window is the user and may change any chat's level (the phone's web host is a window that holds none);
        // another client only one it may act on.
        if (!isWindow && await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct))
            return;

        IReadOnlyList<string> answered;
        try { answered = await _acp.SetPermissionAsync(sessionId, level.Value, ct); }
        catch (KeyNotFoundException)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, _journal.DescribeMissing(sessionId), ct);
            return;
        }

        // The same options can mean something else at the new level.
        if (_acp.ConfigOptionsOf(sessionId) is { Count: > 0 } now) SendConfigOptions(sessionId, now);
        var wire = AcpPermissionPolicy.Wire(level.Value);
        var by = !isWindow ? "client" : client.WindowOrigin == WindowOrigin.Remote ? "remote" : "window";
        _surface.SendGated(sessionId, "acp.permissionLevel", new { sessionId, level = wire, by });
        if (AcpPermissionAuthority.Remembers(isWindow) && _journal.TryGet(sessionId, out var entry))
            PermissionMemory?.Remember(PermissionKeyOf(entry.Command, entry.Cwd), level.Value);
        ChatLevels?.Remember(AcpPermissionMemory.ChatKeyOf(_acp.AgentSessionIdOf(sessionId)), level.Value);
        ServerLog.Log($"ACP permission: {sessionId} -> {wire} by {by}" + (answered.Count > 0 ? $", {answered.Count} waiting request(s) approved" : ""));
        await client.ReplyAsync(request, new { sessionId, level = wire, answered = answered.Count }, ct);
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
        // A chat started by a client that names no folder (the phone, AcpRpcHandler.Watch.cs): a project KEY, or the
        // chat it resumes. The daemon decides the folder, the agent and its own conversation id from its records.
        var started = await ResolveStartAsync(client, request, ct);
        if (started.Refused) return;
        if (started.Command is not null) command = started.Command;
        // Claude runs only through its own CLI (/claude, or a terminal), never through an ACP adapter. Refused before
        // anything is taken or reserved, so a continuation the ledger holds for the chat stays where it is.
        if (AcpService.LaunchesClaude(command))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, AcpAgentRegistry.ClaudeNotAnAcpAgent, ct);
            return;
        }
        string? continued = null;

        // Required, like sessionId. Only the caller knows which session this agent belongs to, so
        // only the caller can name its directory; this daemon's own cwd is whatever launched it,
        // which for a wsl.exe launch is a Windows-mapped path (see SessionRpcHandler). Rejecting
        // here gives the client a named parameter instead of a scrubbed internal error.
        var cwd = started.Cwd ?? request.GetStringParam("cwd");
        if (string.IsNullOrEmpty(cwd))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'cwd' parameter", ct);
            return;
        }
        // Optional: the session manager the chat was opened from, where its agent's terminals run.
        var sessionManagerId = request.GetStringParam("sessionManagerId");

        // A create that names no agent (`bctl chat open` without --agent) starts what bare `/acp` would
        // preselect: BEAGLE_ACP_COMMAND when set (the service reads it), else this project's last agent (D10).
        // Resolved before the permission level below, so a remembered level is keyed on the agent that will run.
        if (string.IsNullOrWhiteSpace(command))
            command = AcpAgentChoice.BareCommand(LastAgentFor(cwd), AcpAgentChoice.EnvCommand());

        // The permission level (AcpPermissionAuthority). Both levels are optional; a spelling that is not a level is
        // refused rather than read as Ask, so a typo never silently means "ask" when the caller meant more — or less.
        var requestedText = request.GetStringParam("permission");
        var defaultText = request.GetStringParam("defaultPermission");
        var requested = AcpPermissionPolicy.Parse(requestedText);
        var userDefault = AcpPermissionPolicy.Parse(defaultText);
        if ((requestedText is not null && requested is null) || (defaultText is not null && userDefault is null))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "'permission' must be ask, accept-edits, review or allow-all", ct);
            return;
        }
        bool typedAllowAll;
        try { typedAllowAll = AcpService.ResolveAgent(command).AllowAll; }
        catch (AcpUserFacingException) { typedAllowAll = false; } // the create below reports the bad command itself
        // A window says so on the request (`window: true`, `remote` for the web host), as every window-only act does.
        client.TryDeclareWindow(request);
        // A chat a caller had the window open (`chat open`), with no Allow from the user, is that caller's: not the user's act.
        // Nor does a chat started or resumed from a phone begin at Allow all: starting one does not need the phone to have
        // Full terminal, and choosing Allow all does. A phone that has it can raise the level in the chat.
        var callerIsUser = client.IsLocalWindow && request.GetParam("openedByCaller") is not { ValueKind: JsonValueKind.True };
        var resumeId = started.ResumeAgentSessionId ?? request.GetStringParam("resumeAgentSessionId");
        var permission = AcpPermissionAuthority.ForCreate(callerIsUser, typedAllowAll, requested,
            PermissionMemory?.LevelFor(PermissionKeyOf(command, cwd)), userDefault,
            resuming: !string.IsNullOrEmpty(resumeId), resumed: ChatLevels?.LevelFor(AcpPermissionMemory.ChatKeyOf(resumeId)));
        if (permission.Refusal is { } refusal)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, refusal,
                new { reason = "user-only" }, ct);
            return;
        }

        // Dispatch chains are per client; another client can create the same id concurrently.
        if (!_creating.TryAdd(sessionId, 0))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "ACP session already exists or is being created", ct);
            return;
        }

        // Chosen from a list that can be old: two agents never write one conversation.
        var chosen = request.GetParam("notIfOpen") is { ValueKind: JsonValueKind.True } && !string.IsNullOrEmpty(resumeId) ? resumeId : null;
        if (chosen is not null && !ReserveConversation(chosen))
        {
            _creating.TryRemove(sessionId, out _);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "This conversation is open in another chat by now.", ct);
            return;
        }

        AgentSessionEntry? registration = null;
        AgentSessionEntry? previous = null;
        var committed = false;

        // A restart of a recovered chat: resume the agent's own session when the agent can
        // (session/load); the transcript the client already holds is the fallback continuity.
        var resumeAgentSessionId = resumeId;
        var created = false;

        var adoptFrom = request.GetStringParam("adoptQueueOf");
        var conversation = request.GetStringParam("resumeAgentSessionId");
        Restart? restart = null;

        try
        {
            registration = _journal.ReserveCreate(sessionId, client.Id, command, cwd, out previous);
            if (registration is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "ACP session already exists or is being created", ct);
                return;
            }
            NoteLatestRestart(sessionId, [adoptFrom, conversation]);
            _surface.BeginCreate(sessionId, correlationId);
            if (!string.IsNullOrEmpty(sessionManagerId)) _chatSessionManagers[sessionId] = sessionManagerId;
            if (CreateReservedForTest is { } reserved) await reserved();

            // The MCP servers the agent is offered (AcpMcpOffer): BeagleTerm's own, as this chat — its
            // identity minted here and revoked when the chat ends — and the user's, from Settings.
            var mcp = OfferMcp(sessionId, command, cwd, request.GetParam("mcp"));

            var replaced = await TakeBackAsync(sessionId, adoptFrom, conversation, client, request, ct);

            // sendInitialPrompt:false — we send acp.created first, then the prompt, so the
            // GUI binds its sessionId before any prompt output streams back.
            await _acp.CreateSessionAsync(initialPrompt, cwd, command, sessionId,
                sendInitialPrompt: false, ct, resumeAgentSessionId: resumeAgentSessionId, permission: permission.Level,
                mcpServers: mcp.Servers);
            created = true;
            if (AfterCreateForTest is { } afterCreate) await afterCreate();

            // The agent's own id, kept with the transcript so a recovered entry can be resumed.
            _journal.CommitCreate(registration, _acp.AgentSessionIdOf(sessionId));
            committed = true;
            restart = ClaimRestart(sessionId, adoptFrom, conversation);
            RecordLastAgent(cwd, command);
            RecordSettings(sessionId, command);
            ChatLevels?.Remember(AcpPermissionMemory.ChatKeyOf(_acp.AgentSessionIdOf(sessionId)), permission.Level);

            // null: nothing was asked to resume. false: a fresh conversation in place of the one asked for.
            var contextRestored = string.IsNullOrEmpty(resumeAgentSessionId) ? (bool?)null : _acp.ContextRestoredOf(sessionId) == true;
            // A resume of a conversation a replace cut off mid-turn: the continuation is its first prompt (ShutdownLedger).
            // Taken once (the record is this chat's), sent only when the agent has PROVEN it took the conversation
            // (session/load answered) — a fresh session told to "continue what you were doing" has nothing to
            // continue — and never when the user turned auto-continue off (`autoContinue: false`).
            var continuation = string.IsNullOrWhiteSpace(initialPrompt) && restart?.Conversation is { } continues
                ? TakeContinuation(continues)
                : null;
            if (restart is not null && continuation is not null)
            {
                if (request.GetParam("autoContinue") is { ValueKind: JsonValueKind.False })
                    ServerLog.Log("ACP continuation not sent: auto-continue is off for this window");
                else if (contextRestored == true)
                {
                    initialPrompt = continued = continuation;
                    NoteContinuationSent(restart, continuation);
                }
                else ServerLog.Log($"ACP continuation not sent: the agent did not resume the conversation (session {sessionId})");
            }

            // Commit, not response delivery, is the lifetime boundary. Even a cancelled reply
            // must finish the created gate so a later attach can replay the full handshake.
            try { await client.WriteResponseAsync(request.Id, new { sessionId, correlationId }, ct); }
            catch (Exception ex)
            {
                _journal.Detach(sessionId, client.Id);
                RpcErrorScrub.LogFault("acp.create response", ex);
            }
            if (client.IsFaulted) _journal.Detach(sessionId, client.Id);
            // Started for nobody's window (`unheld`): left detached, like a terminal the phone starts, so any window may
            // attach it and the starter follows it with acp.watch.
            if (started.Unheld) _journal.Detach(sessionId, client.Id);
            // `queues`: this host keeps a prompt queue for the chat (acp.queue); an in-GUI channel has none.
            _surface.Send(sessionId, "acp.created", new
            {
                sessionId, correlationId, continued, contextRestored, place = PlaceNow(sessionId), queues = true,
                permission = AcpPermissionPolicy.Wire(permission.Level), permissionSource = permission.Source,
                mcp = McpWire(sessionId, mcp),
                // The identity this agent posts and reports as (D7), null when it has none; a notice it posts names it.
                processId = ChatProcessIdOf(sessionId),
            });
            ServerLog.Log($"ACP session created: id={sessionId} owner={client.Id[..Math.Min(8, client.Id.Length)]} " +
                $"permission={AcpPermissionPolicy.Wire(permission.Level)} ({permission.Source})");

            // Release anything the agent reported during session/new — its model, mode and
            // effort options — now that the GUI has a session to attach them to.
            _surface.MarkCreated(sessionId);
            RefreshPlaceInBackground(sessionId);

            // Before the first prompt, so that it is answered by the model that was chosen.
            await ApplyChosenAsync(sessionId, AcpAgentSettings.ModelCategory, request.GetStringParam("model"), ct);
            await ApplyChosenAsync(sessionId, AcpAgentSettings.EffortCategory, request.GetStringParam("effort"), ct);

            // A signed-out agent cannot take it; the chat keeps it, and Retry sends it to the new session.
            if (!string.IsNullOrEmpty(initialPrompt) && _acp.SignInOf(sessionId) is null)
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
                    _surface.Send(sessionId, "acp.error", new { sessionId, error });
                }
            }

            // A restart of a recovered chat takes over that chat's prompt queue. After the initial prompt, so a
            // queue that drains at once cannot take the turn a continuation was about to begin.
            if (restart?.OldChat is { } old && AgentIsGone(old)) await _queue.AdoptAsync(sessionId, old, contextRestored == true);
            // What did not go back to the old chat is still with the agent that was stopped for this one.
            if (restart is not null)
                foreach (var chatId in replaced) await _queue.AdoptAsync(sessionId, chatId, contextRestored == true);
            if (contextRestored == true) await ForgetReplacedAsync(replaced, client.Id);
        }
        catch (Exception ex)
        {
            if (committed)
            {
                RpcErrorScrub.LogFault("acp.create after commit", ex);
                return;
            }
            EndChatCaller(sessionId);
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
            _chatSessionManagers.TryRemove(sessionId, out _);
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
                finally { _surface.ForgetPending(sessionId); }
            }

            if (ex is AcpUserFacingException or AcpMcpOfferException)
            {
                // Composed for the user — the command it typed, the agent's own auth instructions,
                // what is wrong with an MCP server listed in Settings.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct);
                return;
            }
            // The raw message names the agent command, its cwd and whatever the spawn failed on;
            // that goes to the log, and the client gets the allowlisted opaque error.
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.create", ex, ct);
        }
        finally
        {
            EndLatestRestart(sessionId, [adoptFrom, conversation]);
            restart?.Gate.Release();
            if (chosen is not null) _openingConversations.TryRemove(chosen, out _);
            _creating.TryRemove(sessionId, out _);
        }
    }

    /// <summary>
    /// The agent process is gone. The SESSION is not forgotten — a client disconnected at this
    /// moment must still learn of the exit when it reattaches — but the created-gate state is.
    ///
    /// <para>
    /// Only a forget removed the gate's announced state, and it ran on create-failure and explicit
    /// close alone. A session whose agent EXITED was pruned from the journal by
    /// <see cref="PruneExitedSessions"/> while staying announced for the daemon's life: trivial
    /// memory, but it also meant a recycled session id would skip the created gate and leak its
    /// early notifications past the frontend's bind. The exit's drain clears it.
    /// </para>
    /// </summary>
    private void OnAgentExited(string sessionId, int? exitCode)
    {
        // Its tools act for nobody once the agent is gone.
        EndChatCaller(sessionId);
        if (!_journal.TryGet(sessionId, out var entry) || entry.Recovered)
        {
            _surface.ForgetPending(sessionId);
            return;
        }
        // Exit follows the held batch and anything already queued by its callbacks. A failed
        // handshake has no created notification, so force its drain and retain the correlation id.
        var correlationId = _surface.CreatingCorrelationOf(sessionId);
        _journal.MarkExited(sessionId);
        var chat = entry.Summarize();
        _surface.SendGated(sessionId, "acp.exited", new
        {
            sessionId,
            correlationId,
            // Why it ended, as far as the process says.
            exitCode,
            // What a window that has the chat open starts over, as acp.attached says it to one that opens it later.
            command = chat.Command,
            cwd = chat.Cwd,
            // Taken down with this server: its resume record is kept, so the next server offers Resume.
            serverStopping = _journal.Store is { DaemonStopping: true } ? true : (bool?)null,
        });
    }

    /// <summary>The surface (send chain, created-gate, attach), for tests.</summary>
    internal AgentSurface SurfaceForTest => _surface;

    /// <summary>Test seam: drives the same path the agent's own exit event does.</summary>
    internal void SimulateAgentExitedForTest(string sessionId, int? exitCode = null) => OnAgentExited(sessionId, exitCode);

    /// <summary>Test seam: whether the created-gate still holds state for this session.</summary>
    internal bool IsAnnouncedForTest(string sessionId) => _surface.IsAnnouncedForTest(sessionId);

    /// <summary>Test seam: marks a session announced, as a successful acp.create does.</summary>
    internal void MarkCreatedForTest(string sessionId) => _surface.MarkCreated(sessionId);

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
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'content' parameter", ct);
            return;
        }

        // Injecting a prompt into a conversation another window is holding is a mutation of that
        // window's transcript, not a read.
        if (await RefuseIfForeignAsync(client, request, sessionId, ct))
            return;
        ForgetRestartsOf(sessionId);

        try
        {
            // Read by onPromptSent, which StartTurn raises on this thread before it returns.
            var promptId = PromptIdOf(request);
            var started = true;
            _sendingPromptId.Value = promptId;
            try
            {
                if (promptId is not null && _journal.TryGet(sessionId, out var entry))
                    started = entry.StartPromptOnce(promptId, () => _ = _acp.StartTurn(sessionId, content));
                else
                    _ = _acp.StartTurn(sessionId, content);
            }
            finally { _sendingPromptId.Value = null; }
            // On file before anybody says it was sent. The agent has it, whatever the disk says.
            var unsaved = false;
            if (started && _journal.TryGet(sessionId, out var chat) && !await ChatRecord.IsSavedAsync(sessionId, chat.Saved))
            {
                unsaved = true;
                // The windows that show it are told now. The record says it itself, once it can be written again.
                _surface.Announce(sessionId, "acp.gap", new { sessionId, lost = 1, prompt = true });
            }
            // Had it already: no turn of its own will end, so the sender is told whether one is running.
            await client.ReplyAsync(request, started
                ? unsaved ? new { ok = true, unsaved } : new { ok = true }
                : (object)new { ok = true, already = true, busy = _acp.IsTurnInFlight(sessionId) || _acp.HasRunningTerminals(sessionId) }, ct);
        }
        catch (KeyNotFoundException)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                _journal.DescribeMissing(sessionId), ct);
        }
        catch (AcpUserFacingException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, ct);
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
            await CloseCoreAsync(sessionId, ct);
            await client.WriteResponseAsync(request.Id, new { sessionId, closed = true }, ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.close", ex, ct);
        }
    }

    /// <summary>Ends the chat's agent, and says so. What is kept of the chat stays: its queue and its transcript.</summary>
    private async Task StopAgentAsync(string sessionId, CancellationToken ct)
    {
        await _acp.CloseSessionAsync(sessionId, ct);
        _turns.Forget(sessionId);
        _chatSessionManagers.TryRemove(sessionId, out _);
        EndChatCaller(sessionId);
        // Marked first: an attach being answered right now drops the announcement and states this instead.
        _journal.MarkExited(sessionId);
        _surface.Announce(sessionId, "acp.closed", new { sessionId });
        _surface.EndWatchesOfSession(sessionId);
    }

    /// <summary>The user closed the chat of this session id: nothing brings it back.</summary>
    internal Action<string>? ClosedByUser { get; set; }

    private async Task CloseCoreAsync(string sessionId, CancellationToken ct)
    {
        await StopAgentAsync(sessionId, ct);
        ForgetRestartsOf(sessionId);
        // The user's own end of the chat: its queue goes with it. A file left behind is logged, never a failed close.
        try { await _queue.ForgetAsync(sessionId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { RpcErrorScrub.LogFault("acp queue forget", ex); }
        try { await _journal.ForgetAsync(sessionId, ct); }
        finally { _surface.ForgetPending(sessionId); }
        ClosedByUser?.Invoke(sessionId);
        ServerLog.Log($"ACP session closed: id={sessionId}");
    }

    /// <summary>Whether this host's journal holds the chat (running, exited or recovered).</summary>
    internal bool Holds(string sessionId) => _journal.TryGet(sessionId, out _);

    /// <summary>
    /// <c>acp.close</c>'s teardown for <c>desktop.shutdown</c> (<see cref="DesktopWorkStop"/>):
    /// false when this host's journal has no such chat (running, exited or recovered), true once
    /// it is closed and forgotten. Throws when the close fails, which keeps the desktop.
    /// </summary>
    internal async Task<bool> CloseIfHeldAsync(string sessionId, CancellationToken ct)
    {
        if (!_journal.TryGet(sessionId, out _)) return false;
        await CloseCoreAsync(sessionId, ct);
        return true;
    }

    private async Task HandleAbort(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId))
        {
            // Aborting someone else's turn is destructive in the same way closing it is.
            if (await RefuseIfForeignAsync(client, request, sessionId, ct))
                return;
            // The user's Stop pauses the queue: what was queued behind the stopped turn waits for Resume.
            _queue.Post(q => q.OnUserStopAsync(sessionId));
            _acp.Abort(sessionId);
        }
        await client.ReplyAsync(request, new { ok = true }, ct);
    }

    private async Task HandlePermissionResponse(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var requestId = request.GetStringParam("requestId");
        var optionId = request.GetStringParam("optionId");
        var cancelled = request.GetParam("cancelled") is { ValueKind: System.Text.Json.JsonValueKind.True };
        // An agent question's answer (elicitation/create) rides the permission answer path, so it
        // is journaled, gated, owned and released exactly like a permission prompt.
        var answer = AcpQuestionAnswer.From(request.GetParam("answer"));

        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(requestId))
        {
            await client.ReplyAsync(request, new { ok = true }, ct);
            return;
        }

        // Approving a tool call in a conversation another window holds is that window's decision.
        if (await RefuseIfForeignAsync(client, request, sessionId, ct))
            return;

        var answered = _acp.RespondPermission(sessionId, requestId, optionId, cancelled, answer, taken: ask =>
        {
            _turns.NoteSettled(sessionId, requestId, cancelled ? null : optionId);
            // Answered here: every other window showing the question puts it away (the desktop's card when the phone
            // answered, and the other way round).
            _surface.SendGated(sessionId, "acp.permissionResolved", new
            {
                sessionId, requestId, optionId, cancelled, answered = answer is not null,
                // In the record behind the question: the agent does not repeat what it was told.
                answer = answer is null ? null : new { action = answer.Action, content = Secrets.SecretRedactor.Redact(ask is null ? null : AcpQuestions.WithoutSecrets(ask.ChatPayload, answer.Content)) },
            });
        });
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
    /// <c>acp.terminalKill {sessionId, terminalId}</c> — the user's Stop on an agent terminal's block. It is
    /// the spec's <c>terminal/kill</c>: the command ends, the terminal stays readable, and the agent (which
    /// is usually waiting on it) reads the output and the exit and releases it as it would after its own
    /// kill. Checked like every other mutation of a chat: its holder, or a window watching it.
    /// </summary>
    private async Task HandleTerminalKill(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        var terminalId = request.GetStringParam("terminalId");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(terminalId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'terminalId' parameter", ct);
            return;
        }
        if (await RefuseIfForeignAsync(client, request, sessionId, ct))
            return;

        try
        {
            var killed = await _acp.KillTerminalAsync(sessionId, terminalId, ct);
            if (killed) await client.ReplyAsync(request, new { sessionId, terminalId, killed = true }, ct);
            else await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, TerminalGone, ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "acp.terminalKill", ex, ct);
        }
    }

    /// <summary>Test seam: routes one notification through the per-session send chain.</summary>
    internal void SendToOwnerForTest(string sessionId, string method, object payload)
        => _surface.Send(sessionId, method, payload);

    /// <summary>Test seam: registers an attached journal entry without spawning an agent.</summary>
    internal void SeedAttachedJournalSessionForTest(string sessionId, string ownerClientId)
        => _journal.Register(sessionId, ownerClientId, command: null, cwd: null);

    /// <summary>The folder of every chat whose agent runs, for the backlog: no item starts beside one.</summary>
    internal IEnumerable<string> AgentFolders() =>
        _journal.List().Where(s => s is { Exited: false, Recovered: false, Cwd.Length: > 0 }).Select(s => s.Cwd!);

    /// <summary>When each chat whose agent runs was started here (UTC).</summary>
    internal IEnumerable<DateTime> AgentStarts() =>
        _journal.List().Where(s => s is { Exited: false, Recovered: false }).Select(s => s.Created);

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
            transcriptKept = s.TranscriptKept,
            recoveredFromDaemonInstanceId = s.RecoveredFromDaemonInstanceId,
            agentSessionId = s.AgentSessionId,
            permission = _acp.PermissionOf(s.SessionId) is { } level ? AcpPermissionPolicy.Wire(level) : null,
            // The identity a running agent posts and reports as (D7): its notices name this as their poster.
            processId = ChatProcessIdOf(s.SessionId),
            // B11. Null for a recovered conversation: its agent is gone and so are its turns.
            turnState = _acp.TurnState(s.SessionId)?.ToWire(),
            // What a list of chats shows without opening one (the phone's): working, waiting on the user, where.
            busy = !s.Exited && (_acp.IsTurnInFlight(s.SessionId) || _acp.HasRunningTerminals(s.SessionId)),
            waiting = s.Exited ? 0 : _acp.PendingPermissionRequestIds(s.SessionId).Count + (WaitingOn(s.SessionId) is null ? 0 : 1),
            // One of those is the question on a card, which a list of posts counts already.
            waitsOnCard = !s.Exited && WaitingOn(s.SessionId) is not null,
            place = PeekPlace(s.Cwd),
        }).ToList();

        // See ProcessRpcHandler.HandleProcessList: the id makes "missing from this list" mean
        // one thing instead of two. The agent surfaces had no instance id anywhere in their
        // restore path at all.
        await client.WriteResponseAsync(request.Id,
            new { sessions, daemonInstanceId = SessionServer.InstanceId }, ct);
    }

    /// <summary>
    /// Reclaims a surviving ACP session for the calling client and replays the transcript it
    /// missed while detached — the sequence is <see cref="AgentSurface.AttachAsync"/>'s; this
    /// supplies only what ACP says about itself.
    ///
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

        // The chat's resume record (ProgramResumeStore), what a recovered chat's Resume runs.
        var resume = await ProgramResumeStore.WireForAsync(_journal.Store, sessionId, ct);
        if (Ledger is { } ledger) await ledger.WhenGoneAsync([Shutdown.LedgerKinds.ChatId(Shutdown.LedgerKinds.Acp, sessionId)], ct);
        await _surface.AttachAsync(client, request, sessionId, AttachResponse, v => AttachedStatement(v, resume), ct);
        if (_journal.OwnerOf(sessionId) == client.Id) ForgetRestartsOf(sessionId);
        RefreshPlaceInBackground(sessionId);
    }

    /// <summary>
    /// Whether a recovered chat comes back by itself, as the server knows it now. Null while a restart of it is under way:
    /// a window that reloads then must not start a second agent by itself.
    /// </summary>
    private object? ContinuableOf(string sessionId)
    {
        if (IsBeingRestarted(sessionId)) return null;
        var id = Shutdown.LedgerKinds.ChatId(Shutdown.LedgerKinds.Acp, sessionId);
        return Ledger?.Wire([id])?.GetValueOrDefault(id);
    }

    /// <summary>An attach's (and a watch's) result: what the chat is, as the journal knows it.</summary>
    private static object AttachResponse(AgentAttachView v) => new
            {
                sessionId = v.SessionId,
                correlationId = v.CorrelationId,
                command = v.Summary.Command,
                cwd = v.Summary.Cwd,
                exited = v.Summary.Exited,
                recovered = v.Summary.Recovered,
                replayCount = v.Summary.BufferedNotifications,
                droppedNotifications = v.Summary.DroppedNotifications,
            };

    /// <summary>The statement that closes an attach's (and a watch's) replay: what is live NOW, after the history.</summary>
    private object AttachedStatement(AgentAttachView v, object? resume)
    {
        var sessionId = v.SessionId;
        // Not recorded in the transcript: it describes this moment, and replaying it later would be exactly the stale
        // claim it corrects.
        return new
            {
                sessionId,
                correlationId = v.CorrelationId,
                // Where what is older than the replay ends (chat.history). Absent when all of it is replayed.
                before = v.Before,
                // Read after the replay: an agent that exited while its backlog drained was
                // reported here as running, and the replayed exit is history the chat ignores.
                exited = v.Summary.Exited,
                // Recovered: the transcript came from a previous daemon. The agent is not merely
                // exited, it never ran on this one; the chat renders read-only and says so.
                recovered = v.Summary.Recovered,
                recoveredFromDaemonInstanceId = v.Summary.RecoveredFromDaemonInstanceId,
                // What a restart needs: the agent as launched, where, and the agent's own id.
                command = v.Summary.Command,
                cwd = v.Summary.Cwd,
                agentSessionId = v.Summary.AgentSessionId,
                // The resume record, when the chat has one: Resume runs it, its absence is Start over.
                resume,
                // An age, not a time: the window's clock is another computer's.
                ageMs = Math.Max(0, (long)(DateTime.UtcNow - v.Summary.Created).TotalMilliseconds),
                // By the clock that the times on the record are by.
                now = DateTime.UtcNow,
                busy = _acp.IsTurnInFlight(sessionId),
                // The agent's terminals as they stand now (running or exited, not yet released): the
                // replayed acp.terminal history says how each got here, this says where it is.
                terminals = _terminals?.Snapshot(sessionId) ?? [],
                pendingPermissionIds = _acp.PendingPermissionRequestIds(sessionId),
                // The question on a card the agent waits on. Later changes arrive as acp.waitingOn.
                waitingOn = WaitingOn(sessionId),
                // The level as it stands, after the replay (whose acp.permissionLevel lines are history).
                permission = _acp.PermissionOf(sessionId) is { } level ? AcpPermissionPolicy.Wire(level) : null,
                // A recovered chat a replace cut off: whether it comes back by itself (ShutdownLedger).
                continuable = v.Summary.Recovered ? ContinuableOf(sessionId) : null,
                // B11: the snapshot the page baselines this chat's turns on, after the replay.
                turnState = _acp.TurnState(sessionId)?.ToWire(),
                // The prompt queue as it stands (§6.1). Later changes arrive as acp.queue.
                queue = _queue.Snapshot(sessionId).ToWire(),
                // The running turn's work fold (§4.6); ended turns' folds were in the replay.
                turnFold = _turns.Current(sessionId)?.ToWire(),
                // Where the agent works, as it stands (§6.3); a background read follows with git.
                place = PlaceNow(sessionId),
            };
    }

    /// <summary>
    /// Releases the sessions a disconnecting client owned. They stay ALIVE and detached - the
    /// tmux contract (<c>.claude/rules/tmux-architecture.md</c>). This used to close every one of
    /// them, so a GUI reload or a dropped VPN killed a running agent while the PTY sessions next
    /// to it survived.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        _surface.EndWatchesOf(clientId);
        var released = _journal.DetachClient(clientId);
        if (released.Count > 0)
            ServerLog.Log($"ACP: detached {released.Count} session(s) from a disconnecting client; the agents keep running");
    }

    /// <summary>Drops sessions whose agent exited longer ago than <paramref name="cutoff"/>.</summary>
    internal int PruneExitedSessions(DateTime cutoff) => _journal.PruneExited(cutoff);

    string? IHandoverParticipant.HoldWrites() => _queue.HoldWrites(ChatQueueService.HandoverSaveTimeout) ? null : ChatQueueService.HandoverNotSaved;
    string? IHandoverParticipant.NotSaved(TimeSpan tryFor) => _queue.NotSaved(tryFor);
    void IHandoverParticipant.ResumeWrites() => _queue.ResumeWrites();
    void IHandoverParticipant.OnProcessesAdopted(IEnumerable<string> processIds) { }
    void IHandoverParticipant.OnProcessesHandedOver(IEnumerable<string> processIds) { }

    /// <summary>The daemon stops: queued prompts a held file kept off the disk are tried once more.</summary>
    internal void SaveQueuesBeforeStop(TimeSpan within) => _queue.SaveBeforeStop(within);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
        _turns.Dispose();
        _queue.Dispose();
        await _acp.DisposeAsync();
        foreach (var sessionId in _chatCallers.Keys) EndChatCaller(sessionId);
    }
}
