using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// AI and Copilot session operations delegated from <see cref="BridgeSessionContext"/>.
/// Handles create/send/close for Claude AI CLI sessions and Copilot SDK sessions
/// via JSON-RPC calls through a shared bridge accessor.
/// </summary>
internal sealed class BridgeAiContext
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getBridge;

    public BridgeAiContext(Func<CancellationToken, Task<ISessionBridge>> getBridge)
    {
        _getBridge = getBridge;
    }

    public async Task<int> CreateAiSessionAsync(
        string sessionId, string command, string[] args, string? cwd,
        CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("ai.create", new
        {
            sessionId,
            command,
            args,
            cwd
        }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote ai.create failed: {response.Error!.Message} (code {response.Error.Code})");

        var pid = 0;
        if (response.Result is { } result && result.TryGetProperty("pid", out var pidEl)
            && pidEl.ValueKind == JsonValueKind.Number)
        {
            pid = pidEl.GetInt32();
        }

        return pid;
    }

    public async Task SendAiInputAsync(string sessionId, string text, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("ai.input", new
        {
            sessionId,
            text
        }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote ai.input failed: {response.Error!.Message} (code {response.Error.Code})");
    }

    public async Task<bool> CloseAiSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("ai.close", new
        {
            sessionId
        }, ct);

        if (response.IsError)
            return false;

        if (response.Result is { } result && result.TryGetProperty("closed", out var closedEl))
            return closedEl.ValueKind == JsonValueKind.True;

        return true;
    }

    public async Task<string> CreateCopilotSessionAsync(
        string sessionId, string? correlationId, string? model, string? systemPrompt,
        string? initialPrompt, CancellationToken ct = default, string? resumeSessionId = null,
        bool ephemeral = false, string permissionMode = "ask")
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.create", new
        {
            sessionId,
            correlationId,
            model,
            systemPrompt,
            initialPrompt,
            resumeSessionId,
            // A one-shot (/ai): the daemon ends it, rather than detaching it, when this client goes.
            ephemeral,
            // "ask" (tool permissions go to the user) unless the user explicitly chose "approveAll".
            permissionMode
        }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.create failed: {response.Error!.Message} (code {response.Error.Code})");

        if (response.Result is { } result && result.TryGetProperty("sessionId", out var sidEl))
            return sidEl.GetString() ?? sessionId;

        return sessionId;
    }

    public async Task SendCopilotMessageAsync(string sessionId, string content, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.send", new
        {
            sessionId,
            content
        }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.send failed: {response.Error!.Message} (code {response.Error.Code})");
    }

    public async Task AbortCopilotSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.abort", new { sessionId }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.abort failed: {response.Error!.Message} (code {response.Error.Code})");
    }

    public async Task KillCopilotSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.kill", new { sessionId }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.kill failed: {response.Error!.Message} (code {response.Error.Code})");
    }

    /// <summary>
    /// Answers one pending tool permission request (<c>decision</c>: approve / deny / cancel).
    /// The daemon's refusal — a foreign owner, or a request no longer waiting — is allowlisted
    /// there and carried as user-facing, so the chat can say why its click decided nothing.
    /// </summary>
    public async Task RespondCopilotPermissionAsync(
        string sessionId, string requestId, string decision, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.permissionResponse", new
        {
            sessionId,
            requestId,
            decision
        }, ct);
        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
    }

    /// <summary>
    /// Every Copilot session the host currently holds. The list half of the tmux contract:
    /// after a reload the GUI has forgotten what it started, and the host has not.
    /// </summary>
    public async Task<JsonElement?> ListCopilotSessionsAsync(CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.list", new { }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.list failed: {response.Error!.Message} (code {response.Error.Code})");

        return response.Result;
    }

    /// <summary>
    /// Reclaims a surviving Copilot session. The host answers, then streams the notifications
    /// the session produced while detached — beginning with a fresh <c>copilot.created</c> bound
    /// to <paramref name="correlationId"/>, so the caller binds before the backlog arrives.
    /// </summary>
    public async Task AttachCopilotSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.attach", new { sessionId, correlationId, takeover }, ct);

        if (response.IsError)
        {
            if (BeagleTerm.Acp.AgentSessionHeldException.HolderFrom(response.Error!.Data) is { } holder)
                throw new BeagleTerm.Acp.AgentSessionHeldException(holder);
            if (response.Error!.Code == BeagleTerm.Terminal.JsonRpcProtocol.SessionGone)
                throw new BeagleTerm.Acp.AgentSessionGoneException(response.Error.Message);
            throw new InvalidOperationException(
                $"Remote copilot.attach failed: {response.Error.Message} (code {response.Error.Code})");
        }
    }

    public async Task<JsonElement?> ListCopilotModelsAsync(CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.listModels", new { }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.listModels failed: {response.Error!.Message} (code {response.Error.Code})");

        return response.Result;
    }

    public async Task<JsonElement?> GetCopilotAuthStatusAsync(CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("copilot.authStatus", new { }, ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"Remote copilot.authStatus failed: {response.Error!.Message} (code {response.Error.Code})");

        return response.Result;
    }

    // --- ACP (Agent Client Protocol) session operations ---

    public async Task CreateAcpSessionAsync(
        string sessionId, string? correlationId, string? command, string? cwd, string? initialPrompt,
        CancellationToken ct = default, string? resumeAgentSessionId = null)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.create", new
        {
            sessionId,
            correlationId,
            command,
            cwd,
            initialPrompt,
            resumeAgentSessionId
        }, ct);

        // The daemon's error text is already allowlisted (RpcErrorScrub, or an
        // AcpUserFacingException composed there), so it is carried as user-facing rather than
        // re-wrapped in a type the GUI's sanitizer would replace with a generic sentence — which
        // is how "run `opencode auth login`" became "The request failed on the backend".
        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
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
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);

        return response.Result;
    }

    /// <summary>
    /// Reclaims a surviving ACP session. The host answers, then streams the notifications the
    /// session produced while detached — beginning with a fresh <c>acp.created</c> bound to
    /// <paramref name="correlationId"/>, so the caller binds before the backlog arrives.
    /// </summary>
    public async Task AttachAcpSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.attach", new { sessionId, correlationId, takeover }, ct);

        if (response.IsError)
        {
            if (BeagleTerm.Acp.AgentSessionHeldException.HolderFrom(response.Error!.Data) is { } holder)
                throw new BeagleTerm.Acp.AgentSessionHeldException(holder);
            if (response.Error!.Code == BeagleTerm.Terminal.JsonRpcProtocol.SessionGone)
                throw new BeagleTerm.Acp.AgentSessionGoneException(response.Error.Message);
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error.Message);
        }
    }

    public async Task SendAcpMessageAsync(string sessionId, string content, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.input", new { sessionId, content }, ct);

        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
    }

    public async Task CloseAcpSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.close", new { sessionId }, ct);
        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
    }

    public async Task AbortAcpSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.abort", new { sessionId }, ct);
        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
    }

    public async Task RespondAcpPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled, CancellationToken ct = default)
    {
        var bridge = await _getBridge(ct);
        var response = await bridge.SendRequestAsync("acp.permissionResponse", new
        {
            sessionId,
            requestId,
            optionId,
            cancelled
        }, ct);
        // A refusal (foreign owner) or "nothing to answer" (stale request id) must reach the
        // chat, which has already dismissed its dialog on the assumption the click landed.
        if (response.IsError)
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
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
            throw new BeagleTerm.Acp.AcpUserFacingException(response.Error!.Message);
    }
}
