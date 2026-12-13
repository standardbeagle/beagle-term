using System.Text.Json;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The agent chats a session's host runs for it — ACP agents — reached
/// through <see cref="ISessionContext.Agents"/>. A sub-context, like <see cref="ISessionFiles"/>:
/// <see cref="BridgeSessionContext"/> used to forward each of these by hand to its AI context,
/// twenty passthroughs that did nothing else (three of them, <c>ai.*</c>, with no caller at all).
/// Every member is one RPC to the session server on the session's host, so the agent lives there
/// and outlives the GUI (AGENTS.md: "The bridge is the lifetime boundary").
/// </summary>
public interface ISessionAgents
{
    // --- ACP agents ---

    Task CreateAcpSessionAsync(
        string sessionId, string? correlationId, string? command, string? cwd, string? initialPrompt,
        CancellationToken ct = default, string? resumeAgentSessionId = null);

    /// <summary>The ACP sessions the host holds, attached or detached (the raw <c>acp.list</c> result).</summary>
    Task<JsonElement?> ListAcpSessionsAsync(CancellationToken ct = default);

    /// <summary>
    /// What bare <c>/acp</c> does in <paramref name="cwd"/>'s project on the host (the raw <c>acp.agents</c> result):
    /// start <c>BEAGLE_ACP_COMMAND</c>, or the agents to offer with the project's last one preselected (D10).
    /// </summary>
    Task<JsonElement?> ListAcpAgentsAsync(string? cwd, CancellationToken ct = default);

    /// <summary>Reclaims a surviving ACP session and replays what it produced while detached.</summary>
    Task AttachAcpSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null);

    Task SendAcpMessageAsync(string sessionId, string content, CancellationToken ct = default);

    Task CloseAcpSessionAsync(string sessionId, CancellationToken ct = default);

    Task AbortAcpSessionAsync(string sessionId, CancellationToken ct = default);

    Task RespondAcpPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled, CancellationToken ct = default);

    /// <summary>Changes a negotiated agent setting (model, mode, effort).</summary>
    Task SetAcpConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default);
}
