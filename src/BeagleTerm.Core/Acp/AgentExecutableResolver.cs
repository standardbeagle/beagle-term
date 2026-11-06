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
    /// Only a DEFINITIVE probe is cached here — one where the shell actually reported (or ran
    /// to completion without reporting). A probe that timed out says nothing about the PATH,
    /// and caching it for good pinned "no supplemental PATH" for the daemon's entire lifetime
    /// after one slow rc file.
    /// </summary>
    private static string[]? _shellPathEntries;

    /// <summary>
    /// When the last probe timed out, or null. A timed-out probe is not cached as an answer,
    /// but it IS remembered for <see cref="TimedOutProbeBackoff"/>: without that, a slow rc
    /// file cost the full probe timeout on EVERY resolve for the daemon's life — every agent
    /// spawn stalled for five seconds. The cost is now paid at most once per backoff window,
    /// after which the shell is asked again.
    /// </summary>
    private static DateTime? _probeTimedOutAt;
    private static readonly object ProbeLock = new();

    /// <summary>How long a timed-out shell probe is trusted as "empty" before re-probing.</summary>
    internal static readonly TimeSpan TimedOutProbeBackoff = TimeSpan.FromSeconds(60);

    /// <summary>Clock for the backoff. Test seam; null means <see cref="DateTime.UtcNow"/>.</summary>
    internal static Func<DateTime>? ClockForTest;

    private static DateTime Now => ClockForTest?.Invoke() ?? DateTime.UtcNow;

    /// <summary>Outcome of one shell probe. Test seam via <see cref="ProbeOverrideForTest"/>.</summary>
    internal readonly record struct ShellPathProbe(string[] Entries, bool Definitive);

    /// <summary>Replaces the real shell probe so tests need no shell. Reset after each test.</summary>
    internal static Func<Action<string>?, ShellPathProbe>? ProbeOverrideForTest;

    /// <summary>How long to wait for the shell to report its PATH before giving up.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long to keep draining stdout/stderr AFTER the shell has exited. Short, because the
    /// only thing still holding the pipes at that point is a process the shell backgrounded and
    /// left behind; the bytes we want were written before it exited.
    /// </summary>
    private static readonly TimeSpan PipeDrainTimeout = TimeSpan.FromSeconds(2);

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

    /// <summary>Clears the cached shell PATH and any probe override. Test seam.</summary>
    internal static void ResetCacheForTest()
    {
        lock (ProbeLock)
        {
            _shellPathEntries = null;
            _probeTimedOutAt = null;
            ProbeOverrideForTest = null;
            ClockForTest = null;
        }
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
    /// <remarks>
    /// On Windows a name WITHOUT an extension tries the PATHEXT suffixes before the bare file:
    /// npm installs a CLI as an extensionless sh script beside its <c>.cmd</c> shim
    /// (<c>%APPDATA%\npm\claude</c> + <c>claude.cmd</c>), and the extensionless one cannot be
    /// started — preferring it turned a working shim into "not a valid Win32 application".
    /// That is also what cmd does with a bare name. A name that HAS an extension is tried as
    /// given first.
    /// </remarks>
    internal static string? FindInDirectory(string command, string directory)
    {
        var suffixes = ExecutableSuffixes();
        if (OperatingSystem.IsWindows() && !Path.HasExtension(command))
            suffixes = suffixes.Where(s => s.Length > 0).Append(string.Empty);

        foreach (var suffix in suffixes)
        {
            string candidate;
            try { candidate = Path.Combine(directory, command + suffix); }
            catch { return null; } // malformed PATH entry — skip rather than fail the whole spawn

            if (File.Exists(candidate) && IsRunnable(candidate))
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
    /// Asks the user's shell for its PATH, as an INTERACTIVE shell — the only flavour that
    /// sources ~/.bashrc, which is where a large share of CLI installers put their bin dir.
    /// Returns an empty array if the shell cannot be run; the caller then falls back cleanly.
    /// </summary>
    internal static string[] GetShellPathEntries(Action<string>? logger)
    {
        lock (ProbeLock)
        {
            if (_shellPathEntries is not null)
                return _shellPathEntries;

            // A recent timeout: answer "nothing supplemental" without paying the probe again.
            // Bounded — once the backoff elapses the shell is asked afresh.
            var now = Now;
            if (_probeTimedOutAt is { } timedOutAt && now - timedOutAt < TimedOutProbeBackoff)
                return [];

            var override_ = ProbeOverrideForTest;
            var probe = override_ is not null ? override_(logger) : ProbeShellPath(logger);
            if (probe.Definitive)
            {
                _shellPathEntries = probe.Entries;
                _probeTimedOutAt = null;
            }
            else
            {
                _probeTimedOutAt = now;
            }
            return probe.Entries;
        }
    }

    private static ShellPathProbe ProbeShellPath(Action<string>? logger)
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
                return new ShellPathProbe([], Definitive: false);

            // Drain BOTH pipes concurrently. An interactive shell can be chatty on stderr
            // (banners, prompts, rc-file warnings); with stderr redirected but never read, a
            // shell that fills that pipe blocks on write and never exits — the probe then
            // "times out" on every daemon, for a shell that was one read away from finishing.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)ProbeTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                logger?.Invoke($"shell PATH probe timed out after {ProbeTimeout.TotalSeconds}s");
                // Not definitive: a slow rc file today says nothing about the PATH, so the
                // next resolve asks again rather than living with an empty answer forever.
                return new ShellPathProbe([], Definitive: false);
            }

            // The pipes close when the LAST writer closes them, and the shell is not necessarily
            // the last: an rc file that starts ssh-agent, keychain, or anything with `… &`
            // leaves a child holding the inherited write handles for the life of the session.
            // Reading unbounded after WaitForExit therefore parks this thread — inside
            // ProbeLock — forever, and every later agent spawn queues behind it. The exit is
            // bounded, so the drain must be too.
            if (!Task.WhenAll(stdout, stderr).Wait(PipeDrainTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                logger?.Invoke(
                    $"shell PATH probe exited but its output pipes stayed open for " +
                    $"{PipeDrainTimeout.TotalSeconds}s (a backgrounded rc-file child holds them); giving up");
                // Not definitive, for the same reason a timed-out probe is not: nothing was
                // learned about the PATH, so the next resolve asks again.
                return new ShellPathProbe([], Definitive: false);
            }

            // An interactive shell may print banners/prompts to stderr; only stdout carries
            // the printf output, and the last line is the PATH even if rc files were chatty.
            var value = stdout.GetAwaiter().GetResult()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();

            return new ShellPathProbe(SplitPath(value), Definitive: true);
        }
        catch (Exception ex)
        {
            logger?.Invoke($"shell PATH probe failed: {ex.Message}");
            return new ShellPathProbe([], Definitive: false);
        }
    }
}
