using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>The states an add-on is in, as the wire, Settings and <c>bctl addon list</c> say them.</summary>
internal static class AddonStates
{
    /// <summary>Enabled, and the daemon has not got to it yet (it is starting, or about to look for a copy still running).</summary>
    public const string Pending = "pending";
    public const string Running = "running";
    /// <summary>It ended without being asked to; it is started again at <c>retryAt</c>.</summary>
    public const string Backoff = "backoff";
    /// <summary>Ended three times in ten minutes: stopped, and the user told. Waits for a config change, enable or restart.</summary>
    public const string CrashLoop = "crash-loop";
    /// <summary>Its command is not on this host. Waits for a config change, enable or restart; said once.</summary>
    public const string Missing = "missing";
    /// <summary>It was asked for and nobody can tell whether it runs. Not started again by itself: waits for a config change, enable or restart; said once.</summary>
    public const string Unsure = "unsure";
    /// <summary>The server is draining for a replace and starts no new work: started when it can.</summary>
    public const string Waiting = "waiting";
    /// <summary>Turned off (or restarted) and asked to end, and its process has not ended yet: asked again until it has.</summary>
    public const string Stopping = "stopping";
    public const string Disabled = "disabled";
    /// <summary>A service that ended, and is not started again by its restart rule (or whose outside supervisor runs it nowhere now).</summary>
    public const string Ended = "ended";
    /// <summary>Declared for another machine (<see cref="AddonEntry.Host"/>).</summary>
    public const string OtherHost = "other-host";

    /// <summary>Whether it stays as it is until the user acts or its entry changes, also across a restart of the server.</summary>
    public static bool WaitsForUser(string? state) => state is Missing or CrashLoop or Unsure or Ended;
}

/// <summary>
/// The add-on rules, decided in one place and free of effects (<see cref="AddonSupervisor"/> applies them): how long to
/// wait before starting a crashed add-on again, when crashes are a loop, what counts as a stable run, how a command is
/// found on this host and how it is started where tman books work.
/// </summary>
internal static class AddonRules
{
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    /// <summary>Crashes counted together: <see cref="LoopCrashes"/> of them inside this window stop the add-on.</summary>
    public static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);
    public const int LoopCrashes = 3;
    /// <summary>A run this long was a good one: the backoff starts over at <see cref="FirstBackoff"/>.</summary>
    public static readonly TimeSpan StableRun = TimeSpan.FromMinutes(10);
    /// <summary>A draining server is asked again this often.</summary>
    public static readonly TimeSpan DrainRetry = TimeSpan.FromSeconds(30);
    /// <summary>A process that did not end when asked is asked again this often.</summary>
    public static readonly TimeSpan StopRetry = TimeSpan.FromSeconds(30);
    /// <summary>Lines of an add-on's last output kept for Settings and its crash notice.</summary>
    public const int TailLines = 8;
    public const int TailChars = 1200;

    /// <summary>The wait before the <paramref name="consecutive"/>th restart in a row (1-based): 5 s, 10 s, 20 s … at most 5 min.</summary>
    public static TimeSpan Backoff(int consecutive)
    {
        if (consecutive <= 1) return FirstBackoff;
        var seconds = FirstBackoff.TotalSeconds * Math.Pow(2, Math.Min(consecutive - 1, 16));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
    }

    /// <summary>The crashes still inside the window at <paramref name="now"/>, oldest first.</summary>
    public static List<DateTimeOffset> InWindow(IEnumerable<DateTimeOffset> crashes, DateTimeOffset now) =>
        crashes.Where(c => now - c < CrashWindow).OrderBy(c => c).ToList();

    /// <summary>Whether these crashes (already <see cref="InWindow"/>) are a loop.</summary>
    public static bool IsLoop(IReadOnlyCollection<DateTimeOffset> recent) => recent.Count >= LoopCrashes;

    /// <summary>
    /// The last <see cref="TailLines"/> non-empty lines of an output tail, bounded, with anything that is or looks like a
    /// credential replaced before it is kept anywhere; null for nothing.
    /// </summary>
    public static string? LastLines(string? tail)
    {
        if (string.IsNullOrWhiteSpace(tail)) return null;
        var lines = tail.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        var text = string.Join('\n', lines.Skip(Math.Max(0, lines.Count - TailLines)));
        text = StateSummary.ScreenRedactor.Redact(text);
        return text.Length <= TailChars ? text : text[^TailChars..];
    }

    /// <summary><c>~</c> and <c>~/…</c> as the user's home: the file is written by hand, as a shell line would be.</summary>
    public static string ExpandHome(string path, string home) =>
        path == "~" ? home
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) ? Path.Combine(home, path[2..].TrimStart('/', '\\'))
        : path;

    /// <summary>
    /// A command as its entry means it: a relative path (<c>./feed.sh</c>) is one in the folder the entry runs in, as in a
    /// shell line typed there. A bare name stays one for PATH, and without a folder <see cref="Resolve"/> looks at home.
    /// </summary>
    public static string InFolder(string command, string? cwd, string home, bool windows)
    {
        command = ExpandHome(command, home);
        var isPath = command.Contains('/') || (windows && command.Contains('\\'));
        if (!isPath || cwd is null || Path.IsPathFullyQualified(command)) return command;
        var folder = ExpandHome(cwd, home);
        return Path.IsPathFullyQualified(folder) ? Path.GetFullPath(command, folder) : command;
    }

    /// <summary>
    /// The program a command names, as this host would run it, always as a full path: a path (anything with a directory
    /// separator) if that file exists — relative to <paramref name="home"/>, where an add-on is started, never to whatever
    /// directory the daemon runs in — else the first match on <paramref name="pathVariable"/> (with
    /// <paramref name="pathExt"/> on Windows; a relative PATH entry names no fixed program and is skipped). Null when
    /// nothing is there: the add-on's command is missing.
    /// </summary>
    /// <remarks>
    /// On Windows a file without an extension is no program: npm puts an sh script <c>claude</c> beside the <c>claude.cmd</c>
    /// that runs (the rule of <see cref="BeagleTerm.Acp.AgentExecutableResolver"/>), and counting it would say "installed" of
    /// something that cannot start. <paramref name="windows"/> is the host's own system: paths are judged by its rules.
    /// </remarks>
    public static string? Resolve(string command, string? pathVariable, Func<string, bool> fileExists, bool windows, string home, string? pathExt = null)
    {
        if (command.Length == 0) return null;
        var exts = windows
            ? (Path.HasExtension(command) ? new[] { "" } : [])
                .Concat((string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray()
            : [""];
        if (command.Contains('/') || (windows && command.AsSpan().ContainsAny('\\', ':')))
        {
            var path = Path.IsPathFullyQualified(command) ? command : Path.GetFullPath(command, home);
            return exts.Select(e => path + e).FirstOrDefault(fileExists);
        }
        foreach (var listed in (pathVariable ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = windows ? listed.Trim().Trim('"') : listed; // an entry with a ';' in it is quoted there
            if (!Path.IsPathFullyQualified(dir)) continue; // "C:tools" is rooted, and still relative
            foreach (var e in exts)
            {
                var candidate = Path.Combine(dir, command + e);
                if (fileExists(candidate)) return candidate;
            }
        }
        return null;
    }

    /// <summary>What a credential is shown as.</summary>
    internal const string Hidden = "[redacted]";

    private static readonly Regex SecretFlag = new(@"^(--?|/)[A-Za-z0-9_\-]*(password|passwd|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credential)[A-Za-z0-9_\-]*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// A command line's words as they may be shown: the value of a flag that names a secret (<c>--api-key X</c>,
    /// <c>--token=X</c>) and any word that is, or has the shape of, a credential (the same judge the rest of the daemon
    /// uses, <see cref="StateSummary.ScreenRedactor.HoldsCredential"/>) read <see cref="Hidden"/>. The flag's name stays:
    /// a secret is named, never shown.
    /// </summary>
    public static IReadOnlyList<string> ShownArgs(IReadOnlyList<string> words)
    {
        var shown = new List<string>(words.Count);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (i > 1 && SecretFlag.IsMatch(words[i - 1]) && !word.StartsWith("--", StringComparison.Ordinal)) { shown.Add(Hidden); continue; }
            var eq = word.IndexOf('=');
            var name = eq > 0 ? word[..eq] : null;
            var secret = StateSummary.ScreenRedactor.HoldsCredential(word)
                || (name is not null && (SecretFlag.IsMatch(name) || SecretFlag.IsMatch("--" + name)));
            shown.Add(!secret ? word : name is not null && !StateSummary.ScreenRedactor.HoldsCredential(name) ? name + "=" + Hidden : Hidden);
        }
        return shown;
    }

    /// <summary>
    /// A shell line as it may be shown. Its quoting is the shell's, so where a credential ends in it is not known here: one
    /// that seems to hold any is shown as its program alone.
    /// </summary>
    public static string ShownLine(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = ShownArgs(words);
        return shown.SequenceEqual(words) && StateSummary.ScreenRedactor.Redact(line) == line ? line : (shown.Count > 0 ? shown[0] : "") + " " + Hidden;
    }

    /// <summary>
    /// What the status bar says of an add-on in this state, or null for one that is as it should be (running, starting, off,
    /// waiting for its server). Said there so a dead one is noticed without opening Settings.
    /// </summary>
    public static (string? Text, string? Tone) Mark(string state) => state switch
    {
        AddonStates.CrashLoop => ("keeps crashing", "bad"),
        AddonStates.Missing => ("not installed", "bad"),
        AddonStates.Unsure => ("may be running", "warn"),
        AddonStates.Backoff => ("crashed, restarting", "warn"),
        _ => (null, null),
    };

    /// <summary>An add-on's name whatever its case: the one key of its tag, its record, its notice and its tman run.</summary>
    public static string Key(string name) => name.ToLowerInvariant();

    /// <summary>Whether a service may name this folder: a full path or one under <c>~</c>, on one line. Never relative: to what?</summary>
    public static bool IsCwd(string path) => path.Length <= 1024 && !path.Any(char.IsControl)
        && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) || Path.IsPathFullyQualified(path));
}
