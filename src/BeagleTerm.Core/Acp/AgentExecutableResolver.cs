using System.Diagnostics;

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
    /// Cached interactive-shell PATH entries. The probe costs a shell startup, and the answer
    /// cannot change for the life of the daemon without the user editing their rc files.
    /// </summary>
    private static string[]? _shellPathEntries;
    private static readonly object ProbeLock = new();

    /// <summary>How long to wait for the shell to report its PATH before giving up.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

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
    {
        if (string.IsNullOrWhiteSpace(command))
            return command;

        // Already a path — the caller told us exactly what to run.
        if (command.Contains('/') || command.Contains('\\'))
            return command;

        // Fast path: whatever this process already inherited. Unchanged wherever it worked.
        if (FindOnPath(command, SplitPath(Environment.GetEnvironmentVariable("PATH"))) is { } onPath)
            return onPath;

        foreach (var dir in GetSupplementalPathEntries(logger))
        {
            if (FindInDirectory(command, dir) is not { } resolved) continue;
            logger?.Invoke($"resolved '{command}' outside the inherited PATH: {resolved}");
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
    private static string[] GetSupplementalPathEntries(Action<string>? logger)
    {
        if (OperatingSystem.IsWindows())
        {
            // Not cached: the registry read is cheap and picks up an install made while the
            // app was running, which is exactly the case that motivates this.
            return
            [
                .. SplitPath(SafeGetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)),
                .. SplitPath(SafeGetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)),
            ];
        }

        return GetShellPathEntries(logger);
    }

    private static string? SafeGetEnvironmentVariable(string name, EnvironmentVariableTarget target)
    {
        // Reading User/Machine scope hits the registry, which can throw under a restricted
        // token or a stripped-down service account. A failure here must not fail the spawn.
        try { return Environment.GetEnvironmentVariable(name, target); }
        catch { return null; }
    }

    /// <summary>Clears the cached shell PATH. Test seam.</summary>
    internal static void ResetCacheForTest()
    {
        lock (ProbeLock) _shellPathEntries = null;
    }

    /// <summary>Overrides the cached shell PATH so tests need no real shell. Test seam.</summary>
    internal static void SetCacheForTest(string[] entries)
    {
        lock (ProbeLock) _shellPathEntries = entries;
    }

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
    internal static string? FindInDirectory(string command, string directory)
    {
        foreach (var suffix in ExecutableSuffixes())
        {
            string candidate;
            try { candidate = Path.Combine(directory, command + suffix); }
            catch { return null; } // malformed PATH entry — skip rather than fail the whole spawn

            if (File.Exists(candidate))
                return candidate;
        }

        return null;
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
    /// Asks the user's shell for its PATH, as an INTERACTIVE shell — the only flavour that
    /// sources ~/.bashrc, which is where a large share of CLI installers put their bin dir.
    /// Returns an empty array if the shell cannot be run; the caller then falls back cleanly.
    /// </summary>
    private static string[] GetShellPathEntries(Action<string>? logger)
    {
        lock (ProbeLock)
        {
            if (_shellPathEntries is not null)
                return _shellPathEntries;

            _shellPathEntries = ProbeShellPath(logger);
            return _shellPathEntries;
        }
    }

    private static string[] ProbeShellPath(Action<string>? logger)
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (string.IsNullOrWhiteSpace(shell) || !File.Exists(shell))
            shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = shell,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // -i sources the interactive rc files; -l also picks up login-only exports.
            startInfo.ArgumentList.Add("-ilc");
            startInfo.ArgumentList.Add("printf %s \"$PATH\"");

            using var process = Process.Start(startInfo);
            if (process is null)
                return [];

            var stdout = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit((int)ProbeTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                logger?.Invoke($"shell PATH probe timed out after {ProbeTimeout.TotalSeconds}s");
                return [];
            }

            // An interactive shell may print banners/prompts to stderr; only stdout carries
            // the printf output, and the last line is the PATH even if rc files were chatty.
            var value = stdout.GetAwaiter().GetResult()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();

            return SplitPath(value);
        }
        catch (Exception ex)
        {
            logger?.Invoke($"shell PATH probe failed: {ex.Message}");
            return [];
        }
    }
}
