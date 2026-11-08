namespace BeagleTerm.SessionServer;

/// <summary>
/// The environment and command line every PTY this daemon spawns starts with — for BOTH id-spaces,
/// <c>session.create</c> (<see cref="ManagedSession"/>) and <c>process.spawn</c>
/// (<see cref="ManagedProcess"/>).
///
/// <para>
/// Each id-space used to build its own, and they had drifted: <c>process.*</c> PTYs got the
/// <c>FORCE_COLOR</c> override and the <see cref="AiCliOverride"/> substitution, <c>session.*</c>
/// PTYs got neither — so the same CLI rendered monochrome in one terminal and in colour in the
/// other, and a mocked <c>claude</c> was only mocked in one of them. One builder, so a terminal is
/// a terminal whichever RPC opened it (uniform-pty-behavior); both spawn sites also pass their
/// command through <see cref="AiCliOverride.Resolve"/>.
/// </para>
/// </summary>
internal static class PtyEnvironment
{
    /// <param name="overlay">
    /// The owning session manager's own variables (<c>ps.setEnvVar</c>), INCLUDING deletion
    /// tombstones (null values), or null when the PTY belongs to no session manager. A tombstone is
    /// skipped when copying — removing a key from this dictionary cannot unset it in the child (see
    /// the NO_COLOR note below) — but still counts as the session having expressed a colour
    /// preference.
    /// </param>
    public static Dictionary<string, string> Build(int cols, int rows,
        IReadOnlyDictionary<string, string?>? overlay = null,
        System.Collections.IDictionary? parent = null,
        string? toolDir = null)
    {
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in parent ?? Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }

        if (overlay is not null)
        {
            foreach (var (name, value) in overlay)
            {
                if (value == null) continue;
                // Windows names are case-insensitive: replace the inherited entry rather than
                // adding a twin under different casing.
                var key = OperatingSystem.IsWindows()
                    ? env.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name
                    : name;
                env[key] = value;
            }
        }

        // PTY-specific vars
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["COLUMNS"] = cols.ToString();
        env["LINES"] = rows.ToString();

        // ...and do not contradict them. The whole parent environment is copied in above, so a
        // NO_COLOR exported globally (a common developer setting, and present on CI boxes)
        // travelled into the PTY and overrode the colour support just advertised — every
        // colour-aware CLI (anything using chalk/supports-color, e.g. claude) rendered
        // monochrome inside a terminal claiming truecolor.
        //
        // Only an INHERITED suppression is overridden. A colour preference set explicitly for
        // THIS session (via ps.setEnvVar → the overlay) is a deliberate choice and wins.
        //
        // FORCE_COLOR rather than unsetting NO_COLOR, because unsetting is not possible here:
        // the PTY layer merges this dictionary OVER the parent environment rather than
        // replacing it, so Remove() leaves the parent's NO_COLOR=1 intact, and assigning ""
        // does not help either — an empty value is dropped when the Windows environment block
        // is built, so the parent's value survives again. (TERM proves the dictionary IS
        // applied: it is unset in the parent and does arrive.) FORCE_COLOR is ranked above
        // NO_COLOR by chalk/supports-color, which is what the affected CLIs use, and setting
        // it to 3 is a true statement — this PTY is the truecolor terminal it advertises.
        // A user who wants monochrome here can set FORCE_COLOR=0 on the session.
        var colourPinnedForSession = overlay is not null
            && overlay.Keys.Any(k => string.Equals(k, "NO_COLOR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(k, "FORCE_COLOR", StringComparison.OrdinalIgnoreCase));
        if (!colourPinnedForSession)
            env["FORCE_COLOR"] = "3";

        if (!env.ContainsKey("HOME"))
            env["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!env.ContainsKey("LANG"))
            env["LANG"] = "en_US.UTF-8";

        AppendToolDirectory(env, toolDir ?? AppContext.BaseDirectory);

        return env;
    }

    /// <summary>
    /// Puts the directory this daemon runs from on the END of PATH when it carries the
    /// <c>beaglectl</c> command-line tool, so a terminal on any host can run it with no install step.
    /// The Windows app ships it beside <c>BeagleTerm.exe</c> (where the local daemon runs from) and
    /// every host payload ships it beside the server, so the daemon's own directory is the one place
    /// that is right for local, WSL and SSH alike. Appended, never prepended: the user's own tools
    /// win, and a directory holding the whole server is not something to put ahead of them.
    /// </summary>
    internal static void AppendToolDirectory(Dictionary<string, string> env, string directory)
    {
        var tool = OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl";
        if (string.IsNullOrEmpty(directory) || !File.Exists(Path.Combine(directory, tool))) return;

        var separator = Path.PathSeparator;
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Windows names are case-insensitive: extend the inherited "Path" rather than adding a twin.
        var key = OperatingSystem.IsWindows()
            ? env.Keys.FirstOrDefault(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH"
            : "PATH";
        env.TryGetValue(key, out var existing);
        var entries = (existing ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries);
        if (entries.Any(e => string.Equals(e.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                trimmed, comparison)))
            return;
        env[key] = string.IsNullOrEmpty(existing) ? directory : existing.TrimEnd(separator) + separator + directory;
    }
}
