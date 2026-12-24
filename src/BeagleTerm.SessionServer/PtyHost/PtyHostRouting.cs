using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// Whether this daemon's terminals live in the PTY host, and the one connection to it
/// (docs/design/live-upgrade.md §10). On by default on Windows for the real daemon (the only way its
/// terminals can outlive it); off elsewhere, where descriptor passing does the same job, unless
/// <c>BEAGLE_PTY_HOST=on</c>. <c>BEAGLE_PTY_HOST=off</c> turns it off. A daemon that cannot reach or
/// start a host, or finds one it cannot drive, spawns its terminals itself exactly as before.
/// </summary>
internal static class PtyHostRouting
{
    internal const string EnvVar = "BEAGLE_PTY_HOST";
    internal const string PipeEnvVar = "BEAGLE_PTY_HOST_PIPE";
    internal const string HostDirName = "ptyhost";
    internal const string HostDll = "BeagleTerm.PtyHost.dll";

    internal sealed record Options(string PipeName, string SourceDir, string InstallRoot, string? LogPath, string[] ExtraArgs)
    {
        /// <summary>The plain pipe name the endpoint was made from, where a host of an earlier build listens; null when there is none.</summary>
        public string? PlainName { get; init; }

        // The plain name, not the endpoint: on Unix the endpoint is a socket path (HostPipeEndpoint), and its file name a
        // digest where the runtime directory is long. The lock keeps one name, for this build and the ones before it.
        public string LockPath => Path.Combine(InstallRoot, HostPipeEndpoint.Label(PlainName ?? PipeName) + ".lock");
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Options? _options;
    private static PtyHostClient? _client;
    private static DateTime _retryAfter;
    /// <summary>The host that runs speaks a protocol this build cannot. It keeps the terminals it has, unseen, until it ends.</summary>
    private static volatile bool _otherVersion;
    private static Timer? _logCheck;

    public static bool Enabled => Volatile.Read(ref _options) is not null;
    public static Options? Current => Volatile.Read(ref _options);

    /// <summary>The options the real daemon runs with, or null when the host is off for it.</summary>
    public static Options? FromEnvironment()
    {
        var setting = Environment.GetEnvironmentVariable(EnvVar)?.Trim().ToLowerInvariant();
        var on = setting switch
        {
            "off" or "0" or "false" => false,
            "on" or "1" or "true" => true,
            _ => OperatingSystem.IsWindows(),
        };
        if (!on) return null;
        var installRoot = Path.Combine(BeagleTermPaths.DataDirectory, HostDirName);
        var name = Environment.GetEnvironmentVariable(PipeEnvVar) is { Length: > 0 } p
            ? p
            : PtyHostProtocol.PipeName(BeagleTermPaths.InstanceName, Environment.UserName);
        // A given name too: a plain one is resolved here, once, and not by each side under its own TMPDIR.
        var pipe = HostPipeEndpoint.For(name);
        return new Options(pipe, Path.Combine(AppContext.BaseDirectory, HostDirName), installRoot,
            Path.Combine(installRoot, "ptyhost.log"), []) { PlainName = pipe == name ? null : name };
    }

    /// <summary>Turns routing on (or off, with null). Drops a connection to a different host.</summary>
    public static void Configure(Options? options)
    {
        Volatile.Write(ref _options, options);
        _retryAfter = DateTime.MinValue;
        _otherVersion = false;
        Interlocked.Exchange(ref _logCheck, options?.LogPath is { } log
            ? new Timer(CallbackGuard.ForTimer("pty host log check", m => ServerLog.Log(m), () => KeepLogWithinLimits(log)), null, TimeSpan.Zero, LogFiles.AgeCheckEvery)
            : null)?.Dispose();
        if (_client is { } c && (options is null || c.PipeName != options.PipeName))
        {
            _client = null;
            _ = c.DisposeAsync().AsTask();
        }
        if (options is not null) ServerLog.Log($"ptyhost: terminals go to the PTY host at {options.PipeName}");
    }

    /// <summary>
    /// The host bounds its own log while it runs (<see cref="BoundedLineLog"/>). This is for the times it does not: a
    /// host of an older build, which has no bound and runs until its last terminal ends, and no host at all.
    /// </summary>
    internal static void KeepLogWithinLimits(string path)
    {
        try
        {
            if (LogFiles.KeepWithinLimits(path, ServerLog.Files, ServerLog.Days, DateTime.UtcNow) is { } said)
                ServerLog.Log($"ptyhost: log: {said}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"ptyhost: the check for old log files could not finish ({ex.GetType().Name}); trying again later");
        }
    }

    private static readonly Lock TroubleLock = new();
    private static Action<string?>? _trouble;
    /// <summary>What was last found, whether anyone was told or not: crash recovery finds a host of another version before a listener is there.</summary>
    private static string? _standing;
    private static int _failures;

    /// <summary>
    /// Who is told that new terminals can't go to the host, in the user's words (<see cref="PtyHostTrouble"/>), and with null that
    /// they can. Told at once what was found before it listened.
    /// </summary>
    /// <param name="notLooked">Told instead when nothing was found yet: a notice still there is a previous server's, whose cause may
    /// be gone. The first terminal finds out. Without it that is told as null.</param>
    internal static void ReportTo(Action<string?>? trouble, Action? notLooked = null)
    {
        lock (TroubleLock)
        {
            _trouble = trouble;
            if (_client is { IsClosed: false }) trouble?.Invoke(null);
            else if (Enabled && _standing is { } said) trouble?.Invoke(said);
            else if (notLooked is not null) notLooked();
            else trouble?.Invoke(null);
        }
    }

    private static void Failed(Exception why)
    {
        lock (TroubleLock)
        {
            if (PtyHostTrouble.Explain(why, ++_failures) is not { } said) return;
            _standing = said;
            _trouble?.Invoke(said);
        }
    }

    /// <summary>For whoever could not pass it on the first time.</summary>
    private static void SayAgain()
    {
        lock (TroubleLock) { if (_standing is { } said) _trouble?.Invoke(said); }
    }

    /// <summary>The one way a connection becomes the daemon's own: from here on new terminals go to the host again.</summary>
    private static PtyHostClient Took(PtyHostClient client)
    {
        lock (TroubleLock)
        {
            _client = client;
            _otherVersion = false;
            _failures = 0;
            _standing = null;
            _trouble?.Invoke(null);
        }
        return client;
    }

    /// <summary>
    /// Not tried now: a start failed a moment ago, or the host that runs is one this process will never speak to. That one's
    /// end is seen here, and the next terminal starts a host of this build.
    /// </summary>
    private static bool Resting => _otherVersion ? LockHeld() : DateTime.UtcNow < _retryAfter;

    /// <summary>The connected host, starting it when none runs. Null when routing is off or the host cannot be had.</summary>
    public static async Task<PtyHostClient?> GetAsync(CancellationToken ct)
    {
        var options = Current;
        if (options is null) return null;
        if (_client is { IsClosed: false } live) return live;
        if (Resting) { SayAgain(); return null; }
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is { IsClosed: false } again) return again;
            // The start this waited for failed: its answer is this one's too, and not a second failure.
            if (Resting) return null;
            try
            {
                var client = await ConnectToRunningAsync(options, ct).ConfigureAwait(false);
                if (client is null)
                {
                    Start(options);
                    client = await ConnectWithRetryAsync(options.PipeName, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                }
                if (client is null) throw new TimeoutException("the PTY host did not come up");
                ServerLog.Log($"ptyhost: connected to pid {client.HostPid} (protocol {client.Protocol}; features {string.Join(",", client.Features)})");
                return Took(client);
            }
            catch (PtyHostIncompatibleException ex)
            {
                // The host keeps the terminals it has; this daemon spawns its own, which a stop then hands to the ledger.
                ServerLog.Log($"ptyhost: {ex.Message}; spawning terminals directly");
                _otherVersion = true;
                Failed(ex);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                ServerLog.Log($"ptyhost: unavailable ({ex.GetType().Name}: {ex.Message}); spawning terminals directly for 30s");
                _otherVersion = false;
                _retryAfter = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                Failed(ex);
                return null;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// The connection to the host at <paramref name="pipeName"/> (an adopter's: the donor names it).
    /// Never starts a host — a handed-over session lives in one that runs. Becomes this daemon's
    /// routing connection too when it is the configured host.
    /// </summary>
    public static async Task<PtyHostClient> ClientForAsync(string pipeName, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is { IsClosed: false } live && live.PipeName == pipeName) return live;
            var client = await ConnectWithRetryAsync(pipeName, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false)
                ?? throw new IOException("the PTY host holding the handed-over terminals did not answer");
            if (Current is { } options && (options.PipeName == pipeName || options.PlainName == pipeName)) Took(client);
            return client;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// The host a predecessor left running, connected as this daemon's own, or null when none runs (or it speaks a
    /// protocol this build cannot). Never starts one: a fresh daemon asks this to find what a crash left
    /// (<see cref="SessionServer.RecoverFromCrashAsync"/>).
    /// </summary>
    public static async Task<PtyHostClient?> ExistingAsync(CancellationToken ct)
    {
        if (Current is not { } options) return null;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (SilentForTests?.Invoke() == true) return null;
            if (_client is { IsClosed: false } live) return live;
            try { return await ConnectToRunningAsync(options, ct).ConfigureAwait(false) is { } running ? Took(running) : null; }
            catch (PtyHostIncompatibleException ex)
            {
                _otherVersion = true;
                Failed(ex);
                return null;
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Whether a host process runs that may yet answer (not one whose protocol this build cannot speak): it holds its lock file for life and the OS drops that with the
    /// process. What tells "no host, so no terminals" from "a host too busy to answer", whose terminals run on.
    /// </summary>
    public static bool HostRuns() => !_otherVersion && LockHeld();

    /// <summary>A host runs that this build cannot speak to: its terminals run on, and nobody here can say which they are.</summary>
    public static bool OtherVersionRuns() => _otherVersion && LockHeld();

    private static bool LockHeld()
    {
        if (Current is not { } options || !File.Exists(options.LockPath)) return false;
        try
        {
            using var probe = new FileStream(options.LockPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Test seam: a host that runs and does not answer.</summary>
    internal static Func<bool>? SilentForTests { get; set; }

    /// <summary>
    /// The host that runs, or null. At this build's endpoint; else, when the lock says a host runs, at the plain name where
    /// a host started by an earlier build listens: it holds the lock, so no other can start, and it holds the terminals.
    /// Used until it ends by itself; the next one listens at the endpoint.
    /// </summary>
    private static async Task<PtyHostClient?> ConnectToRunningAsync(Options options, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMilliseconds(500);
        if (await PtyHostClient.ConnectAsync(options.PipeName, timeout, ct).ConfigureAwait(false) is { } client) return client;
        if (options.PlainName is not { } plain || !HostRuns()) return null;
        var earlier = await PtyHostClient.ConnectAsync(plain, timeout, ct).ConfigureAwait(false);
        if (earlier is not null) ServerLog.Log($"ptyhost: using the host an earlier build started (pid {earlier.HostPid})");
        return earlier;
    }

    private static async Task<PtyHostClient?> ConnectWithRetryAsync(string pipe, TimeSpan budget, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < budget)
        {
            var client = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            if (client is not null) return client;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>
    /// Starts a host from a copy of this build's host binaries OUTSIDE the install directory
    /// (<c>&lt;data&gt;/ptyhost/&lt;content hash&gt;/</c>): an installer renames the app directory under a
    /// running host, and a host must never run from the directory the next install deletes.
    /// </summary>
    internal static void Start(Options options)
    {
        var dir = Install(options);
        var psi = StartInfo(options, dir, PathSettings.Current);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("the PTY host did not start");
        // The host writes to no console; closing our ends keeps it from holding the daemon's.
        try { process.StandardInput.Close(); process.StandardOutput.Close(); process.StandardError.Close(); } catch { }
        ServerLog.Log($"ptyhost: started pid {process.Id} from {dir}");
    }

    /// <summary>
    /// How a host from <paramref name="dir"/> is started. On Unix its runtime endpoints go to the private runtime temp
    /// directory (<see cref="RuntimeTempDirectory"/>), where the daemon sweeps a killed host's leftovers, and not to the
    /// shared <c>$TMPDIR</c>. The host's terminals never see that <c>TMPDIR</c>: the daemon sends every spawn its own
    /// environment whole (<c>inheritEnv: false</c>, <see cref="PtyHostClient"/>).
    /// </summary>
    internal static ProcessStartInfo StartInfo(Options options, string dir, PathSettings settings)
    {
        var dll = Path.Combine(dir, HostDll);
        var exe = Path.Combine(dir, "BeagleTerm.PtyHost.exe");
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var argv = new List<string> { "--pipe", options.PipeName, "--lock", options.LockPath };
        if (options.LogPath is { } log) argv.AddRange(["--log", log]);
        argv.AddRange(options.ExtraArgs);
        if (OperatingSystem.IsWindows() && File.Exists(exe))
        {
            psi.FileName = exe;
        }
        else if (OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is { } setsid)
        {
            // Its own session: a signal to the daemon's process group must not reach the terminals' owner.
            psi.FileName = setsid;
            psi.ArgumentList.Add(Muxer());
            psi.ArgumentList.Add(dll);
        }
        else
        {
            psi.FileName = Muxer();
            psi.ArgumentList.Add(dll);
        }
        foreach (var a in argv) psi.ArgumentList.Add(a);
        // A plain pipe name means a socket under the process's own TMPDIR: redirected, the host would listen where nobody asks.
        if (Path.IsPathRooted(options.PipeName)) RuntimeTempDirectory.ApplyTo(psi.Environment, settings);
        return psi;
    }

    /// <summary>Copies the host binaries to their content-addressed directory (once per distinct build of the host).</summary>
    internal static string Install(Options options)
    {
        var source = options.SourceDir;
        if (!File.Exists(Path.Combine(source, HostDll)))
            throw new FileNotFoundException($"the PTY host binaries are not in {source}");
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(source, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rel in files)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(rel + "\n"));
            sha.AppendData(File.ReadAllBytes(Path.Combine(source, rel)));
        }
        var hash = Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
        var target = Path.Combine(options.InstallRoot, hash);
        if (File.Exists(Path.Combine(target, HostDll))) return target;

        Directory.CreateDirectory(options.InstallRoot);
        var staging = Path.Combine(options.InstallRoot, ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var rel in files)
            {
                var to = Path.Combine(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(Path.Combine(source, rel), to);
            }
            MoveIntoPlace(staging, target);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
        ServerLog.Log($"ptyhost: installed host binaries to {target}");
        return target;
    }

    /// <summary>How long a just-copied host directory may stay locked before the install gives up.</summary>
    internal static readonly TimeSpan MoveRetryBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Renames the staged copy into place. On Windows the rename of binaries copied a moment ago is refused
    /// (<c>Access to the path '.staging-…' is denied</c>) while something still has one of them open — the virus
    /// scanner reading every new DLL is the usual holder, and every build's host is new to it — so a refused rename
    /// is tried again for a few seconds before the install fails. Another start that put the same copy in place
    /// first is a success, not a failure.
    /// </summary>
    private static void MoveIntoPlace(string staging, string target)
    {
        var sw = Stopwatch.StartNew();
        var pause = TimeSpan.FromMilliseconds(100);
        while (true)
        {
            if (File.Exists(Path.Combine(target, HostDll))) return; // another start won the race
            try
            {
                Directory.Move(staging, target);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (File.Exists(Path.Combine(target, HostDll))) return;
                if (sw.Elapsed >= MoveRetryBudget) throw;
                ServerLog.Log($"ptyhost: installing the host binaries was refused ({ex.GetType().Name}); retrying");
                Thread.Sleep(pause);
                if (pause < TimeSpan.FromSeconds(1)) pause *= 2;
            }
        }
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

    /// <summary>Test seam: the connection goes as a killed daemon's does; the configuration stays for the next one.</summary>
    internal static async Task DropConnectionForTestsAsync()
    {
        var c = _client;
        _client = null;
        if (c is not null) await c.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Test seam: forget the connection and the configuration.</summary>
    internal static async Task ResetForTestsAsync()
    {
        var c = _client;
        _client = null;
        Volatile.Write(ref _options, null);
        _retryAfter = DateTime.MinValue;
        _otherVersion = false;
        _trouble = null;
        _standing = null;
        _failures = 0;
        if (c is not null) await c.DisposeAsync().ConfigureAwait(false);
    }
}
