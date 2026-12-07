using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Makes every terminal look like a tmux pane, so a program built to drive tmux drives BeagleTerm.
///
/// <para>
/// Claude Code's agent teams (and other tmux-aware agents) decide "I am in tmux" from <c>$TMUX</c>,
/// find their own pane from <c>$TMUX_PANE</c>, and then run <c>tmux split-window</c>,
/// <c>send-keys</c>, <c>capture-pane</c>, <c>list-panes</c>, <c>kill-pane</c> and
/// <c>display-message -p</c>. The payload ships <c>beaglectl</c> a second time as
/// <c>tmux-shim/tmux</c>; under that name it answers those commands from the daemon's
/// <c>pane.*</c> RPCs (<see cref="PaneRegistry"/>), and a new pane comes up as a tile in the window.
/// </para>
/// <para>
/// The shim directory is PREPENDED to PATH, unlike the tool directory (appended): the point is
/// that a bare <c>tmux</c> finds the shim, ahead of a real tmux the host may have. The shim hands
/// <c>tmux</c> with no command, <c>new-session</c> and <c>attach</c> to the real one with
/// <c>TMUX</c> unset, so a user who runs tmux by hand still gets tmux.
/// </para>
/// <para>
/// Off when the payload has no shim, when <c>BEAGLE_FAKE_TMUX=off</c> (inherited or set on the
/// session), or when the session set <c>TMUX</c> itself. An INHERITED <c>TMUX</c> — a daemon
/// started from inside a real tmux — is overwritten: these terminals are not panes of that tmux,
/// and a program told they are would split the wrong terminal.
/// </para>
/// <para>
/// Claiming tmux has a cost: a program that sees <c>TMUX</c> may assume the terminal behind it is
/// unknown and turn features off (agy dropped OSC 8 hyperlinks). What the terminal really supports
/// is stated by <see cref="TerminalIdentity"/>, which every PTY gets whether or not it is a pane.
/// </para>
/// </summary>
internal static class FakeTmuxEnvironment
{
    public const string OptOutVar = "BEAGLE_FAKE_TMUX";
    public const string ShimDirName = "tmux-shim";

    public static string ShimPath(string directory) =>
        Path.Combine(directory, ShimDirName, OperatingSystem.IsWindows() ? "tmux.exe" : "tmux");

    public static void Apply(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay,
        string paneId, string? directory = null, int? daemonPid = null)
    {
        directory ??= ServerImage.ToolDirectory;
        if (string.IsNullOrEmpty(directory) || !File.Exists(ShimPath(directory))) return;
        if (overlay is not null && overlay.Keys.Any(k => string.Equals(k, "TMUX", StringComparison.Ordinal))) return;
        if (Lookup(env, OptOutVar) is { } optOut && string.Equals(optOut.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return;

        var shimDir = Path.Combine(directory, ShimDirName);
        // tmux's own shape: socket path, server pid, session index. Callers pass the socket back as
        // `-S`, which the shim ignores; a comma would split the field, so none survives in it.
        env["TMUX"] = $"{Path.Combine(shimDir, "default").Replace(',', '_')},{daemonPid ?? Environment.ProcessId},0";
        env["TMUX_PANE"] = paneId;
        PrependPath(env, shimDir);
    }

    private static string? Lookup(Dictionary<string, string> env, string name) =>
        env.FirstOrDefault(kv => string.Equals(kv.Key, name,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Value;

    internal static void PrependPath(Dictionary<string, string> env, string directory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var key = OperatingSystem.IsWindows()
            ? env.Keys.FirstOrDefault(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH"
            : "PATH";
        env.TryGetValue(key, out var existing);
        var separator = Path.PathSeparator;
        var rest = (existing ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries)
            .Where(e => !string.Equals(e.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), comparison));
        env[key] = string.Join(separator, new[] { directory }.Concat(rest));
    }
}
