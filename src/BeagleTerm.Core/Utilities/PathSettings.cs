namespace BeagleTerm.Utilities;

/// <summary>A location the user can move. See <see cref="PathSettings"/>.</summary>
public enum PathSetting
{
    /// <summary>Sockets, pid files and keys: the session server's address. Must be short and private.</summary>
    Runtime,
    /// <summary>The desktop/profile/history database and everything else kept per instance.</summary>
    Data,
    /// <summary>The control socket's discovery file (<c>control.json</c>).</summary>
    State,
    /// <summary>The window's debug logs and the session server's <c>server.log</c>.</summary>
    Logs,
    /// <summary>Crash reports.</summary>
    Crash,
    /// <summary>Session transcripts (console history, agent chats, pipes) the daemon keeps across restarts.</summary>
    Transcripts,
    /// <summary>The command-history file (a file, not a directory).</summary>
    History,
    /// <summary>Plugins and their <c>plugins.kdl</c>.</summary>
    Plugins,
    /// <summary>The encrypted last lines of each terminal, shown again after a restart. On this computer only.</summary>
    Screens,
}

/// <summary>One setting's names: its key in <c>paths.conf</c> and the variable that overrides it.</summary>
/// <param name="ExactVariable">
/// True when the variable names the exact location even for a named instance. Those are the four
/// variables that predate <c>paths.conf</c> (<c>BEAGLE_TRANSCRIPT_DIR</c>, <c>BEAGLE_DEBUG_LOG_DIR</c>,
/// <c>BEAGLE_SERVER_LOG</c>, <c>BEAGLE_HISTORY_FILE</c>), which tests and the E2E runner use to point
/// one process at one place. Every other directory setting is a ROOT, and a named instance gets its
/// own directory under it (<see cref="BeagleTermPaths"/>).
/// </param>
public sealed record PathSettingInfo(PathSetting Setting, string Key, string Variable, string Description, bool ExactVariable = false);

/// <summary>A configured value and where it came from: a variable's name, or <c>file:line</c>.</summary>
public sealed record ConfiguredPath(string Value, string Source);

/// <summary>
/// The user's overrides for where BeagleTerm keeps things, read from the environment and
/// <c>~/.config/beagleterm/paths.conf</c>. The ONE reader of that configuration: the window, the
/// session server and the host scripts all resolve through <see cref="BeagleTermPaths"/>, which asks
/// this. <c>bctl</c> (Go) mirrors it, held to the same answers by the shared vectors in
/// <c>tests/fixtures/paths-vectors.json</c>.
///
/// <para>
/// <b>Why it exists.</b> Every default location is derived from the profile, TEMP or
/// <c>XDG_RUNTIME_DIR</c>, and on some machines one of them is unusable: a redirected or service
/// account TEMP too long for a Unix socket path (the daemon cannot bind and the app does not start),
/// a profile on a network share, a disk that is full. Before this the only recourse was four
/// unrelated variables covering four of the locations.
/// </para>
///
/// <para>
/// <b>Format.</b> One <c>key = value</c> per line, <c>#</c> starts a comment line, keys are lower
/// case, a value may be wrapped in double quotes, <c>~</c> or <c>~/</c> at its start is the home
/// directory, and it must be an absolute path. The last line for a key wins, and an empty value
/// unsets it. Deliberately not JSON: a WSL/SSH host's scripts are POSIX shell and read the
/// <c>runtime</c> key themselves (<c>RemoteHostLayout</c>), with <c>sed</c>.
/// </para>
///
/// <para>
/// <b>Precedence.</b> A non-empty environment variable, then the file, then the default. The file is
/// found at <c>BEAGLE_PATHS_FILE</c>, else <c>~/.config/beagleterm/paths.conf</c> — a fixed place,
/// never under a location the file itself can move.
/// </para>
/// </summary>
public sealed class PathSettings
{
    /// <summary>Names the settings file to read instead of the default.</summary>
    public const string FileVariable = "BEAGLE_PATHS_FILE";

    /// <summary>The settings file's name under <see cref="BeagleTermPaths.ConfigRoot"/>.</summary>
    public const string FileName = "paths.conf";

    public static readonly IReadOnlyList<PathSettingInfo> All =
    [
        new(PathSetting.Runtime, "runtime", "BEAGLE_RUNTIME_DIR",
            "sockets, pid files and keys (keep it short: a socket path is limited to 100 bytes)"),
        new(PathSetting.Data, "data", "BEAGLE_DATA_DIR", "sessions database and per-instance data"),
        new(PathSetting.State, "state", "BEAGLE_STATE_DIR", "control socket discovery file"),
        new(PathSetting.Logs, "logs", "BEAGLE_LOG_DIR", "window debug logs and the session server's log"),
        new(PathSetting.Crash, "crash", "BEAGLE_CRASH_DIR", "crash reports"),
        new(PathSetting.Transcripts, "transcripts", "BEAGLE_TRANSCRIPT_DIR",
            "session transcripts kept across restarts (\"off\" disables them)", ExactVariable: true),
        new(PathSetting.History, "history", "BEAGLE_HISTORY_FILE", "command history file", ExactVariable: true),
        new(PathSetting.Plugins, "plugins", "BEAGLE_PLUGINS_DIR", "plugins and plugins.kdl"),
        new(PathSetting.Screens, "screens", "BEAGLE_SCREENS_DIR", "encrypted last lines of each terminal, in a screens folder"),
    ];

    /// <summary>The value a setting may take instead of a path: the transcripts switch.</summary>
    public const string Off = "off";

    private readonly Dictionary<PathSetting, ConfiguredPath> _values;

    private PathSettings(string? filePath, Dictionary<PathSetting, ConfiguredPath> values, IReadOnlyList<string> problems)
    {
        FilePath = filePath;
        _values = values;
        Problems = problems;
    }

    /// <summary>The settings file consulted (whether or not it exists).</summary>
    public string? FilePath { get; }

    /// <summary>
    /// Lines that were ignored, and why: an unknown key, a line with no <c>=</c>, a relative path.
    /// Reported by <c>--paths</c>; never fatal, because a typo must not stop the app from starting.
    /// </summary>
    public IReadOnlyList<string> Problems { get; }

    public static PathSettingInfo InfoFor(PathSetting setting) => All.First(i => i.Setting == setting);

    /// <summary>The configured value of <paramref name="setting"/>, or null for its default.</summary>
    public ConfiguredPath? Get(PathSetting setting) => _values.GetValueOrDefault(setting);

    /// <summary>The process's settings: its environment and its settings file.</summary>
    public static PathSettings Current
    {
        get
        {
            var path = Environment.GetEnvironmentVariable(FileVariable);
            if (string.IsNullOrWhiteSpace(path)) path = Path.Combine(BeagleTermPaths.ConfigRoot, FileName);
            return Resolve(Environment.GetEnvironmentVariable, path, ReadCached(path),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
    }

    /// <summary>
    /// The settings for an explicit environment and file text: the pure half of <see cref="Current"/>,
    /// and what the shared vectors drive.
    /// </summary>
    public static PathSettings Resolve(Func<string, string?> environment, string? filePath, string? fileText, string home)
    {
        var values = new Dictionary<PathSetting, ConfiguredPath>();
        var problems = new List<string>();

        if (fileText is not null)
        {
            var lines = fileText.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                var where = $"{filePath}:{i + 1}";
                var eq = line.IndexOf('=');
                if (eq < 0) { problems.Add($"{where}: expected key = value"); continue; }

                var key = line[..eq].Trim();
                var info = All.FirstOrDefault(s => s.Key == key);
                if (info is null) { problems.Add($"{where}: unknown key '{key}'"); continue; }

                var value = Normalize(line[(eq + 1)..], home, info.Setting, out var problem);
                if (problem is not null) { problems.Add($"{where}: {problem}"); continue; }

                if (value is null) values.Remove(info.Setting);
                else values[info.Setting] = new ConfiguredPath(value, where);
            }
        }

        foreach (var info in All)
        {
            var raw = environment(info.Variable);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var value = Normalize(raw, home, info.Setting, out var problem);
            if (problem is not null) { problems.Add($"{info.Variable}: {problem}"); continue; }
            if (value is not null) values[info.Setting] = new ConfiguredPath(value, info.Variable);
        }

        return new PathSettings(filePath, values, problems);
    }

    /// <summary>
    /// Trims, unquotes and expands <c>~</c>. Null for an empty value (unset). A value that is not
    /// rooted is refused: a socket or database location relative to whatever directory a process
    /// happened to start in is a different place for every process.
    /// </summary>
    internal static string? Normalize(string raw, string home, PathSetting setting, out string? problem)
    {
        problem = null;
        var value = raw.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1].Trim();
        if (value.Length == 0) return null;
        if (setting == PathSetting.Transcripts && string.Equals(value, Off, StringComparison.OrdinalIgnoreCase)) return Off;

        if (value == "~") value = home;
        else if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            value = home.TrimEnd('/', '\\') + value[1..];

        if (!Path.IsPathRooted(value))
        {
            problem = $"'{value}' is not an absolute path";
            return null;
        }
        return value;
    }

    private static readonly Lock CacheLock = new();
    private static (string Path, DateTime Stamp, string? Text) _cache;

    /// <summary>
    /// The file's text, re-read only when it changes. Socket paths are built per session and the
    /// file is read on every <see cref="Current"/>; a missing file is the common case and costs a stat.
    /// </summary>
    private static string? ReadCached(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            var stamp = info.LastWriteTimeUtc;
            lock (CacheLock)
            {
                if (_cache.Path == path && _cache.Stamp == stamp) return _cache.Text;
            }
            var text = File.ReadAllText(path);
            lock (CacheLock) _cache = (path, stamp, text);
            return text;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
