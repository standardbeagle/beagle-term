using System.Text.Json;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The agent chats a session's host runs for it — Copilot SDK sessions and ACP agents — reached
/// through <see cref="ISessionContext.Agents"/>. A sub-context, like <see cref="ISessionFiles"/>:
/// <see cref="BridgeSessionContext"/> used to forward each of these by hand to its AI context,
/// twenty passthroughs that did nothing else (three of them, <c>ai.*</c>, with no caller at all).
/// Every member is one RPC to the session server on the session's host, so the agent lives there
/// and outlives the GUI (AGENTS.md: "The bridge is the lifetime boundary").
/// </summary>
public interface ISessionAgents
{
    // --- Copilot SDK sessions ---

    /// <summary>
    /// Creates a Copilot session on the host. Returns the id the host named it by.
    /// <paramref name="permissionMode"/> is <c>"ask"</c> (every tool call waits for the user) unless
    /// the user deliberately chose <c>"approveAll"</c>.
    /// </summary>
    Task<string> CreateCopilotSessionAsync(
        string sessionId, string? correlationId, string? model, string? systemPrompt,
        string? initialPrompt, CancellationToken ct = default, string? resumeSessionId = null,
        bool ephemeral = false, string permissionMode = "ask");

    Task SendCopilotMessageAsync(string sessionId, string content, CancellationToken ct = default);

    Task AbortCopilotSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Answers a pending tool permission request (<c>copilot.permissionResponse</c>) with
    /// <c>approve</c> / <c>deny</c> / <c>cancel</c>. Throws when the host refuses the answer.
    /// </summary>
    Task RespondCopilotPermissionAsync(
        string sessionId, string requestId, string decision, CancellationToken ct = default);

    Task KillCopilotSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>The Copilot sessions the host is still holding (the raw <c>copilot.list</c> result).</summary>
    Task<JsonElement?> ListCopilotSessionsAsync(CancellationToken ct = default);

    /// <summary>Reattaches to a Copilot session that outlived the GUI; the host replays what it missed.</summary>
    Task AttachCopilotSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null);

    Task<JsonElement?> ListCopilotModelsAsync(CancellationToken ct = default);

    Task<JsonElement?> GetCopilotAuthStatusAsync(CancellationToken ct = default);

    // --- ACP agents ---

    Task CreateAcpSessionAsync(
        string sessionId, string? correlationId, string? command, string? cwd, string? initialPrompt,
        CancellationToken ct = default, string? resumeAgentSessionId = null, string? adoptQueueOf = null);

    /// <summary>The ACP sessions the host holds, attached or detached (the raw <c>acp.list</c> result).</summary>
    Task<JsonElement?> ListAcpSessionsAsync(CancellationToken ct = default);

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

    /// <summary>One op on a chat's prompt queue (<c>acp.queue</c>); the raw result (<c>{ sessionId, queue }</c>).</summary>
    Task<JsonElement?> AcpQueueAsync(
        string sessionId, string op, string? text, string? itemId, CancellationToken ct = default);
}
