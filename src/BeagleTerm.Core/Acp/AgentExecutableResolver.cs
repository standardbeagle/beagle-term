using System.Diagnostics;
using BeagleTerm.Utilities;

namespace BeagleTerm.Acp;

/// <summary>
/// Resolves a bare agent command name to an absolute path, using the PATH the user's own
/// shell would have, not merely the one this process inherited.
/// <para>
/// The session server is a daemon. On a WSL host it is started through a non-interactive
/// <c>wsl.exe</c> invocation, and it spawns agents with <see cref="ProcessStartInfo"/> — a
/// direct exec, no shell involved. Modern CLI installers routinely append their bin directory
/// to <c>~/.bashrc</c> alone, which bash sources only for INTERACTIVE shells: not for login
/// shells, and not for the daemon. Measured on this project's WSL host, with opencode
/// installed and working in the user's terminal:
/// </para>
/// <code>
///   non-interactive : NOTFOUND
///   login           : NOTFOUND
///   interactive     : /home/dev/.opencode/bin/opencode
/// </code>
/// <para>
/// So `/acp opencode` failed to launch on a machine where the user runs opencode daily. This
/// closes that gap by asking the user's shell what its PATH is, once, and searching it.
/// </para>
/// <para>
/// Windows has the same disease with a different cause: a process inherits PATH at creation,
/// so a directory added by an installer afterwards is present for the user and absent here
/// until a restart. Measured on this machine, <c>%USERPROFILE%\.opencode\bin</c> is in the User
/// PATH and missing from the process PATH. There the supplement is the live User and Machine
/// PATH rather than a shell probe.
/// </para>
/// </summary>
public static class AgentExecutableResolver
{
    /// <summary>
    /// How long a resolve waits for the user's shell to report. The probe itself is shared and
    /// keeps running past this (<see cref="UserShellEnvironment"/>); a resolve that gives up here
    /// falls back to the command unchanged, and the next one finds the answer cached.
    /// </summary>
    private static readonly TimeSpan ShellPathWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Returns an absolute path for <paramref name="command"/> when one can be found, or the
    /// command unchanged so the caller's normal "not found" error still surfaces.
    /// </summary>
    /// <remarks>
    /// A command containing a directory separator is already a path and is returned untouched.
    /// A command found on the current process PATH is returned untouched too — the common case
    /// costs nothing and behaviour is unchanged wherever it already worked.
    /// </remarks>
    public static string Resolve(string command, Action<string>? logger = null)
        => Resolve(command, logger, ReadPathScope);

    /// <summary>
    /// <see cref="Resolve(string, Action{string}?)"/> with the Windows User/Machine PATH read
    /// through <paramref name="readPathScope"/>. Test seam: those scopes live in the registry,
    /// and the test that covered them used to WRITE the developer's real User PATH to get a
    /// directory into it — a crash mid-test left it there, and every run raced any other process
    /// reading or writing that key. Per call rather than a static, so nothing a test injects can
    /// reach a concurrent production resolve.
    /// </summary>
    internal static string Resolve(string command, Action<string>? logger,
        Func<EnvironmentVariableTarget, string?> readPathScope)
    {
        if (string.IsNullOrWhiteSpace(command))
            return command;

        // Already a path — the caller told us exactly what to run.
        if (command.Contains('/') || command.Contains('\\'))
            return command;

        // Fast path: whatever this process already inherited. Unchanged wherever it worked.
        if (FindOnPath(command, SplitPath(Environment.GetEnvironmentVariable("PATH"))) is { } onPath)
            return onPath;

        foreach (var dir in GetSupplementalPathEntries(logger, readPathScope))
        {
            if (FindInDirectory(command, dir) is not { } resolved) continue;
            logger?.Invoke($"resolved {CommandLog.Program(command)} outside the inherited PATH: {resolved}");
            return resolved;
        }

        return command;
    }

    /// <summary>
    /// PATH entries the user has but this process did not inherit.
    /// <para>
    /// Windows: the User and Machine PATH read live from the environment. A process inherits
    /// PATH at creation, so anything installed after the backend started — or after whatever
    /// long-lived shell launched it — is missing from the inherited copy while being present
    /// for the user. Measured on this machine: <c>%USERPROFILE%\.opencode\bin</c> is in the
    /// User PATH and absent from the process PATH.
    /// </para>
    /// <para>
    /// Unix: the user's shell PATH, which is the only place a ~/.bashrc export appears.
    /// </para>
    /// </summary>
    private static string[] GetSupplementalPathEntries(Action<string>? logger,
        Func<EnvironmentVariableTarget, string?> readPathScope)
    {
        if (OperatingSystem.IsWindows())
        {
            // Not cached: the registry read is cheap and picks up an install made while the
            // app was running, which is exactly the case that motivates this.
            return
            [
                .. SplitPath(readPathScope(EnvironmentVariableTarget.User)),
                .. SplitPath(readPathScope(EnvironmentVariableTarget.Machine)),
            ];
        }

        return GetShellPathEntries(logger);
    }

    /// <summary>The live PATH of one scope (User / Machine), or null if it cannot be read.</summary>
    private static string? ReadPathScope(EnvironmentVariableTarget target)
    {
        // Reading User/Machine scope hits the registry, which can throw under a restricted
        // token or a stripped-down service account. A failure here must not fail the spawn.
        try { return Environment.GetEnvironmentVariable("PATH", target); }
        catch { return null; }
    }

    /// <summary>Clears the shared shell environment and its seams. Test seam.</summary>
    internal static void ResetCacheForTest() => UserShellEnvironment.ResetForTest();

    /// <summary>Installs a shell PATH as if the user's shell had reported it. Test seam.</summary>
    internal static void SetCacheForTest(string[] entries) =>
        UserShellEnvironment.SetForTest(new Dictionary<string, string>
        {
            ["PATH"] = string.Join(Path.PathSeparator, entries),
        });

    /// <summary>
    /// Splits a PATH value into existing directory entries, dropping blanks so an empty
    /// element (which POSIX reads as "current directory") never turns into a cwd search.
    /// </summary>
    internal static string[] SplitPath(string? path) =>
        string.IsNullOrEmpty(path)
            ? []
            : path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Finds an executable file named <paramref name="command"/> in the given directories.</summary>
    internal static string? FindOnPath(string command, IEnumerable<string> directories)
    {
        foreach (var dir in directories)
        {
            if (FindInDirectory(command, dir) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>
    /// Looks for <paramref name="command"/> in one directory, applying the platform's
    /// executable-suffix rules. On Windows a bare name is not a file name: `opencode` has to
    /// be tried as `opencode.exe`, `.cmd`, and the rest of PATHEXT, which is what the OS
    /// loader does when resolving a bare command itself.
    /// </summary>
    /// <remarks>
    /// On Windows a name WITHOUT an extension tries the PATHEXT suffixes before the bare file:
    /// npm installs a CLI as an extensionless sh script beside its <c>.cmd</c> shim
    /// (<c>%APPDATA%\npm\claude</c> + <c>claude.cmd</c>), and the extensionless one cannot be
    /// started — preferring it turned a working shim into "not a valid Win32 application".
    /// That is also what cmd does with a bare name. A name that HAS an extension is tried as
    /// given first.
    /// </remarks>
    internal static string? FindInDirectory(string command, string directory) =>
        FindInDirectory(command, directory, AgentStandIns.Current);

    /// <summary>
    /// <see cref="FindInDirectory(string, string)"/> under a given guard. In an E2E run a real agent CLI
    /// is passed over here, so neither a start nor an "is it installed" check can find one.
    /// </summary>
    internal static string? FindInDirectory(string command, string directory, AgentStandIns standIns)
    {
        var suffixes = ExecutableSuffixes();
        if (OperatingSystem.IsWindows() && !Path.HasExtension(command))
            suffixes = suffixes.Where(s => s.Length > 0).Append(string.Empty);

        foreach (var suffix in suffixes)
        {
            string candidate;
            try { candidate = Path.Combine(directory, command + suffix); }
            catch { return null; } // malformed PATH entry — skip rather than fail the whole spawn

            if (File.Exists(candidate) && IsRunnable(candidate) && standIns.MayResolveTo(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// On Unix a file is a candidate only if something may execute it — what execvp does when it walks
    /// PATH. Without this a stray non-executable file (an empty `~/.local/bin/env`) shadowed the real
    /// binary later on PATH, and the spawn of it died at once with EACCES (exit 13). Windows decides
    /// runnability by extension, which the suffix list already encodes.
    /// </summary>
    private static bool IsRunnable(string path)
    {
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            return (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Suffixes to try, most-specific-first. Always includes the empty suffix so an exact file
    /// name still matches (and so Unix, which has no suffix convention, tries only that).
    /// </summary>
    internal static IEnumerable<string> ExecutableSuffixes()
    {
        yield return string.Empty;

        if (!OperatingSystem.IsWindows())
            yield break;

        var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = string.IsNullOrWhiteSpace(pathExt)
            ? [".COM", ".EXE", ".BAT", ".CMD"]   // documented default when PATHEXT is unset
            : SplitPath(pathExt);

        foreach (var ext in extensions)
            yield return ext.StartsWith('.') ? ext : "." + ext;
    }

    /// <summary>
    /// The PATH entries the user's interactive shell reports (<see cref="UserShellEnvironment"/>),
    /// or none when it has not answered within <see cref="ShellPathWait"/>.
    /// </summary>
    internal static string[] GetShellPathEntries(Action<string>? logger) =>
        UserShellEnvironment.WaitFor(ShellPathWait, logger)?.PathEntries ?? [];
}
