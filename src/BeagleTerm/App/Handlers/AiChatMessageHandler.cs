using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Copilot;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

internal sealed class AiChatMessageHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly CopilotService _copilotService;
    private readonly SessionContextManager _contextManager;

    /// <summary>
    /// Maps sessionId to correlationId so event-based callbacks can include
    /// the correlationId that the frontend uses to filter session messages.
    /// Used only for the LOCAL CopilotService path; remote sessions carry the
    /// correlationId in the forwarded copilot.created notification.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _correlationIds = new();

    /// <summary>
    /// sessionId -> remote bridge context. Present only for sessions created on a
    /// non-local channel (WSL/SSH) so follow-up input/close/abort reach the same bridge.
    /// </summary>
    private readonly ConcurrentDictionary<string, BridgeSessionContext> _remoteSessions = new();

    /// <summary>
    /// Bridge contexts we have wired copilot.* notification forwarding on, with the tracked
    /// subscription so it can be undone. The bridge survives GUI reconnects, so the subscription
    /// MUST be reversed on Dispose — see .claude/rules/event-subscriptions.md — and a disposed
    /// context's is undone when it is noticed (<see cref="PruneDeadForwarding"/>).
    /// </summary>
    private readonly ConcurrentDictionary<BridgeSessionContext, IDisposable> _wiredContexts = new();
    private readonly EventSubscriptionTracker _tracker = new();

    /// <summary>
    /// Remote SessionServer copilot.* notifications -> frontend copilot:* message types.
    /// Mirrors the local CopilotService event wiring in EventBridge.WireCopilotEvents so
    /// remote sessions drive the same UI.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> CopilotNotificationMap =
        new Dictionary<string, string>
        {
            ["copilot.created"] = "copilot:created",
            ["copilot.delta"] = "copilot:delta",
            ["copilot.idle"] = "copilot:idle",
            // B11: a turn began. Carries the daemon's turn state, like copilot.idle.
            ["copilot.turnBegan"] = "copilot:turnBegan",
            ["copilot.error"] = "copilot:error",
            ["copilot.exited"] = "copilot:exited",
            ["copilot.toolStart"] = "copilot:toolStart",
            ["copilot.toolComplete"] = "copilot:toolComplete",
            ["copilot.reasoning"] = "copilot:reasoning",
            ["copilot.compactionStart"] = "copilot:compactionStart",
            ["copilot.compactionComplete"] = "copilot:compactionComplete",
            // Tokens / cost / quota per model call, and the context window's fill (stats strip).
            ["copilot.usage"] = "copilot:usage",
            ["copilot.contextUsage"] = "copilot:contextUsage",
            ["copilot.inputRequest"] = "copilot:inputRequest",
            // A tool the agent wants to run, waiting for the user (copilot:permissionResponse),
            // and the decision that settled it — the user's, or a release when the session ended.
            ["copilot.permissionRequest"] = "copilot:permissionRequest",
            ["copilot.permissionResolved"] = "copilot:permissionResolved",
            // The daemon's closing statement after an attach replay: what is live NOW (exited,
            // recovered from a previous daemon). Same role as acp.attached.
            ["copilot.attached"] = "copilot:attached",
            // A transcript entry of the daemon's own: a resume it auto-continued (reason "auto-continued").
            ["copilot.system"] = "copilot:system",
            // Another client named this bridge in a takeover and the host handed it the chat.
            ["copilot.displaced"] = "copilot:displaced",
        };

    // No SessionManager. It was here only to reach GetOrCreateDefaultSession() for a cwd, and a
    // default session is never the right answer to "where is this chat's session" — taking the
    // dependency away is what stops the next caller reaching for it.
    public AiChatMessageHandler(
        MessageSender sender,
        CopilotService copilotService,
        SessionContextManager contextManager)
    {
        _sender = sender;
        _copilotService = copilotService;
        _contextManager = contextManager;

        _tracker.Track(
            () => _copilotService.SessionCreated += OnCopilotSessionCreated,
            () => _copilotService.SessionCreated -= OnCopilotSessionCreated);
    }

    /// <summary>
    /// Look up and remove the correlationId for a sessionId (one-time use for created events).
    /// </summary>
    private string? PopCorrelationId(string sessionId)
    {
        _correlationIds.TryRemove(sessionId, out var correlationId);
        return correlationId;
    }

    private void OnCopilotSessionCreated(string sessionId)
    {
        try
        {
            var correlationId = PopCorrelationId(sessionId);
            _sender.Send("copilot:created", new { sessionId, correlationId });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Failed to send copilot:created: {ex.Message}");
        }
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("copilot:create", HandleCopilotCreateAsync);
        register("copilot:input", HandleCopilotInputAsync);
        register("copilot:close", HandleCopilotCloseAsync);
        register("copilot:abort", HandleCopilotAbortAsync);
        register("copilot:permissionResponse", HandleCopilotPermissionResponseAsync);
        register("copilot:listModels", HandleCopilotListModelsAsync);
        register("copilot:authStatus", HandleCopilotAuthStatusAsync);
        register("copilot:list", HandleCopilotListAsync);
        register("copilot:attach", HandleCopilotAttachAsync);
        register("ai:localFallback", HandleLocalFallbackAsync);
    }

    /// <summary>
    /// How long a list or attach waits for a session manager that is not registered yet — the
    /// same race <c>AcpMessageHandler.ContextWait</c> covers: on a reload restore sends
    /// <c>createSession</c> (which registers the context) and the list back to back, and they
    /// dispatch concurrently.
    /// </summary>
    internal TimeSpan ContextWait { get; set; } = TimeSpan.FromSeconds(5);

    private async Task<BridgeSessionContext?> ResolveRemoteContextAsync(string? sessionManagerId)
    {
        var remote = ResolveRemoteContext(sessionManagerId);
        if (remote is not null || string.IsNullOrEmpty(sessionManagerId)) return remote;

        return await _contextManager.WaitForContextAsync(sessionManagerId, ContextWait);
    }

    /// <summary>
    /// Reports the Copilot sessions a host is still holding, so a GUI that has just started can
    /// find what it left running. Answers with <c>copilot:sessions</c>, echoing the requested
    /// <c>sessionManagerId</c> so a caller with several hosts open can tell the replies apart —
    /// the same contract as <c>acp:list</c> / <c>acp:sessions</c>.
    ///
    /// <para>
    /// A request that NAMES a session manager the GUI does not hold answers an ERROR, never an
    /// empty list: restore reads an empty list as "these chats exited" and forgets their layout
    /// rows, and "no context" is "could not verify", not "the host holds nothing". Only a request
    /// that names no session manager at all answers empty — in-GUI Copilot sessions are children
    /// of the GUI and died with it, so there is genuinely nothing to restore there.
    /// </para>
    /// </summary>
    private async Task HandleCopilotListAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
        var remote = await ResolveRemoteContextAsync(sessionManagerId);
        if (remote is null && !string.IsNullOrEmpty(sessionManagerId))
        {
            _sender.ReplyErrorAs("copilot:error", ids, UnknownSessionManagerError);
            return;
        }

        try
        {
            object sessions = Array.Empty<object>();
            string? daemonInstanceId = null;
            JsonElement listResult = default;
            if (remote is not null && await remote.Agents.ListCopilotSessionsAsync() is { } result)
            {
                listResult = result;
                if (result.TryGetProperty("sessions", out var sessionsEl))
                    sessions = JsonSerializer.Deserialize<object>(sessionsEl.GetRawText())!;
                daemonInstanceId = SmHandler.DaemonInstanceId(result);
            }

            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionManagerId"] = sessionManagerId,
                ["sessions"] = sessions,
            };
            // Verbatim when the host sent it, absent otherwise — see acp:sessions for why an
            // unknown id must not be read as a mismatch.
            if (daemonInstanceId is not null) fields["daemonInstanceId"] = daemonInstanceId;
            // Restore's records, each with the reconcile rule's verdict — see acp:sessions.
            if (SessionReconciler.ReadRecords(payload) is { Count: > 0 } records)
                fields["verdicts"] = SessionReconciler.ToWire(SessionReconciler.FromAgentList(listResult, records));
            ids.MergeInto(fields);
            _sender.Send("copilot:sessions", fields);
        }
        catch (Exception ex)
        {
            // NEVER an empty list — that reads as "these chats are gone" and restore then deletes
            // the layout rows of chats still running in the daemon. A failure is "could not
            // verify", and only an error reply can say so. See the acp:list twin.
            DiagnosticLog.Log($"copilot:list failed for sm={sessionManagerId}: {ex}");
            _sender.ReplyErrorAs("copilot:error", ids, ListFailedError);
        }
    }

    /// <summary>Allowlisted <c>copilot:error</c> text for a list that could not be answered.</summary>
    internal const string ListFailedError = "Could not list the Copilot sessions on that host";

    /// <summary>
    /// Reattaches to a Copilot session that outlived the GUI. The daemon emits
    /// <c>copilot.created</c> with this correlation id before replaying anything, so the chat
    /// binds and then receives its own history through the ordinary event path — no
    /// restore-specific rendering, mirroring <c>acp:attach</c>.
    /// </summary>
    private async Task HandleCopilotAttachAsync(JsonElement payload)
    {
        // Answered, not dropped: a restore waiting on this attach otherwise sat out its whole
        // silence budget before it could offer the user anything.
        if (RequireSessionId(payload, "copilot:attach", "copilot:error") is not { } sessionId) return;

        var correlationId = payload.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null;
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;

        var remote = await ResolveRemoteContextAsync(sessionManagerId);
        if (remote is null)
        {
            // Not proof the session is gone — the bridge may simply not be registered yet — so no
            // `code`: the frontend keeps the desktop linkage and offers a retry.
            _sender.Send("copilot:error", new
            {
                sessionId,
                correlationId,
                error = "Could not reattach to the Copilot session: no session bridge is available"
            });
            return;
        }

        try
        {
            EnsureCopilotForwarding(remote);
            _remoteSessions[sessionId] = remote;
            var takeover = payload.TryGetProperty("takeover", out var tk) && tk.ValueKind == JsonValueKind.String
                ? tk.GetString() : null;
            await remote.Agents.AttachCopilotSessionAsync(sessionId, correlationId, takeover: takeover);
        }
        catch (BeagleTerm.Acp.AgentSessionHeldException ex)
        {
            // Alive, and in another window — see AcpMessageHandler.HandleAttachAsync.
            _remoteSessions.TryRemove(sessionId, out _);
            _sender.Send("copilot:error", new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["correlationId"] = correlationId,
                ["error"] = "Another window holds this chat.",
                ["code"] = BeagleTerm.Acp.AttachErrorCodes.HeldElsewhere,
                ["holderClientId"] = ex.HolderClientId,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotAttachAsync failed: {ex}");
            _remoteSessions.TryRemove(sessionId, out _);
            // `code` is present ONLY when the host proved the session is gone; the chat forgets
            // its desktop linkage on that and on nothing else.
            _sender.Send("copilot:error", new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["correlationId"] = correlationId,
                ["error"] = $"Could not reattach to the Copilot session: {ErrorSanitizer.ForClient(ex)}",
                ["code"] = ex is BeagleTerm.Acp.AgentSessionGoneException
                    ? BeagleTerm.Acp.AttachErrorCodes.SessionGone : null,
            });
        }
    }

    /// <summary>
    /// Resolve the session bridge for a session manager. Returns null only when the session has
    /// no bridge context at all, in which case the caller uses the in-GUI CopilotService.
    ///
    /// <para>
    /// It used to exclude <c>local</c>, so a local Copilot chat ran as a child of the GUI and died
    /// with it while an identical WSL/SSH chat — same command, same UI — survived a reload. That
    /// is the <c>IsLocal</c> branch <c>.claude/rules/session-bridge-first.md</c> bans, and the
    /// asymmetry it produced is precisely what the tmux contract exists to remove. A session on
    /// the bridge is owned by the session server, so a disconnect detaches it (see
    /// <c>AgentSessionJournal</c>) instead of killing it.
    /// </para>
    /// <para>
    /// Nothing is lost if the daemon cannot serve it: a failure here already sends
    /// <c>copilot:bridgeFailed</c>, and the frontend's "Run locally instead?" button routes to
    /// <c>ai:localFallback</c>, which still uses the in-GUI SDK.
    /// </para>
    /// </summary>
    private BridgeSessionContext? ResolveRemoteContext(string? sessionManagerId)
    {
        if (string.IsNullOrEmpty(sessionManagerId))
            return null;

        return _contextManager.TryGetContext(sessionManagerId) as BridgeSessionContext;
    }

    /// <summary>
    /// True when the request NAMED a session manager the GUI does not hold. That is a stale
    /// desktop record or a daemon that restarted underneath the GUI, and it must fail rather
    /// than fall through to the in-GUI SDK: "named a session, got a different one" is the
    /// substitution <c>SessionContextManager.GetContextForSession</c> forbids, and the fallback
    /// would also give the agent the GUI's lifetime instead of the daemon's. A request that
    /// names NO session still takes the local path — that is what the local path is for.
    /// </summary>
    private bool IsUnknownSessionManager(string? sessionManagerId)
        => !string.IsNullOrEmpty(sessionManagerId) && _contextManager.TryGetContext(sessionManagerId) is null;

    /// <summary>Allowlisted text for a request that named a session manager the GUI does not hold.</summary>
    internal const string UnknownSessionManagerError =
        "The session this agent was asked to run in is not connected";

    /// <summary>Allowlisted text for an operation on a session this window does not route.</summary>
    internal const string UnboundSessionError = AcpMessageHandler.UnboundSessionError;

    private async Task HandleCopilotCreateAsync(JsonElement payload)
    {
        var initialPrompt = payload.TryGetProperty("initialPrompt", out var promptElement)
            ? promptElement.GetString()
            : null;

        var model = payload.TryGetProperty("model", out var modelElement)
            ? modelElement.GetString()
            : null;

        var correlationId = payload.TryGetProperty("correlationId", out var corrElement)
            ? corrElement.GetString()
            : null;

        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smElement)
            ? smElement.GetString()
            : null;

        // "ask" unless the page explicitly chose otherwise; parsed (not forwarded raw) so only the
        // exact opt-in reaches the daemon as one.
        var permissionMode = ReadPermissionMode(payload);

        var sessionId = Guid.NewGuid().ToString();
        if (IsUnknownSessionManager(sessionManagerId))
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] copilot:create named unknown sessionManagerId={sessionManagerId}; refusing local fallback");
            _sender.Send("copilot:error", new { sessionId, correlationId, error = UnknownSessionManagerError });
            return;
        }
        var remote = ResolveRemoteContext(sessionManagerId);

        if (remote is not null)
        {
            try
            {
                EnsureCopilotForwarding(remote);
                _remoteSessions[sessionId] = remote;

                // The REMOTE session's directory, resolved from the session itself. Omit the line
                // entirely when it cannot be resolved: an agent told "Current working directory: "
                // is worse informed than one told nothing, and a GUI-side path would name a
                // directory that does not exist on the host the agent runs on.
                string? systemContext = null;
                try
                {
                    if (await SessionCwd.ResolveAsync(remote).ConfigureAwait(false) is { } remoteCwd)
                        systemContext = $"Current working directory: {remoteCwd}";
                }
                catch { /* Non-critical */ }

                // A restart of a recovered chat resumes the SDK session by its id (the daemon
                // names its Copilot sessions by the GUI's id, so the recovered id is the SDK's).
                var resumeSessionId = payload.TryGetProperty("resumeSessionId", out var resumeEl)
                    && resumeEl.ValueKind == JsonValueKind.String ? resumeEl.GetString() : null;
                // `/ai` one-shots: nothing records or restores them, so the daemon ends them on a
                // client disconnect instead of detaching them. (The in-GUI fallback below needs no
                // flag: it dies with the GUI.)
                var ephemeral = payload.TryGetProperty("ephemeral", out var ephemeralEl)
                    && ephemeralEl.ValueKind == JsonValueKind.True;
                await remote.Agents.CreateCopilotSessionAsync(sessionId, correlationId, model, systemContext, initialPrompt,
                    resumeSessionId: resumeSessionId, ephemeral: ephemeral,
                    permissionMode: permissionMode == AgentPermissionMode.ApproveAll ? "approveAll" : "ask",
                    autoContinue: AutoContinueParam.From(payload) is { } ac ? (ac.Text, ac.Cut) : null);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotCreateAsync failed: {ex}");
                _remoteSessions.TryRemove(sessionId, out _);
                // Surface a typed failure so the frontend can offer "Run locally instead?".
                _sender.Send("copilot:bridgeFailed", new { correlationId, provider = "copilot", reason = ErrorSanitizer.ForClient(ex) });
            }
            return;
        }

        // Local channel: in-GUI Copilot SDK.
        if (correlationId != null)
            _correlationIds[sessionId] = correlationId;

        try
        {
            await _copilotService.CreateSessionAsync(
                initialPrompt, await GetLocalSystemContextAsync(sessionManagerId), model, sessionId, permissionMode);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotCreateAsync failed: {ex}");
            _correlationIds.TryRemove(sessionId, out _);
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), $"Failed to create Copilot session: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// Forces the LOCAL Copilot path for a session that previously failed on a remote
    /// bridge. Reuses the frontend's correlationId so the existing chat session adopts it.
    /// </summary>
    private async Task HandleLocalFallbackAsync(JsonElement payload)
    {
        var provider = payload.TryGetProperty("provider", out var provEl) ? provEl.GetString() : null;
        if (provider is not null && provider != "copilot")
            return; // Only Copilot has a local-fallback path today.

        var initialPrompt = payload.TryGetProperty("initialPrompt", out var promptEl) ? promptEl.GetString() : null;
        var model = payload.TryGetProperty("model", out var modelEl) ? modelEl.GetString() : null;
        var correlationId = payload.TryGetProperty("correlationId", out var corrEl) ? corrEl.GetString() : null;
        // Carried through the fallback so the local agent lands in the same session the failed
        // remote one was opened for. Without it this path had no session to ask and resolved
        // against a default.
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smEl)
            ? smEl.GetString()
            : null;

        var sessionId = Guid.NewGuid().ToString();
        if (correlationId != null)
            _correlationIds[sessionId] = correlationId;

        try
        {
            await _copilotService.CreateSessionAsync(
                initialPrompt, await GetLocalSystemContextAsync(sessionManagerId), model, sessionId,
                ReadPermissionMode(payload));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleLocalFallbackAsync failed: {ex}");
            _correlationIds.TryRemove(sessionId, out _);
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), $"Failed to create local Copilot session: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// System context for the in-GUI Copilot path, resolved from the session the chat was opened
    /// in — the same rule the remote path follows.
    ///
    /// <para>
    /// It used to read <c>GetOrCreateDefaultSession()</c> and fall back to
    /// <c>Directory.GetCurrentDirectory()</c>. That is the <c>/acp</c> bug verbatim, described in
    /// <see cref="BeagleTerm.Sessions.SessionScope"/>: the DEFAULT session is not the one the user
    /// typed into, so on any desktop but the first, or after a <c>cd</c>, the agent was told about
    /// a directory the user had never been in — and when even that missed, about the GUI process's
    /// own cwd, which is wherever the app was launched from. Both answers looked like they worked.
    /// </para>
    /// <para>
    /// Returns null when the session cannot say where it is. An agent told
    /// "Current working directory: " is worse informed than one told nothing.
    /// </para>
    /// </summary>
    private async Task<string?> GetLocalSystemContextAsync(string? sessionManagerId)
    {
        try
        {
            if (string.IsNullOrEmpty(sessionManagerId)) return null;
            if (_contextManager.TryGetContext(sessionManagerId) is not BridgeSessionContext ctx)
                return null;

            return await SessionCwd.ResolveAsync(ctx).ConfigureAwait(false) is { } cwd
                ? $"Current working directory: {cwd}"
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Subscribe copilot.* notification forwarding on a remote bridge context once.
    /// Tracked so Dispose() reverses it (the bridge outlives this handler across reconnects).
    /// </summary>
    private void EnsureCopilotForwarding(BridgeSessionContext ctx)
    {
        if (_wiredContexts.ContainsKey(ctx))
            return;
        PruneDeadForwarding();
        WireForwarding(ctx);
    }

    /// <summary>Wires <paramref name="ctx"/>'s forwarding once. No pruning: see <see cref="LiveRoute"/>.</summary>
    private void WireForwarding(BridgeSessionContext ctx)
    {
        if (_wiredContexts.ContainsKey(ctx))
            return;

        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (!CopilotNotificationMap.TryGetValue(e.Method, out var frontendType))
                return;
            if (e.Params is not { } p)
                return;
            // A bridge is shared by every context on that host, and each context wires its own
            // handler onto it, so N contexts would forward the same notification N times and the
            // frontend would append every token N times. Forward only for the sessions THIS
            // context owns; the daemon names the session in every copilot.* notification.
            if (!p.TryGetProperty("sessionId", out var sidEl) || sidEl.ValueKind != JsonValueKind.String
                || sidEl.GetString() is not { } notifiedSession
                || !_remoteSessions.TryGetValue(notifiedSession, out var owner)
                || !ReferenceEquals(owner, ctx))
                return;
            try { _sender.Send(frontendType, JsonSerializer.Deserialize<object>(p.GetRawText())!); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to forward {e.Method}: {ex.Message}"); }
        };

        lock (_wiredContexts)
        {
            if (_wiredContexts.ContainsKey(ctx)) return;
            _wiredContexts[ctx] = _tracker.Track(
                () => ctx.SubscribeNotifications(handler),
                () => ctx.UnsubscribeNotifications(handler));
        }
    }

    /// <summary>
    /// Unwires the forwarding of contexts that have been disposed — a session manager that
    /// reconnected was re-registered under a new context. Without this the map, and the tracker
    /// behind it, held one dead context and one handler per reconnect for the life of the window.
    /// The same event <c>AcpMessageHandler.PruneDeadChannels</c> has always pruned on.
    /// </summary>
    private void PruneDeadForwarding()
    {
        UnwireDisposed();

        // The routes of those contexts follow their session manager to its live context, or go.
        foreach (var (sessionId, ctx) in _remoteSessions)
        {
            if (ctx.IsDisposed) LiveRoute(sessionId, ctx);
        }
    }

    /// <summary>
    /// The context a routed session is served by NOW. A route is recorded against the context the
    /// session was created or attached on, and a session manager that reconnects has that context
    /// disposed and a new one registered under its id. The route used to stay pinned to the
    /// disposed one: input still went out over its stale bridge reference, but its notification
    /// handlers had been removed and nothing wired the new context's — a chat that could ask and
    /// never hear the answer — and the dead context was held for the life of the window.
    ///
    /// <para>
    /// So a disposed context's route is rebound to the live context registered under the same
    /// session-manager id (forwarding wired on it), and when there is none the route is DROPPED:
    /// the session manager is not connected, which is "unbound" — the chat is told so and offers a
    /// reattach — never a send through a context that has been torn down.
    /// </para>
    /// </summary>
    private BridgeSessionContext? LiveRoute(string sessionId, BridgeSessionContext ctx)
    {
        if (!ctx.IsDisposed) return ctx;
        UnwireDisposed();

        if (!string.IsNullOrEmpty(ctx.SessionManagerId)
            && _contextManager.TryGetContext(ctx.SessionManagerId) is BridgeSessionContext current
            && !current.IsDisposed)
        {
            // Wired before the route moves, so no notification for the session finds the route on
            // a context that cannot forward it.
            WireForwarding(current);
            _remoteSessions.TryUpdate(sessionId, current, ctx);
        }
        else
        {
            _remoteSessions.TryRemove(new KeyValuePair<string, BridgeSessionContext>(sessionId, ctx));
        }

        // Whatever a concurrent rebind left behind, provided it is live.
        return _remoteSessions.TryGetValue(sessionId, out var now) && !now.IsDisposed ? now : null;
    }

    /// <summary>Unwires the forwarding of every disposed context; its handlers are dead already.</summary>
    private void UnwireDisposed()
    {
        foreach (var (ctx, _) in _wiredContexts)
        {
            if (!ctx.IsDisposed) continue;
            if (_wiredContexts.TryRemove(ctx, out var subscription)) subscription.Dispose();
        }
    }

    /// <summary>
    /// A session manager was retired and its context disposed (the router's registry hook runs
    /// <c>SessionContextManager.UnregisterSession</c> first). Drops the forwarding wired on that
    /// context and every route through it now, rather than at the next unrelated wiring — a desktop
    /// shutdown kills its chats through the daemon directly, and their routes otherwise stayed here.
    /// </summary>
    internal void OnSessionManagerRetired(string sessionManagerId) => PruneDeadForwarding();

    /// <summary>Test seam: how many bridge contexts have Copilot forwarding wired.</summary>
    internal int WiredContextCountForTest => _wiredContexts.Count;

    /// <summary>Test seam: how many sessions hold a remote route.</summary>
    internal int RemoteSessionCountForTest => _remoteSessions.Count;

    /// <summary>
    /// Where an existing session is served: its remote route, the in-GUI service when that holds
    /// it, or null when this window routes it nowhere.
    ///
    /// <para>
    /// The null is the point. An id with no remote route used to fall through to the in-GUI
    /// service, whose close of an unknown id is a silent no-op — so <c>copilot:close</c> answered
    /// success for a session that was never closed. A remote chat whose route this backend had
    /// lost (a GUI backend restart under an open page) was "closed", the frontend forgot its desktop
    /// record on that answer, and the agent ran on with nothing anywhere pointing at it. Same rule
    /// as <c>AcpMessageHandler.ChannelFor</c>.
    /// </para>
    /// </summary>
    private CopilotRoute? RouteFor(string sessionId)
    {
        if (_remoteSessions.TryGetValue(sessionId, out var ctx))
        {
            // A route through a disposed context is rebound to its manager's live one, or is no
            // route at all — never a send through the dead context (see LiveRoute).
            return LiveRoute(sessionId, ctx) is { } live ? new CopilotRoute(live) : null;
        }
        return _copilotService.HasSession(sessionId) ? new CopilotRoute(null) : null;
    }

    /// <summary>A session's route: a remote context, or (null) the in-GUI service.</summary>
    private sealed record CopilotRoute(BridgeSessionContext? Remote);

    /// <summary>
    /// Reads the session id an operation on an existing session carries. A missing one is a
    /// malformed message, answered on <paramref name="errorType"/> with the request's ids rather than
    /// thrown: the dispatcher's catch-all replies on a generic channel these callers never hear,
    /// so they used to wait out their whole silence budget for nothing.
    /// </summary>
    private string? RequireSessionId(JsonElement payload, string method, string errorType)
    {
        if (RequestIds.From(payload).SessionId is { } sessionId) return sessionId;
        DiagnosticLog.Log($"[AiChatMessageHandler] {method} without a sessionId");
        _sender.ReplyErrorAs(errorType, RequestIds.From(payload), $"{method} needs a sessionId");
        return null;
    }

    private async Task HandleCopilotInputAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "copilot:input", "copilot:error") is not { } sessionId) return;
        var content = payload.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
            ? contentEl.GetString() ?? "" : "";

        if (RouteFor(sessionId) is not { } route)
        {
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), UnboundSessionError);
            return;
        }

        try
        {
            if (route.Remote is { } ctx)
                await ctx.Agents.SendCopilotMessageAsync(sessionId, content);
            else
                await _copilotService.SendMessageAsync(sessionId, content);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotInputAsync failed: {ex}");
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), $"Failed to send to Copilot session {sessionId}: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    private async Task HandleCopilotCloseAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "copilot:close", "copilot:close:error") is not { } sessionId) return;
        var ids = RequestIds.From(payload);

        // Unrouted is not closed. Answering success here is how a frontend forgot the record of an
        // agent still running on a host this backend had lost its route to — see RouteFor.
        if (RouteFor(sessionId) is not { } route)
        {
            _sender.ReplyError("copilot:close", ids, UnboundSessionError);
            return;
        }

        try
        {
            // The route is dropped only after the host confirmed the kill — see
            // AcpMessageHandler.HandleCloseAsync. A failed kill keeps the session reachable here.
            if (route.Remote is { } ctx)
            {
                await ctx.Agents.KillCopilotSessionAsync(sessionId);
                _remoteSessions.TryRemove(new KeyValuePair<string, BridgeSessionContext>(sessionId, ctx));
            }
            else
            {
                await _copilotService.CloseSessionAsync(sessionId);
            }
            _sender.Reply("copilot:close", ids, new Dictionary<string, object?> { ["sessionId"] = sessionId });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotCloseAsync failed: {ex}");
            // On the method channel: the closer awaits it. `copilot:error` is the chat panel's
            // channel, and the panel that sent this close is gone by the time it fails.
            _sender.ReplyError("copilot:close", ids, AcpMessageHandler.CloseFailedError);
        }
    }

    private async Task HandleCopilotAbortAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "copilot:abort", "copilot:error") is not { } sessionId) return;

        if (RouteFor(sessionId) is not { } route)
        {
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), UnboundSessionError);
            return;
        }

        try
        {
            if (route.Remote is { } ctx)
                await ctx.Agents.AbortCopilotSessionAsync(sessionId);
            else
                await _copilotService.AbortAsync(sessionId);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotAbortAsync failed: {ex}");
            _sender.ReplyErrorAs("copilot:error", RequestIds.From(payload), $"Failed to abort Copilot session {sessionId}: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>Allowlisted text for an answer that named a permission request nothing is waiting on.</summary>
    internal const string PermissionNotPendingError =
        "That permission request is no longer waiting for an answer — it was already answered, released, or belongs to an agent that has exited";

    /// <summary>
    /// A create's permission mode. Only the exact <c>"approveAll"</c> opts a session out of being
    /// asked; anything else, including nothing, is <see cref="AgentPermissionMode.Ask"/>.
    /// </summary>
    private static AgentPermissionMode ReadPermissionMode(JsonElement payload) =>
        AgentPermissionPrompts.ParseMode(payload.TryGetProperty("permissionMode", out var el)
            && el.ValueKind == JsonValueKind.String ? el.GetString() : null);

    /// <summary>
    /// The user's answer to a <c>copilot:permissionRequest</c>: <c>{sessionId, requestId,
    /// decision}</c>. Every failure is reported on <c>copilot:error</c> WITH the requestId: the
    /// chat dismissed its card on the click, and the requestId is how it knows which one to put back.
    /// </summary>
    private async Task HandleCopilotPermissionResponseAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "copilot:permissionResponse", "copilot:error") is not { } sessionId) return;
        var requestId = payload.TryGetProperty("requestId", out var reqEl) && reqEl.ValueKind == JsonValueKind.String
            ? reqEl.GetString() : null;
        var correlationId = payload.TryGetProperty("correlationId", out var corrEl) && corrEl.ValueKind == JsonValueKind.String
            ? corrEl.GetString() : null;

        void Fail(string error) => _sender.Send("copilot:error", new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId,
            ["requestId"] = requestId,
            ["correlationId"] = correlationId,
            ["error"] = error,
        });

        if (string.IsNullOrEmpty(requestId))
        {
            Fail("copilot:permissionResponse needs a requestId");
            return;
        }
        var decisionName = payload.TryGetProperty("decision", out var decEl) && decEl.ValueKind == JsonValueKind.String
            ? decEl.GetString() : null;
        if (!AgentPermissionPrompts.TryParseDecision(decisionName, out var decision))
        {
            Fail("Unknown permission decision; expected 'approve', 'deny' or 'cancel'");
            return;
        }

        if (RouteFor(sessionId) is not { } route)
        {
            Fail(UnboundSessionError);
            return;
        }

        try
        {
            if (route.Remote is { } ctx)
                await ctx.Agents.RespondCopilotPermissionAsync(sessionId, requestId, AgentPermissionPrompts.WireName(decision));
            else if (!_copilotService.RespondPermission(sessionId, requestId, decision))
                Fail(PermissionNotPendingError);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] copilot:permissionResponse failed for {sessionId}: {ex}");
            Fail($"The permission answer was not delivered: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// The model catalogue of the host the chat RUNS on.
    ///
    /// <para>
    /// The chat is created in the session server on the session's host (see
    /// <see cref="HandleCopilotCreateAsync"/>), but this used to ask the in-GUI SDK no matter what:
    /// a WSL or SSH chat offered the Windows machine's models, under the Windows machine's login,
    /// and picking one the host's account does not have failed at the next create. The request
    /// names its session manager and is resolved exactly as <c>copilot:create</c> resolves it —
    /// the bridge whenever the session has a context, the in-GUI service only when the request
    /// names no session at all.
    /// </para>
    /// <para>
    /// A NAMED session manager the GUI does not hold is an error, never the local catalogue: that
    /// is the same substitution, reached by a different road. So is a host that fails to answer.
    /// </para>
    /// </summary>
    private async Task HandleCopilotListModelsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var remote = await ResolveRemoteContextAsync(ids.SessionManagerId);
            if (remote is null && ids.SessionManagerId is not null)
            {
                _sender.ReplyErrorAs("copilot:error", ids, UnknownSessionManagerError);
                return;
            }

            object models;
            if (remote is not null)
            {
                // Verbatim: the daemon already answers in the wire shape ({ id, name }).
                models = await remote.Agents.ListCopilotModelsAsync() is { ValueKind: JsonValueKind.Object } result
                    && result.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array
                    ? JsonSerializer.Deserialize<object>(modelsEl.GetRawText())!
                    : Array.Empty<object>();
            }
            else
            {
                models = (await _copilotService.ListModelsAsync())
                    .Select(m => new { id = m.Id, name = m.Name ?? m.Id }).ToArray();
            }

            // The ids are echoed so a window with chats on two hosts can tell the catalogues apart.
            _sender.ReplyAs("copilot:models", ids, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["models"] = models,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotListModelsAsync failed: {ex}");
            _sender.ReplyErrorAs("copilot:error", ids, $"Failed to list Copilot models: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// The Copilot login of the host the chat runs on — resolved like
    /// <see cref="HandleCopilotListModelsAsync"/>, for the same reason: "signed in" on the GUI's
    /// machine says nothing about the account the remote agent will actually use.
    /// </summary>
    private async Task HandleCopilotAuthStatusAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var remote = await ResolveRemoteContextAsync(ids.SessionManagerId);
            if (remote is null && ids.SessionManagerId is not null)
            {
                _sender.ReplyErrorAs("copilot:error", ids, UnknownSessionManagerError);
                return;
            }

            string status;
            bool? isAuthenticated;
            if (remote is not null)
            {
                var result = await remote.Agents.GetCopilotAuthStatusAsync();
                if (result is not { ValueKind: JsonValueKind.Object } auth)
                    throw new InvalidOperationException("copilot.authStatus returned no result");
                status = auth.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                    ? statusEl.GetString() ?? "unknown" : "unknown";
                isAuthenticated = auth.TryGetProperty("isAuthenticated", out var authEl)
                    && authEl.ValueKind == JsonValueKind.True;
            }
            else
            {
                var authStatus = await _copilotService.GetAuthStatusAsync();
                status = authStatus.StatusMessage ?? "unknown";
                isAuthenticated = authStatus.IsAuthenticated;
            }

            _sender.ReplyAs("copilot:authStatus", ids, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["status"] = status,
                ["isAuthenticated"] = isAuthenticated,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AiChatMessageHandler] HandleCopilotAuthStatusAsync failed: {ex}");
            _sender.ReplyErrorAs("copilot:error", ids, $"Failed to get Copilot auth status: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    public void Dispose()
    {
        _tracker.Dispose();
    }
}
