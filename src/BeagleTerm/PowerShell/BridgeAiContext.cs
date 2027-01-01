using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.App;

namespace BeagleTerm.PowerShell;

/// <summary>
/// A bridge session's <see cref="ISessionAgents"/>: ACP sessions on the session's
/// host, each operation one JSON-RPC call through the session's bridge accessor. Reached as
/// <see cref="BridgeSessionContext.Agents"/>.
/// </summary>
internal sealed class BridgeAiContext : ISessionAgents
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getBridge;
    private readonly Func<string?> _sessionManagerId;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getHostBridge;

    /// <param name="sessionManagerId">
    /// The session's manager id on its host, named in <c>acp.create</c> so the agent's terminals (ACP
    /// client terminals) run under it — and so the chat's terminal blocks can attach through it.
    /// </param>
    /// <param name="getHostBridge">
    /// The bridge for what starts an agent in a folder of the session's host. The rest addresses an agent that already
    /// runs, by id, and must keep working wherever that is.
    /// </param>
    public BridgeAiContext(Func<CancellationToken, Task<ISessionBridge>> getBridge, Func<string?>? sessionManagerId = null,
        Func<CancellationToken, Task<ISessionBridge>>? getHostBridge = null)
    {
        _getHostBridge = getHostBridge ?? getBridge;
        _getBridge = getBridge;
        _sessionManagerId = sessionManagerId ?? (() => null);
    }

    public async Task CreateAcpSessionAsync(
        string sessionId, string? correlationId, string? command, string? cwd, string? initialPrompt,
        CancellationToken ct = default, string? resumeAgentSessionId = null, string? adoptQueueOf = null, bool? autoContinue = null,
        string? permission = null, string? defaultPermission = null, bool remoteWindow = false, bool openedByCaller = false,
        JsonElement? mcp = null, string? model = null, string? effort = null, bool notIfOpen = false)
    {
        var bridge = await _getHostBridge(ct);
        // Only a window's backend builds this context, and it says which window it is: the daemon lets a window — the
        // user, here or on a paired device — and never a terminal's client start a chat at Allow all (AcpPermissionAuthority).
        var response = await bridge.SendRequestAsync("acp.create", WindowDeclaration.For(remoteWindow).Into(new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId,
            ["correlationId"] = correlationId,
            ["command"] = command,
            ["cwd"] = cwd,
            ["initialPrompt"] = initialPrompt,
            ["resumeAgentSessionId"] = resumeAgentSessionId,
            ["notIfOpen"] = notIfOpen,
            ["adoptQueueOf"] = adoptQueueOf,
            ["autoContinue"] = autoContinue,
            ["permission"] = permission,
            ["defaultPermission"] = defaultPermission,
            ["openedByCaller"] = openedByCaller,
            ["sessionManagerId"] = _sessionManagerId(),
            ["mcp"] = mcp,
            ["model"] = model,
            ["effort"] = effort,
        }), ct);

        // The daemon's error text is already allowlisted (RpcErrorScrub, or an
        // AcpUserFacingException composed there), so it is carried as user-facing rather than
        // re-wrapped in a type the GUI's sanitizer would replace with a generic sentence — which
        // is how "run `opencode auth login`" became "The request failed on the backend".
        if (response.IsError)
            throw Refused("acp.create", response.Error!);
    }

    /// <summary>
    /// Every ACP session the host currently holds. The list half of the tmux contract: after a
    /// reload or a reconnect the GUI has forgotten what it started, and the host has not.
    /// </summary>
    public async Task<JsonElement?> ListAcpSessionsAsync(CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.list", new { }, ct);

        if (response.IsError)
            throw Refused("acp.list", response.Error!);

        return response.Result;
    }

    /// <summary>The host's answer to what bare <c>/acp</c> offers in <paramref name="cwd"/>'s project (D10).</summary>
    public async Task<JsonElement?> ListAcpAgentsAsync(string? cwd, CancellationToken ct = default)
    {
        var bridge = await _getHostBridge(ct);
        var response = await bridge.SendRequestAsync("acp.agents", new { cwd }, ct);

        if (response.IsError)
            throw Refused("acp.agents", response.Error!);

        return response.Result;
    }

    /// <summary>
    /// Reclaims a surviving ACP session. The host answers, then streams the notifications the
    /// session produced while detached — beginning with a fresh <c>acp.created</c> bound to
    /// <paramref name="correlationId"/>, so the caller binds before the backlog arrives. Only the
    /// newest page of the chat is streamed; <c>acp.attached</c> says where the rest is (<c>chat:history</c>).
    /// </summary>
    public async Task AttachAcpSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.attach", new { sessionId, correlationId, takeover, page = true }, ct);

        if (response.IsError)
        {
            if (BeagleTerm.Acp.AgentSessionHeldException.HolderFrom(response.Error!.Data) is { } holder)
                throw new BeagleTerm.Acp.AgentSessionHeldException(holder);
            if (response.Error!.Code == BeagleTerm.Terminal.JsonRpcProtocol.SessionGone)
                throw new BeagleTerm.Acp.AgentSessionGoneException(response.Error.Message);
            throw Refused("acp.attach", response.Error!);
        }
    }

    public async Task SendAcpMessageAsync(string sessionId, string content, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.input", new { sessionId, content }, ct);

        if (response.IsError)
            throw Refused("acp.input", response.Error!);
    }

    public async Task CloseAcpSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.close", new { sessionId }, ct);
        if (response.IsError)
            throw Refused("acp.close", response.Error!);
    }

    public async Task KillAcpTerminalAsync(string sessionId, string terminalId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.terminalKill", new { sessionId, terminalId }, ct);
        if (response.IsError)
            throw Refused("acp.terminalKill", response.Error!);
    }

    public async Task AbortAcpSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.abort", new { sessionId }, ct);
        if (response.IsError)
            throw Refused("acp.abort", response.Error!);
    }

    public async Task RespondAcpPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled, CancellationToken ct = default,
        BeagleTerm.Acp.AcpQuestionAnswer? answer = null)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.permissionResponse", new
        {
            sessionId,
            requestId,
            optionId,
            cancelled,
            // An agent question's answer (elicitation): {action, content}. Absent for a permission.
            answer = answer is null ? null : new { action = answer.Action, content = answer.Content }
        }, ct);
        // A refusal (foreign owner) or "nothing to answer" (stale request id) must reach the
        // chat, which has already dismissed its dialog on the assumption the click landed.
        if (response.IsError)
            throw Refused("acp.permissionResponse", response.Error!);
    }

    public async Task<JsonElement?> PlaceAcpAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.place", new { sessionId }, ct);
        if (response.IsError)
            throw Refused("acp.place", response.Error!);
        return response.Result;
    }

    public async Task<JsonElement?> ListAcpConversationsAsync(string sessionId, string? query, string? cursor, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.conversations", new { sessionId, query, cursor }, ct);
        if (response.IsError)
            throw response.Error!.Code == BeagleTerm.Terminal.JsonRpcProtocol.MethodNotFound
                ? new BeagleTerm.Acp.AcpUserFacingException("This host's session server is too old for this. Update it from its menu.")
                : Refused("acp.conversations", response.Error!);
        return response.Result;
    }

    public async Task SetAcpConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.setConfigOption", new
        {
            sessionId,
            optionId,
            value
        }, ct);

        if (response.IsError)
            throw Refused("acp.setConfigOption", response.Error!);
    }

    public async Task<JsonElement?> AcpQueueAsync(
        string sessionId, string op, string? text, string? itemId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.queue", new { sessionId, op, text, itemId }, ct);
        // The daemon's refusals are composed for the user ("That prompt is no longer in the queue").
        if (response.IsError)
            throw Refused("acp.queue", response.Error!);
        return response.Result;
    }

    /// <summary>The daemon's refusal, in its own words for the user. Those can quote a launch command, so a log gets the method and the code.</summary>
    private static BeagleTerm.Acp.AcpUserFacingException Refused(string method, BeagleTerm.Terminal.JsonRpcError error) =>
        new(error.Message, logMessage: $"the session server refused {method} (error {error.Code}; its log has the reason)");
}
