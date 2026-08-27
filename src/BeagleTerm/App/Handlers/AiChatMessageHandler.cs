using System.Collections.Concurrent;
using System.Text.Json;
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
    /// Bridge contexts we have wired copilot.* notification forwarding on, with the
    /// handler instance so it can be detached. The bridge survives GUI reconnects, so
    /// the subscription MUST be reversed on Dispose — see .claude/rules/event-subscriptions.md.
    /// </summary>
    private readonly ConcurrentDictionary<BridgeSessionContext, EventHandler<WorkspaceNotificationEventArgs>> _wiredContexts = new();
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
            ["copilot.error"] = "copilot:error",
            ["copilot.exited"] = "copilot:exited",
            ["copilot.toolStart"] = "copilot:toolStart",
            ["copilot.toolComplete"] = "copilot:toolComplete",
            ["copilot.reasoning"] = "copilot:reasoning",
            ["copilot.compactionStart"] = "copilot:compactionStart",
            ["copilot.compactionComplete"] = "copilot:compactionComplete",
            ["copilot.inputRequest"] = "copilot:inputRequest",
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
        register("copilot:listModels", _ => HandleCopilotListModelsAsync());
        register("copilot:authStatus", _ => HandleCopilotAuthStatusAsync());
        register("copilot:list", HandleCopilotListAsync);
        register("copilot:attach", HandleCopilotAttachAsync);
        register("ai:localFallback", HandleLocalFallbackAsync);
    }

    /// <summary>
    /// Reports the Copilot sessions a host is still holding, so a GUI that has just started can
    /// find what it left running. Answers with <c>copilot:sessions</c>, echoing the requested
    /// <c>sessionManagerId</c> so a caller with several hosts open can tell the replies apart —
    /// the same contract as <c>acp:list</c> / <c>acp:sessions</c>.
    ///
    /// <para>
    /// A session with no bridge context answers an EMPTY list, not an error: in-GUI Copilot
    /// sessions are children of the GUI and died with it, so there is genuinely nothing to
    /// restore there.
    /// </para>
    /// </summary>
    private async Task HandleCopilotListAsync(JsonElement payload)
    {
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
        var remote = ResolveRemoteContext(sessionManagerId);

        try
        {
            object sessions = Array.Empty<object>();
            if (remote is not null
                && await remote.ListCopilotSessionsAsync() is { } result
                && result.TryGetProperty("sessions", out var sessionsEl))
            {
                sessions = JsonSerializer.Deserialize<object>(sessionsEl.GetRawText())!;
            }
            _sender.Send("copilot:sessions", new { sessionManagerId, sessions });
        }
        catch (Exception ex)
        {
            // An empty list, not a missing reply: the caller is a restore path waiting on this,
            // and leaving it waiting strands the chats it was trying to bring back.
            DiagnosticLog.Log($"copilot:list failed for sm={sessionManagerId}: {ex.Message}");
            _sender.Send("copilot:sessions", new { sessionManagerId, sessions = Array.Empty<object>() });
        }
    }

    /// <summary>
    /// Reattaches to a Copilot session that outlived the GUI. The daemon emits
    /// <c>copilot.created</c> with this correlation id before replaying anything, so the chat
    /// binds and then receives its own history through the ordinary event path — no
    /// restore-specific rendering, mirroring <c>acp:attach</c>.
    /// </summary>
    private async Task HandleCopilotAttachAsync(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;
        if (string.IsNullOrEmpty(sessionId)) return;

        var correlationId = payload.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null;
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;

        var remote = ResolveRemoteContext(sessionManagerId);
        if (remote is null)
        {
            // Only bridge-owned sessions survive a reload; a session with no bridge has nothing
            // to attach to. The frontend drops the desktop linkage on this error so the record
            // does not come back every restart.
            _sender.Send("copilot:error", new
            {
                sessionId,
                error = "Could not reattach to the Copilot session: no session bridge is available"
            });
            return;
        }

        try
        {
            EnsureCopilotForwarding(remote);
            _remoteSessions[sessionId] = remote;
            await remote.AttachCopilotSessionAsync(sessionId, correlationId);
        }
        catch (Exception ex)
        {
            _remoteSessions.TryRemove(sessionId, out _);
            _sender.Send("copilot:error", new
            {
                sessionId,
                error = $"Could not reattach to the Copilot session: {ex.Message}"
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

        var sessionId = Guid.NewGuid().ToString();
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

                await remote.CreateCopilotSessionAsync(sessionId, correlationId, model, systemContext, initialPrompt);
            }
            catch (Exception ex)
            {
                _remoteSessions.TryRemove(sessionId, out _);
                // Surface a typed failure so the frontend can offer "Run locally instead?".
                _sender.Send("copilot:bridgeFailed", new { correlationId, provider = "copilot", reason = ex.Message });
            }
            return;
        }

        // Local channel: in-GUI Copilot SDK.
        if (correlationId != null)
            _correlationIds[sessionId] = correlationId;

        try
        {
            await _copilotService.CreateSessionAsync(
                initialPrompt, await GetLocalSystemContextAsync(sessionManagerId), model, sessionId);
        }
        catch (Exception ex)
        {
            _correlationIds.TryRemove(sessionId, out _);
            _sender.SendError($"Failed to create Copilot session: {ex.Message}");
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
                initialPrompt, await GetLocalSystemContextAsync(sessionManagerId), model, sessionId);
        }
        catch (Exception ex)
        {
            _correlationIds.TryRemove(sessionId, out _);
            _sender.SendError($"Failed to create local Copilot session: {ex.Message}");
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

        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (!CopilotNotificationMap.TryGetValue(e.Method, out var frontendType))
                return;
            if (e.Params is not { } p)
                return;
            try { _sender.Send(frontendType, JsonSerializer.Deserialize<object>(p.GetRawText())!); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to forward {e.Method}: {ex.Message}"); }
        };

        if (_wiredContexts.TryAdd(ctx, handler))
        {
            _tracker.Track(
                () => ctx.SubscribeNotifications(handler),
                () => ctx.UnsubscribeNotifications(handler));
        }
    }

    private async Task HandleCopilotInputAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var content = payload.GetProperty("content").GetString() ?? "";

        try
        {
            if (_remoteSessions.TryGetValue(sessionId, out var ctx))
                await ctx.SendCopilotMessageAsync(sessionId, content);
            else
                await _copilotService.SendMessageAsync(sessionId, content);
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to send to Copilot session {sessionId}: {ex.Message}");
        }
    }

    private async Task HandleCopilotCloseAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        try
        {
            if (_remoteSessions.TryRemove(sessionId, out var ctx))
                await ctx.KillCopilotSessionAsync(sessionId);
            else
                await _copilotService.CloseSessionAsync(sessionId);
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to close Copilot session {sessionId}: {ex.Message}");
        }
    }

    private async Task HandleCopilotAbortAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        try
        {
            if (_remoteSessions.TryGetValue(sessionId, out var ctx))
                await ctx.AbortCopilotSessionAsync(sessionId);
            else
                await _copilotService.AbortAsync(sessionId);
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to abort Copilot session {sessionId}: {ex.Message}");
        }
    }

    private async Task HandleCopilotListModelsAsync()
    {
        try
        {
            var models = await _copilotService.ListModelsAsync();
            _sender.Send("copilot:models", new
            {
                models = models.Select(m => new { id = m.Id, name = m.Name ?? m.Id }).ToArray()
            });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to list Copilot models: {ex.Message}");
        }
    }

    private async Task HandleCopilotAuthStatusAsync()
    {
        try
        {
            var authStatus = await _copilotService.GetAuthStatusAsync();
            _sender.Send("copilot:authStatus", new
            {
                status = authStatus.StatusMessage ?? "unknown",
                isAuthenticated = authStatus.IsAuthenticated
            });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to get Copilot auth status: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _tracker.Dispose();
    }
}
