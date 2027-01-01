using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What an ACP agent this daemon launches runs with (design D7, "the same as <c>/claude</c> and terminals, without
/// <c>auto</c> secrets"):
/// <list type="bullet">
/// <item>the terminal environment (<see cref="PtyEnvironment.Build"/>: the session server's tools on PATH,
/// <c>BEAGLE_DAEMON_SOCKET</c>, <c>$BROWSER</c>, the agent plugin) with <c>autoSecrets: false</c>, as a
/// <c>/claude</c> pipes process gets it — agents get only the secrets named for them;</item>
/// <item>the chat's own identity, when it has one: <c>BEAGLE_PROCESS_ID</c> (the chat's caller id) and the
/// <c>BEAGLE_PROCESS_TOKEN</c> that proves it, so a <c>bctl</c> the agent runs from its own shell acts as the
/// chat, as BeagleTerm's MCP server does.</item>
/// </list>
/// <para>
/// The identity is not minted here. It is the chat caller's (<see cref="AgentChatCallers"/>), minted when the chat
/// is offered BeagleTerm's MCP server (<see cref="AcpMcpOffer"/>) — before the launch — and revoked when the chat
/// ends. A chat offered no BeagleTerm server (<c>BEAGLE_AGENT_PLUGIN=off</c>, the Settings switch, no
/// <c>bctl</c>) has no identity, and its agent acts as nobody, as before. The token is read here
/// (<see cref="ProcessTokens.TokenOf"/>), never minted.
/// </para>
/// <para>
/// Every line the agent writes is passed through <see cref="ProcessTokens.Redact"/> before the chat, the transcript
/// or the log sees it: an agent can print its own environment.
/// </para>
/// </summary>
internal static class AcpAgentEnvironment
{
    // A pipes child has no window; these are what PtyEnvironment puts in COLUMNS/LINES for it.
    private const int Cols = 120;
    private const int Rows = 40;

    /// <param name="toolDir">Where the daemon's tools are; the daemon's own directory unless a test names one.</param>
    /// <param name="parent">The inherited environment; the daemon's own unless a test names one.</param>
    public static AcpLaunchEnvironment Build(AcpLaunchRequest request, string? toolDir = null,
        System.Collections.IDictionary? parent = null, IEnvironmentRefresh? refresh = null,
        Secrets.SecretLeaseCache? secrets = null)
    {
        var env = PtyEnvironment.Build(Cols, Rows, overlay: null, parent: parent, toolDir: toolDir ?? ServerImage.ToolDirectory,
            secrets: secrets, autoSecrets: false, refresh: refresh, terminal: false, acp: true);
        // Never an identity the daemon itself inherited (one started from a BeagleTerm terminal carries that
        // terminal's): the agent is the chat, or nobody. A terminal overwrites these; a chat with no identity must drop them.
        foreach (var name in new[] { ProcessTokens.EnvVar, SessionManagerInstance.ProcessIdEnvVar })
            foreach (var key in env.Keys.Where(k => string.Equals(k, name,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).ToList())
                env.Remove(key);
        return new AcpLaunchEnvironment
        {
            Process = env,
            Identity = IdentityOf(request.SessionId),
            Redact = ProcessTokens.Redact,
        };
    }

    /// <summary>The chat's <c>BEAGLE_PROCESS_ID</c> and <c>BEAGLE_PROCESS_TOKEN</c>, or none when it has no identity.</summary>
    internal static IReadOnlyDictionary<string, string> IdentityOf(string sessionId)
    {
        var callerId = AgentChatCallers.CallerIdOf(sessionId);
        if (!AgentChatCallers.IsLive(callerId) || ProcessTokens.TokenOf(callerId) is not { } token)
            return new Dictionary<string, string>();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SessionManagerInstance.ProcessIdEnvVar] = callerId,
            [ProcessTokens.EnvVar] = token,
        };
    }
}
