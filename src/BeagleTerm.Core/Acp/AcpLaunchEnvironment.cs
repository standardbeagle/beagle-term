namespace BeagleTerm.Acp;

/// <summary>What <see cref="AcpService"/> asks its host for before it launches an agent.</summary>
/// <param name="SessionId">The chat's id (the client's name for it).</param>
/// <param name="Cwd">The directory the agent runs in.</param>
/// <param name="Command">The program as resolved (<see cref="AcpAgentLaunch.Command"/>).</param>
/// <param name="Agent">The registry entry, or null for an agent the registry does not know.</param>
public sealed record AcpLaunchRequest(string SessionId, string Cwd, string Command, AcpAgentDefinition? Agent);

/// <summary>
/// The environment and identity a host gives an agent it launches (design D7). The session server fills it — the
/// terminal environment without <c>auto</c> secrets, and the chat's own identity when it has one — and
/// <see cref="AcpService"/> applies it in one order: <see cref="Process"/> → the registry's
/// <see cref="AcpAgentDefinition.Environment"/> → <see cref="Identity"/>. A host that supplies nothing (the GUI's
/// no-bridge fallback, which has no daemon to prove an identity to) launches the agent on its own inherited
/// environment, as before.
///
/// <para>
/// The MCP servers the agent is offered are not here: the caller decides them (<c>AcpMcpOffer</c> on the daemon) and
/// passes them to <see cref="AcpService.CreateSessionAsync"/>. Nor is the identity's lifetime: the token is the
/// daemon's chat caller's (<c>AgentChatCallers</c>), minted with the offer and revoked when the chat ends.
/// </para>
/// </summary>
public sealed class AcpLaunchEnvironment
{
    /// <summary>
    /// The agent's whole environment, REPLACING what the host process inherited; null keeps the
    /// inherited one. Built by the host (the terminal environment), never by Core.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Process { get; init; }

    /// <summary>
    /// The variables that say who the agent is (<c>BEAGLE_PROCESS_ID</c>, <c>BEAGLE_PROCESS_TOKEN</c>).
    /// Applied last, so neither the inherited environment nor a registry entry can shadow them. Empty for a chat
    /// that has no identity (BeagleTerm's tools switched off): it acts as nobody, as before.
    /// </summary>
    public IReadOnlyDictionary<string, string> Identity { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Applied to every line the agent writes (stdout and stderr) before anything reads it, so a token
    /// the agent prints never reaches a chat, a transcript or a log. Null: lines pass as written.
    /// </summary>
    public Func<string, string>? Redact { get; init; }

    /// <summary>
    /// The variables laid over <see cref="Process"/>: the registry's for this agent, then <see cref="Identity"/>.
    /// </summary>
    internal static Dictionary<string, string> Overlay(IReadOnlyDictionary<string, string>? registry,
        IReadOnlyDictionary<string, string>? identity)
    {
        var overlay = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in registry ?? new Dictionary<string, string>()) overlay[name] = value;
        foreach (var (name, value) in identity ?? new Dictionary<string, string>()) overlay[name] = value;
        return overlay;
    }
}
