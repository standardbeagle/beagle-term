using System.Globalization;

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
    /// <summary>The server is draining for a replace and starts no new work: started when it can.</summary>
    public const string Waiting = "waiting";
    public const string Disabled = "disabled";
    /// <summary>Declared for another machine (<see cref="AddonEntry.Host"/>).</summary>
    public const string OtherHost = "other-host";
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

    /// <summary>The last <see cref="TailLines"/> non-empty lines of an output tail, bounded; null for nothing.</summary>
    public static string? LastLines(string? tail)
    {
        if (string.IsNullOrWhiteSpace(tail)) return null;
        var lines = tail.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        var text = string.Join('\n', lines.Skip(Math.Max(0, lines.Count - TailLines)));
        return text.Length <= TailChars ? text : text[^TailChars..];
    }

    /// <summary><c>~</c> and <c>~/…</c> as the user's home: the file is written by hand, as a shell line would be.</summary>
    public static string ExpandHome(string path, string home) =>
        path == "~" ? home
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) ? Path.Combine(home, path[2..])
        : path;

    /// <summary>
    /// The program a command names, as this host would run it: a path (anything with a directory separator) if that file
    /// exists, else the first match on <paramref name="pathVariable"/> (with <paramref name="pathExt"/> on Windows). Null
    /// when nothing is there: the add-on's command is missing.
    /// </summary>
    public static string? Resolve(string command, string? pathVariable, Func<string, bool> fileExists, bool windows, string? pathExt = null)
    {
        if (command.Length == 0) return null;
        var exts = windows
            ? new[] { "" }.Concat((pathExt ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray()
            : [""];
        if (command.Contains('/') || (windows && command.Contains('\\')))
            return exts.Select(e => command + e).FirstOrDefault(fileExists);
        foreach (var dir in (pathVariable ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
            foreach (var e in exts)
            {
                var candidate = Path.Combine(dir, command + e);
                if (fileExists(candidate)) return candidate;
            }
        return null;
    }

    /// <summary>
    /// The tman run name of an add-on: one per instance and add-on, so <c>--replace</c> ends a copy an earlier server left
    /// running (it crashed, and nothing took its terminals) and never another instance's.
    /// </summary>
    public static string TmanRunName(string instance, string name) => $"beagleterm-{instance}-addon-{name}";

    /// <summary>
    /// The argv that starts an add-on. Where tman runs work (<paramref name="tman"/> found) and the entry does not opt out,
    /// it runs as a service booking — <c>--service</c> never queues behind builds, and its small cores/memory floor books
    /// what it costs — under its own run name with <c>--replace</c>, so there is never a second copy. Otherwise it runs
    /// directly.
    /// </summary>
    public static (string Command, string[] Args) Launch(AddonEntry entry, string program, string? tman, string instance)
    {
        if (!entry.Service || tman is null) return (program, entry.Args.ToArray());
        var args = new List<string>
        {
            "run", "--service",
            "--cores", entry.Cores.ToString("0.###", CultureInfo.InvariantCulture),
            "--mem", entry.MemoryMb.ToString(CultureInfo.InvariantCulture),
            "--name", TmanRunName(instance, entry.Name), "--replace",
            "--label", "owner=beagleterm", "--label", "addon=" + entry.Name,
            "--", program,
        };
        args.AddRange(entry.Args);
        return (tman, args.ToArray());
    }

    /// <summary>The process tag the daemon puts on an add-on's process: how the next server finds it still running.</summary>
    public static string Tag(string name) => "addon:" + name;
}
