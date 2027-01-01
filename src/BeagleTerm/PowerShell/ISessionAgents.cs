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
        CancellationToken ct = default, string? resumeAgentSessionId = null, string? adoptQueueOf = null, bool? autoContinue = null,
        string? permission = null, string? defaultPermission = null, bool remoteWindow = false, bool openedByCaller = false,
        JsonElement? mcp = null, string? model = null, string? effort = null, bool notIfOpen = false);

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

    /// <summary>
    /// Ends an agent terminal's command (the user's Stop on its block): the ACP <c>terminal/kill</c>, so the
    /// agent still reads its output and exit. Hosts without agent terminals refuse.
    /// </summary>
    Task KillAcpTerminalAsync(string sessionId, string terminalId, CancellationToken ct = default)
        => throw new NotSupportedException("This session's host runs no agent terminals.");

    Task RespondAcpPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled, CancellationToken ct = default,
        BeagleTerm.Acp.AcpQuestionAnswer? answer = null);

    /// <summary>Changes a negotiated agent setting (model, mode, effort).</summary>
    Task SetAcpConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default);

    /// <summary>One op on a chat's prompt queue (<c>acp.queue</c>); the raw result (<c>{ sessionId, queue }</c>).</summary>
    Task<JsonElement?> AcpQueueAsync(
        string sessionId, string op, string? text, string? itemId, CancellationToken ct = default);

    /// <summary>The ACP session's place as its host reads it now (the raw <c>acp.place</c> result).</summary>
    Task<JsonElement?> PlaceAcpAsync(string sessionId, CancellationToken ct = default);

    /// <summary>The earlier conversations the chat's agent keeps (the raw <c>acp.conversations</c> result).</summary>
    Task<JsonElement?> ListAcpConversationsAsync(string sessionId, string? query, string? cursor, CancellationToken ct = default);
}
