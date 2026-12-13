namespace BeagleTerm.Acp;

/// <summary>One agent as the <c>/acp</c> picker lists it: the registry's own facts, nothing derived by the UI.</summary>
/// <param name="Id">What the picker sends back as the chat's command (<c>copilot</c>, <c>cursor</c>).</param>
/// <param name="DisplayName">How the agent is named to the user.</param>
/// <param name="InstallHint">How to install it and sign in, when the registry knows.</param>
public sealed record AcpAgentMenuItem(string Id, string DisplayName, string? InstallHint);

/// <summary>
/// What bare <c>/acp</c> does on one host, in one project (D10): start <c>BEAGLE_ACP_COMMAND</c> without asking
/// (<see cref="UseEnvCommand"/>), or offer <see cref="Agents"/> with <see cref="Preselect"/> chosen so one Enter starts
/// the agent this project used last.
/// </summary>
/// <param name="Agents">The offered agents, in the registry's order.</param>
/// <param name="LastAgentId">The agent this project last started on this host, as recorded; null when none.</param>
/// <param name="Preselect">The entry Enter starts: the last agent when it is offered, else the default agent.</param>
/// <param name="UseEnvCommand">True when <c>BEAGLE_ACP_COMMAND</c> is set: bare <c>/acp</c> starts it, no picker.</param>
public sealed record AcpAgentMenu(
    IReadOnlyList<AcpAgentMenuItem> Agents, string? LastAgentId, string? Preselect, bool UseEnvCommand);

/// <summary>
/// The one rule for which agent a bare <c>/acp</c> means (docs/design/agent-chat-improvements.md, D10). The daemon on
/// the session's host asks it, because only that host knows its environment and what its projects used last; the
/// picker and <c>beaglectl chat open</c> pass facts and render the answer.
/// <list type="number">
///   <item><c>BEAGLE_ACP_COMMAND</c>, when set, is the agent: no picker.</item>
///   <item>Otherwise the picker, with the project's last agent preselected (else <see cref="AcpService.DefaultAgentCommand"/>).</item>
///   <item><c>/acp &lt;name&gt;</c> never reaches this: a named agent skips the picker.</item>
/// </list>
/// A create that names no agent (<c>beaglectl chat open</c> without <c>--agent</c>) launches the same answer the picker
/// would preselect, so the command line and the window agree.
/// </summary>
public static class AcpAgentChoice
{
    /// <summary>The variable that names the agent for bare <c>/acp</c> on a host.</summary>
    public const string EnvVar = "BEAGLE_ACP_COMMAND";

    /// <summary>This process's <c>BEAGLE_ACP_COMMAND</c>, or null when unset or blank.</summary>
    public static string? EnvCommand()
        => Environment.GetEnvironmentVariable(EnvVar) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>The picker's contents for a project whose last agent is <paramref name="lastAgentId"/>.</summary>
    public static AcpAgentMenu Menu(string? lastAgentId, string? envCommand)
    {
        var agents = AcpAgentRegistry.Agents
            .Where(a => a.Offered)
            .Select(a => new AcpAgentMenuItem(a.Id, a.DisplayName, a.InstallHint))
            .ToList();
        var last = OfferedId(lastAgentId);
        var preselect = last ?? OfferedId(AcpService.DefaultAgentCommand) ?? agents.FirstOrDefault()?.Id;
        return new AcpAgentMenu(agents, string.IsNullOrWhiteSpace(lastAgentId) ? null : lastAgentId, preselect,
            UseEnvCommand: envCommand is not null);
    }

    /// <summary>
    /// The command a create that names no agent launches: null (the service's own fallback, which reads
    /// <c>BEAGLE_ACP_COMMAND</c>) when the variable is set or nothing was recorded; otherwise the project's last agent.
    /// </summary>
    public static string? BareCommand(string? lastAgentId, string? envCommand)
        => envCommand is not null ? null : AcpAgentRegistry.Find(lastAgentId)?.Id;

    /// <summary>
    /// The agent id worth recording as a project's last agent for a chat started with <paramref name="command"/> (null
    /// meaning the host's bare default): the registry entry it resolved to, or null for a CLI the registry does not
    /// know — a picker cannot offer that, so remembering it would preselect nothing.
    /// </summary>
    public static string? RecordableId(string? command)
    {
        try { return AcpService.ResolveAgent(command).Agent?.Id; }
        catch (AcpUserFacingException) { return null; }
    }

    private static string? OfferedId(string? id)
        => AcpAgentRegistry.Find(id) is { Offered: true } agent ? agent.Id : null;
}
