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

        // Windows resolution (PATHEXT, App Paths, shims) is handled by the OS loader and the
        // daemon there is not started through a shell that would differ from the user's.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return command;

        if (FindOnPath(command, SplitPath(Environment.GetEnvironmentVariable("PATH"))) is { } onPath)
            return onPath;

        var shellEntries = GetShellPathEntries(logger);
        if (shellEntries.Length == 0)
            return command;

        if (FindOnPath(command, shellEntries) is { } viaShell)
        {
            logger?.Invoke($"resolved '{command}' via the user's shell PATH: {viaShell}");
            return viaShell;
        }

        return command;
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
            string candidate;
            try { candidate = Path.Combine(dir, command); }
            catch { continue; } // malformed PATH entry — skip rather than fail the whole spawn

            if (File.Exists(candidate))
                return candidate;
        }

        return null;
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
