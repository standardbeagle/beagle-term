using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.App;
using BeagleTerm.Utilities;

// Namespace matches the Core ACP types deliberately. A `BeagleTerm.App.Acp` namespace would
// SHADOW `BeagleTerm.Acp` for every file under `BeagleTerm.App`, so `AcpService` there would
// silently stop resolving — which is exactly what it did.
namespace BeagleTerm.Acp;

/// <summary>
/// <see cref="IAcpChannel"/> for an agent running in a SESSION SERVER, driven through the session
/// bridge (<c>acp.*</c> RPC → <c>AcpRpcHandler</c> → a <see cref="LocalAcpChannel"/> there).
/// <para>
/// "Remote" here means across the bridge, not across the network: a LOCAL session goes down this
/// same path over <c>LocalSessionBridge</c>. That is the point. The agent deliberately runs in
/// the session server rather than being driven pipe-by-pipe from the GUI, which is what keeps the
/// tmux model (<c>.claude/rules/tmux-architecture.md</c>): the session outlives the GUI, survives
/// a VPN drop and a page reload, and its tool calls touch that host's filesystem. A pipe-level
/// remoting of stdio would put the agent's lifetime back in the GUI and undo that — which is
/// exactly what local sessions used to get, and why a local <c>/acp</c> died on reload while an
/// identical WSL one lived.
/// </para>
/// <para>
/// So the split is: the protocol lives in <see cref="AcpService"/> on whichever host runs the
/// agent, and the channel is the thin thing that differs. Callers above see one interface.
/// </para>
/// </summary>
internal sealed class RemoteAcpChannel : IAcpChannel, IDisposable
{
    /// <summary>Remote <c>acp.*</c> notification → frontend <c>acp:*</c> message type.</summary>
    private static readonly IReadOnlyDictionary<string, string> NotificationMap =
        new Dictionary<string, string>
        {
            ["acp.created"] = "acp:created",
            ["acp.delta"] = "acp:delta",
            ["acp.reasoning"] = "acp:reasoning",
            ["acp.idle"] = "acp:idle",
            // B11: a turn began. Carries the daemon's turn state, like acp.idle.
            ["acp.turnBegan"] = "acp:turnBegan",
            ["acp.error"] = "acp:error",
            ["acp.exited"] = "acp:exited",
            ["acp.toolStart"] = "acp:toolStart",
            ["acp.toolComplete"] = "acp:toolComplete",
            ["acp.permissionRequest"] = "acp:permissionRequest",
            // A permission request the host approved at the chat's level, and a change of that level.
            ["acp.permissionAutoApproved"] = "acp:permissionAutoApproved",
            ["acp.permissionLevel"] = "acp:permissionLevel",
            ["acp.configOptions"] = "acp:configOptions",
            // D9: the agent is signed out, and what to run (AcpSignIn).
            ["acp.signedOut"] = "acp:signedOut",
            ["acp.update"] = "acp:update",
            ["acp.attached"] = "acp:attached",
            // The prompt queue changed (design §6.1): the whole queue, and the item just sent, if one was.
            ["acp.queue"] = "acp:queue",
            // The running or settled turn's work fold, reduced by the daemon (design §4.6).
            ["acp.turnFold"] = "acp:turnFold",
            ["acp.callResult"] = "acp:callResult",
            // Where the agent works changed (a turn's end, a git state that moved): §6.3.
            ["acp.placeChanged"] = "acp:placeChanged",
            // Another client named this bridge in a takeover and the host handed it the chat.
            ["acp.displaced"] = "acp:displaced",
            // One of the agent's terminals started or ended (ACP client terminals: AcpTerminalHost).
            ["acp.terminal"] = "acp:terminal",
            // Another window (the paired phone) sent a prompt, or answered the question this chat shows (AcpRpcHandler.Watch).
            ["acp.prompted"] = "acp:prompted",
            ["acp.permissionResolved"] = "acp:permissionResolved",
            // The agent waits for the user's answer on a card, or no longer does (AcpRpcHandler.Waits).
            ["acp.waitingOn"] = "acp:waitingOn",
            // Something the agent said is missing from the chat here.
            ["acp.gap"] = "acp:gap",
        };

    private readonly BridgeSessionContext _context;
    private readonly EventSubscriptionTracker _tracker = new();
    private int _disposed;

    public event Action<AcpChannelEvent>? Event;

    public RemoteAcpChannel(BridgeSessionContext context)
    {
        _context = context;

        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (!NotificationMap.TryGetValue(e.Method, out var frontendType)) return;
            if (e.Params is not { } p) return;

            try
            {
                var payload = JsonSerializer.Deserialize<object>(p.GetRawText());
                var sessionId = p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String
                        ? sid.GetString()
                        : null;
                if (payload is not null)
                    Event?.Invoke(new AcpChannelEvent(frontendType, payload, sessionId));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"RemoteAcpChannel: failed to forward {e.Method}: {ex.Message}");
            }
        };

        _tracker.Track(
            () => _context.SubscribeNotifications(handler),
            () => _context.UnsubscribeNotifications(handler));
    }

    public async Task CreateSessionAsync(AcpCreateRequest request, CancellationToken ct = default)
    {
        // Resolved against the REMOTE session this channel is bound to — the GUI's own cwd is
        // meaningless on that host. A derived scope names a path the caller already knows to be
        // remote; otherwise the session's own directory is the answer.
        // One resolution, no fallback chain — the same contract LocalAcpChannel enforces. An
        // unresolved cwd used to travel to the daemon as null, and the daemon then started the
        // agent in whatever directory it had inherited; for a WSL-launched daemon that is a
        // Windows-mapped path like /mnt/c/Windows. The two channels must fail the same way, or
        // the remote one quietly becomes the lenient path.
        var cwd = request.Scope.Derivation?.Cwd;
        if (string.IsNullOrEmpty(cwd))
            cwd = await SessionCwd.ResolveAsync(_context, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(cwd))
        {
            throw new InvalidOperationException(
                $"Cannot start an ACP agent: session '{request.Scope.SessionId}' has no resolvable working directory.");
        }

        await _context.Agents.CreateAcpSessionAsync(
            request.SessionId, request.CorrelationId, request.Command, cwd, request.InitialPrompt, ct,
            request.ResumeAgentSessionId, request.AdoptQueueOf, request.AutoContinue, request.Permission, request.DefaultPermission,
            request.RemoteWindow, request.OpenedByCaller, request.Mcp, request.Model, request.Effort, request.NotIfOpen)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// What bare <c>/acp</c> offers in the session's project, as the session's host decides it (D10). The cwd is
    /// resolved the way a create resolves it; one that cannot be resolved asks without a project, and the host answers
    /// with no last agent rather than failing the picker.
    /// </summary>
    public async Task<AcpAgentMenu> ListAgentsAsync(SessionScope scope, CancellationToken ct = default)
    {
        var cwd = scope.Derivation?.Cwd;
        if (string.IsNullOrEmpty(cwd))
            cwd = await SessionCwd.ResolveAsync(_context, ct).ConfigureAwait(false);
        var result = await _context.Agents.ListAcpAgentsAsync(cwd, ct).ConfigureAwait(false);
        return ParseAgentMenu(result);
    }

    /// <summary>Reads an <c>acp.agents</c> result defensively: a missing field is "none", never a throw.</summary>
    internal static AcpAgentMenu ParseAgentMenu(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } r) return new AcpAgentMenu([], null, null, false);
        static string? Str(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var agents = new List<AcpAgentMenuItem>();
        if (r.TryGetProperty("agents", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object || Str(a, "id") is not { Length: > 0 } id) continue;
                agents.Add(new AcpAgentMenuItem(id, Str(a, "displayName") ?? id, Str(a, "installHint")));
            }
        }
        return new AcpAgentMenu(agents, Str(r, "lastAgentId"), Str(r, "preselect"),
            r.TryGetProperty("useEnvCommand", out var env) && env.ValueKind == JsonValueKind.True);
    }

    /// <summary>
    /// The sessions the host is holding for us. Deliberately asks the host rather than trusting
    /// anything the GUI remembers: the GUI's memory is the thing a reload destroys, and a session
    /// it recorded may since have exited.
    /// </summary>
    public async Task<AcpSessionListing> ListSessionsAsync(CancellationToken ct = default)
    {
        var result = await _context.Agents.ListAcpSessionsAsync(ct).ConfigureAwait(false);
        // Read defensively: a daemon older than the field simply omits it, and unknown is a valid
        // answer that callers must not mistake for a mismatch.
        var daemonInstanceId = result is { } r
            && r.ValueKind == JsonValueKind.Object
            && r.TryGetProperty("daemonInstanceId", out var idEl)
            && idEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(idEl.GetString())
                ? idEl.GetString()
                : null;

        if (result is not { } payload
            || !payload.TryGetProperty("sessions", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return new AcpSessionListing([], daemonInstanceId);
        }

        var sessions = new List<AcpSessionSummary>();
        foreach (var el in arr.EnumerateArray())
        {
            var id = el.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;
            if (string.IsNullOrEmpty(id)) continue;

            sessions.Add(new AcpSessionSummary(
                id,
                el.TryGetProperty("command", out var cmd) ? cmd.GetString() : null,
                el.TryGetProperty("cwd", out var cwd) ? cwd.GetString() : null,
                Attached: el.TryGetProperty("attached", out var att) && att.ValueKind == JsonValueKind.True,
                Exited: el.TryGetProperty("exited", out var ex) && ex.ValueKind == JsonValueKind.True,
                Recovered: el.TryGetProperty("recovered", out var rec) && rec.ValueKind == JsonValueKind.True,
                AgentSessionId: el.TryGetProperty("agentSessionId", out var asid) && asid.ValueKind == JsonValueKind.String
                    ? asid.GetString() : null,
                TurnState: el.TryGetProperty("turnState", out var ts) && ts.ValueKind == JsonValueKind.Object
                    ? ts.Clone() : null,
                TranscriptKept: el.TryGetProperty("transcriptKept", out var kept) && kept.ValueKind == JsonValueKind.True));
        }
        return new AcpSessionListing(sessions, daemonInstanceId);
    }

    public Task AttachSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
        => _context.Agents.AttachAcpSessionAsync(sessionId, correlationId, ct, takeover);

    public Task SendMessageAsync(string sessionId, string content, CancellationToken ct = default)
        => _context.Agents.SendAcpMessageAsync(sessionId, content, ct);

    public Task CloseSessionAsync(string sessionId, CancellationToken ct = default)
        => _context.Agents.CloseAcpSessionAsync(sessionId, ct);

    public Task AbortAsync(string sessionId, CancellationToken ct = default)
        => _context.Agents.AbortAcpSessionAsync(sessionId, ct);

    public Task KillTerminalAsync(string sessionId, string terminalId, CancellationToken ct = default)
        => _context.Agents.KillAcpTerminalAsync(sessionId, terminalId, ct);

    public Task RespondPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled,
        CancellationToken ct = default, AcpQuestionAnswer? answer = null)
        => _context.Agents.RespondAcpPermissionAsync(sessionId, requestId, optionId, cancelled, ct, answer);

    public Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
        => _context.Agents.SetAcpConfigOptionAsync(sessionId, optionId, value, ct);

    public Task<JsonElement?> QueueAsync(
        string sessionId, string op, string? text, string? itemId, CancellationToken ct = default)
        => _context.Agents.AcpQueueAsync(sessionId, op, text, itemId, ct);

    /// <summary>The place the host reads now; the <c>place</c> field of its <c>acp.place</c> answer.</summary>
    public async Task<JsonElement?> PlaceAsync(string sessionId, CancellationToken ct = default)
    {
        var result = await _context.Agents.PlaceAcpAsync(sessionId, ct).ConfigureAwait(false);
        return result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("place", out var place)
            && place.ValueKind == JsonValueKind.Object
            ? place.Clone()
            : null;
    }

    public Task<JsonElement?> ListConversationsAsync(string sessionId, string? query, string? cursor, CancellationToken ct = default)
        => _context.Agents.ListAcpConversationsAsync(sessionId, query, cursor, ct);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
    }
}
