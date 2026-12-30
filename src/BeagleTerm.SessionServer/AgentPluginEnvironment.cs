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
/// <c>bctl plugin install</c> gets one copy, not two. Other agent CLIs have no equivalent
/// variable; <c>bctl agents setup</c> registers them on request.
/// </para>
/// <para>
/// Appended to whatever the variable already holds, never over it. Off when Settings > Add-ons says so (<see cref="OffHere"/>), when the directory lacks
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

    /// <summary>Settings > Add-ons switched it off on this host: terminals started from now on lack it.</summary>
    internal static bool OffHere { get => Volatile.Read(ref s_offHere); set => Volatile.Write(ref s_offHere, value); }
    private static bool s_offHere;

    public static string PluginDirectory(string directory) => Path.Combine(directory, "agent-plugin", "beagleterm");

    public static void Apply(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, string directory, bool? off = null)
    {
        if (off ?? OffHere) return;
        if (string.IsNullOrEmpty(directory)) return;
        if (!File.Exists(Path.Combine(directory, CliTool.FileName))) return;
        var plugin = PluginDirectory(directory);
        if (!File.Exists(Path.Combine(plugin, ".claude-plugin", "plugin.json"))) return;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (overlay is not null && overlay.Keys.Any(k => string.Equals(k, ClaudePluginDirsVar, comparison))) return;
        var optOutKey = env.Keys.FirstOrDefault(k => string.Equals(k, OptOutVar, comparison));
        if (optOutKey is not null && string.Equals(env[optOutKey].Trim(), "off", StringComparison.OrdinalIgnoreCase)) return;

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
