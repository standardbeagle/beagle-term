using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The identity this daemon gives an ACP agent it runs (design D7): a process id of its own and the
/// <see cref="ProcessTokens"/> secret that proves it, so a <c>beaglectl</c> the agent runs (its MCP
/// server) acts as that chat and nothing else.
///
/// <para>
/// A lightweight record, not a <see cref="ManagedProcess"/>: an ACP agent speaks JSON-RPC over pipes and
/// has no screen, ring or turn heuristics to keep. What it answers is the one question the notice
/// surface asks of a poster — who it is (name, agent, launch directory) and whether it is still live —
/// through <see cref="Posts.PostRpcHandler.DescribeProcess"/> and the answer delivery's liveness. The
/// handlers that need a full process record (mailboxes, surfaces, <c>process_list</c>) do not see these
/// ids; registering the agent as a full process record is a separate item.
/// </para>
/// <para>
/// The id is minted here, never the chat's session id: that one is the client's choice, and
/// <see cref="ProcessTokens.Issue"/> is idempotent per id, so a client that named a terminal's process id
/// as its chat's id would otherwise have handed the agent THAT terminal's token. Revoked with the agent:
/// on exit, on close, or when the service drops it (<see cref="BeagleTerm.Acp.AcpLaunchEnvironment.Release"/>).
/// </para>
/// </summary>
internal sealed class AgentChatIdentities
{
    /// <summary>Prefix of every ACP agent's process id, so a log line or a post's poster says what it is.</summary>
    internal const string IdPrefix = "acp-";

    /// <summary>One agent's identity. Holds no token: the token lives in <see cref="ProcessTokens"/> only.</summary>
    internal sealed record Identity(string ProcessId, string SessionId, string Name, string Agent, string Cwd);

    private readonly ConcurrentDictionary<string, Identity> _byProcess = new(StringComparer.Ordinal);

    /// <summary>
    /// A fresh identity for the chat <paramref name="sessionId"/>, and its token for the agent's environment.
    /// The caller must never log, print or return the token.
    /// </summary>
    public (Identity Identity, string Token) Issue(string sessionId, string name, string agent, string cwd)
    {
        var identity = new Identity(IdPrefix + Guid.NewGuid().ToString("N"), sessionId, name, agent, cwd);
        _byProcess[identity.ProcessId] = identity;
        return (identity, ProcessTokens.Issue(identity.ProcessId));
    }

    /// <summary>The poster a notice records: (name, agent, launch directory), or null for an id this does not hold.</summary>
    public (string? Name, string? Agent, string? LaunchCwd)? Describe(string processId) =>
        _byProcess.TryGetValue(processId, out var id) ? (id.Name, id.Agent, id.Cwd) : null;

    /// <summary>Whether <paramref name="processId"/> is a live ACP agent's identity.</summary>
    public bool IsLive(string processId) => _byProcess.ContainsKey(processId);

    /// <summary>The live identity of the chat <paramref name="sessionId"/>, or null.</summary>
    public Identity? OfSession(string sessionId) =>
        _byProcess.Values.FirstOrDefault(i => string.Equals(i.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>Forgets an identity and revokes its token. Idempotent.</summary>
    public void Revoke(string processId)
    {
        _byProcess.TryRemove(processId, out _);
        ProcessTokens.Revoke(processId);
    }

    /// <summary>Test seam: how many identities are live.</summary>
    internal int Count => _byProcess.Count;
}
