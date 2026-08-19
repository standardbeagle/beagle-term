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
/// A session's channel is chosen ONCE — at <c>acp:create</c>, or at <c>acp:attach</c> for one
/// that outlived the GUI — and recorded in <see cref="_sessionChannels"/>. Every operation after
/// that is a straight call on that channel. The previous shape re-decided it inside each method,
/// which is the <c>IsRemote</c> branching <c>.claude/rules/session-bridge-first.md</c> bans —
/// and it had already cost real behaviour: each new capability had to be threaded through two
/// paths, so remote sessions quietly lacked what local ones had.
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
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly AcpService _acpService;
    private readonly SessionContextManager _contextManager;

    /// <summary>The channel that owns each live session, chosen at create time.</summary>
    private readonly ConcurrentDictionary<string, IAcpChannel> _sessionChannels = new();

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
        MessageSender sender, SessionManager sessionManager, AcpService acpService,
        SessionContextManager contextManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _acpService = acpService;
        _contextManager = contextManager;

        _localChannel = new Lazy<IAcpChannel>(() =>
        {
            // Resolved per REQUEST from the scope's own session — never once from a global
            // default. SessionCwd is the only resolver; if it cannot answer, the channel fails
            // the request instead of starting the agent somewhere arbitrary.
            var channel = new LocalAcpChannel(
                _acpService, (scope, ct) => SessionCwd.ResolveAsync(_contextManager, scope, ct));
            _tracker.Track(() => channel.Event += ForwardEvent,
                           () => channel.Event -= ForwardEvent);
            return channel;
        });
    }

    /// <summary>
    /// Channel events are already frontend-shaped; forward without inspection.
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
    private void ForwardEvent(AcpChannelEvent e)
    {
        // Deltas and reasoning are per-token and logged by name only; everything else carries its
        // payload. The type alone was not enough: "acp:update" 43 times says nothing about whether
        // a tool completed, a plan advanced or the agent went quiet, and answering that meant
        // going to the remote host to inspect the agent process instead of reading the log.
        DiagnosticLog.Log(e.Type is "acp:delta" or "acp:reasoning"
            ? $"[acp] {e.Type}"
            : $"[acp] {e.Type} {Truncate(System.Text.Json.JsonSerializer.Serialize(e.Payload), 400)}");

        try { _sender.Send(e.Type, e.Payload); }
        catch (Exception ex) { DiagnosticLog.Log($"Failed to send {e.Type}: {ex.Message}"); }
    }

    /// <summary>Caps a logged payload so one large tool result cannot flood the log.</summary>
    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("acp:create", HandleCreateAsync);
        register("acp:input", HandleInputAsync);
        register("acp:close", HandleCloseAsync);
        register("acp:abort", HandleAbortAsync);
        register("acp:permissionResponse", HandlePermissionResponseAsync);
        register("acp:setConfigOption", HandleSetConfigOptionAsync);
        register("acp:list", HandleListAsync);
        register("acp:attach", HandleAttachAsync);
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
    /// </summary>
    private IAcpChannel ResolveChannel(string? sessionManagerId)
    {
        if (!string.IsNullOrEmpty(sessionManagerId)
            && _contextManager.TryGetContext(sessionManagerId) is BridgeSessionContext ctx)
        {
            return _remoteChannels.GetOrAdd(ctx, c =>
            {
                var channel = new RemoteAcpChannel(c);
                _tracker.Track(() => channel.Event += ForwardEvent,
                               () => channel.Event -= ForwardEvent);
                return channel;
            });
        }

        return _localChannel.Value;
    }

    private async Task HandleCreateAsync(JsonElement payload)
    {
        var sessionId = Guid.NewGuid().ToString();
        var correlationId = payload.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null;
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;

        // The agent belongs to the session the command was typed in. An explicit cwd is not a
        // parameter alongside it — it derives a side session from it, so both cases resolve
        // down one path. See SessionScope.
        var scope = SessionScope.For(sessionManagerId ?? string.Empty);
        if (payload.TryGetProperty("cwd", out var cw) && cw.GetString() is { Length: > 0 } explicitCwd)
            scope = scope.DeriveAt(explicitCwd);

        var request = new AcpCreateRequest
        {
            SessionId = sessionId,
            CorrelationId = correlationId,
            Command = payload.TryGetProperty("command", out var c) ? c.GetString() : null,
            InitialPrompt = payload.TryGetProperty("initialPrompt", out var p) ? p.GetString() : null,
            Scope = scope,
        };

        var channel = ResolveChannel(sessionManagerId);
        _sessionChannels[sessionId] = channel;

        try
        {
            await channel.CreateSessionAsync(request);
        }
        catch (Exception ex)
        {
            _sessionChannels.TryRemove(sessionId, out _);
            _sender.Send("acp:error", new
            {
                sessionId,
                correlationId,
                error = $"Failed to start ACP agent: {ex.Message}"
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
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;
        var channel = ResolveChannel(sessionManagerId);

        try
        {
            var sessions = await channel.ListSessionsAsync();
            _sender.Send("acp:sessions", new
            {
                sessionManagerId,
                sessions = sessions.Select(x => new
                {
                    sessionId = x.SessionId,
                    command = x.Command,
                    cwd = x.Cwd,
                    attached = x.Attached,
                    exited = x.Exited,
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            // An empty list, not a missing reply: the caller is a restore path waiting on this,
            // and leaving it waiting strands the chats it was trying to bring back.
            DiagnosticLog.Log($"acp:list failed for sm={sessionManagerId}: {ex.Message}");
            _sender.Send("acp:sessions", new { sessionManagerId, sessions = Array.Empty<object>() });
        }
    }

    /// <summary>
    /// Reattaches to a session that outlived the GUI. The channel emits <c>acp:created</c> with
    /// this correlation id before replaying anything, so the chat binds and then receives its own
    /// history through the ordinary event path — no separate restore rendering.
    /// </summary>
    private async Task HandleAttachAsync(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;
        if (string.IsNullOrEmpty(sessionId)) return;

        var correlationId = payload.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null;
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;

        var channel = ResolveChannel(sessionManagerId);
        _sessionChannels[sessionId] = channel;

        try
        {
            await channel.AttachSessionAsync(sessionId, correlationId);
        }
        catch (Exception ex)
        {
            _sessionChannels.TryRemove(sessionId, out _);
            _sender.Send("acp:error", new
            {
                sessionId,
                correlationId,
                error = $"Could not reattach to the agent session: {ex.Message}"
            });
        }
    }

    /// <summary>
    /// Resolves the channel that owns a live session. Returns null once the session is gone,
    /// which is normal for a late message after close and not worth reporting.
    /// </summary>
    private IAcpChannel? ChannelFor(string sessionId)
        => _sessionChannels.TryGetValue(sessionId, out var channel) ? channel : null;

    private async Task HandleInputAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var content = payload.GetProperty("content").GetString() ?? "";

        if (ChannelFor(sessionId) is not { } channel) return;

        try { await channel.SendMessageAsync(sessionId, content); }
        catch (Exception ex) { _sender.SendError($"Failed to send to ACP session {sessionId}: {ex.Message}"); }
    }

    private async Task HandleCloseAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        if (!_sessionChannels.TryRemove(sessionId, out var channel)) return;

        try { await channel.CloseSessionAsync(sessionId); }
        catch (Exception ex) { DiagnosticLog.Log($"acp:close failed for {sessionId}: {ex.Message}"); }
    }

    private async Task HandleAbortAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        if (ChannelFor(sessionId) is not { } channel) return;

        try { await channel.AbortAsync(sessionId); }
        catch (Exception ex) { DiagnosticLog.Log($"acp:abort failed for {sessionId}: {ex.Message}"); }
    }

    private async Task HandlePermissionResponseAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var requestId = payload.GetProperty("requestId").GetString()!;
        var optionId = payload.TryGetProperty("optionId", out var o) ? o.GetString() : null;
        var cancelled = payload.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True;

        if (ChannelFor(sessionId) is not { } channel) return;

        try { await channel.RespondPermissionAsync(sessionId, requestId, optionId, cancelled); }
        catch (Exception ex) { DiagnosticLog.Log($"acp:permissionResponse failed for {sessionId}: {ex.Message}"); }
    }

    private async Task HandleSetConfigOptionAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var optionId = payload.GetProperty("optionId").GetString()!;
        var value = payload.GetProperty("value").GetString() ?? "";

        if (ChannelFor(sessionId) is not { } channel) return;

        try
        {
            await channel.SetConfigOptionAsync(sessionId, optionId, value);
        }
        catch (Exception ex)
        {
            // Surfaced, not swallowed: a silently ignored model switch looks like the agent
            // obeying and then answering as the wrong model.
            _sender.Send("acp:error", new
            {
                sessionId,
                error = $"Failed to set {optionId}: {ex.Message}"
            });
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

        _sessionChannels.Clear();
    }
}
