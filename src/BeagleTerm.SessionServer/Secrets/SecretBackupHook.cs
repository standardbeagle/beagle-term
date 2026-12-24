using System.Diagnostics;
using System.Text;
using BeagleTerm.Secrets;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>The user's after-backup command (SPEC §4.5), as stored in <c>backup.json</c>.</summary>
internal sealed class SecretBackupHookSettings
{
    public string Command { get; set; } = "";

    /// <summary>The vault secrets the command may have (names; resolved by the lease cache at run time).</summary>
    public List<string> Secrets { get; set; } = [];

    public int TimeoutSeconds { get; set; } = (int)SecretBackupHook.DefaultTimeout.TotalSeconds;
}

/// <summary>What happened the last time(s) the hook ran.</summary>
internal sealed class SecretBackupHookState
{
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastFailureAt { get; set; }
    public int? LastExitCode { get; set; }

    /// <summary><c>ok</c>, <c>exit</c>, <c>timeout</c>, <c>not-started</c>, <c>missing-secret</c>.</summary>
    public string? LastOutcome { get; set; }

    /// <summary>For the user: "exit 1", "timed out after 5m", "B2_APPLICATION_KEY is not held here".</summary>
    public string? LastMessage { get; set; }

    public string? LastReason { get; set; }
    public string? LastFile { get; set; }
}

/// <summary>One run's context: the backup it is about and why it was written.</summary>
internal sealed record SecretBackupHookRun(string File, string Directory, string Sha256, DateTimeOffset CreatedAt, string Instance,
    string Machine, string Reason);

/// <summary>What one run came to.</summary>
internal sealed record SecretBackupHookResult(bool Ok, string Outcome, int? ExitCode, string Message, SecretBackupHookRun Run, DateTimeOffset At);

/// <summary>
/// Runs the after-backup command (SPEC §4.5): one at a time, coalescing — a backup that lands while it
/// runs becomes ONE more run with the newest file — with its context in <c>BEAGLE_BACKUP_*</c> variables,
/// the secrets it lists (and only those) in its environment, a timeout that kills its process tree, and
/// its output redacted into a bounded, rotated log.
/// </summary>
/// <remarks>
/// The file it is handed is the encrypted backup. Nothing here ever gives it a decrypted secret other
/// than the ones it listed, the vault key or the recovery key.
/// </remarks>
internal sealed class SecretBackupHook
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(1);

    /// <summary>Most output kept from one run; the rest is dropped with a marker.</summary>
    internal const int MaxCapturedBytes = 256 * 1024;

    /// <summary>The log rotates past this, keeping one previous file.</summary>
    internal const long MaxLogBytes = 1024 * 1024;

    public const string LogFileName = "secrets-backup-hook.log";

    /// <summary>The variables a run is given; anything of the same name the daemon inherited is removed first.</summary>
    internal static readonly string[] ContextVariables =
    [
        "BEAGLE_BACKUP_FILE", "BEAGLE_BACKUP_DIR", "BEAGLE_BACKUP_SHA256", "BEAGLE_BACKUP_CREATED_AT",
        "BEAGLE_BACKUP_INSTANCE", "BEAGLE_BACKUP_MACHINE", "BEAGLE_BACKUP_FORMAT_VERSION", "BEAGLE_BACKUP_REASON",
    ];

    /// <summary>
    /// Variables that identify a terminal or reach the daemon: a hook is not a terminal and must not act
    /// as one (a token would let it pass as the process that started the daemon, if any did).
    /// </summary>
    private static readonly string[] Withheld = ["BEAGLE_PROCESS_TOKEN", "BEAGLE_PROCESS_ID"];

    private readonly Func<SecretBackupHookSettings?> _settings;
    private readonly SecretLeaseCache _cache;
    private readonly string? _logPath;
    private readonly TimeProvider _time;
    private readonly Action<SecretBackupHookResult> _completed;
    private readonly object _gate = new();
    private bool _running;
    private (SecretBackupHookRun Run, TaskCompletionSource<SecretBackupHookResult> Done)? _next;
    private string _lastOutput = "";

    /// <summary>Tests only: a timeout below <see cref="MinTimeout"/>.</summary>
    internal TimeSpan? TimeoutOverride { get; set; }

    /// <summary>Runs started (tests: coalescing).</summary>
    internal int Started { get; private set; }

    public SecretBackupHook(Func<SecretBackupHookSettings?> settings, SecretLeaseCache cache, string? logPath, TimeProvider time,
        Action<SecretBackupHookResult> completed)
    {
        _settings = settings;
        _cache = cache;
        _logPath = logPath;
        _time = time;
        _completed = completed;
    }

    public string? LogPath => _logPath;

    public static string? DefaultLogPath() => ServerLog.LogDirectory is { } dir ? Path.Combine(dir, LogFileName) : null;

    /// <summary>
    /// Queues a run. While one is running, the queue holds at most one more: a later backup replaces an
    /// earlier waiting one, and every caller whose run was replaced hears the result of the run that went.
    /// </summary>
    public Task<SecretBackupHookResult> Enqueue(SecretBackupHookRun run)
    {
        TaskCompletionSource<SecretBackupHookResult> done;
        lock (_gate)
        {
            if (_running)
            {
                if (_next is { } waiting)
                {
                    _next = (run, waiting.Done);
                    return waiting.Done.Task;
                }
                done = new TaskCompletionSource<SecretBackupHookResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _next = (run, done);
                return done.Task;
            }
            _running = true;
            done = new TaskCompletionSource<SecretBackupHookResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = Task.Run(() => LoopAsync(run, done));
        return done.Task;
    }

    private async Task LoopAsync(SecretBackupHookRun run, TaskCompletionSource<SecretBackupHookResult> done)
    {
        while (true)
        {
            SecretBackupHookResult result;
            try
            {
                result = await RunOnceAsync(run);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ServerLog.Log($"[secrets] backup hook failed to run: {ex.GetType().Name}");
                result = new SecretBackupHookResult(false, "not-started", null, "the hook could not be started", run, _time.GetUtcNow());
            }
            try { _completed(result); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ServerLog.Log($"[secrets] recording the hook's result failed: {ex.GetType().Name}"); }
            done.TrySetResult(result);
            lock (_gate)
            {
                if (_next is not { } next)
                {
                    _running = false;
                    return;
                }
                _next = null;
                (run, done) = next;
            }
        }
    }

    private async Task<SecretBackupHookResult> RunOnceAsync(SecretBackupHookRun run)
    {
        var settings = _settings();
        var started = _time.GetUtcNow();
        if (settings is null || string.IsNullOrWhiteSpace(settings.Command))
            return new SecretBackupHookResult(false, "not-started", null, "no hook is set", run, started);
        Started++;

        // The secrets it listed, through the cache `bctl secret run` reads — and only those.
        var (leases, missing, conflicts) = _cache.Resolve(settings.Secrets);
        if (missing.Count > 0 || conflicts.Count > 0)
        {
            var why = missing.Count > 0
                ? $"{string.Join(", ", missing)} {(missing.Count == 1 ? "is" : "are")} not held on this computer (check its scope includes This computer)"
                : string.Join("; ", conflicts.Select(c => c.Message));
            AppendLog(run, started, $"not started: {why}\n", null);
            return new SecretBackupHookResult(false, "missing-secret", null, why, run, started);
        }

        var timeout = TimeoutOverride ?? Clamp(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        var psi = StartInfo(settings.Command, run.Directory);
        foreach (var name in ContextVariables.Concat(Withheld)) psi.Environment.Remove(name);
        psi.Environment["BEAGLE_BACKUP_FILE"] = run.File;
        psi.Environment["BEAGLE_BACKUP_DIR"] = run.Directory;
        psi.Environment["BEAGLE_BACKUP_SHA256"] = run.Sha256;
        psi.Environment["BEAGLE_BACKUP_CREATED_AT"] = run.CreatedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        psi.Environment["BEAGLE_BACKUP_INSTANCE"] = run.Instance;
        psi.Environment["BEAGLE_BACKUP_MACHINE"] = run.Machine;
        psi.Environment["BEAGLE_BACKUP_FORMAT_VERSION"] = SecretBackupFile.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["BEAGLE_BACKUP_REASON"] = run.Reason;
        foreach (var lease in leases)
            foreach (var variable in lease.Variables)
                psi.Environment[variable] = lease.Value;

        var output = new BoundedOutput(MaxCapturedBytes);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) output.Add(e.Data); };
        try
        {
            if (!TryStart(process)) throw new InvalidOperationException("no shell");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            var why = OperatingSystem.IsWindows() ? "could not start pwsh or powershell.exe" : "could not start /bin/sh";
            AppendLog(run, started, $"not started: {why}\n", leases);
            return new SecretBackupHookResult(false, "not-started", null, why, run, started);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var timedOut = false;
        using (var cts = new CancellationTokenSource(timeout))
        {
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { ServerLog.Log("[secrets] backup hook did not exit after being killed"); }
            }
        }

        var at = _time.GetUtcNow();
        int? exit = timedOut ? null : process.ExitCode;
        var (ok, outcome, message) = timedOut
            ? (false, "timeout", $"timed out after {Describe(timeout)}")
            : exit == 0 ? (true, "ok", "exit 0") : (false, "exit", $"exit {exit}");
        AppendLog(run, started, output.Text() + $"--- {message}\n", leases);
        ServerLog.Log($"[secrets] backup hook ({run.Reason}): {message}");
        return new SecretBackupHookResult(ok, outcome, exit, message, run, at);
    }

    private static bool TryStart(Process process)
    {
        try
        {
            return process.Start();
        }
        catch (System.ComponentModel.Win32Exception) when (OperatingSystem.IsWindows() && process.StartInfo.FileName == "pwsh")
        {
            // Windows PowerShell 5.1 is on every Windows; pwsh is not.
            process.StartInfo.FileName = "powershell.exe";
            return process.Start();
        }
    }

    internal static ProcessStartInfo StartInfo(string command, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = BeagleTerm.Utilities.LaunchDirectory.Program("pwsh");
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        return psi;
    }

    public static TimeSpan Clamp(TimeSpan t) => t < MinTimeout ? MinTimeout : t > MaxTimeout ? MaxTimeout : t;

    internal static string Describe(TimeSpan t) => t.TotalMinutes >= 1 && t.Seconds == 0 ? $"{(int)t.TotalMinutes}m" : $"{(int)t.TotalSeconds}s";

    /// <summary>The newest part of the log (already redacted), for "View log"; the last run's output when there is no log file.</summary>
    public string Tail(int maxChars = 64 * 1024)
    {
        if (_logPath is null || !File.Exists(_logPath)) { lock (_gate) return _lastOutput; }
        try
        {
            using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - maxChars);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (start > 0 && text.IndexOf('\n') is var nl and >= 0) text = text[(nl + 1)..];
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_gate) return _lastOutput;
        }
    }

    /// <summary>Writes one run to the log, every value it held and every value this daemon holds redacted.</summary>
    private void AppendLog(SecretBackupHookRun run, DateTimeOffset started, string body, IReadOnlyList<SecretLease>? leases)
    {
        var text = $"=== {started.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z reason={run.Reason} file={Path.GetFileName(run.File)}\n{body}";
        if (leases is { Count: > 0 }) text = SecretText.Redact(RedactionSet.From(leases), text);
        text = SecretText.Redact(text);
        lock (_gate) _lastOutput = text;
        if (_logPath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
            LogFiles.RotateIfOversized(_logPath, MaxLogBytes);
            File.AppendAllText(_logPath, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[secrets] could not write the backup hook log: {ex.GetType().Name}");
        }
    }

    /// <summary>stdout and stderr interleaved as they arrive, up to a byte budget.</summary>
    private sealed class BoundedOutput(int maxBytes)
    {
        private readonly StringBuilder _sb = new();
        private int _bytes;
        private bool _truncated;

        public void Add(string line)
        {
            lock (_sb)
            {
                if (_truncated) return;
                var n = Encoding.UTF8.GetByteCount(line) + 1;
                if (_bytes + n > maxBytes)
                {
                    _truncated = true;
                    _sb.Append("[… output beyond ").Append(maxBytes / 1024).Append(" KB dropped …]\n");
                    return;
                }
                _bytes += n;
                _sb.Append(line).Append('\n');
            }
        }

        public string Text()
        {
            lock (_sb) return _sb.ToString();
        }
    }
}
