using System.Globalization;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>What one instance-directory sweep did, for the summary log line.</summary>
internal sealed record InstanceDirSweepResult(int Candidates, int Removed, int KeptRecent, int KeptLive, int Failed)
{
    public string Summary =>
        $"instance dir sweep: {Candidates} named instance dir(s); removed {Removed}, " +
        $"kept {KeptRecent} recently used and {KeptLive} with a live daemon" +
        (Failed > 0 ? $"; {Failed} could not be removed completely" : "");
}

/// <summary>
/// Removes the install directories of NAMED instances (<c>~/.beagle-term-&lt;name&gt;</c>) that
/// nobody has run for a long time, on the host this daemon runs on.
///
/// <para>
/// Every named instance that ever connected to a host — a dev build, an E2E run, a one-off
/// <c>--instance</c> — deployed a full payload (~100 MB self-contained) into a directory of its
/// own, and nothing ever removed one: a deploy only replaces its OWN instance's directory. So a
/// host that a developer's checkouts and test runs connected to collected one payload per
/// instance name, forever. Whichever daemon starts on the host looks after the others.
/// </para>
/// <para>
/// Conservative on purpose — deleting a live install is the one outcome that must never happen:
/// <list type="bullet">
///   <item>Never the default instance's <c>~/.beagle-term</c>, and never this daemon's own directory.</item>
///   <item>Only a directory that looks like an install: it holds a version marker, a daemon log or
///     a daemon binary. Anything else named <c>.beagle-term-*</c> (the deploy-lock directories
///     among them) is not ours to judge.</item>
///   <item>Only when its newest sign of use — the directory itself, its version markers, its
///     <c>server.log</c> (which a running daemon keeps appending to) — is older than the
///     retention (<see cref="RetentionDaysEnvVar"/>, 30 days).</item>
///   <item>Only when no process of that instance is running: no pid file in its socket directory
///     naming a live process, and no process whose command line names its install directory
///     (a daemon or an <c>--attach</c> relay of that instance). Where that cannot be checked
///     (no <c>/proc</c>), nothing is removed.</item>
/// </list>
/// With the install directory go that instance's stale deploy lock and its startup log in
/// <c>/tmp</c>. Its transcripts and databases are core data and are left alone. Every removal and every failure is logged; nothing throws.
/// <c>BEAGLE_INSTANCE_DIR_SWEEP=off</c> switches it off.
/// </para>
/// </summary>
internal static class InstanceDirSweeper
{
    internal const string EnvVar = "BEAGLE_INSTANCE_DIR_SWEEP";
    internal const string RetentionDaysEnvVar = "BEAGLE_INSTANCE_DIR_RETENTION_DAYS";
    internal const int DefaultRetentionDays = 30;
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(90);

    /// <summary>Files whose mtime says the instance was used: version markers and the daemon log.</summary>
    internal static readonly string[] UseMarkers = [".version", ".version-fd", "server.log", "server.log.1"];

    /// <summary>Files that make a directory an install at all.</summary>
    internal static readonly string[] InstallMarkers =
        [".version", ".version-fd", "server.log", "workspace-server", "BeagleTerm.SessionServer.dll"];

    internal static bool IsEnabled(string? value) =>
        !string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    internal static TimeSpan ParseRetention(string? raw) =>
        TimeSpan.FromDays(long.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var d) && d > 0
            ? Math.Min(d, 3650)
            : DefaultRetentionDays);

    /// <summary>
    /// The instance name a directory under home belongs to, or null when it is not a named
    /// instance's install directory name (the default's, a deploy lock, anything else).
    /// </summary>
    internal static string? InstanceOf(string dirName)
    {
        var prefix = BeagleTermPaths.DefaultServerDirName + "-";
        if (!dirName.StartsWith(prefix, StringComparison.Ordinal)) return null;
        if (dirName.EndsWith(".deploy.lock", StringComparison.Ordinal)) return null;
        var name = dirName[prefix.Length..];
        // Only a name the rule would have produced: ServerDirNameFor(name) must give this exact
        // directory back, so ".beagle-term-Foo" or ".beagle-term-" is never mistaken for one.
        if (name.Length == 0 || !string.Equals(BeagleTermPaths.Normalize(name), name, StringComparison.Ordinal)) return null;
        if (string.Equals(name, BeagleTermPaths.DefaultInstance, StringComparison.Ordinal)) return null;
        return string.Equals(BeagleTermPaths.ServerDirNameFor(name), dirName, StringComparison.Ordinal) ? name : null;
    }

    /// <summary>
    /// One pass over <paramref name="home"/>. <paramref name="isLive"/> answers whether any process
    /// of an instance (name, install directory path) is running; it is asked only about a
    /// directory that is otherwise removable. <paramref name="removeExtras"/> removes what goes
    /// with a removed instance (lock, startup log).
    /// </summary>
    internal static InstanceDirSweepResult Sweep(
        string home, string ownInstance, TimeSpan retention, DateTime nowUtc,
        Func<string, string, bool> isLive, Action<string> log, Action<string, string>? removeExtras = null)
    {
        var own = BeagleTermPaths.ServerDirNameFor(ownInstance);
        var cutoff = nowUtc - retention;
        int candidates = 0, removed = 0, recent = 0, live = 0, failed = 0;

        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(home, BeagleTermPaths.DefaultServerDirName + "-*").ToList(); }
        catch (Exception ex)
        {
            log($"instance dir sweep skipped: cannot list {home}: {ex.GetType().Name}: {ex.Message}");
            return new InstanceDirSweepResult(0, 0, 0, 0, 0);
        }

        foreach (var path in dirs)
        {
            var dirName = Path.GetFileName(path);
            if (string.Equals(dirName, own, StringComparison.Ordinal)) continue;
            if (InstanceOf(dirName) is not { } instance) continue;

            try
            {
                var info = new DirectoryInfo(path);
                // A symlink is someone's arrangement, never our install: leave it and its target.
                if (info.LinkTarget is not null) continue;
                if (!InstallMarkers.Any(m => Path.Exists(Path.Combine(path, m)))) continue;
                candidates++;

                var lastUse = LastUse(path, info);
                if (lastUse >= cutoff) { recent++; continue; }
                if (isLive(instance, path)) { live++; continue; }

                try
                {
                    Directory.Delete(path, recursive: true);
                    removed++;
                    log($"instance dir sweep: removed {path} (instance '{instance}', last used {lastUse:yyyy-MM-dd}, no live daemon)");
                }
                catch (Exception ex)
                {
                    failed++;
                    log($"instance dir sweep: could not remove {path}: {ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                try { removeExtras?.Invoke(instance, dirName); }
                catch (Exception ex) { log($"instance dir sweep: cleanup after '{instance}' failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            catch (Exception ex)
            {
                failed++;
                log($"instance dir sweep: skipped {path}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return new InstanceDirSweepResult(candidates, removed, recent, live, failed);
    }

    /// <summary>The newest of the directory's own mtime and its use markers' mtimes.</summary>
    internal static DateTime LastUse(string path, DirectoryInfo info)
    {
        var newest = info.LastWriteTimeUtc;
        foreach (var marker in UseMarkers)
        {
            var file = new FileInfo(Path.Combine(path, marker));
            if (file.Exists && file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
        }
        return newest;
    }

    /// <summary>
    /// Schedules one sweep of this user's home after <see cref="StartupDelay"/>, on a
    /// Lowest-priority background thread. Linux only (the hosts named instances deploy to, and
    /// the only place the liveness check can read <c>/proc</c>); returns at once.
    /// </summary>
    public static void ScheduleAfterStartup()
    {
        if (!OperatingSystem.IsLinux() || !IsEnabled(Environment.GetEnvironmentVariable(EnvVar))) return;
        _ = Task.Delay(StartupDelay).ContinueWith(static _ =>
        {
            var thread = new Thread(RunOnce)
            {
                IsBackground = true,
                Priority = ThreadPriority.Lowest,
                Name = "instance-dir-sweep",
            };
            thread.Start();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void RunOnce()
    {
        void Log(string m)
        {
            try { ServerLog.Log(m, "instance-sweep"); } catch { /* best effort */ }
        }

        try
        {
            if (!Directory.Exists("/proc/self"))
            {
                Log("instance dir sweep skipped: no /proc, so a live daemon cannot be ruled out");
                return;
            }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) return;
            var result = Sweep(home, BeagleTermPaths.InstanceName,
                ParseRetention(Environment.GetEnvironmentVariable(RetentionDaysEnvVar)), DateTime.UtcNow,
                IsInstanceLive, Log, (instance, dirName) => RemoveExtras(home, instance, dirName, Log));
            if (result.Candidates > 0) Log(result.Summary);
        }
        catch (Exception ex)
        {
            Log($"instance dir sweep failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether any process of <paramref name="instance"/> is running: a pid file in one of its
    /// socket directories naming a live pid, or a process whose command line names its install
    /// directory. Any doubt (an unreadable <c>/proc</c> entry is just skipped; a failed scan is
    /// "live") answers yes.
    /// </summary>
    internal static bool IsInstanceLive(string instance, string installDir)
    {
        try
        {
            foreach (var dir in SocketDirectoriesFor(instance))
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var pidFile in Directory.EnumerateFiles(dir, "*.pid"))
                {
                    if (int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid) && pid > 0 &&
                        Directory.Exists($"/proc/{pid}"))
                        return true;
                }
            }
            return AnyProcessNames(installDir.TrimEnd('/') + "/", "/proc");
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// True when any <c>&lt;procRoot&gt;/&lt;pid&gt;/cmdline</c> contains <paramref name="needle"/>
    /// (the install directory with a trailing slash, so <c>.beagle-term-dev/</c> never matches
    /// <c>.beagle-term-dev2/</c>). An entry that cannot be read is skipped: it is a process that
    /// exited mid-scan or one this user cannot see, and a daemon of this user's is always visible.
    /// </summary>
    internal static bool AnyProcessNames(string needle, string procRoot)
    {
        var bytes = Encoding.UTF8.GetBytes(needle);
        var self = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        foreach (var dir in Directory.EnumerateDirectories(procRoot))
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0 || !name.All(char.IsAsciiDigit) || name == self) continue;
            byte[] cmdline;
            try { cmdline = File.ReadAllBytes(Path.Combine(dir, "cmdline")); }
            catch { continue; }
            if (cmdline.AsSpan().IndexOf(bytes) >= 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Where <paramref name="instance"/>'s daemon could have put its socket and pid file: the
    /// runtime directory and the temp fallback, each with the full and the compacted instance
    /// suffix (<see cref="SocketPathBuilder"/>'s rule; never a second copy of it).
    /// </summary>
    internal static IEnumerable<string> SocketDirectoriesFor(string instance)
    {
        var suffixes = new[]
        {
            SocketPathBuilder.InstanceSuffixFor(instance),
            SocketPathBuilder.CompactInstanceSuffixFor(instance),
        };
        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var user = Environment.GetEnvironmentVariable("UID") ?? Environment.UserName;
        foreach (var suffix in suffixes.Distinct())
        {
            if (!string.IsNullOrEmpty(xdg)) yield return Path.Combine(xdg, $"beagle-term{suffix}");
            yield return Path.Combine(Path.GetTempPath(), $"beagle-term-{user}{suffix}");
            // A remote start's prologue always uses /tmp, whatever TMPDIR says.
            yield return $"/tmp/beagle-term-{user}{suffix}";
        }
    }

    /// <summary>
    /// What goes with a removed instance: its stale deploy lock and startup logs — incidental files
    /// that mean nothing without the install. Its transcripts are NOT removed: they are the record of
    /// the user's sessions, not a byproduct of the install, and only their own retention or the
    /// user's own close may delete them.
    /// </summary>
    private static void RemoveExtras(string home, string instance, string dirName, Action<string> log)
    {
        void Try(string what, Action act)
        {
            try { act(); }
            catch (Exception ex) { log($"instance dir sweep: could not remove {what}: {ex.GetType().Name}: {ex.Message}"); }
        }

        var lockDir = Path.Combine(home, dirName + ".deploy.lock");
        if (Directory.Exists(lockDir)) Try(lockDir, () => Directory.Delete(lockDir, recursive: true));

        // The startup log now lives in the install directory and goes with it; these are where builds before that kept
        // it, left behind on hosts they deployed to.
        var uid = new LinuxRuntimeTempHost().EffectiveUid.ToString(CultureInfo.InvariantCulture);
        foreach (var log1 in new[] { $"/tmp/beagle-term-daemon-{uid}-{instance}.log", $"/tmp/beagle-term-daemon-{uid}-{instance}.log.1" })
            if (File.Exists(log1)) Try(log1, () => File.Delete(log1));

        log($"instance dir sweep: removed the deploy lock and startup log left by '{instance}'");
    }
}
