using BeagleTerm.Agents;
using BeagleTerm.Agents.Turns;
using BeagleTerm.Sessions;

namespace BeagleTerm.Acp;

/// <summary>
/// <see cref="IAcpChannel"/> over an <see cref="AcpService"/> running in THIS process.
/// <para>
/// Its real home is inside the session server — every session, local or remote, ends up here
/// after crossing the bridge, because the agent is always local to whichever daemon runs it.
/// That reuse is the point of the seam: one implementation of the protocol, wrapped differently
/// depending on which side of the bridge is speaking.
/// </para>
/// <para>
/// <b>In the GUI process it is the degraded fallback, not the local path.</b> "Local session"
/// used to mean "use this channel", and that quietly made the agent a child of the GUI: it died
/// on reload, while the identical agent over WSL or SSH survived. Local sessions now go over
/// <c>LocalSessionBridge</c> like everything else (see <c>AcpMessageHandler.ResolveChannel</c>),
/// and this channel is reached only when a session has no bridge at all — the local session
/// server could not be started, or the caller named no session. An agent started here still dies
/// with the GUI, and <see cref="ListSessionsAsync"/> still has nothing to report after a restart.
/// That is the cost of having no daemon, not a design choice worth spreading.
/// </para>
/// <para>
/// This type only adapts: it translates the service's many typed events into the uniform
/// <see cref="AcpChannelEvent"/> stream, and resolves the cwd for the machine it runs on.
/// Protocol logic stays in <see cref="AcpService"/>.
/// </para>
/// </summary>
public sealed class LocalAcpChannel : IAcpChannel, IDisposable
{
    private readonly AcpService _service;
    private readonly Func<SessionScope, CancellationToken, Task<string?>>? _resolveCwd;
    private readonly BeagleTerm.Utilities.EventSubscriptionTracker _tracker = new();
    /// <summary>The work fold of each chat's running turn (design §4.6) — the same reducer the daemon runs.</summary>
    private readonly AcpTurnTracker _turns;
    private int _disposed;

    public event Action<AcpChannelEvent>? Event;

    /// <param name="service">Owns the agent processes and the ACP protocol.</param>
    /// <param name="resolveCwd">
    /// Turns a <see cref="SessionScope"/> into a directory ON THIS HOST. This is the channel's
    /// one job beyond adapting events: only the host running the agent can say where a session
    /// is. Returning null means the session could not be resolved, and the request fails rather
    /// than starting the agent in an arbitrary directory.
    /// <para>
    /// Optional only so tests can construct a channel that never creates a session. A null
    /// resolver with a real request is a configuration error, not a cue to guess.
    /// </para>
    /// </param>
    public LocalAcpChannel(
        AcpService service, Func<SessionScope, CancellationToken, Task<string?>>? resolveCwd = null)
    {
        _service = service;
        _resolveCwd = resolveCwd;

        // Before the subscriptions below: the final fold is then emitted ahead of acp:idle.
        _turns = new AcpTurnTracker(service);
        Action<string, ChatTurnFoldSnapshot> onTurnFold = OnTurnFold;
        _tracker.Track(() => _turns.Changed += onTurnFold, () => _turns.Changed -= onTurnFold);
        Action<string, ChatCallResult> onCallResult = (sid, result) => Emit("acp:callResult", result.ToWire(sid), sid);
        _tracker.Track(() => _turns.CallReported += onCallResult, () => _turns.CallReported -= onCallResult);

        // Through the tracker, not bare `+=`: AcpService outlives this channel (the handler
        // rebuilds channels on reconnect), so an unpaired subscription would double-forward
        // every event thereafter. See .claude/rules/event-subscriptions.md.
        _tracker.Track(() => _service.SessionCreated += OnSessionCreated,
                       () => _service.SessionCreated -= OnSessionCreated);
        _tracker.Track(() => _service.DeltaReceived += OnDelta,
                       () => _service.DeltaReceived -= OnDelta);
        _tracker.Track(() => _service.ReasoningDeltaReceived += OnReasoning,
                       () => _service.ReasoningDeltaReceived -= OnReasoning);
        _tracker.Track(() => _service.SessionIdle += OnIdle,
                       () => _service.SessionIdle -= OnIdle);
        _tracker.Track(() => _service.TurnBegan += OnTurnBegan,
                       () => _service.TurnBegan -= OnTurnBegan);
        _tracker.Track(() => _service.ErrorOccurred += OnError,
                       () => _service.ErrorOccurred -= OnError);
        _tracker.Track(() => _service.ToolExecutionStarted += OnToolStart,
                       () => _service.ToolExecutionStarted -= OnToolStart);
        _tracker.Track(() => _service.ToolExecutionCompleted += OnToolComplete,
                       () => _service.ToolExecutionCompleted -= OnToolComplete);
        _tracker.Track(() => _service.PermissionRequested += OnPermission,
                       () => _service.PermissionRequested -= OnPermission);
        _tracker.Track(() => _service.PermissionAutoAnswered += OnAutoApproved,
                       () => _service.PermissionAutoAnswered -= OnAutoApproved);
        _tracker.Track(() => _service.PermissionSettled += OnPermissionSettled,
                       () => _service.PermissionSettled -= OnPermissionSettled);
        _tracker.Track(() => _service.SessionExited += OnExited,
                       () => _service.SessionExited -= OnExited);
        _tracker.Track(() => _service.SignInRequired += OnSignInRequired,
                       () => _service.SignInRequired -= OnSignInRequired);
        _tracker.Track(() => _service.ConfigOptionsReceived += OnConfigOptions,
                       () => _service.ConfigOptionsReceived -= OnConfigOptions);
        _tracker.Track(() => _service.SessionUpdateReceived += OnSessionUpdate,
                       () => _service.SessionUpdateReceived -= OnSessionUpdate);
    }

    /// <summary>
    /// Correlation ids are held here rather than passed through <see cref="AcpService"/>:
    /// they are a GUI-binding concern, and the service should not carry transport bookkeeping.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _correlationIds = new();

    /// <summary>
    /// Events of sessions still in their handshake, held until <c>acp:created</c> has gone out.
    ///
    /// <para>
    /// The agent talks before it is created: a real one reports its commands and mode right
    /// after session/new, and session/load REPLAYS the whole conversation as session/update before
    /// it answers. Forwarded as they came, all of it reached the GUI ahead of the created that
    /// binds the chat, and the chat drops events for a session it has not bound — a resumed
    /// conversation came back empty. Held here and released, in order, right behind the created.
    /// </para>
    /// <para>
    /// Guarded by <see cref="_holdGate"/>, and the release runs under it, so an event raised on
    /// another thread while the held ones go out queues behind them rather than overtaking them.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, List<AcpChannelEvent>> _held = new(StringComparer.Ordinal);
    private readonly object _holdGate = new();

    /// <summary>
    /// Events a chat must hear while it is still unbound. Both carry the create's correlation id
    /// (see <see cref="OnError"/> / <see cref="OnExited"/>), which is how an unbound chat matches
    /// them; holding them would hide the failure of the very create they report.
    /// </summary>
    private static bool PassesWhileHeld(string type) => type is "acp:error" or "acp:exited";

    public async Task CreateSessionAsync(AcpCreateRequest request, CancellationToken ct = default)
    {
        if (request.CorrelationId is { } cid)
            _correlationIds[request.SessionId] = cid;
        lock (_holdGate) _held[request.SessionId] = new List<AcpChannelEvent>();

        try
        {
            // One resolution, no fallback chain. An agent started in the wrong directory answers
            // confidently about the wrong project, so "could not resolve" must surface as an error
            // the user sees rather than as this process's own cwd.
            var cwd = (_resolveCwd is null
                    ? null
                    : await _resolveCwd(request.Scope, ct).ConfigureAwait(false))
                ?? throw new InvalidOperationException(
                    $"Cannot start an ACP agent: session '{request.Scope.SessionId}' has no resolvable working directory.");

            // No daemon here to decide or remember a level: this channel serves the window itself, so it takes what
            // the window asked for — an explicit level, then a typed allow-all flag, then the user's default.
            var permission = AcpPermissionPolicy.Parse(request.Permission)
                ?? (AcpService.ResolveAgent(request.Command).AllowAll ? AcpPermissionLevel.AllowAll : (AcpPermissionLevel?)null)
                ?? AcpPermissionPolicy.Parse(request.DefaultPermission) ?? AcpPermissionLevel.Ask;
            // No host keeps a record here, so neither a resume nor a chat a caller opened is taken as the user's Allow all.
            if (AcpPermissionPolicy.UserOnly(permission) && (request.OpenedByCaller || !string.IsNullOrEmpty(request.ResumeAgentSessionId)))
                permission = AcpPermissionLevel.Ask;
            await _service.CreateSessionAsync(
                request.InitialPrompt, cwd, request.Command, request.SessionId, ct: ct,
                resumeAgentSessionId: request.ResumeAgentSessionId, permission: permission)
                .ConfigureAwait(false);
        }
        catch
        {
            _correlationIds.TryRemove(request.SessionId, out _);
            // Nothing was created, so nothing held belongs to a chat: drop it, and stop holding.
            lock (_holdGate) _held.Remove(request.SessionId);
            // An agent that died in its handshake was recorded as exited; nobody will close a
            // session that was never created, so that record would be kept for good.
            _exited.TryRemove(request.SessionId, out _);
            throw;
        }
    }

    /// <summary>
    /// The agents this process is running. Non-empty only while the process that started them is
    /// still alive — which is exactly the limitation that makes this channel the degraded one:
    /// an in-process agent dies with its host, so after a restart there is nothing here to list.
    /// A session server's own <see cref="LocalAcpChannel"/> is the case where this matters, and
    /// there the host outlives the GUI.
    /// </summary>
    public Task<AcpSessionListing> ListSessionsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<AcpSessionSummary> sessions = _service.ListSessions()
            .Select(s => new AcpSessionSummary(s.SessionId, Command: null, s.Cwd,
                Attached: true, Exited: false, TurnState: _service.TurnState(s.SessionId)?.ToWire()))
            .ToList();
        // No daemon answered this, so there is no instance to compare against: unknown, which
        // callers read as "cannot prove a restart".
        return Task.FromResult(new AcpSessionListing(sessions, DaemonInstanceId: null));
    }

    /// <summary>
    /// The picker for the no-daemon fallback: this process's <c>BEAGLE_ACP_COMMAND</c> and the registry, with no last
    /// agent — that record is a daemon's, and this channel is the path that has none.
    /// </summary>
    public Task<AcpAgentMenu> ListAgentsAsync(SessionScope scope, CancellationToken ct = default)
        => Task.FromResult(AcpAgentChoice.Menu(lastAgentId: null, AcpAgentChoice.EnvCommand()));

    /// <summary>
    /// Rebinds a session this process still owns to a new correlation id and re-announces it.
    /// <para>
    /// There is no transcript to replay here: an in-process channel forwards events as the
    /// service raises them and buffers nothing, so what a caller gets back is a live session, not
    /// its history. Buffering belongs to the session server (see <c>AgentSessionJournal</c>), and
    /// this channel is the path that has no server.
    /// </para>
    /// </summary>
    public Task AttachSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
    {
        if (!_service.HasSession(sessionId))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        Emit("acp:created", new { sessionId, correlationId }, sessionId);
        // Same contract as the daemon's attach: after the (here, empty) history, one statement
        // of what is live now. The chat holds replayed events as history until it hears this.
        Emit("acp:attached", new
        {
            sessionId,
            correlationId,
            exited = false,
            busy = _service.IsTurnInFlight(sessionId),
            pendingPermissionIds = _service.PendingPermissionRequestIds(sessionId),
            // B11: the snapshot an attach is baselined on.
            turnState = _service.TurnState(sessionId)?.ToWire(),
            // The running turn's work fold (§4.6).
            turnFold = _turns.Current(sessionId)?.ToWire(),
        }, sessionId);
        return Task.CompletedTask;
    }

    public Task SendMessageAsync(string sessionId, string content, CancellationToken ct = default)
        => _service.SendMessageAsync(sessionId, content);

    /// <summary>
    /// Stops the agent and returns once it has exited. Async end to end: this runs from a message
    /// handler, and the synchronous <c>AcpService.CloseSession</c> it used to call blocked the GUI's
    /// WebSocket read thread for up to the stop's 5s plus a kill.
    /// <para>
    /// A close that closed nothing is not a success. The service's answer used to be ignored, so a
    /// close of a session this process never held reported success and the chat forgot its
    /// record. An agent that EXITED on its own is the exception: there is nothing left to end, and
    /// the close is answered as done.
    /// </para>
    /// </summary>
    public async Task CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (!await _service.CloseSessionAsync(sessionId, ct).ConfigureAwait(false)
            && !_exited.TryRemove(sessionId, out _))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");
        _correlationIds.TryRemove(sessionId, out _);
        _turns.Forget(sessionId);
    }

    /// <summary>
    /// Sessions whose agent exited on its own, so a later close can tell "already over" from
    /// "never held". Removed by that close or by a failed create, and capped at
    /// <see cref="MaxExitedRemembered"/> (oldest forgotten first): an exited chat the user never
    /// closes would otherwise be remembered for the life of the session server.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _exited = new();
    private readonly Queue<string> _exitedOrder = new(); // guarded by _exitedGate
    private readonly object _exitedGate = new();

    /// <summary>
    /// Exited sessions remembered for <see cref="CloseSessionAsync"/>. Forgetting one only means a
    /// late close of it is answered "not found" instead of "already over".
    /// </summary>
    public const int MaxExitedRemembered = 1024;

    internal int ExitedRememberedCount => _exited.Count;

    private void RememberExited(string sessionId)
    {
        lock (_exitedGate)
        {
            if (!_exited.TryAdd(sessionId, 0))
                return;
            _exitedOrder.Enqueue(sessionId);

            // Every remembered id has an entry in the order queue, so this always terminates
            // at the cap. Entries for ids a close already removed are skipped as they come up.
            while (_exited.Count > MaxExitedRemembered && _exitedOrder.TryDequeue(out var oldest))
                _exited.TryRemove(oldest, out _);

            // Closes leave stale entries behind; never let them outnumber the live ones.
            if (_exitedOrder.Count > 2 * MaxExitedRemembered)
            {
                var live = _exitedOrder.Where(_exited.ContainsKey).ToList();
                _exitedOrder.Clear();
                foreach (var id in live) _exitedOrder.Enqueue(id);
            }
        }
    }

    public Task AbortAsync(string sessionId, CancellationToken ct = default)
    {
        _service.Abort(sessionId);
        return Task.CompletedTask;
    }

    /// <summary>Allowlisted text for a permission answer that answered nothing.</summary>
    public const string PermissionNotWaitingError =
        "That permission request is no longer waiting for an answer — it was already answered, released, or belongs to an agent that has exited";

    public Task RespondPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled,
        CancellationToken ct = default, AcpQuestionAnswer? answer = null)
    {
        // The service says whether the click answered anything. Ignoring that reported success for
        // an answer that changed nothing: the chat had dismissed its dialog, and the agent stayed
        // blocked (or the question was long gone) with no sign of it. The daemon's acp.permission
        // handler refuses the same way, so both channels fail alike.
        if (!_service.RespondPermission(sessionId, requestId, optionId, cancelled, answer, taken: ask =>
            {
                _turns.NoteSettled(sessionId, requestId, cancelled ? null : optionId);
                Emit("acp:permissionResolved", new
                {
                    sessionId, requestId, optionId, cancelled, answered = answer is not null,
                    answer = answer is null || ask is null ? null : new { action = answer.Action, content = AcpQuestions.WithoutSecrets(ask.ChatPayload, answer.Content) },
                }, sessionId);
            }))
            throw new AcpUserFacingException(PermissionNotWaitingError);
        return Task.CompletedTask;
    }

    public Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
        => _service.SetConfigOptionAsync(sessionId, optionId, value, ct);

    private string? Correlation(string sessionId)
        => _correlationIds.TryGetValue(sessionId, out var c) ? c : null;

    private void Emit(string type, object payload, string? sessionId = null)
    {
        var e = new AcpChannelEvent(type, payload, sessionId);
        if (sessionId is not null && !PassesWhileHeld(type))
        {
            lock (_holdGate)
            {
                if (_held.TryGetValue(sessionId, out var held))
                {
                    held.Add(e);
                    return;
                }
            }
        }
        Event?.Invoke(e);
    }

    private void OnSessionCreated(string sessionId)
    {
        // Consume the correlation id: it binds exactly one acp:created to one open chat.
        _correlationIds.TryRemove(sessionId, out var correlationId);
        var created = new AcpChannelEvent("acp:created", new
        {
            sessionId, correlationId,
            permission = _service.PermissionOf(sessionId) is { } level ? AcpPermissionPolicy.Wire(level) : null,
        }, sessionId);

        // Created, then what the handshake said, in order — under the gate, so nothing raised
        // meanwhile on another thread can slip between them (see _held).
        lock (_holdGate)
        {
            _held.Remove(sessionId, out var held);
            Event?.Invoke(created);
            foreach (var e in held ?? [])
                Event?.Invoke(e);
        }
    }

    private void OnDelta(string sessionId, string content)
        => Emit("acp:delta", new { sessionId, content, segKey = _turns.SegmentKeyOf(sessionId) }, sessionId);

    private void OnTurnFold(string sessionId, ChatTurnFoldSnapshot fold)
        => Emit("acp:turnFold", new { sessionId, fold = fold.ToWire() }, sessionId);

    private void OnReasoning(string sessionId, string content)
        => Emit("acp:reasoning", new { sessionId, content }, sessionId);

    private void OnIdle(string sessionId, AgentTurnSnapshot state)
        => Emit("acp:idle", new { sessionId, turnState = state.ToWire() }, sessionId);

    private void OnTurnBegan(string sessionId, AgentTurnSnapshot state)
        => Emit("acp:turnBegan", new { sessionId, turnState = state.ToWire() }, sessionId);

    private void OnError(string sessionId, string error)
        => Emit("acp:error", new { sessionId, correlationId = Correlation(sessionId), error }, sessionId);

    // Field names are the frontend's, not the service's: AcpChat reads `toolName` and
    // `result`. Renaming them here would silently blank the tool display — the payload still
    // arrives, the property is just undefined, so nothing errors and nothing shows.
    private void OnToolStart(string sessionId, string toolCallId, string title, string argsJson)
        => Emit("acp:toolStart", new { sessionId, toolCallId, toolName = title, args = argsJson }, sessionId);

    private void OnToolComplete(string sessionId, string toolCallId, string title, string status)
        => Emit("acp:toolComplete", new { sessionId, toolCallId, toolName = title, result = status }, sessionId);

    private void OnPermission(string sessionId, string requestJson)
        => Emit("acp:permissionRequest", new { sessionId, request = requestJson }, sessionId);

    private void OnAutoApproved(string sessionId, AcpAutoApproval approval)
        => Emit("acp:permissionAutoApproved", approval.Wire(sessionId), sessionId);

    private void OnPermissionSettled(string sessionId, string requestId)
        => Emit("acp:permissionResolved", new { sessionId, requestId, cancelled = true }, sessionId);

    // Carries the correlation id when the agent dies BEFORE created: the chat has no session id
    // yet and would otherwise drop the one event telling it the agent is gone.
    private void OnExited(string sessionId, int? exitCode)
    {
        RememberExited(sessionId);
        Emit("acp:exited", new { sessionId, correlationId = Correlation(sessionId), exitCode }, sessionId);
    }

    // D9: held like the rest until acp:created, so the chat has bound the session it names.
    private void OnSignInRequired(string sessionId, AcpSignInRequired signIn)
        => Emit("acp:signedOut", signIn.ToWire(sessionId), sessionId);

    private void OnConfigOptions(string sessionId, IReadOnlyList<AcpConfigOption> options)
        => Emit("acp:configOptions", new { sessionId, options }, sessionId);

    /// <summary>
    /// Every session update, raw. The renderer needs the parts the typed events never carried —
    /// a tool call's status and streamed content, the plan, the agent's commands and mode.
    /// </summary>
    private void OnSessionUpdate(string sessionId, string kind, System.Text.Json.JsonElement update)
        => Emit("acp:update", new { sessionId, kind, update }, sessionId);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _tracker.Dispose();
        _turns.Dispose();
        _correlationIds.Clear();
        lock (_exitedGate)
        {
            _exited.Clear();
            _exitedOrder.Clear();
        }
        lock (_holdGate) _held.Clear();
    }
}
