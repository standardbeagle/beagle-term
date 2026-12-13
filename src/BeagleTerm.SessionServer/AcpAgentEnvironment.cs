using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What an ACP agent this daemon launches is given (design D7, "the same as <c>/claude</c> and terminals,
/// without <c>auto</c> secrets"):
/// <list type="bullet">
/// <item>the terminal environment (<see cref="PtyEnvironment.Build"/>: the session server's tools on PATH,
/// <c>BEAGLE_DAEMON_SOCKET</c>, <c>$BROWSER</c>, the agent plugin) with <c>autoSecrets: false</c>, as a
/// <c>/claude</c> pipes process gets it — agents get only the secrets named for them;</item>
/// <item>an identity of its own (<see cref="AgentChatIdentities"/>): <c>BEAGLE_PROCESS_ID</c> and the
/// <c>BEAGLE_PROCESS_TOKEN</c> that proves it, revoked when the agent goes;</item>
/// <item><c>beaglectl mcp</c> in <c>mcpServers</c>, with the identity in that entry's <c>env</c> — an agent
/// need not pass its own environment to an MCP server it starts, and without the token every call would act
/// as nobody.</item>
/// </list>
/// <para>
/// The <c>beaglectl</c> is this daemon's own (<see cref="ServerImage.ToolDirectory"/>), the one terminals find on
/// PATH, so on a WSL or SSH host it is that host's. The entry is skipped when that directory has no
/// <c>beaglectl</c>, when <c>BEAGLE_AGENT_PLUGIN=off</c> (the switch that already turns off the agent plugin
/// for terminals), and for an agent whose registry entry says its own configuration registers beagleterm
/// (<see cref="AcpAgentDefinition.SkipBeagleMcp"/>). That last is a registry flag rather than a probe of the
/// agent's config: each CLI keeps it somewhere else, in several scopes (user, project, a trusted-project rule,
/// <c>CODEX_HOME</c>, JSONC), and agy's and Cursor's are not documented, so a probe would be wrong in ways
/// nobody would see. The entry is named <c>beagleterm</c>, the name <c>beaglectl agents setup</c> writes, so an
/// agent that keys its servers by name keeps one.
/// </para>
/// </summary>
internal static class AcpAgentEnvironment
{
    /// <summary>The MCP server's name, the same as <c>beaglectl agents setup</c> registers.</summary>
    public const string McpServerName = "beagleterm";

    // A pipes child has no window; these are what PtyEnvironment puts in COLUMNS/LINES for it.
    private const int Cols = 120;
    private const int Rows = 40;

    /// <param name="toolDir">Where <c>beaglectl</c> is; the daemon's own directory unless a test names one.</param>
    /// <param name="parent">The inherited environment; the daemon's own unless a test names one.</param>
    public static AcpLaunchEnvironment Build(AcpLaunchRequest request, AgentChatIdentities identities,
        string? toolDir = null, System.Collections.IDictionary? parent = null, IEnvironmentRefresh? refresh = null,
        Secrets.SecretLeaseCache? secrets = null)
    {
        var dir = toolDir ?? ServerImage.ToolDirectory;
        var env = PtyEnvironment.Build(Cols, Rows, overlay: null, parent: parent, toolDir: dir, secrets: secrets,
            autoSecrets: false, refresh: refresh);

        var display = request.Agent?.DisplayName ?? ProgramName(request.Command);
        var agent = request.Agent?.Id ?? ProgramName(request.Command);
        var (identity, token) = identities.Issue(request.SessionId, display + " chat", agent, request.Cwd);
        var identityVars = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SessionManagerInstance.ProcessIdEnvVar] = identity.ProcessId,
            [ProcessTokens.EnvVar] = token,
        };
        var mcp = BeagleMcp(env, identityVars, dir, request.Agent);
        return new AcpLaunchEnvironment
        {
            Process = env,
            Identity = identityVars,
            McpServers = mcp is null ? [] : [mcp],
            // The agent's stdout and stderr: a token it prints is masked before a chat, a transcript or a log.
            Redact = ProcessTokens.Redact,
            Release = () => identities.Revoke(identity.ProcessId),
        };
    }

    /// <summary>The <c>beaglectl mcp</c> entry, or null when it is skipped (see the class remarks).</summary>
    internal static AcpMcpServer? BeagleMcp(IReadOnlyDictionary<string, string> env,
        IReadOnlyDictionary<string, string> identity, string directory, AcpAgentDefinition? agent)
    {
        if (agent?.SkipBeagleMcp == true) return null;
        if (string.IsNullOrEmpty(directory)) return null;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var optOut = env.FirstOrDefault(kv => string.Equals(kv.Key, AgentPluginEnvironment.OptOutVar, comparison)).Value;
        if (string.Equals(optOut?.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return null;
        var tool = Path.Combine(directory, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl");
        if (!File.Exists(tool)) return null;

        var entryEnv = new Dictionary<string, string>(identity, StringComparer.Ordinal);
        // The daemon that knows this identity, as a terminal's beaglectl is told (PtyEnvironment.SetDaemonSocket).
        var socket = env.FirstOrDefault(kv => string.Equals(kv.Key, PtyEnvironment.DaemonSocketEnvVar, comparison)).Value;
        if (!string.IsNullOrEmpty(socket)) entryEnv[PtyEnvironment.DaemonSocketEnvVar] = socket;
        return new AcpMcpServer(McpServerName, tool, ["mcp"], entryEnv);
    }

    private static string ProgramName(string command)
    {
        var name = Path.GetFileNameWithoutExtension(command[(command.LastIndexOfAny(['/', '\\']) + 1)..]);
        return string.IsNullOrEmpty(name) ? "ACP agent" : name;
    }
}
