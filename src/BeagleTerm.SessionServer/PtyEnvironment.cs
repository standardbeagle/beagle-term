using BeagleTerm.Utilities;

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
    /// skipped when copying, so the inherited value stays, but still counts as the session having
    /// expressed a colour preference.
    /// </param>
    /// <param name="terminal">
    /// False for a program on pipes: it has no terminal to ask for its size, so it is told
    /// <paramref name="cols"/> and <paramref name="rows"/> in COLUMNS and LINES.
    /// </param>
    /// <param name="acp">For an /acp agent, whose chat offers it BeagleTerm's tools (<see cref="AgentPluginEnvironment.Apply"/>).</param>
    public static Dictionary<string, string> Build(int cols, int rows,
        IReadOnlyDictionary<string, string?>? overlay = null,
        System.Collections.IDictionary? parent = null,
        string? toolDir = null,
        Secrets.SecretLeaseCache? secrets = null,
        bool autoSecrets = true,
        bool agent = false,
        IEnvironmentRefresh? refresh = null,
        string? claudeTui = null,
        bool terminal = true,
        bool acp = false)
    {
        // Named as the host names them: on Windows a second spelling of a name would be a second definition,
        // which Porta.Pty refuses in an environment that is all the program gets.
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in parent ?? Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }

        // What the user's environment says NOW, where it moved on from the daemon's (Windows: an install
        // that added to the registry PATH after the daemon started — EnvironmentRefresh). Laid over the
        // inherited block and under everything after it, so a session's own value and the daemon's
        // per-terminal variables still win.
        ApplyRefresh(env, (refresh ?? EnvironmentRefresh.Current).Changes());

        // A terminal's size is the terminal's to say: it follows a resize and a variable cannot. ncurses believes
        // COLUMNS and LINES over the terminal, so htop kept drawing for the size it was started at. An inherited
        // pair describes another terminal; one the session sets, below, is the user's choice.
        if (terminal)
        {
            env.Remove("COLUMNS");
            env.Remove("LINES");
        }

        // The `auto` secrets this daemon holds for its host (docs/design/secrets/SPEC.md §5.3), from
        // its in-memory lease cache — never from the spawn request and never from this process's own
        // environment. Before the session's overlay, so a variable the session set explicitly wins.
        // Off for a pipes process (`/claude`, SPEC §2: agents get only what is named for them); a terminal started as
        // an agent (AgentStart) gets those the user allowed agents to have.
        if (autoSecrets)
            foreach (var (name, value) in (secrets ?? Secrets.SecretLeaseCache.Process).AutoEnvironment(agent))
                env[name] = value;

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

        // OSC 7577: a terminal never passes on a token from its own environment. A process.spawn
        // terminal gets its own (SessionManagerInstance); every other terminal gets none.
        env.Remove(Osc7577.TokenEnvVar);
        // The Program Question endpoint and token are the terminal's own, never inherited (ApplyProgramQuestion).
        env.Remove(ProgramQuestionSocketEnvVar);
        env.Remove(ProcessTokens.QuestionEnvVar);
        env.Remove(ProgramQuestionAskEnvVar);

        // PTY-specific vars
        TerminalIdentity.Apply(env, overlay);
        if (!terminal)
        {
            env["COLUMNS"] = cols.ToString();
            env["LINES"] = rows.ToString();
        }

        // ...and do not contradict them. The whole parent environment is copied in above, so a
        // NO_COLOR exported globally (a common developer setting, and present on CI boxes)
        // travelled into the PTY and overrode the colour support just advertised — every
        // colour-aware CLI (anything using chalk/supports-color, e.g. claude) rendered
        // monochrome inside a terminal claiming truecolor.
        //
        // Only an INHERITED suppression is overridden. A colour preference set explicitly for
        // THIS session (via ps.setEnvVar → the overlay) is a deliberate choice and wins.
        //
        // FORCE_COLOR rather than unsetting NO_COLOR, because unsetting does not reach every
        // child: a terminal gets exactly this dictionary (PtyOptions.InheritEnvironment is false
        // at both spawns), but for a program on pipes it is laid OVER the parent environment, so
        // Remove() leaves the parent's NO_COLOR=1 intact there. FORCE_COLOR is ranked above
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

        AppendToolDirectory(env, toolDir ?? ServerImage.ToolDirectory);
        SetBrowser(env, overlay, toolDir ?? ServerImage.ToolDirectory, posix: !OperatingSystem.IsWindows());
        SetDaemonSocket(env, DaemonSocketPath);
        SetViewerFormats(env, ViewerFormats?.Now.Formats);
        AgentPluginEnvironment.Apply(env, overlay, toolDir ?? ServerImage.ToolDirectory, claudeOnly: acp);
        // Where tman holds runs small: an agent's build and test steps go through the daemon first (HubGuard/HubStepGuard).
        HubGuard.HubStepGuard.ApplyEnvironment(env, overlay, toolDir ?? ServerImage.ToolDirectory);
        ClaudeRendererEnvironment.Apply(env, overlay, claudeTui);

        return env;
    }

    /// <summary>
    /// Lays <paramref name="changes"/> over <paramref name="env"/>: a null value removes the variable.
    /// Names match case-insensitively on Windows, so a refreshed <c>Path</c> replaces an inherited
    /// <c>PATH</c> rather than becoming its twin.
    /// </summary>
    internal static void ApplyRefresh(Dictionary<string, string> env, IReadOnlyDictionary<string, string?> changes)
    {
        foreach (var (name, value) in changes)
        {
            var key = OperatingSystem.IsWindows()
                ? env.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name
                : name;
            if (value is null) env.Remove(key);
            else env[key] = value;
        }
    }

    /// <summary>
    /// Restores the execute bit on the tools a host payload carries — <c>bctl</c>, its
    /// <c>tmux-shim/tmux</c> copy and the <c>beaglectl</c> shim — and returns how many it changed. The Windows packager builds
    /// the Linux payload on NTFS and archives it with the system bsdtar, which records those files
    /// <c>0644</c>, and the deploy marks only the server binary executable: a deployed
    /// <c>bctl</c> was <c>-rw-r--r--</c>, so <c>$BROWSER</c> and the documented command were
    /// "Permission denied", and a shell searching PATH for <c>tmux</c> skips a non-executable shim
    /// and runs the host's real tmux. Fixed where the files are used rather than in each
    /// transport's extract script: the daemon is the one thing every deploy path starts.
    /// Best-effort; a no-op on Windows and for a file that is already executable.
    /// </summary>
    internal static int MakeToolsExecutable(string directory)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(directory)) return 0;
        var changed = 0;
        foreach (var tool in new[] { Path.Combine(directory, CliTool.Name), Path.Combine(directory, CliTool.LegacyName),
                     FakeTmuxEnvironment.ShimPath(directory), Path.Combine(directory, ProgramAskName) }
                     .Concat(AgentPluginEnvironment.Shimmed.Select(a => AgentPluginEnvironment.ShimPath(directory, a))))
        {
            try
            {
                if (!File.Exists(tool)) continue;
                var mode = File.GetUnixFileMode(tool);
                if ((mode & UnixFileMode.UserExecute) != 0) continue;
                // Execute wherever read is granted: the same audience the file already has.
                var add = UnixFileMode.UserExecute;
                if ((mode & UnixFileMode.GroupRead) != 0) add |= UnixFileMode.GroupExecute;
                if ((mode & UnixFileMode.OtherRead) != 0) add |= UnixFileMode.OtherExecute;
                File.SetUnixFileMode(tool, mode | add);
                changed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"could not mark {tool} executable: {ex.Message}");
            }
        }
        return changed;
    }

    internal const string ProgramQuestionSocketEnvVar = "PROGRAM_QUESTION_SOCKET";
    internal const string ProgramQuestionAskEnvVar = "PROGRAM_QUESTION_ASK";
    /// <summary>The Program Question Protocol's standard helper, shipped beside bctl as a copy of it.</summary>
    internal const string ProgramAskName = "program-ask";

    /// <summary>
    /// This daemon's Program Question endpoint (<see cref="ProgramQuestion.ProgramQuestionListener"/>), set once it
    /// listens — by a production daemon only, as <see cref="DaemonSocketPath"/>. Null: no terminal is told of one.
    /// </summary>
    internal static string? ProgramQuestionEndpoint
    {
        get => Volatile.Read(ref _programQuestionEndpoint);
        set => Volatile.Write(ref _programQuestionEndpoint, value);
    }
    private static string? _programQuestionEndpoint;

    /// <summary>
    /// Gives a terminal the Program Question Protocol (docs/protocols/program-question.md, Token): the endpoint, ITS
    /// token, and the helper's path. Only where there is an endpoint and the terminal has a daemon process id (the
    /// owner every round is filed under and revoked with).
    /// </summary>
    internal static void ApplyProgramQuestion(IDictionary<string, string> env, string processId, string? toolDir = null)
    {
        if (ProgramQuestionEndpoint is not { Length: > 0 } endpoint) return;
        env[ProgramQuestionSocketEnvVar] = endpoint;
        env[ProcessTokens.QuestionEnvVar] = ProcessTokens.IssueQuestion(processId);
        var dir = toolDir ?? ServerImage.ToolDirectory;
        foreach (var name in OperatingSystem.IsWindows() ? new[] { ProgramAskName + ".exe" } : [ProgramAskName])
            if (File.Exists(Path.Combine(dir, name))) env[ProgramQuestionAskEnvVar] = Path.Combine(dir, name);
    }

    internal const string DaemonSocketEnvVar = "BEAGLE_DAEMON_SOCKET";

    /// <summary>
    /// The socket this process's daemon listens on, set once it is bound — only by a production
    /// daemon (<c>--daemon</c>, or the <c>--local</c> one with the well-known name); an in-process test
    /// daemon leaves it alone, since this is process-wide. Null: nothing is exported.
    /// </summary>
    internal static string? DaemonSocketPath
    {
        get => Volatile.Read(ref _daemonSocketPath);
        set => Volatile.Write(ref _daemonSocketPath, value);
    }
    private static string? _daemonSocketPath;

    /// <summary>
    /// Names this daemon in <c>BEAGLE_DAEMON_SOCKET</c>, so <c>bctl</c> in the terminal — its
    /// <c>$BROWSER</c>, its tmux shim, an agent's <c>bctl msg</c> — talks to the daemon that owns
    /// the terminal's <c>BEAGLE_PROCESS_ID</c>. Discovery alone cannot know which: a host with a GUI's
    /// own <c>--local</c> daemon and a <c>--daemon</c> deployed there over SSH has both in one runtime
    /// directory, the <c>--local</c> discovery file wins, and <c>gh auth</c>'s device page went to a
    /// daemon that had never heard of the terminal — the wrong window, or none. Always overwritten:
    /// a daemon started from inside another daemon's terminal inherits that one's value. The key is
    /// never exported; bctl reads it from beside the socket.
    /// </summary>
    internal static void SetDaemonSocket(IDictionary<string, string> env, string? socketPath)
    {
        if (string.IsNullOrEmpty(socketPath)) return;
        env[DaemonSocketEnvVar] = socketPath;
    }

    internal const string LocaleEnvVar = "BEAGLE_LOCALE", TimeZoneEnvVar = "BEAGLE_TIME_ZONE", HourCycleEnvVar = "BEAGLE_HOUR_CYCLE";

    /// <summary>Set with <see cref="DaemonSocketPath"/>, by the same daemons and for the same reason. Null: nothing is exported.</summary>
    internal static ViewerFormatsBook? ViewerFormats
    {
        get => Volatile.Read(ref _viewerFormats);
        set => Volatile.Write(ref _viewerFormats, value);
    }
    private static ViewerFormatsBook? _viewerFormats;

    /// <summary>
    /// How the user reads dates and times, for a program that wants to know. As it was when the terminal opened: one that
    /// runs on asks <c>bctl formats --json</c>. Never TZ, LANG or LC_*: those change what every other program does.
    /// Always written over an inherited value, which describes another daemon's user.
    /// </summary>
    internal static void SetViewerFormats(IDictionary<string, string> env, BeagleTerm.Formatting.ViewerFormats? f)
    {
        if (f is null) return;
        env[LocaleEnvVar] = f.Locale;
        env[TimeZoneEnvVar] = f.TimeZone;
        env[HourCycleEnvVar] = f.HourCycle;
    }

    internal const string BrowserEnvVar = "BROWSER";

    /// <summary>
    /// Points <c>$BROWSER</c> at <c>bctl</c>, which takes a bare address as "open this in the
    /// window's browser" (<c>process.openUrl</c>). On a WSL or SSH host there is no browser the user
    /// can see — a dev server's <c>--open</c>, <c>xdg-open</c> without a desktop, a CLI's login flow
    /// all consult <c>$BROWSER</c> and otherwise fail or open nothing — so this is what brings those
    /// pages to the machine the user is sitting at, with a localhost port forwarded first.
    ///
    /// <para>
    /// The value is the tool's path alone, no arguments: <c>xdg-open</c>, Python's
    /// <c>webbrowser</c> and <c>gh</c> would split a command line, but Vite and the <c>open</c>
    /// package spawn <c>$BROWSER</c> as one executable name, and a space in it is a file that does
    /// not exist. A path with whitespace is therefore skipped rather than half-working.
    /// </para>
    ///
    /// <para>
    /// Never over a choice already made: an inherited <c>BROWSER</c> (e.g. <c>wslview</c>) or one
    /// set — or unset — for this session wins. Not on Windows, whose programs do not read it and
    /// already open the browser on the machine the window is on.
    /// </para>
    /// </summary>
    internal static void SetBrowser(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay,
        string directory, bool posix)
    {
        if (!posix || string.IsNullOrEmpty(directory)) return;
        if (overlay is not null && overlay.ContainsKey(BrowserEnvVar)) return;
        if (env.TryGetValue(BrowserEnvVar, out var existing) && !string.IsNullOrWhiteSpace(existing)) return;
        var tool = Path.Combine(directory, CliTool.Name);
        if (!File.Exists(tool) || tool.Any(char.IsWhiteSpace)) return;
        env[BrowserEnvVar] = tool;
    }

    /// <summary>
    /// Puts the directory this daemon runs from on the END of PATH when it carries the
    /// <c>bctl</c> command-line tool, so a terminal on any host can run it with no install step.
    /// The Windows app ships it beside <c>BeagleTerm.exe</c> (where the local daemon runs from) and
    /// every host payload ships it beside the server, so the daemon's own directory is the one place
    /// that is right for local, WSL and SSH alike. Appended, never prepended: the user's own tools
    /// win, and a directory holding the whole server is not something to put ahead of them.
    /// </summary>
    internal static void AppendToolDirectory(Dictionary<string, string> env, string directory)
    {
        if (string.IsNullOrEmpty(directory) || !File.Exists(Path.Combine(directory, CliTool.FileName))) return;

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
