using System.Collections;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The environment of ONE shell session: the daemon's process environment with this session's own
/// changes laid over it. It is the single answer to "what is <c>$X</c> in this session?" for every
/// reader and writer: the session's <c>Env:</c> drive (<see cref="SessionEnvironmentProvider"/>,
/// so <c>$env:X</c>, <c>Set-Item Env:X</c>, ps-bash <c>export</c>), the environment panel
/// (<c>ps.getEnvVars</c> / <c>ps.setEnvVar</c> / <c>ps.deleteEnvVar</c>), native commands run
/// inside the runspace (<see cref="SessionEnvironmentCommandBinder"/>), and processes the daemon
/// spawns for the session (PTY tiles, pipes processes).
/// </summary>
/// <remarks>
/// <para>
/// Why it exists: PowerShell's built-in Environment provider IS the process environment, which
/// every runspace in the daemon shares. A <c>$env:X = 1</c> typed in one desktop was visible in
/// every other desktop's shell, while the panel kept a private overlay that the shell never saw —
/// two contracts for one concept, each wrong in a different direction.
/// </para>
/// <para>
/// Never swap the process environment to "apply" a session: other sessions run on other threads at
/// the same moment, and a child process inherits whatever the block holds when it starts. The
/// process environment is only ever the BASE here; a session's changes live in its overlay.
/// </para>
/// <para>
/// <see cref="WriteThrough"/> is the one exception, and it is a construction-time one: while a
/// session's host is being built its startup files (the user's <c>~/.psbashrc</c>, the same file
/// for every session on the host) are sourced, and their exports are written to the process
/// environment as they always were. Host construction is serialized daemon-wide
/// (<c>PowerShellWarmup</c>), and the values are the same for every session, so this is not a
/// per-session leak — and keeping it means a user's rc does not force every later native command
/// through the launcher.
/// </para>
/// </remarks>
public sealed class SessionEnvironment
{
    /// <summary>Environment variable names are case-insensitive on Windows only.</summary>
    public static StringComparer NameComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Value null = removed in this session (a tombstone over a variable the base may still have).
    private readonly Dictionary<string, string?> _overlay = new(NameComparer);
    private readonly object _lock = new();
    private volatile bool _writeThrough;

    /// <param name="nativeLauncherPath">
    /// Windows only: the session server's own executable, which a native command started from the
    /// runspace is routed through so it starts with THIS environment (see
    /// <see cref="SessionEnvironmentCommandBinder"/>). Null when there is none, in which case such
    /// a command inherits the daemon's environment, as it did before this type existed.
    /// </param>
    /// <param name="refresh">
    /// Where the user's environment has moved on from the process's (<see cref="IEnvironmentRefresh"/>),
    /// laid between the process environment and this session's own changes. Null:
    /// <see cref="EnvironmentRefresh.Current"/>, asked at each read.
    /// </param>
    public SessionEnvironment(string? nativeLauncherPath = null, IEnvironmentRefresh? refresh = null)
    {
        NativeLauncherPath = nativeLauncherPath;
        _refresh = refresh;
    }

    private readonly IEnvironmentRefresh? _refresh;

    private IReadOnlyDictionary<string, string?> RefreshChanges() => (_refresh ?? EnvironmentRefresh.Current).Changes();

    /// <summary>
    /// What this session inherits for <paramref name="name"/> when it has not set it: the process's
    /// value, unless the user's environment has since changed it (<see cref="IEnvironmentRefresh"/>).
    /// </summary>
    private string? BaseValue(string name) =>
        RefreshChanges().TryGetValue(name, out var refreshed) ? refreshed : System.Environment.GetEnvironmentVariable(name);

    public string? NativeLauncherPath { get; }

    /// <summary>
    /// While true, writes go to the process environment (and clear any overlay entry for the
    /// name). Set only while the session's host is being constructed; see the remarks above.
    /// </summary>
    public bool WriteThrough
    {
        get => _writeThrough;
        set => _writeThrough = value;
    }

    /// <summary>Whether <paramref name="name"/> can be a variable name at all.</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.IndexOf('=') < 0 && name.IndexOf('\0') < 0;

    /// <summary>
    /// Variables the PowerShell engine reads from the PROCESS environment itself, so a
    /// session-scoped value would be silently ignored by the very thing it configures: module
    /// discovery reads <c>PSModulePath</c> with <c>Environment.GetEnvironmentVariable</c>, never
    /// through the Env: drive (<c>SmModuleScripts</c> puts the user module directory on it around
    /// each lookup, and restores it). These stay process-wide, exactly as before this type existed.
    /// </summary>
    private static readonly HashSet<string> EngineReadNames = new(NameComparer) { "PSModulePath" };

    /// <summary>The value of <paramref name="name"/> in this session, or null when it is unset.</summary>
    public string? Get(string name)
    {
        if (!IsValidName(name)) return null;
        if (EngineReadNames.Contains(name)) return System.Environment.GetEnvironmentVariable(name);
        lock (_lock)
        {
            if (_overlay.TryGetValue(name, out var value))
                return value;
        }
        return BaseValue(name);
    }

    /// <summary>
    /// Sets <paramref name="name"/> in this session. A null or empty value removes it — the same
    /// rule the process environment has, so <c>$env:X = ''</c> means what it always meant.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty or contains <c>=</c> or NUL.</exception>
    public void Set(string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Remove(name);
            return;
        }
        if (!IsValidName(name))
            throw new ArgumentException(InvalidNameMessage, nameof(name));

        lock (_lock)
        {
            if (_writeThrough || EngineReadNames.Contains(name))
            {
                System.Environment.SetEnvironmentVariable(name, value);
                _overlay.Remove(name);
            }
            else
            {
                _overlay[name] = value;
            }
        }
    }

    /// <summary>Removes <paramref name="name"/> from this session (never from the process).</summary>
    /// <exception cref="ArgumentException">The name is empty or contains <c>=</c> or NUL.</exception>
    public void Remove(string name)
    {
        if (!IsValidName(name))
            throw new ArgumentException(InvalidNameMessage, nameof(name));

        lock (_lock)
        {
            if (_writeThrough || EngineReadNames.Contains(name))
            {
                System.Environment.SetEnvironmentVariable(name, null);
                _overlay.Remove(name);
            }
            else
            {
                _overlay[name] = null;
            }
        }
    }

    internal const string InvalidNameMessage =
        "An environment variable name cannot be empty or contain '=' or NUL";

    /// <summary>Every variable this session sees, with its value.</summary>
    public Dictionary<string, string> Snapshot()
    {
        var result = new Dictionary<string, string>(NameComparer);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                result[key] = value;
        }

        foreach (var (name, value) in RefreshChanges())
        {
            if (EngineReadNames.Contains(name)) continue;
            if (value is null) result.Remove(name);
            else result[name] = value;
        }

        lock (_lock)
        {
            foreach (var (name, value) in _overlay)
            {
                if (value is null) result.Remove(name);
                else result[name] = value;
            }
        }
        return result;
    }

    /// <summary>
    /// A new environment that starts as a copy of this one's effective state and is independent
    /// from then on: a background job takes one at launch, so it sees what its pane saw when it was
    /// started, and its own writes (<c>$env:X = …</c> inside the job) never reach the pane, another
    /// session or the daemon. Only the overlay is copied; the process environment stays the shared
    /// base, exactly as for the session itself.
    /// </summary>
    public SessionEnvironment Fork()
    {
        var fork = new SessionEnvironment(NativeLauncherPath, _refresh);
        lock (_lock)
        {
            foreach (var (name, value) in _overlay)
                fork._overlay[name] = value;
        }
        return fork;
    }

    /// <summary>
    /// What a native command started from the runspace must be given over the process environment
    /// (null = removed): the user's refreshed environment (<see cref="IEnvironmentRefresh"/>) with this
    /// session's own changes over it. <see cref="SnapshotOverlay"/> is the session's changes alone.
    /// </summary>
    public Dictionary<string, string?> SnapshotLaunchChanges()
    {
        var result = new Dictionary<string, string?>(NameComparer);
        foreach (var (name, value) in RefreshChanges())
            if (!EngineReadNames.Contains(name)) result[name] = value;
        lock (_lock)
        {
            foreach (var (name, value) in _overlay)
                result[name] = value;
        }
        return result;
    }

    /// <summary>This session's changes over the process environment (null = removed).</summary>
    public Dictionary<string, string?> SnapshotOverlay()
    {
        lock (_lock)
            return new Dictionary<string, string?>(_overlay, NameComparer);
    }

    /// <summary>This session's own values (the overlay without its removals).</summary>
    public Dictionary<string, string> GetOverrides()
    {
        var result = new Dictionary<string, string>(NameComparer);
        lock (_lock)
        {
            foreach (var (name, value) in _overlay)
            {
                if (value is not null) result[name] = value;
            }
        }
        return result;
    }

    // ps-bash's `cd` sets these on every directory change. A child that cares about the session's
    // directory is started IN it, so on Windows — where routing a native command through the
    // launcher costs a process start — they alone do not justify the launcher. They are still
    // passed whenever something else does.
    private static readonly string[] IgnoredForLauncher = ["PWD", "OLDPWD"];

    /// <summary>
    /// Whether a native command started from the runspace must be given this session's
    /// environment explicitly, because it differs from the process environment it would inherit.
    /// Compared by value: a save-and-restore (<c>$old = $env:X; …; $env:X = $old</c>) leaves an
    /// entry equal to the process's, which must not cost every later command a launcher.
    /// </summary>
    internal bool DiffersFromProcess
    {
        get
        {
            var ignorePwd = OperatingSystem.IsWindows();
            var refreshed = RefreshChanges();
            lock (_lock)
            {
                foreach (var (name, value) in _overlay)
                {
                    if (ignorePwd && Array.IndexOf(IgnoredForLauncher, name.ToUpperInvariant()) >= 0)
                        continue;
                    var processValue = System.Environment.GetEnvironmentVariable(name);
                    if (!string.Equals(value, processValue, StringComparison.Ordinal))
                        return true;
                }
                // The user's environment moved on from the process's (a tool installed since the daemon
                // started): a child that inherits the process block would miss it.
                foreach (var (name, value) in refreshed)
                {
                    if (_overlay.ContainsKey(name) || EngineReadNames.Contains(name)) continue;
                    if (!string.Equals(value, System.Environment.GetEnvironmentVariable(name), StringComparison.Ordinal))
                        return true;
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Whether this session changed the variables a bare command name is resolved with, so a
    /// name resolved against the process environment may name the wrong executable (or none).
    /// </summary>
    public bool OverridesSearchPath
    {
        get
        {
            var refreshed = RefreshChanges();
            lock (_lock)
                return Overrides("PATH") || (OperatingSystem.IsWindows() && Overrides("PATHEXT"));

            bool Overrides(string name) =>
                (_overlay.TryGetValue(name, out var value) || refreshed.TryGetValue(name, out value))
                && !string.Equals(value, System.Environment.GetEnvironmentVariable(name), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Resolves a bare command name (no directory part) against this session's <c>PATH</c> (and
    /// <c>PATHEXT</c> on Windows). Null when <paramref name="name"/> has a directory part or no
    /// such executable exists on the session's search path.
    /// </summary>
    public string? ResolveExecutable(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(name))
            return null;

        var searchPath = Get("PATH");
        if (string.IsNullOrEmpty(searchPath)) return null;

        var isWindows = OperatingSystem.IsWindows();
        var extensions = isWindows
            ? (Get("PATHEXT") is { Length: > 0 } pathExt ? pathExt : ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        var hasExtension = isWindows &&
            extensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

        foreach (var rawDir in searchPath.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                if (!isWindows || hasExtension)
                {
                    var candidate = Path.Combine(dir, name);
                    if (IsExecutableFile(candidate)) return candidate;
                    if (!isWindows) continue;
                }
                foreach (var ext in extensions)
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (IsExecutableFile(candidate)) return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
            {
                // An unusable PATH entry is skipped, as every shell skips it.
            }
        }
        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        const UnixFileMode anyExecute =
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & anyExecute) != 0;
    }
}
