using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Agent chats that can prove who they are (AGENTS.md, security requirement 6). An <c>/acp</c> agent is not a
/// terminal — it has no <see cref="ManagedProcess"/>, no pane — but it is given BeagleTerm's own MCP server
/// (<see cref="AcpMcpOffer"/>), and that server acts for it: a notice it posts, a message it sends, a mailbox it
/// reads must be the chat's, attributed to the chat in the window, never a client with no identity.
///
/// <para>
/// So a chat gets a caller id (<see cref="CallerIdOf"/>: <c>acp-</c> and the chat's session id) and a process
/// token minted for that id (<see cref="ProcessTokens.Issue"/>) — the same secret, the same redaction, the same
/// <see cref="CallerIdentity"/> lookup as a terminal's. The prefix keeps the two id-spaces apart: a client names the
/// chat's session id, and an id equal to a live terminal's would otherwise be handed THAT terminal's token
/// (<see cref="ProcessTokens.Issue"/> is idempotent per id). The token is revoked when the chat ends — closed,
/// its agent exited, its create failed, the daemon disposed (<see cref="End"/>).
/// </para>
/// <para>
/// Process-wide (static) like <see cref="ProcessTokens"/>, for the same reason: the ids are GUID-based, so two
/// in-process test daemons cannot confuse each other's chats.
/// </para>
/// </summary>
internal static class AgentChatCallers
{
    /// <summary>The prefix of every chat caller id.</summary>
    public const string Prefix = "acp-";

    /// <summary>What a chat is called in the window and in a mailbox, the agent it runs, and where it works.</summary>
    internal sealed record Chat(string Id, string SessionId, string Name, string? Agent, string? Cwd);

    private static readonly ConcurrentDictionary<string, Chat> s_chats = new(StringComparer.Ordinal);

    /// <summary>The caller id of the chat <paramref name="sessionId"/>.</summary>
    public static string CallerIdOf(string sessionId) => Prefix + sessionId;

    /// <summary>
    /// Registers a chat and mints its token. Returns the token: put it ONLY in what the chat itself runs — its agent's
    /// environment (<see cref="AcpAgentEnvironment"/>) and the tools it is offered — never on the wire, in a log or a transcript.
    /// </summary>
    public static string Begin(string sessionId, string name, string? agent, string? cwd)
    {
        var id = CallerIdOf(sessionId);
        s_chats[id] = new Chat(id, sessionId, name, agent, cwd);
        return ProcessTokens.Issue(id);
    }

    /// <summary>The live chat a caller id names, or null.</summary>
    public static Chat? Of(string? callerId) =>
        callerId is { Length: > 0 } id && s_chats.TryGetValue(id, out var c) ? c : null;

    public static bool IsLive(string? callerId) => Of(callerId) is not null;

    /// <summary>The chat ended: forget it and revoke its token. Idempotent. Returns its caller id when it was live.</summary>
    public static string? End(string sessionId)
    {
        var id = CallerIdOf(sessionId);
        var was = s_chats.TryRemove(id, out _);
        ProcessTokens.Revoke(id);
        return was ? id : null;
    }

    /// <summary>
    /// What the chat's agent is called: the registry's name for a known agent (<c>Antigravity</c>), else the
    /// command's program, with "chat" after it — <c>Antigravity chat</c>, the sender the window shows.
    /// </summary>
    public static string NameFor(string? command)
    {
        try
        {
            var launch = BeagleTerm.Acp.AcpService.ResolveAgent(command);
            var label = launch.Agent?.DisplayName ?? Path.GetFileNameWithoutExtension(launch.Command);
            return string.IsNullOrWhiteSpace(label) ? "Agent chat" : $"{label} chat";
        }
        catch (Exception ex) when (ex is BeagleTerm.Acp.AcpUserFacingException or ArgumentException)
        {
            return "Agent chat";
        }
    }

    /// <summary>The agent id (<c>agy</c>, <c>opencode</c>), or the program for an unknown agent.</summary>
    public static string? AgentFor(string? command)
    {
        try
        {
            var launch = BeagleTerm.Acp.AcpService.ResolveAgent(command);
            return launch.Agent?.Id ?? Path.GetFileNameWithoutExtension(launch.Command);
        }
        catch (Exception ex) when (ex is BeagleTerm.Acp.AcpUserFacingException or ArgumentException)
        {
            return null;
        }
    }
}
