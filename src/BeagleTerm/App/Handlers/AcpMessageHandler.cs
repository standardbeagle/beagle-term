using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.PowerShell;
using BeagleTerm.Sessions;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Bridges frontend <c>acp:*</c> messages to an <see cref="IAcpChannel"/>.
/// <para>
/// WHERE a session lives is decided ONCE — at <c>acp:create</c>, or at <c>acp:attach</c> for one
/// that outlived the GUI — and recorded in <see cref="_sessionHosts"/> as the session manager it
/// belongs to. Every operation after that resolves the channel for that host through
/// <see cref="ResolveChannel"/>, the single place the bridge-or-in-process choice is made. The
/// previous shape re-decided it inside each method, which is the <c>IsRemote</c> branching
/// <c>.claude/rules/session-bridge-first.md</c> bans — and it had already cost real behaviour:
/// each new capability had to be threaded through two paths, so remote sessions quietly lacked
/// what local ones had.
/// </para>
/// <para>
/// The host is recorded rather than the channel object itself because a channel is bound to one
/// <see cref="BridgeSessionContext"/>, and the context manager disposes and replaces a context when
/// a session manager reconnects. A session pinned to the old channel could still SEND (the bridge
/// underneath is shared) but its events were subscribed on a context whose handlers had been
/// detached — a chat that could ask and never hear the answer. Resolving by host finds the
/// current context, and <see cref="PruneDeadChannels"/> drops the channels of the disposed ones.
/// </para>
/// <para>
/// <c>acp:list</c> is the one message that resolves a channel WITHOUT owning a session: it is
/// asking a host what it is holding, so it is addressed by <c>sessionManagerId</c> rather than
/// by session. That is not a second decision about an existing session, and must not become one.
/// </para>
/// <para>
/// Events are forwarded verbatim from the channel, so a new ACP event type needs no change
/// here at all.
/// </para>
/// </summary>
internal sealed class AcpMessageHandler : IMessageHandler, IDisposable
{
    /// <summary>Which window this backend is (the desktop's, or the web host's): declared on the chats it creates.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    private readonly MessageSender _sender;
    private readonly AcpService _acpService;
    private readonly SessionContextManager _contextManager;

    /// <summary>
    /// The session manager each live session belongs to, chosen at create/attach time. An empty
    /// string is the in-process channel (no session manager was named).
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _sessionHosts = new();

    /// <summary>
    /// One channel per remote context, reused across sessions: each wires a notification
    /// subscription, so a channel per session would multiply forwarding of the same events.
    /// </summary>
    private readonly ConcurrentDictionary<BridgeSessionContext, IAcpChannel> _remoteChannels = new();

    private readonly Lazy<IAcpChannel> _localChannel;
    // Channels are owned here and disposed with this handler, so the subscriptions below are
    // already paired — but they go through the tracker anyway so the invariant is enforced by
    // construction rather than by remembering to dispose in the right order.
    private readonly EventSubscriptionTracker _tracker = new();
    private int _disposed;

    public AcpMessageHandler(
        MessageSender sender, AcpService acpService,
        SessionContextManager contextManager)
    {
        _sender = sender;
        _acpService = acpService;
        _contextManager = contextManager;

        _localChannel = new Lazy<IAcpChannel>(() =>
        {
            // Resolved per REQUEST from the scope's own session — never once from a global
            // default. SessionCwd is the only resolver; if it cannot answer, the channel fails
            // the request instead of starting the agent somewhere arbitrary.
            var channel = new LocalAcpChannel(
                _acpService, (scope, ct) => SessionCwd.ResolveAsync(_contextManager, scope, ct));
            Subscribe(channel);
            return channel;
        });
    }

    /// <summary>Wires a channel's events to the forwarder, tagged with the channel they came from.</summary>
    private void Subscribe(IAcpChannel channel)
    {
        Action<AcpChannelEvent> handler = e => ForwardEvent(channel, e);
        _tracker.Track(() => channel.Event += handler, () => channel.Event -= handler);
    }

    /// <summary>
    /// Channel events are already frontend-shaped; forward without inspection — but only from
    /// the channel that SERVES the session. Every channel on a bridge hears every notification on
    /// it, and a bridge can carry more than one channel: a page reload registers a new local
    /// session context while the old one stays alive, and two channels then forwarded the same
    /// replay, so every token of a restored conversation arrived twice ("Echo: xEcho: x").
    ///
    /// <para>
    /// Every event is traced, because until it was, an agent session produced NO record at all.
    /// "The agent started subagents and seems stuck on them" is a question about which events
    /// arrived — a toolStart with no matching toolComplete, or no idle — and with nothing logged
    /// there was no way to tell an agent that had stopped talking from a forwarding path that had
    /// stopped listening. The type alone answers it, so this stays cheap; only errors carry their
    /// payload.
    /// </para>
    /// </summary>
    private void ForwardEvent(IAcpChannel source, AcpChannelEvent e)
    {
        if (e.SessionId is { } sessionId
            && _sessionHosts.TryGetValue(sessionId, out var host)
            && ResolveChannel(host) is { } serving
            && !ReferenceEquals(serving, source))
        {
            return;
        }

        // Deltas and reasoning are per-token and logged by name only; everything else carries its
        // payload's shape: ids, kinds, states and lengths, never the text. The type alone was not enough: "acp:update" 43 times says nothing about whether
        // a tool completed, a plan advanced or the agent went quiet, and answering that meant
        // going to the remote host to inspect the agent process instead of reading the log.
        DiagnosticLog.Log(e.Type is "acp:delta" or "acp:reasoning"
            ? $"[acp] {e.Type}"
            : $"[acp] {e.Type} {PayloadLog.Shape(e.Payload)}");

        try { _sender.Send(e.Type, e.Payload); }
        catch (Exception ex) { DiagnosticLog.Log($"Failed to send {e.Type}: {CommandLog.Fault(ex)}"); }
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("acp:create", HandleCreateAsync);
        register("acp:input", HandleInputAsync);
        register("acp:close", HandleCloseAsync);
        register("acp:abort", HandleAbortAsync);
        register("acp:terminalKill", HandleTerminalKillAsync);
        register("acp:permissionResponse", HandlePermissionResponseAsync);
        register("acp:setConfigOption", HandleSetConfigOptionAsync);
        register("acp:queue", HandleQueueAsync);
        register("acp:list", HandleListAsync);
        register("acp:attach", HandleAttachAsync);
        register("acp:agents", HandleAgentsAsync);
        register("acp:place", HandlePlaceAsync);
        register("acp:conversations", HandleConversationsAsync);
    }

    /// <summary>
    /// Selects the channel for a session manager: the SESSION BRIDGE whenever the session has a
    /// bridge context, and the in-process channel only when it has none. The ONLY place this
    /// decision is made.
    ///
    /// <para>
    /// It used to exclude <c>local</c> from the bridge path, which is the <c>IsLocal</c> branch
    /// <c>.claude/rules/session-bridge-first.md</c> bans ("勿驗 IsRemote / IsLocal 以分支") — and
    /// the exclusion cost the thing that rule exists to protect. An agent on the bridge runs
    /// inside the session server and outlives the GUI; an agent on the in-process channel is a
    /// child of the GUI and dies with it. So a <c>/acp</c> in a WSL or SSH session survived a
    /// reload while the identical command in a local session was killed by it. Local sessions
    /// already register a <see cref="BridgeSessionContext"/> over <c>LocalSessionBridge</c>
    /// (<c>SessionContextManager.RegisterLocalBridgeSession</c>), so routing them the same way
    /// costs nothing and makes the tmux contract uniform.
    /// </para>
    /// <para>
    /// The in-process fallback remains for the case it is actually for: no bridge at all — the
    /// local session server could not be started, or the caller named no session. That path still
    /// works, and still dies with the GUI; it is a degraded mode, not a peer.
    /// </para>
    /// <para>
    /// A request that NAMES a session manager the context manager does not know gets null, not
    /// the in-process fallback. That case is a stale desktop record or a daemon that restarted
    /// underneath the GUI, and answering it with a GUI-hosted agent is "named a session, got a
    /// different one" — the substitution <c>SessionContextManager.GetContextForSession</c> was
    /// changed to forbid — with the wrong lifetime on top (the agent would die with the GUI).
    /// Callers report <see cref="UnknownSessionManagerError"/> on their own error channel.
    /// </para>
    /// </summary>
    private IAcpChannel? ResolveChannel(string? sessionManagerId)
    {
        if (string.IsNullOrEmpty(sessionManagerId))
            return _localChannel.Value;

        if (_contextManager.TryGetContext(sessionManagerId) is BridgeSessionContext ctx && !ctx.IsDisposed)
        {
            return _remoteChannels.GetOrAdd(ctx, c =>
            {
                PruneDeadChannels();
                var channel = new RemoteAcpChannel(c);
                Subscribe(channel);
                return channel;
            });
        }

        DiagnosticLog.Log($"[AcpMessageHandler] no session context for sessionManagerId={sessionManagerId}; refusing local fallback");
        return null;
    }

    /// <summary>
    /// How long a request that names a session manager waits for its context to appear before
    /// giving up. The frontend's restore sends <c>createSession</c> — which registers the local
    /// context, after an await on the bridge — and <c>acp:list</c> back to back, and the dispatcher
    /// runs handlers concurrently, so the list regularly arrived a few milliseconds before the
    /// context it needed. Waiting turns that race into a short delay; the bound keeps a genuinely
    /// unknown id from hanging the request.
    /// </summary>
    internal TimeSpan ContextWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// <see cref="ResolveChannel"/>, waiting up to <see cref="ContextWait"/> for a session manager
    /// that is not registered yet. Used by the requests that establish a session's host (create,
    /// attach, list); operations on an already-bound session resolve immediately.
    /// </summary>
    private async Task<IAcpChannel?> ResolveChannelAsync(string? sessionManagerId)
    {
        var channel = ResolveChannel(sessionManagerId);
        if (channel is not null || string.IsNullOrEmpty(sessionManagerId)) return channel;

        if (await _contextManager.WaitForContextAsync(sessionManagerId, ContextWait) is null) return null;
        if (_disposed == 1) return null;
        return ResolveChannel(sessionManagerId);
    }

    /// <summary>
    /// Drops channels whose context has been disposed (a session manager reconnected and was
    /// re-registered). Their subscriptions are dead already; this stops them accumulating one per
    /// reconnect for the life of the window.
    /// </summary>
    private void PruneDeadChannels()
    {
        foreach (var (ctx, channel) in _remoteChannels)
        {
            if (!ctx.IsDisposed) continue;
            if (_remoteChannels.TryRemove(ctx, out _))
                (channel as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// A session manager was retired (its context is already disposed): the sessions recorded as
    /// hosted on it and the channel over its context go now. A desktop shutdown closes its chats on
    /// the daemon directly, so nothing else ever removed their host records.
    /// </summary>
    internal void OnSessionManagerRetired(string sessionManagerId)
    {
        foreach (var (sessionId, host) in _sessionHosts)
        {
            if (host == sessionManagerId)
                _sessionHosts.TryRemove(new KeyValuePair<string, string>(sessionId, host));
        }
        PruneDeadChannels();
    }

    /// <summary>
    /// Another session manager took the place of one whose daemon was replaced: its chats are asked of there from now on.
    /// Their agents may be gone, but what the host keeps of them is not. Without the route the chat a replaced server cut off
    /// could not be closed: the page said that its agent may still run, and the chat came back at the next reload.
    /// </summary>
    internal void OnSessionManagerReplaced(string sessionManagerId, string successor)
    {
        foreach (var (sessionId, host) in _sessionHosts)
        {
            if (host == sessionManagerId)
                _sessionHosts.TryUpdate(sessionId, successor, host);
        }
    }

    /// <summary>Test seam: how many sessions have a recorded host.</summary>
    internal int SessionHostCountForTest => _sessionHosts.Count;

    /// <summary>Test seam: records a session as hosted on a session manager, as create/attach do.</summary>
    internal void RecordSessionHostForTest(string sessionId, string sessionManagerId)
        => _sessionHosts[sessionId] = sessionManagerId;

    /// <summary>Allowlisted text for a request that named a session manager the GUI does not hold.</summary>
    internal const string UnknownSessionManagerError =
        "The session this agent was asked to run in is not connected";

    /// <summary>Allowlisted text for an operation on a session this window is no longer bound to.</summary>
    internal const string UnboundSessionError =
        "This chat is no longer bound to its agent session; reopen it to reattach";

    private async Task HandleCreateAsync(JsonElement payload)
    {
        var sessionId = Guid.NewGuid().ToString();
        var correlationId = JsonPayload.String(payload, "correlationId");
        var sessionManagerId = JsonPayload.String(payload, "sessionManagerId");

        // The agent belongs to the session the command was typed in. An explicit cwd is not a
        // parameter alongside it — it derives a side session from it, so both cases resolve
        // down one path. See SessionScope.
        var scope = SessionScope.For(sessionManagerId ?? string.Empty);
        if (JsonPayload.String(payload, "cwd") is { Length: > 0 } explicitCwd)
            scope = scope.DeriveAt(explicitCwd);

        var request = new AcpCreateRequest
        {
            SessionId = sessionId,
            CorrelationId = correlationId,
            Command = JsonPayload.String(payload, "command"),
            InitialPrompt = JsonPayload.String(payload, "initialPrompt"),
            Model = JsonPayload.String(payload, "model"),
            Effort = JsonPayload.String(payload, "effort"),
            Scope = scope,
            // A restart of a recovered chat names the agent's own session id so the agent can
            // pick the conversation up (session/load) where the daemon restart cut it.
            ResumeAgentSessionId = JsonPayload.String(payload, "resumeAgentSessionId"),
            NotIfOpen = payload.TryGetProperty("notIfOpen", out var notIfOpen) && notIfOpen.ValueKind == JsonValueKind.True,
            // ...and takes over that chat's prompt queue (the daemon moves it to the new session).
            AdoptQueueOf = JsonPayload.String(payload, "adoptQueueOf"),
            AutoContinue = payload.TryGetProperty("autoContinue", out var autoContinue)
                && autoContinue.ValueKind is JsonValueKind.True or JsonValueKind.False ? autoContinue.GetBoolean() : null,
            // The level asked for (a chat opened with --permission) and the user's default; the host decides.
            Permission = JsonPayload.String(payload, "permission"),
            DefaultPermission = JsonPayload.String(payload, "defaultPermission"),
            RemoteWindow = Window.IsRemote,
            OpenedByCaller = payload.TryGetProperty("openedByCaller", out var byCaller) && byCaller.ValueKind == JsonValueKind.True,
            // Passed through as facts: the daemon validates them and decides what the agent is offered.
            Mcp = payload.TryGetProperty("mcp", out var mcp) && mcp.ValueKind == JsonValueKind.Object ? mcp.Clone() : null,
        };

        var channel = await ResolveChannelAsync(sessionManagerId);
        if (channel is null)
        {
            _sender.Send("acp:error", new { sessionId, correlationId, error = UnknownSessionManagerError });
            return;
        }
        _sessionHosts[sessionId] = sessionManagerId ?? string.Empty;
        if (UserOpen.SeenBy(payload) is { } seen && !string.IsNullOrEmpty(sessionManagerId)
            && _contextManager.TryGetContext(sessionManagerId) is BridgeSessionContext openedOn)
            openedOn.OpenedByUser(seen);

        try
        {
            await channel.CreateSessionAsync(request);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] HandleCreateAsync failed: {ex}");
            _sessionHosts.TryRemove(sessionId, out _);
            _sender.Send("acp:error", new
            {
                sessionId,
                correlationId,
                error = $"Failed to start ACP agent: {ErrorSanitizer.ForClient(ex)}"
            });
        }
    }

    /// <summary>
    /// Reports the agent sessions a host is still holding, so a GUI that has just started or just
    /// reconnected can find what it left running. Answers with <c>acp:sessions</c>, echoing the
    /// requested <c>sessionManagerId</c> so a caller with several hosts open can tell the replies
    /// apart.
    /// </summary>
    private async Task HandleListAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = JsonPayload.String(payload, "sessionManagerId");
        var channel = await ResolveChannelAsync(sessionManagerId);
        if (channel is null)
        {
            // An ERROR, never an empty list. The caller is a restore path and an empty answer
            // means "these chats are gone" — it deletes their layout rows. But no channel means
            // the GUI is not holding a context for that host, which is not the same as the host
            // holding nothing: on a reload the restore sends `createSession` (which registers the
            // local context) and `acp:list` back to back, and the dispatcher runs them
            // concurrently, so this branch was reached by every local restore that lost the race
            // and it deleted the records of agents that were still running. "Could not verify"
            // keeps them and offers the retry.
            _sender.ReplyErrorAs("acp:error", ids, UnknownSessionManagerError);
            return;
        }

        try
        {
            var listing = await channel.ListSessionsAsync();
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionManagerId"] = sessionManagerId,
                ["sessions"] = listing.Sessions.Select(x => new
                {
                    sessionId = x.SessionId,
                    command = x.Command,
                    cwd = x.Cwd,
                    attached = x.Attached,
                    exited = x.Exited,
                    recovered = x.Recovered,
                    transcriptKept = x.TranscriptKept,
                    agentSessionId = x.AgentSessionId,
                    turnState = x.TurnState,
                }).ToList(),
            };
            // Forwarded verbatim, and ABSENT when the host reported none: restore forgets a
            // recorded chat only when the list proves it came from the same daemon that recorded
            // it, and an unknown id must keep the pre-migration behaviour rather than fabricate
            // proof of a restart.
            if (listing.DaemonInstanceId is { } daemonInstanceId)
                fields["daemonInstanceId"] = daemonInstanceId;

            // Restore's records, each with the reconcile rule's verdict (SessionReconciler.ForRecords):
            // the frontend no longer decides what a missing chat means.
            if (SessionReconciler.ReadRecords(payload) is { Count: > 0 } records)
            {
                var listed = listing.Sessions
                    .GroupBy(x => x.SessionId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => new ListedState(!g.First().Exited, null), StringComparer.Ordinal);
                fields["verdicts"] = SessionReconciler.ToWire(
                    SessionReconciler.ForRecords(records, listed, listing.DaemonInstanceId));
            }

            ids.MergeInto(fields);
            _sender.Send("acp:sessions", fields);
        }
        catch (Exception ex)
        {
            // NEVER an empty list. A transient RPC failure is "could not verify", and only an
            // error reply can say that.
            DiagnosticLog.Log($"acp:list failed for sm={sessionManagerId}: {ex}");
            _sender.ReplyErrorAs("acp:error", ids, ListFailedError);
        }
    }

    /// <summary>
    /// What bare <c>/acp</c> does in a session's project (D10), asked of the daemon on that session's host and answered
    /// as <c>acp:agents:result</c> — <c>useEnvCommand</c> (start <c>BEAGLE_ACP_COMMAND</c>, no picker), else the
    /// agents to offer and the one to preselect. Like <c>acp:list</c> it is addressed by <c>sessionManagerId</c> and
    /// owns no session. The frontend renders the answer; it never decides which agent a project means.
    /// </summary>
    private async Task HandleAgentsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = JsonPayload.String(payload, "sessionManagerId");
        var channel = await ResolveChannelAsync(sessionManagerId);
        if (channel is null)
        {
            _sender.ReplyError("acp:agents", ids, UnknownSessionManagerError);
            return;
        }

        var scope = SessionScope.For(sessionManagerId ?? string.Empty);
        if (JsonPayload.String(payload, "cwd") is { Length: > 0 } explicitCwd)
            scope = scope.DeriveAt(explicitCwd);

        try
        {
            var menu = await channel.ListAgentsAsync(scope);
            _sender.Reply("acp:agents", ids, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionManagerId"] = sessionManagerId,
                ["agents"] = menu.Agents.Select(a => new { id = a.Id, displayName = a.DisplayName, installHint = a.InstallHint }).ToList(),
                ["lastAgentId"] = menu.LastAgentId,
                ["preselect"] = menu.Preselect,
                ["useEnvCommand"] = menu.UseEnvCommand,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:agents failed for sm={sessionManagerId}: {ex}");
            _sender.ReplyError("acp:agents", ids, ex is BeagleTerm.Pty.Transport.HostWorkUnavailableException ? ErrorSanitizer.ForClient(ex) : AgentsFailedError);
        }
    }

    /// <summary>Allowlisted text for a picker the host could not answer.</summary>
    internal const string AgentsFailedError = "Could not ask that host which agents it offers";

    /// <summary>Allowlisted <c>acp:error</c> text for a list that could not be answered.</summary>
    internal const string ListFailedError = "Could not list the agent sessions on that host";

    /// <summary>
    /// Reattaches to a session that outlived the GUI. The channel emits <c>acp:created</c> with
    /// this correlation id before replaying anything, so the chat binds and then receives its own
    /// history through the ordinary event path — no separate restore rendering.
    /// </summary>
    private async Task HandleAttachAsync(JsonElement payload)
    {
        // Answered, not dropped: the chat restoring this session waited out its whole silence
        // budget on an attach that had already been discarded here.
        if (RequireSessionId(payload, "acp:attach") is not { } sessionId) return;

        var correlationId = JsonPayload.String(payload, "correlationId");
        var sessionManagerId = JsonPayload.String(payload, "sessionManagerId");

        var channel = await ResolveChannelAsync(sessionManagerId);
        if (channel is null)
        {
            _sender.Send("acp:error", new { sessionId, correlationId, error = UnknownSessionManagerError });
            return;
        }
        _sessionHosts[sessionId] = sessionManagerId ?? string.Empty;

        try
        {
            await channel.AttachSessionAsync(sessionId, correlationId, takeover: JsonPayload.String(payload, "takeover"));
        }
        catch (AgentSessionHeldException ex)
        {
            // Alive, and in another window. Not a failure to forget anything over: the chat
            // keeps its linkage and offers the takeover, which has to name this holder.
            _sessionHosts.TryRemove(sessionId, out _);
            _sender.Send("acp:error", new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["correlationId"] = correlationId,
                ["error"] = "Another window holds this chat.",
                ["code"] = AttachErrorCodes.HeldElsewhere,
                ["holderClientId"] = ex.HolderClientId,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] HandleAttachAsync failed: {ex}");
            _sessionHosts.TryRemove(sessionId, out _);
            // `code` is present ONLY when the host proved the session is gone; the chat forgets
            // its desktop linkage on that and on nothing else.
            _sender.Send("acp:error", new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["correlationId"] = correlationId,
                ["error"] = $"Could not reattach to the agent session: {ErrorSanitizer.ForClient(ex)}",
                ["code"] = ex is AgentSessionGoneException ? AttachErrorCodes.SessionGone : null,
            });
        }
    }

    /// <summary>
    /// Resolves the channel that currently serves a live session, or null when the session is
    /// unknown here (closed, or never bound in this window). Callers that act on the user's
    /// behalf report the null — a click that silently did nothing is how a permission dialog
    /// disappeared while the agent stayed blocked on it.
    /// </summary>
    private IAcpChannel? ChannelFor(string sessionId)
        => _sessionHosts.TryGetValue(sessionId, out var host) ? ResolveChannel(host) : null;

    /// <summary>
    /// Reads the session id every mutate message carries. A missing one is a malformed message,
    /// reported on the error channel rather than thrown — the dispatcher's catch-all replies on the
    /// method channel, which these fire-and-forget messages never listen on.
    /// </summary>
    private string? RequireSessionId(JsonElement payload, string method)
    {
        var sessionId = JsonPayload.String(payload, "sessionId");
        if (!string.IsNullOrEmpty(sessionId)) return sessionId;
        DiagnosticLog.Log($"[AcpMessageHandler] {method} without a sessionId");
        _sender.ReplyErrorAs("acp:error", RequestIds.From(payload), $"{method} needs a sessionId");
        return null;
    }

    private void ReportUnbound(JsonElement payload, string sessionId)
        => _sender.Send("acp:error", new { sessionId, correlationId = JsonPayload.String(payload, "correlationId"), error = UnboundSessionError });

    private async Task HandleInputAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "acp:input") is not { } sessionId) return;
        var content = JsonPayload.String(payload, "content") ?? "";

        if (ChannelFor(sessionId) is not { } channel) { ReportUnbound(payload, sessionId); return; }

        try { await channel.SendMessageAsync(sessionId, content); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] acp:input failed for {sessionId}: {ex}");
            // acp:error, not acp:input:error: the chat listens on its own error channel (keyed by
            // sessionId), and a failed send to a running agent was invisible on the method channel.
            _sender.Send("acp:error", new
            {
                sessionId,
                correlationId = JsonPayload.String(payload, "correlationId"),
                error = $"Failed to send to the agent: {ErrorSanitizer.ForClient(ex)}"
            });
        }
    }

    /// <summary>Allowlisted <c>acp:close:error</c> text for a close the host did not confirm.</summary>
    internal const string CloseFailedError = "Could not close the agent session on its host.";

    private async Task HandleCloseAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "acp:close") is not { } sessionId) return;
        // Logged whether or not it is bound: "was the close ever sent" is the first question
        // when a closed chat comes back after a reload, and the trace had no answer.
        DiagnosticLog.Log($"[acp] acp:close {sessionId}");
        var ids = RequestIds.From(payload);

        // The route goes only once the host has confirmed the close. Removing it first and
        // swallowing the failure left an agent the host had (correctly) kept for retry with no
        // route to it here and, since the frontend forgot the attachment alongside, no record of
        // it anywhere: running, unreachable, and holding the daemon alive. Every outcome is
        // answered so the caller can keep the record when the close did not happen.
        if (!_sessionHosts.TryGetValue(sessionId, out var host))
        {
            _sender.ReplyError("acp:close", ids, UnboundSessionError);
            return;
        }
        if (ResolveChannel(host) is not { } channel)
        {
            _sender.ReplyError("acp:close", ids, UnknownSessionManagerError);
            return;
        }

        try
        {
            await channel.CloseSessionAsync(sessionId);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:close failed for {sessionId}: {ex}");
            _sender.ReplyError("acp:close", ids, CloseFailedError);
            return;
        }

        _sessionHosts.TryRemove(sessionId, out _);
        _sender.Reply("acp:close", ids, new Dictionary<string, object?> { ["sessionId"] = sessionId });
    }

    private async Task HandleAbortAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "acp:abort") is not { } sessionId) return;
        if (ChannelFor(sessionId) is not { } channel) { ReportUnbound(payload, sessionId); return; }

        try { await channel.AbortAsync(sessionId); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:abort failed for {sessionId}: {CommandLog.Fault(ex)}");
            _sender.ReplyErrorAs("acp:error", RequestIds.From(payload), $"Could not stop the agent: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// <c>acp:terminalKill {sessionId, terminalId}</c> — Stop on an agent terminal's block. Answered with
    /// <c>acp:terminalKill:result</c> or <c>acp:terminalKill:error</c> naming why, never silence.
    /// </summary>
    private async Task HandleTerminalKillAsync(JsonElement payload)
    {
        const string method = "acp:terminalKill";
        var ids = RequestIds.From(payload);
        var sessionId = JsonPayload.String(payload, "sessionId");
        var terminalId = JsonPayload.String(payload, "terminalId");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(terminalId))
        {
            _sender.ReplyError(method, ids, "Which terminal to stop was not named");
            return;
        }
        if (ChannelFor(sessionId) is not { } channel)
        {
            _sender.ReplyError(method, ids, "This chat is not connected here");
            return;
        }

        try
        {
            await channel.KillTerminalAsync(sessionId, terminalId);
            _sender.Reply(method, ids, new Dictionary<string, object?> { ["sessionId"] = sessionId, ["terminalId"] = terminalId });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:terminalKill failed for {sessionId}/{terminalId}: {CommandLog.Fault(ex)}");
            _sender.ReplyError(method, ids, $"Could not stop the terminal: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    private async Task HandlePermissionResponseAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "acp:permissionResponse") is not { } sessionId) return;
        var requestId = JsonPayload.String(payload, "requestId");
        if (string.IsNullOrEmpty(requestId))
        {
            ReplyPermissionAnswerError(payload, requestId: null, "acp:permissionResponse needs a requestId");
            return;
        }
        var optionId = JsonPayload.String(payload, "optionId");
        var cancelled = payload.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True;
        // The answer to an agent's question (elicitation) rides the same message.
        var answer = AcpQuestionAnswer.From(payload.TryGetProperty("answer", out var a) ? a : (JsonElement?)null);

        if (ChannelFor(sessionId) is not { } channel)
        {
            // With the requestId, like every other failed answer: the chat dismissed the prompt on
            // the click, and the requestId is how it knows which question to put back.
            ReplyPermissionAnswerError(payload, requestId, UnboundSessionError);
            return;
        }

        try { await channel.RespondPermissionAsync(sessionId, requestId, optionId, cancelled, answer: answer); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:permissionResponse failed for {sessionId}: {CommandLog.Fault(ex)}");
            // The chat dismissed its dialog when it clicked; it has to hear that the click did
            // not land, or the agent sits blocked behind a panel that says "Responding...".
            ReplyPermissionAnswerError(payload, requestId,
                $"The permission answer was not delivered: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>
    /// A failed permission answer, with the request's ids echoed. Not <see cref="RequestIds.From"/>
    /// as it stands: on this message <c>requestId</c> is the AGENT's question id, which the generic
    /// reader would take for the legacy spelling of a correlation id and echo back as one. The
    /// question id goes back as itself — it is how the chat knows which prompt to put back.
    /// </summary>
    private void ReplyPermissionAnswerError(JsonElement payload, string? requestId, string error)
    {
        var correlationId = JsonPayload.String(payload, RequestCorrelation.Canonical);
        var ids = RequestIds.From(payload) with
        {
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId
        };
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        if (requestId is not null) fields[RequestCorrelation.Legacy] = requestId;
        ids.MergeInto(fields);
        _sender.Send("acp:error", fields);
    }

    private async Task HandleSetConfigOptionAsync(JsonElement payload)
    {
        if (RequireSessionId(payload, "acp:setConfigOption") is not { } sessionId) return;
        var optionId = JsonPayload.String(payload, "optionId");
        if (string.IsNullOrEmpty(optionId))
        {
            _sender.ReplyErrorAs("acp:error", RequestIds.From(payload), "acp:setConfigOption needs an optionId");
            return;
        }
        var value = JsonPayload.String(payload, "value") ?? "";

        if (ChannelFor(sessionId) is not { } channel) { ReportUnbound(payload, sessionId); return; }

        try
        {
            await channel.SetConfigOptionAsync(sessionId, optionId, value);
            _sender.Reply("acp:setConfigOption", RequestIds.From(payload), new Dictionary<string, object?> { ["sessionId"] = sessionId });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] HandleSetConfigOptionAsync failed: {ex}");
            // Surfaced, not swallowed: a silently ignored model switch looks like the agent
            // obeying and then answering as the wrong model.
            _sender.ReplyErrorAs("acp:error", RequestIds.From(payload),
                $"Failed to set {optionId}: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>Allowlisted <c>acp:queue:error</c> text for a queue op the host did not answer.</summary>
    internal const string QueueFailedError = "The queue could not be changed.";

    /// <summary>
    /// One op on a chat's prompt queue — the window passes the fact (<c>op</c>, <c>text</c>, <c>itemId</c>), the
    /// daemon decides what is sent and when (design §6.1). Answered <c>acp:queue:result</c> with the queue, or
    /// <c>acp:queue:error</c>; later changes arrive as <c>acp:queue</c> notifications.
    /// </summary>
    private async Task HandleQueueAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = JsonPayload.String(payload, "sessionId");
        var op = JsonPayload.String(payload, "op");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(op))
        {
            _sender.ReplyError("acp:queue", ids, "acp:queue needs a sessionId and an op");
            return;
        }
        if (ChannelFor(sessionId) is not { } channel)
        {
            _sender.ReplyError("acp:queue", ids, UnboundSessionError);
            return;
        }

        JsonElement? result;
        try
        {
            result = await channel.QueueAsync(sessionId, op,
                JsonPayload.String(payload, "text"), JsonPayload.String(payload, "itemId"));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"acp:queue failed for {sessionId}: {CommandLog.Fault(ex)}");
            // A refusal composed for the user (the daemon's, or a channel with no queue) goes as written; anything
            // else is the fixed text.
            _sender.ReplyError("acp:queue", ids,
                ErrorSanitizer.IsUserFacing(ex) ? ErrorSanitizer.ForClient(ex) : QueueFailedError);
            return;
        }

        var fields = new Dictionary<string, object?> { ["sessionId"] = sessionId };
        if (result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("queue", out var queue))
            fields["queue"] = queue.Clone();
        _sender.Reply("acp:queue", ids, fields);
    }

    /// <summary>Allowlisted <c>acp:place:error</c> text for a place the host could not read.</summary>
    internal const string PlaceFailedError = "Could not read where the agent works.";

    /// <summary>
    /// <c>acp:place {sessionId}</c> → <c>acp:place:result {sessionId, place}</c>: the chat's place read now by the
    /// host that runs its agent (cwd, repository, branch, git summary). Null where the host reads none.
    /// </summary>
    private async Task HandlePlaceAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = JsonPayload.String(payload, "sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            _sender.ReplyError("acp:place", ids, "acp:place needs a sessionId");
            return;
        }
        if (ChannelFor(sessionId) is not { } channel)
        {
            _sender.ReplyError("acp:place", ids, UnboundSessionError);
            return;
        }
        try
        {
            var place = await channel.PlaceAsync(sessionId, GuiRequestCancellation.Token);
            _sender.Reply("acp:place", ids, new Dictionary<string, object?> { ["sessionId"] = sessionId, ["place"] = place });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] acp:place failed for {sessionId}: {ex.GetType().Name}");
            _sender.ReplyError("acp:place", ids, PlaceFailedError);
        }
    }

    /// <summary>Allowlisted <c>acp:conversations:error</c> text for a list the host did not answer.</summary>
    internal const string ConversationsFailedError = "Could not read the agent's earlier conversations.";

    /// <summary>
    /// <c>acp:conversations {sessionId, query?, cursor?}</c> → <c>acp:conversations:result</c> with the host's answer
    /// (<c>supported</c>, <c>items</c>, <c>nextCursor</c>).
    /// </summary>
    private async Task HandleConversationsAsync(JsonElement payload)
    {
        const string method = "acp:conversations";
        var ids = RequestIds.From(payload);
        if (JsonPayload.String(payload, "sessionId") is not { Length: > 0 } sessionId)
        {
            _sender.ReplyError(method, ids, "acp:conversations needs a sessionId");
            return;
        }
        if (ChannelFor(sessionId) is not { } channel)
        {
            _sender.ReplyError(method, ids, UnboundSessionError);
            return;
        }
        try
        {
            var answer = await channel.ListConversationsAsync(sessionId,
                JsonPayload.String(payload, "query"), JsonPayload.String(payload, "cursor"), GuiRequestCancellation.Token);
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionId"] = sessionId };
            if (answer is { ValueKind: JsonValueKind.Object } a)
                foreach (var name in (string[])["supported", "items", "nextCursor"])
                    if (a.TryGetProperty(name, out var value)) fields[name] = value.Clone();
            _sender.Reply(method, ids, fields);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AcpMessageHandler] acp:conversations failed for {sessionId}: {CommandLog.Fault(ex)}");
            _sender.ReplyError(method, ids, ErrorSanitizer.IsUserFacing(ex) ? ErrorSanitizer.ForClient(ex) : ConversationsFailedError);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _tracker.Dispose();

        foreach (var channel in _remoteChannels.Values)
            (channel as IDisposable)?.Dispose();
        _remoteChannels.Clear();

        if (_localChannel.IsValueCreated)
            (_localChannel.Value as IDisposable)?.Dispose();

        _sessionHosts.Clear();
    }
}
