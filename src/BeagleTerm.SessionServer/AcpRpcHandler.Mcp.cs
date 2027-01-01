using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>A malformed <c>acp.create {mcp}</c>: its message names the listed server and the field, never a value.</summary>
internal sealed class AcpMcpOfferException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// The MCP servers an <c>/acp</c> agent is given (docs/features/acp-mcp-servers.md): what <see cref="AcpMcpOffer"/>
/// decides, and the chat's caller identity (<see cref="AgentChatCallers"/>) that BeagleTerm's own server acts as —
/// minted at create, ended with the chat.
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>Where <c>bctl</c> is found; a test points it at a directory of its own.</summary>
    internal string McpToolDirectory { get; set; } = ServerImage.ToolDirectory;

    /// <summary>The leases user servers' secrets resolve from; a test gives its own.</summary>
    internal Secrets.SecretLeaseCache McpSecrets { get; set; } = Secrets.SecretLeaseCache.Process;

    /// <summary>The daemon's environment as the offer reads it (<c>BEAGLE_AGENT_PLUGIN</c>); a test gives its own.</summary>
    internal Func<string, string?> McpEnvironment { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>A chat that ended: its caller id, so its surfaces and inbox state go as a terminal's do.</summary>
    internal Action<string>? ChatCallerEnded { get; set; }

    /// <summary>Chats this handler minted an identity for, so a dispose ends every one.</summary>
    private readonly ConcurrentDictionary<string, byte> _chatCallers = new(StringComparer.Ordinal);

    private AcpMcpOffer.Result OfferMcp(string sessionId, string? command, string cwd, JsonElement? mcp)
    {
        try
        {
            return AcpMcpOffer.Build(AgentChatCallers.CallerIdOf(sessionId), mcp, () =>
            {
                _chatCallers[sessionId] = 0;
                return AgentChatCallers.Begin(sessionId, AgentChatCallers.NameFor(command), AgentChatCallers.AgentFor(command), cwd);
            }, McpToolDirectory, McpSecrets, McpEnvironment, PtyEnvironment.DaemonSocketPath, AgentDefinitionOf(command));
        }
        catch (ArgumentException ex)
        {
            throw new AcpMcpOfferException("An MCP server in Settings is not valid: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// What <c>acp.created</c> says about the chat's tools: the servers offered, and those withheld with why (a secret
    /// this host does not hold, a transport the agent cannot reach). Names only — journaled, so never a value.
    /// </summary>
    private object McpWire(string sessionId, AcpMcpOffer.Result offer)
    {
        var (offered, filtered) = _acp.McpServersOf(sessionId) ?? ([], []);
        return new
        {
            offered = offered.ToArray(),
            withheld = offer.Withheld.Concat(filtered).Select(w => new { name = w.Name, reason = w.Reason }).ToArray(),
            identity = ChatProcessIdOf(sessionId),
        };
    }

    /// <summary>The registry entry <paramref name="command"/> resolves to, or null (unknown, or a bad command the create reports).</summary>
    private static BeagleTerm.Acp.AcpAgentDefinition? AgentDefinitionOf(string? command)
    {
        try { return BeagleTerm.Acp.AcpService.ResolveAgent(command).Agent; }
        catch (Exception ex) when (ex is BeagleTerm.Acp.AcpUserFacingException or ArgumentException) { return null; }
    }

    /// <summary>The caller id a live chat acts as (its <c>BEAGLE_PROCESS_ID</c>), or null when it has no identity.</summary>
    internal static string? ChatProcessIdOf(string sessionId) =>
        AgentChatCallers.IsLive(AgentChatCallers.CallerIdOf(sessionId)) ? AgentChatCallers.CallerIdOf(sessionId) : null;

    /// <summary>The chat ended (closed, exited, failed to start, the daemon disposed): revoke its identity. Idempotent.</summary>
    private void EndChatCaller(string sessionId)
    {
        _chatCallers.TryRemove(sessionId, out _);
        var ended = AgentChatCallers.End(sessionId);
        EndUserWaits(sessionId, _ => true);
        if (ended is not { } callerId) return;
        try { ChatCallerEnded?.Invoke(callerId); }
        catch (Exception ex) { RpcErrorScrub.LogFault("acp chat caller ended", ex); }
    }
}
