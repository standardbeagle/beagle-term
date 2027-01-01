using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Lets a coding agent started in a BeagleTerm terminal discover what BeagleTerm can do, with no
/// setup and without writing anyone's config.
///
/// <para>
/// The payload ships bctl's agent plugin (<c>agent-plugin/beagleterm</c>: skills plus the
/// <c>bctl mcp</c> server; the same files <c>bctl plugin install</c> writes out, from
/// <c>tools/bctl/agent-plugin</c>) beside <c>bctl</c>. This names it in
/// <c>CLAUDE_CODE_PLUGIN_DIRS</c>, which Claude Code (2.1.280+) loads for that session only, as if
/// passed with <c>--plugin-dir</c> — nothing is installed and nothing outlives the process. A
/// session-only plugin replaces an installed plugin of the same name, so a user who also ran
/// <c>bctl plugin install</c> gets one copy, not two.
/// </para>
/// <para>
/// The other agents are given BeagleTerm's tools the way each allows for one start: opencode and Qwen Code by a variable that is
/// merged under the user's own settings, and those that take them only on their command line (Codex, Copilot, goose, Pi) by a shim
/// of their name, first on PATH, that adds the arguments and becomes the real program (<c>tools/bctl/cmd/agentshim</c>).
/// An agent that reads only its own settings file gets nothing here: its user is asked once
/// (<see cref="Addons.AgentSetupOffer"/>). An /acp agent is offered the server by the chat (<see cref="AcpMcpOffer"/>) and gets none of this.
/// </para>
/// <para>
/// Appended to whatever the variable already holds, never over it. Off when Settings > Add-ons says so (<see cref="OffHere"/>, per agent), when the directory lacks
/// <c>bctl</c> (the plugin's MCP server is <c>bctl mcp</c>, so a terminal without it on
/// PATH would get a server that cannot start) or the plugin, when <c>BEAGLE_AGENT_PLUGIN=off</c>
/// (inherited or set on the session), or when the session set or unset the variable itself.
/// Claude Code users can also switch it off with <c>"enabledPlugins": {"beagleterm@inline": false}</c>.
/// </para>
/// </summary>
internal static class AgentPluginEnvironment
{
    public const string OptOutVar = "BEAGLE_AGENT_PLUGIN";
    public const string ClaudePluginDirsVar = "CLAUDE_CODE_PLUGIN_DIRS";

    /// <summary>opencode reads this as one more settings file, merged with the user's own.</summary>
    public const string OpencodeConfigVar = "OPENCODE_CONFIG_CONTENT";
    /// <summary>Without "enabled": a user's own <c>"enabled": false</c> for it still holds.</summary>
    internal const string OpencodeConfig = """{"mcp":{"beagleterm":{"type":"local","command":["bctl","mcp"]}}}""";

    /// <summary>Qwen Code's lowest settings layer: the user's and the project's own are laid over it.</summary>
    public const string QwenDefaultsVar = "QWEN_CODE_SYSTEM_DEFAULTS_PATH";

    /// <summary>Holds a folder per agent with a shim of its name; the packages and the shim itself use the same name.</summary>
    public const string ShimDirName = "agent-shim";

    /// <summary>The agents that are given the tools by a shim.</summary>
    internal static readonly IReadOnlyList<string> Shimmed = ["codex", "copilot", "goose", "pi"];

    /// <summary>The agents Settings > Add-ons switched off on this host: terminals started from now on give them nothing.</summary>
    internal static IReadOnlySet<string> OffHere { get => Volatile.Read(ref s_offHere); set => Volatile.Write(ref s_offHere, value); }
    private static IReadOnlySet<string> s_offHere = new HashSet<string>();

    private static StringComparison Names => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string ShimPath(string directory, string agent) =>
        Path.Combine(directory, ShimDirName, agent, OperatingSystem.IsWindows() ? agent + ".exe" : agent);

    public static string PluginDirectory(string directory) => Path.Combine(directory, "agent-plugin", "beagleterm");

    /// <param name="claudeOnly">For an /acp agent: the chat offers it the server itself, and a second one would act as nobody.</param>
    public static void Apply(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, string directory,
        IReadOnlySet<string>? off = null, bool claudeOnly = false)
    {
        DropInherited(env);
        off ??= OffHere;
        if (string.IsNullOrEmpty(directory)) return;
        if (!File.Exists(Path.Combine(directory, CliTool.FileName))) return;
        var plugin = PluginDirectory(directory);
        if (!File.Exists(Path.Combine(plugin, ".claude-plugin", "plugin.json"))) return;
        if (Lookup(env, OptOutVar) is { } optOut && string.Equals(optOut.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return;
        bool Theirs(string name) => overlay is not null && overlay.Keys.Any(k => string.Equals(k, name, Names));

        if (!off.Contains("claude") && !Theirs(ClaudePluginDirsVar)) AddClaudePlugin(env, plugin);
        if (claudeOnly) return;
        if (!off.Contains("opencode") && !Theirs(OpencodeConfigVar) && string.IsNullOrEmpty(Lookup(env, OpencodeConfigVar)))
            env[OpencodeConfigVar] = OpencodeConfig;
        var servers = ServersFile(plugin);
        if (!off.Contains("qwen") && !Theirs(QwenDefaultsVar) && string.IsNullOrEmpty(Lookup(env, QwenDefaultsVar))
            && File.Exists(servers) && !File.Exists(QwenSystemDefaults))
            env[QwenDefaultsVar] = servers;
        foreach (var agent in Shimmed)
            if (!off.Contains(agent) && File.Exists(ShimPath(directory, agent)))
                FakeTmuxEnvironment.PrependPath(env, Path.GetDirectoryName(ShimPath(directory, agent))!);
    }

    /// <summary>The plugin's own list of its MCP server, in the form Qwen Code (and Copilot's flag) reads.</summary>
    private static string ServersFile(string plugin) => Path.Combine(plugin, ".mcp.json");

    /// <summary>What the variable stands in for: an administrator's defaults on this computer are never hidden.</summary>
    private static string QwenSystemDefaults => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "qwen-code", "system-defaults.json")
        : OperatingSystem.IsMacOS() ? "/Library/Application Support/QwenCode/system-defaults.json" : "/etc/qwen-code/system-defaults.json";

    /// <summary>A daemon started from a BeagleTerm terminal has that terminal's: an /acp agent must not get them, nor a terminal where they are off.</summary>
    private static void DropInherited(Dictionary<string, string> env)
    {
        if (KeyOf(env, OpencodeConfigVar) is { } config && env[config] == OpencodeConfig) env.Remove(config);
        if (KeyOf(env, QwenDefaultsVar) is { } defaults
            && env[defaults].Replace('\\', '/').EndsWith("/agent-plugin/beagleterm/.mcp.json", StringComparison.Ordinal)) env.Remove(defaults);
        if (KeyOf(env, "PATH") is { } path && env[path].Contains(ShimDirName, StringComparison.OrdinalIgnoreCase))
            env[path] = WithoutShims(env[path]);
    }

    /// <summary>A search path as it is without BeagleTerm: where an agent's own program is looked for.</summary>
    internal static string WithoutShims(string path) => string.Join(Path.PathSeparator, path.Split(Path.PathSeparator).Where(d => !IsShimDirectory(d)));

    /// <summary>
    /// At the daemon's start: one started from a BeagleTerm terminal has that terminal's shims on its own PATH, and would take them for
    /// the agents whenever it looks one up (an /acp agent, what is installed here).
    /// </summary>
    internal static void RemoveShimsFromProcess()
    {
        if (Environment.GetEnvironmentVariable("PATH") is { } path && WithoutShims(path) is var without && without != path)
            Environment.SetEnvironmentVariable("PATH", without);
    }

    /// <summary>
    /// Whether <paramref name="found"/>, found for <paramref name="command"/> on the child's PATH, is a shim. The daemon's own search
    /// then goes on behind it: a shim whose program is elsewhere (<c>~/.bashrc</c> alone names its folder) could only say "not found".
    /// </summary>
    internal static bool IsShim(string found) => Path.GetDirectoryName(found) is { } directory && IsShimDirectory(directory);

    private static bool IsShimDirectory(string directory) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))), ShimDirName, StringComparison.OrdinalIgnoreCase);

    private static string? KeyOf(Dictionary<string, string> env, string name) => env.Keys.FirstOrDefault(k => string.Equals(k, name, Names));
    private static string? Lookup(Dictionary<string, string> env, string name) => KeyOf(env, name) is { } key ? env[key] : null;

    /// <summary>The agents a terminal with this environment starts through their shims, unless its shell puts another folder first.</summary>
    internal static IReadOnlyList<string> ShimmedIn(IReadOnlyDictionary<string, string> env) =>
        env.FirstOrDefault(kv => string.Equals(kv.Key, "PATH", Names)).Value is { } path
            ? [.. path.Split(Path.PathSeparator).Where(IsShimDirectory).Select(d => Path.GetFileName(Path.TrimEndingDirectorySeparator(d)))] : [];

    /// <summary>
    /// Whether a running agent was started past its shim (a shell profile put another folder first), by its arguments. False for an
    /// agent without a shim, and where the arguments are not known.
    /// </summary>
    internal static bool WentPastShim(string agent, IReadOnlyList<string> args) =>
        agent is "codex" or "copilot" && args.Count > 0 && !args.Any(a => a.Contains("beagleterm", StringComparison.Ordinal));

    private static void AddClaudePlugin(Dictionary<string, string> env, string plugin)
    {
        var comparison = Names;
        var separator = Path.PathSeparator;
        // The variable is a list: a path holding the separator would be read as two entries.
        if (plugin.Contains(separator)) return;
        var key = env.Keys.FirstOrDefault(k => string.Equals(k, ClaudePluginDirsVar, comparison)) ?? ClaudePluginDirsVar;
        env.TryGetValue(key, out var existing);
        var trimmed = plugin.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var entries = (existing ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries);
        if (entries.Any(e => string.Equals(e.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmed, comparison)))
            return;
        env[key] = string.IsNullOrEmpty(existing) ? plugin : existing.TrimEnd(separator) + separator + plugin;
    }

    /// <summary>Whether a terminal with this environment has the plugin, and so Claude's hooks report to the daemon.</summary>
    public static bool IsIn(IReadOnlyDictionary<string, string> env, string directory) =>
        !string.IsNullOrEmpty(directory) && env.TryGetValue(ClaudePluginDirsVar, out var dirs)
        && dirs.Split(Path.PathSeparator).Any(d => string.Equals(Path.TrimEndingDirectorySeparator(d), Path.TrimEndingDirectorySeparator(PluginDirectory(directory)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
}
