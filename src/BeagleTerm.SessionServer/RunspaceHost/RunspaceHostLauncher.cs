using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// Starts runspace hosts (docs/design/live-upgrade.md §11.2, §11.5, §11.7): installs this build's copy
/// outside the install directory, starts one host per session from it, connects, and keeps count. The
/// daemon's one instance is <see cref="Current"/>; null means runspaces are built in the daemon.
/// </summary>
internal sealed class RunspaceHostLauncher
{
    /// <summary><c>off</c>/<c>0</c>/<c>false</c>: runspaces in the daemon. <c>on</c>: in hosts.</summary>
    internal const string EnvVar = "BEAGLE_PS_HOST";
    internal const string MaxEnvVar = "BEAGLE_PS_HOST_MAX";
    internal const string MemoryEnvVar = "BEAGLE_PS_HOST_MEMORY_MB";
    internal const string OrphanEnvVar = "BEAGLE_PS_HOST_ORPHAN_SECONDS";
    internal const string HostDirName = BeagleTermPaths.RunspaceHostFolderName;
    internal const string InUsePrefix = ".inuse-";
    internal const int DefaultMaxHosts = 32;
    internal const int DefaultMemoryMb = 2048;

    /// <summary>What is not copied: payloads for other machines, the PTY host, the GUI's web root, older copies.</summary>
    internal static readonly string[] ExcludedTopDirs =
        ["linux-x64", "linux-x64-fd", "session-server", "ptyhost", "tbl", HostDirName, "wwwroot", "agent-plugin", "publish"];

    /// <summary>How long a started host may take to accept its pipe, and to say welcome (it builds its runspace first).</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan WelcomeTimeout = TimeSpan.FromSeconds(90);

    internal sealed record Options(int MaxHosts, int MemoryMb, int OrphanSeconds, string SourceDir, string InstallRoot, string[] ExtraArgs)
    {
        public string LogDir => Path.Combine(InstallRoot, "logs");
    }

    private static RunspaceHostLauncher? _current;
    private readonly object _lock = new();
    private readonly HashSet<HostedRunspace> _live = new();
    private string? _installed;
    private int _reserved;

    public RunspaceHostLauncher(Options options) => Settings = options;

    public Options Settings { get; }

    /// <summary>The daemon's launcher, or null when runspaces are built in the daemon.</summary>
    public static RunspaceHostLauncher? Current => Volatile.Read(ref _current);

    public static void Configure(RunspaceHostLauncher? launcher)
    {
        Volatile.Write(ref _current, launcher);
        if (launcher is not null)
            ServerLog.Log($"ps-host: PowerShell sessions run in runspace hosts (max {launcher.Settings.MaxHosts}, " +
                $"{launcher.Settings.MemoryMb} MB each)", "ps-host");
    }

    /// <summary>
    /// The real daemon's options, or null when <see cref="EnvVar"/> keeps runspaces in the daemon.
    /// <paramref name="defaultOn"/> is what an unset variable means.
    /// </summary>
    public static Options? FromEnvironment(bool defaultOn)
    {
        var setting = Environment.GetEnvironmentVariable(EnvVar)?.Trim().ToLowerInvariant();
        var on = setting switch
        {
            "off" or "0" or "false" or "no" => false,
            "on" or "1" or "true" or "yes" => true,
            _ => defaultOn,
        };
        return on ? Read() : null;
    }

    /// <summary>The options as the environment sets them, whether or not PowerShell sessions run in hosts: remote terminals always do.</summary>
    internal static Options Read()
    {
        static int Int(string name, int fallback, int min) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v >= min ? v : fallback;
        return new Options(
            Int(MaxEnvVar, DefaultMaxHosts, 1),
            Int(MemoryEnvVar, DefaultMemoryMb, 256),
            Int(OrphanEnvVar, (int)RunspaceHostMain.DefaultOrphanTimeout.TotalSeconds, 5),
            AppContext.BaseDirectory,
            Path.Combine(BeagleTermPaths.ProgramCopiesDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current), HostDirName),
            []);
    }

    /// <summary>
    /// Clears the folder the copies were in before <see cref="BeagleTermPaths.ProgramCopiesDirectoryFor(string?, PathSettings)"/>.
    /// Whether or not runspace hosts are on now: they may have been.
    /// </summary>
    internal static void PruneFormerCopies()
    {
        var former = Path.Combine(BeagleTermPaths.DataDirectory, HostDirName);
        var now = Path.Combine(BeagleTermPaths.ProgramCopiesDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current), HostDirName);
        if (string.Equals(former, now, StringComparison.OrdinalIgnoreCase)) return;
        PruneCopies(new Options(0, 0, 0, "", former, []));
    }

    /// <summary>Hosts this launcher started that are still live (spares included).</summary>
    public int LiveCount { get { lock (_lock) return _live.Count + _reserved; } }

    /// <summary>
    /// Starts a host for <paramref name="spec"/> and connects to it once its runspace is built. Throws when
    /// the limit is reached (<see cref="RunspaceHostLimitException"/>) or the host cannot be had; the
    /// caller then builds the runspace in the daemon, as before.
    /// </summary>
    public async Task<HostedRunspace> LaunchAsync(SpareHostSpec spec, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_live.Count + _reserved >= Settings.MaxHosts)
                throw new RunspaceHostLimitException($"{Settings.MaxHosts} runspace hosts are running ({MaxEnvVar})");
            _reserved++;
        }
        var reserved = true;
        try
        {
            var sw = Stopwatch.StartNew();
            var dir = await Task.Run(EnsureInstalled, ct).ConfigureAwait(false);
            // The daemon's user-shell answer, waited for exactly as a session in the daemon waits
            // (SessionManagerInstance.ShellEnvironmentWait), and passed on: a host never probes.
            var shell = await Task.Run(() => UserShellEnvironment.WaitFor(SessionManagerInstance.ShellEnvironmentWait,
                m => ServerLog.Log(m, "shell-env")), ct).ConfigureAwait(false);
            var sessionId = Guid.NewGuid().ToString("N");
            var hostId = RunspaceHostProtocol.NewHostId();
            var pipe = HostPipeEndpoint.For(RunspaceHostProtocol.PipeName(BeagleTermPaths.InstanceName, Environment.UserName, hostId));
            var process = Start(dir, pipe, sessionId, hostId, spec, shell);
            var started = sw.ElapsedMilliseconds;
            RunspaceHostClient? client = null;
            try
            {
                client = await ConnectAsync(pipe, process, ct).ConfigureAwait(false);
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                HostPipeEndpoint.Remove(pipe);
                throw;
            }
            var hosted = new HostedRunspace(client, process) { OnEnded = Forget };
            lock (_lock)
            {
                _reserved--;
                reserved = false;
                _live.Add(hosted);
            }
            ServerLog.Log($"ps-host: session {sessionId[..8]} in pid {process.Id} ready in {sw.ElapsedMilliseconds}ms " +
                $"(start {started}ms)", "ps-host");
            return hosted;
        }
        finally
        {
            if (reserved) lock (_lock) _reserved--;
        }
    }

    /// <summary>A host this launcher did not start (handed over by a predecessor) counts against the limit too.</summary>
    public void Track(HostedRunspace hosted)
    {
        lock (_lock) _live.Add(hosted);
        hosted.OnEnded = Forget;
    }

    private void Forget(HostedRunspace hosted)
    {
        lock (_lock) _live.Remove(hosted);
    }

    private static async Task<RunspaceHostClient> ConnectAsync(string pipe, Process process, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < StartTimeout)
        {
            if (process.HasExited) throw new IOException($"the runspace host exited at start ({process.ExitCode})");
            var client = await RunspaceHostClient.ConnectAsync(pipe, 0, TimeSpan.FromMilliseconds(250), WelcomeTimeout, ct).ConfigureAwait(false);
            if (client is not null) return client;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("the runspace host did not open its pipe");
    }

    private Process Start(string dir, string pipe, string sessionId, string hostId, SpareHostSpec spec, UserShellEnvironment.Snapshot? shell)
    {
        var argv = new List<string>(Program(dir))
        {
            RunspaceHostProtocol.Mode, "--pipe", pipe, "--session-id", sessionId,
            "--orphan-seconds", Settings.OrphanSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        argv.AddRange(Settings.ExtraArgs);
        return StartProcess(Settings, argv, $"pshost-{hostId}.log", env =>
        {
            env[RunspaceHostMain.DefaultRcEnvVar] = spec.DefaultPsBashRc is { } rc ? Convert.ToBase64String(Encoding.UTF8.GetBytes(rc)) : null;
            env[RunspaceHostMain.ShellEnvVar] = RunspaceHostMain.WriteShellSnapshot(shell);
            if (spec.Environment is { } extra)
                foreach (var (k, v) in extra) env[k] = v;
        });
    }

    /// <summary>Starts a host process that outlives this one: no window, no console of ours, its own log under the copies' folder.</summary>
    internal static Process StartProcess(Options settings, List<string> argv, string logName, Action<IDictionary<string, string?>>? more = null)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // Where the daemon runs (LaunchDirectory.ForDaemon), as the successor of a live upgrade: never an
            // install directory (it would pin it), never under ~ (a tool claiming same-named processes by
            // working directory would stop all but one of these). The session's own location is home, set
            // by PowerShellHost, and its native commands start there.
            WorkingDirectory = LaunchDirectory.ForDaemon(),
            // Our ends are closed at once: the host writes to no console, and must not hold the
            // daemon's (a bridge reading the daemon's stdout would never see it end).
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is { } setsid)
        {
            // Its own session: a signal to the daemon's process group must not reach a runspace.
            psi.FileName = setsid;
            foreach (var a in argv) psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = argv[0];
            foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        }

        var env = psi.Environment;
        // The managed heap is bounded per session: a runaway session fails in its own process.
        env["DOTNET_GCHeapHardLimit"] = ((long)settings.MemoryMb * 1024 * 1024).ToString("X");
        // One heap, not one per core: a host is one session, and server GC would multiply its footprint.
        env["DOTNET_gcServer"] = "0";
        Directory.CreateDirectory(settings.LogDir);
        env[ServerLog.PathOverrideEnvVar] = Path.Combine(settings.LogDir, logName);
        more?.Invoke(env);
        GlobalizationFallback.ApplyTo(env);
        // Its runtime endpoints in the private runtime temp directory, not the shared $TMPDIR; it gives the
        // session the user's TMPDIR back at startup (RuntimeTempAdoption).
        RuntimeTempDirectory.ApplyTo(env, PathSettings.Current);

        var process = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("the host process did not start");
        try { process.StandardInput.Close(); process.StandardOutput.Close(); process.StandardError.Close(); } catch { }
        return process;
    }

    /// <summary>
    /// How to run the session server from <paramref name="dir"/>: the apphost of the same name as this
    /// daemon's when there is one (Windows, a self-contained payload), else <c>dotnet &lt;dll&gt;</c>.
    /// </summary>
    internal static string[] Program(string dir)
    {
        // This daemon's own apphost (BeagleTerm.SessionServer[.exe], or workspace-server on a remote
        // host), when the copy has it: the same way of starting as the daemon's own.
        if (Environment.ProcessPath is { } self
            && Path.GetFileNameWithoutExtension(self) is "BeagleTerm.SessionServer" or "workspace-server"
            && File.Exists(Path.Combine(dir, Path.GetFileName(self))))
            return [Path.Combine(dir, Path.GetFileName(self))];
        return [Muxer(), Path.Combine(dir, "BeagleTerm.SessionServer.dll")];
    }

    private static string Muxer()
    {
        var self = Environment.ProcessPath;
        if (self is not null && Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return self;
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
        {
            var candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }
        return BeagleTerm.Utilities.LaunchDirectory.Program("dotnet");
    }

    // ---- the copy ------------------------------------------------------------------------------

    /// <summary>This build's copy, installed on first use (once per process, retried after a failure).</summary>
    public string EnsureInstalled()
    {
        lock (_lock)
        {
            if (_installed is { } done && Directory.Exists(done)) return done;
        }
        var dir = Install(Settings);
        lock (_lock) _installed = dir;
        return dir;
    }

    /// <summary>The files a copy holds, relative to <paramref name="source"/>, in a stable order.</summary>
    internal static List<string> FilesToCopy(string source) =>
        Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(source, f).Replace('\\', '/'))
            .Where(rel =>
            {
                var top = rel.Split('/')[0];
                if (rel.Contains('/') && ExcludedTopDirs.Contains(top, StringComparer.OrdinalIgnoreCase)) return false;
                var name = Path.GetFileName(rel);
                return !name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith(InUsePrefix, StringComparison.Ordinal)
                    && !ProgramCopy.IsOwnFile(rel);
            })
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The copy's name: every file's path and size, and the bytes of what changes with every build of our
    /// own code (<c>BeagleTerm*.dll</c>, <c>*.deps.json</c>, <c>*.runtimeconfig.json</c>). Reading every byte
    /// of a 100-300 MB payload at each daemon start would cost more than the copy it decides.
    /// </summary>
    internal static string ContentHash(string source, IReadOnlyList<string> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rel in files)
        {
            var path = Path.Combine(source, rel);
            var info = new FileInfo(path);
            sha.AppendData(Encoding.UTF8.GetBytes($"{rel}\n{info.Length}\n"));
            var name = Path.GetFileName(rel);
            if (name.StartsWith("BeagleTerm", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                sha.AppendData(File.ReadAllBytes(path));
        }
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    internal static string Install(Options options, ProgramCopy.Steps? steps = null)
    {
        var source = options.SourceDir;
        if (!File.Exists(Path.Combine(source, "BeagleTerm.SessionServer.dll")))
            throw new FileNotFoundException($"the session server is not in {source}");
        var files = FilesToCopy(source);
        var hash = ContentHash(source, files);
        var target = Path.Combine(options.InstallRoot, hash);
        if (ProgramCopy.IsWhole(target, source, files)) return target;

        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(options.InstallRoot);
        var staging = Path.Combine(options.InstallRoot, ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        ProgramCopy.Make(source, files, "BeagleTerm.SessionServer.dll", target, staging, m => ServerLog.Log($"ps-host: {m}", "ps-host"), steps: steps);
        var bytes = files.Sum(rel => new FileInfo(Path.Combine(target, rel)).Length);
        ServerLog.Log($"ps-host: installed {files.Count} files ({bytes / (1024 * 1024)} MB) to {target} in {sw.ElapsedMilliseconds}ms", "ps-host");
        return target;
    }

    /// <summary>
    /// Removes copies no running host uses (a host marks its copy with <c>.inuse-&lt;pid&gt;</c>), leftover
    /// staging directories, and host logs older than a week. Never the copy this build would use.
    /// </summary>
    internal static void PruneCopies(Options options, string? keep = null)
    {
        if (!Directory.Exists(options.InstallRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(options.InstallRoot))
        {
            var name = Path.GetFileName(dir);
            if (name == "logs" || keep is not null && Path.GetFullPath(dir) == Path.GetFullPath(keep)) continue;
            try
            {
                if (name.StartsWith(".staging-", StringComparison.Ordinal))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromHours(1))
                        Directory.Delete(dir, recursive: true);
                    continue;
                }
                if (InUse(dir) || ProgramCopy.IsBeingFilled(dir)) continue;
                Directory.Delete(dir, recursive: true);
                ServerLog.Log($"ps-host: removed the unused copy {name}", "ps-host");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file still open on Windows: it is in use after all, or will be removed next start.
            }
        }
        var logs = Path.Combine(options.InstallRoot, "logs");
        if (!Directory.Exists(logs)) return;
        foreach (var log in Directory.EnumerateFiles(logs, "pshost-*"))
        {
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(log) > TimeSpan.FromDays(7)) File.Delete(log); }
            catch { }
        }
    }

    /// <summary>Whether a live process named by an <c>.inuse-&lt;pid&gt;</c> marker started no later than the marker was written.</summary>
    internal static bool InUse(string dir)
    {
        foreach (var marker in Directory.EnumerateFiles(dir, InUsePrefix + "*"))
        {
            if (!int.TryParse(Path.GetFileName(marker)[InUsePrefix.Length..], out var pid)) continue;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (process.HasExited) continue;
                var written = File.GetLastWriteTimeUtc(marker);
                // A reused pid belongs to a process that started after the marker was written.
                if (process.StartTime.ToUniversalTime() <= written.AddMinutes(1)) return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return false;
    }
}

/// <summary>The daemon already runs as many runspace hosts as it may (<c>BEAGLE_PS_HOST_MAX</c>).</summary>
internal sealed class RunspaceHostLimitException(string message) : Exception(message);

/// <summary>
/// A started runspace host that no session has adopted yet: the spare pool's item when runspaces live in
/// hosts (§11.5). Disposing it ends the host.
/// </summary>
internal sealed class SpareRunspaceHost(HostedRunspace runspace) : IDisposable
{
    public HostedRunspace Runspace { get; } = runspace;

    /// <summary>Adopted: the session owns the host now, and disposing this does nothing.</summary>
    public HostedRunspace Adopt()
    {
        Interlocked.Exchange(ref _adopted, 1);
        return Runspace;
    }

    private int _adopted;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _adopted, 1) == 1) return;
        _ = Runspace.StopAsync();
    }
}
