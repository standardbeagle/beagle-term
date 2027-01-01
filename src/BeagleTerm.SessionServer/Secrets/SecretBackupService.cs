using System.Security.Cryptography;
using System.Text.Json;
using BeagleTerm.Secrets;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>Where backups go and how the last ones went (<c>&lt;secrets dir&gt;/backup.json</c>, per instance).</summary>
internal sealed class SecretBackupSettings
{
    public string? Folder { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastFile { get; set; }
    public DateTimeOffset? LastFailureAt { get; set; }

    /// <summary>An allowlisted reason (<see cref="SecretBackupService.Reasons"/>), never an exception's text.</summary>
    public string? LastFailure { get; set; }

    public SecretBackupHookSettings? Hook { get; set; }
    public SecretBackupHookState HookState { get; set; } = new();
}

/// <summary>What one backup attempt came to.</summary>
internal sealed record SecretBackupResult(bool Ok, string? File, string? Failure, string Message);

/// <summary>
/// Writes the vault's backups to the folder the user chose (SPEC §4.4): after every change (debounced),
/// at least daily, and on request. Each write is staged in the folder, read back and verified with the
/// in-memory vault key, then renamed into place; retention then prunes this instance and machine's
/// files only. A verified backup hands its file to the after-backup hook (SPEC §4.5).
/// </summary>
/// <remarks>
/// Failure is never silent: <c>backup.json</c> records it, Settings shows it, and <see cref="Alert"/> posts
/// an Inbox notice once per run of failures, cleared by the next success.
/// </remarks>
internal sealed class SecretBackupService : IDisposable
{
    internal static TimeSpan Debounce = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Daily = TimeSpan.FromHours(24);
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);
    internal const int KeepNewest = 10;
    internal const int KeepWeeks = 8;
    internal static readonly TimeSpan StaleStaging = TimeSpan.FromHours(1);
    private const string SettingsFileName = "backup.json";

    /// <summary>Every failure a backup can record, each with what Settings says about it.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
    {
        ["no-folder"] = "No backup folder is chosen",
        ["folder-missing"] = "The backup folder does not exist (is the drive or cloud folder available?)",
        ["no-space"] = "There is not enough free space in the backup folder",
        ["write-failed"] = "The backup could not be written to the folder",
        ["verify-failed"] = "The written backup did not read back correctly, so it was removed",
        ["too-large"] = "The vault is too large to back up",
        [SecretBackupException.NoRecoveryKey] = "No recovery key is set, so no backup can be written",
    };

    public const string AlertBackup = "backup-failed";
    public const string AlertHook = "backup-hook-failed";

    private readonly SecretVault _vault;
    private readonly string _settingsPath;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _run = new(1, 1);
    private SecretBackupSettings _settings;
    private ITimer? _debounce;
    private readonly ITimer _daily;
    private bool _disposed;

    public string Instance { get; }
    public string Machine { get; }
    public SecretBackupHook Hook { get; }

    /// <summary>Posts (key, title, body) to the Inbox; the daemon wires it to its notices.</summary>
    internal Action<string, string, string>? Alert { get; set; }

    /// <summary>Takes a posted alert down once what it reported is fixed.</summary>
    internal Action<string>? ClearAlert { get; set; }

    /// <summary>The newest hook run queued after a backup (tests wait on it).</summary>
    internal Task<SecretBackupHookResult>? LastHook { get; private set; }

    /// <summary>The newest attempt (tests wait on it).</summary>
    internal Task<SecretBackupResult> Last { get; private set; } = Task.FromResult(new SecretBackupResult(true, null, null, ""));

    public SecretBackupService(SecretVault vault, string settingsDirectory, string instance, string machine, SecretLeaseCache cache,
        string? hookLogPath, TimeProvider? time = null)
    {
        _vault = vault;
        _settingsPath = Path.Combine(settingsDirectory, SettingsFileName);
        _time = time ?? TimeProvider.System;
        Instance = instance;
        Machine = machine;
        _settings = Load(_settingsPath);
        Hook = new SecretBackupHook(() => { lock (_gate) return _settings.Hook; }, cache, hookLogPath, _time, OnHookDone);
        SweepStaging();
        _daily = _time.CreateTimer(_ => DailyCheck(), null, CheckEvery, CheckEvery);
    }

    public SecretBackupSettings Snapshot()
    {
        lock (_gate) return Clone(_settings);
    }

    // --- Configuration ------------------------------------------------------------------------

    /// <summary>Sets (or, with null, clears) the folder. Throws <see cref="ArgumentException"/> with a message for the user.</summary>
    public void Configure(string? folder)
    {
        folder = FolderOf(folder);
        lock (_gate)
        {
            _settings.Folder = folder;
            if (folder is null)
            {
                _settings.LastFailure = null;
                _settings.LastFailureAt = null;
            }
            SaveLocked();
        }
        if (folder is null) ClearAlert?.Invoke(AlertBackup);
        else SweepStaging();
    }

    /// <summary>The folder this names, or null for none. Throws <see cref="ArgumentException"/> for what no backup folder may be.</summary>
    public static string? FolderOf(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        folder = folder.Trim();
        if (folder.Length > 1024 || !Path.IsPathFullyQualified(folder))
            throw new ArgumentException("Choose a folder by its full path");
        if (folder.Any(char.IsControl)) throw new ArgumentException("The folder's path has a line break or another control character in it");
        folder = Path.GetFullPath(folder);
        // What this returns is a folder this returns unchanged.
        if (folder != folder.Trim()) throw new ArgumentException("The folder's name ends in a space");
        if (!Directory.Exists(folder)) throw new ArgumentException("That folder does not exist");
        return folder;
    }

    public void SetHook(string command, IReadOnlyList<string> secrets, TimeSpan? timeout) => SetHook(HookOf(command, secrets, timeout));

    /// <summary>The hook these describe. Throws <see cref="ArgumentException"/> for what no hook may be.</summary>
    public static SecretBackupHookSettings HookOf(string command, IReadOnlyList<string> secrets, TimeSpan? timeout)
    {
        command = command.Trim();
        if (command.Length == 0) throw new ArgumentException("Enter the command to run");
        if (command.Length > 4096) throw new ArgumentException("The command is longer than 4096 characters");
        if (secrets.Count > 32) throw new ArgumentException("A hook may name at most 32 secrets");
        foreach (var s in secrets)
            if (!SecretRules.IsValidName(s)) throw new ArgumentException("Each secret must be a valid environment variable name");
        return new SecretBackupHookSettings
        {
            Command = command,
            Secrets = secrets.Distinct(StringComparer.Ordinal).ToList(),
            TimeoutSeconds = (int)SecretBackupHook.Clamp(timeout ?? SecretBackupHook.DefaultTimeout).TotalSeconds,
        };
    }

    public void SetHook(SecretBackupHookSettings hook)
    {
        lock (_gate)
        {
            _settings.Hook = hook;
            SaveLocked();
        }
        ServerLog.Log($"[secrets] backup hook set ({hook.Secrets.Count} secret(s), timeout {SecretBackupHook.Describe(TimeSpan.FromSeconds(hook.TimeoutSeconds))})");
    }

    public void ClearHook()
    {
        lock (_gate)
        {
            _settings.Hook = null;
            _settings.HookState = new SecretBackupHookState();
            SaveLocked();
        }
        ClearAlert?.Invoke(AlertHook);
        ServerLog.Log("[secrets] backup hook cleared");
    }

    /// <summary>Runs the hook now against the newest backup, with reason <c>test</c>.</summary>
    public Task<SecretBackupHookResult> TestHookAsync()
    {
        SecretBackupSettings s;
        lock (_gate) s = Clone(_settings);
        if (s.Hook is null) throw new ArgumentException("No hook is set");
        if (s.Folder is null || s.LastFile is null || !File.Exists(Path.Combine(s.Folder, s.LastFile)))
            throw new ArgumentException("There is no backup to test with yet; back up first");
        var path = Path.Combine(s.Folder, s.LastFile);
        var bytes = File.ReadAllBytes(path);
        var header = SecretBackupFile.Parse(bytes);
        return Hook.Enqueue(new SecretBackupHookRun(path, s.Folder, Convert.ToHexStringLower(SHA256.HashData(bytes)), header.CreatedAt,
            Instance, Machine, "test"));
    }

    // --- Scheduling ---------------------------------------------------------------------------

    /// <summary>The vault changed: back up once it has been quiet for <see cref="Debounce"/>.</summary>
    public void NotifyChanged()
    {
        lock (_gate)
        {
            if (_disposed || _settings.Folder is null) return;
            _debounce ??= _time.CreateTimer(_ => Last = RunAsync("change"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _debounce.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void DailyCheck()
    {
        lock (_gate)
        {
            if (_disposed || _settings.Folder is null) return;
            if (_settings.LastSuccessAt is { } ok && _time.GetUtcNow() - ok < Daily) return;
            // A failing folder is retried hourly by this same tick; a failure is already on screen.
        }
        Last = RunAsync("daily");
    }

    // --- Writing a backup ---------------------------------------------------------------------

    /// <summary>One backup, now (serialised with any other). <paramref name="reason"/> is <c>change</c>, <c>daily</c> or <c>manual</c>.</summary>
    public async Task<SecretBackupResult> RunAsync(string reason)
    {
        await _run.WaitAsync();
        try
        {
            return RunLocked(reason);
        }
        finally
        {
            _run.Release();
        }
    }

    private SecretBackupResult RunLocked(string reason)
    {
        string? folder;
        lock (_gate) folder = _settings.Folder;
        var now = _time.GetUtcNow();
        if (folder is null) return new SecretBackupResult(false, null, "no-folder", Reasons["no-folder"]);
        if (!Directory.Exists(folder)) return Fail(now, "folder-missing", null);

        SecretVault.SealedBackup sealedBackup;
        try
        {
            sealedBackup = _vault.CreateBackup(Instance, Machine, now);
        }
        catch (SecretBackupException ex) when (ex.Reason == SecretBackupException.NoRecoveryKey)
        {
            return Fail(now, SecretBackupException.NoRecoveryKey, null);
        }
        var bytes = sealedBackup.File;
        if (bytes.Length > SecretBackupFile.MaxBytes) return Fail(now, "too-large", null);
        if (!HasRoomFor(folder, bytes.Length)) return Fail(now, "no-space", null);

        var final = UniquePath(folder, now);
        var staging = final + ".tmp";
        try
        {
            try
            {
                using (var fs = new FileStream(staging, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None }))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(now, "write-failed", ex);
            }
            try
            {
                _vault.VerifyBackup(File.ReadAllBytes(staging), sealedBackup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or SecretBackupException or CryptographicException)
            {
                return Fail(now, "verify-failed", ex);
            }
            try
            {
                File.Move(staging, final, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(now, "write-failed", ex);
            }
        }
        finally
        {
            TryDelete(staging);
        }

        var name = Path.GetFileName(final);
        lock (_gate)
        {
            _settings.LastAttemptAt = now;
            _settings.LastSuccessAt = now;
            _settings.LastFile = name;
            _settings.LastFailure = null;
            _settings.LastFailureAt = null;
            TrySaveLocked();
        }
        ServerLog.Log($"[secrets] backed up {sealedBackup.SecretCount} secret(s) ({reason})");
        ClearAlert?.Invoke(AlertBackup);
        Prune(folder, name);

        bool hasHook;
        lock (_gate) hasHook = _settings.Hook is not null;
        if (hasHook)
            LastHook = Hook.Enqueue(new SecretBackupHookRun(final, folder, Convert.ToHexStringLower(SHA256.HashData(bytes)), now, Instance, Machine, reason));
        return new SecretBackupResult(true, name, null, "Backed up");
    }

    private SecretBackupResult Fail(DateTimeOffset now, string reason, Exception? ex)
    {
        bool firstOfRun;
        lock (_gate)
        {
            firstOfRun = _settings.LastFailure is null;
            _settings.LastAttemptAt = now;
            _settings.LastFailure = reason;
            _settings.LastFailureAt = now;
            TrySaveLocked();
        }
        ServerLog.Log($"[secrets] backup failed: {reason}{(ex is null ? "" : $" ({ex.GetType().Name})")}");
        if (firstOfRun) Alert?.Invoke(AlertBackup, "Secrets backup failed", Reasons[reason] + ". Open Settings › Secrets to fix it.");
        return new SecretBackupResult(false, null, reason, Reasons[reason]);
    }

    private void OnHookDone(SecretBackupHookResult r)
    {
        bool firstOfRun;
        lock (_gate)
        {
            var st = _settings.HookState;
            firstOfRun = st.LastOutcome is null or "ok";
            st.LastRunAt = r.At;
            st.LastExitCode = r.ExitCode;
            st.LastOutcome = r.Outcome;
            st.LastMessage = r.Message;
            st.LastReason = r.Run.Reason;
            st.LastFile = Path.GetFileName(r.Run.File);
            if (r.Ok) st.LastSuccessAt = r.At;
            else st.LastFailureAt = r.At;
            TrySaveLocked();
        }
        if (r.Ok) ClearAlert?.Invoke(AlertHook);
        else if (firstOfRun || r.Run.Reason == "test")
            Alert?.Invoke(AlertHook, "After-backup command failed", $"The command run after each secrets backup failed: {r.Message}. " +
                "Open Settings › Secrets › Backups and press View log.");
    }

    private static bool HasRoomFor(string folder, int bytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return true;
            var drive = new DriveInfo(root);
            return !drive.IsReady || drive.AvailableFreeSpace >= bytes * 2L + 64 * 1024;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A network share may not say; the write then fails cleanly if there is no room.
            return true;
        }
    }

    private string UniquePath(string folder, DateTimeOffset now)
    {
        var name = SecretBackupFile.FileName(Instance, Machine, now);
        var path = Path.Combine(folder, name);
        for (var n = 2; File.Exists(path) || File.Exists(path + ".tmp"); n++)
            path = Path.Combine(folder, name[..^SecretBackupFile.Extension.Length] + $"-{n}" + SecretBackupFile.Extension);
        return path;
    }

    // --- Retention ----------------------------------------------------------------------------

    /// <summary>
    /// Which files to delete: of <paramref name="files"/> (this instance and machine's, by time), keep the
    /// newest <see cref="KeepNewest"/> and the newest in each of the last <see cref="KeepWeeks"/> seven-day
    /// windows before <paramref name="now"/>; everything else goes.
    /// </summary>
    internal static IReadOnlyList<string> ToPrune(IReadOnlyList<(string Name, DateTimeOffset At)> files, DateTimeOffset now)
    {
        var ordered = files.OrderByDescending(f => f.At).ThenByDescending(f => f.Name, StringComparer.Ordinal).ToList();
        var keep = new HashSet<string>(ordered.Take(KeepNewest).Select(f => f.Name), StringComparer.Ordinal);
        for (var w = 0; w < KeepWeeks; w++)
        {
            var end = now - TimeSpan.FromDays(7 * w);
            var start = end - TimeSpan.FromDays(7);
            if (ordered.FirstOrDefault(f => f.At <= end && f.At > start) is { Name: not null } newest) keep.Add(newest.Name);
        }
        return ordered.Where(f => !keep.Contains(f.Name)).Select(f => f.Name).ToList();
    }

    private void Prune(string folder, string justWritten)
    {
        try
        {
            var prefix = SecretBackupFile.Prefix(Instance, Machine);
            var files = Directory.EnumerateFiles(folder, prefix + "*" + SecretBackupFile.Extension)
                .Take(1000)
                .Select(p => Path.GetFileName(p))
                .Select(n => (Name: n, At: SecretBackupFile.TimeOf(n, prefix)))
                .Where(f => f.At is not null)
                .Select(f => (f.Name, At: f.At!.Value))
                .ToList();
            var removed = 0;
            foreach (var name in ToPrune(files, _time.GetUtcNow()))
            {
                if (name == justWritten) continue;
                if (TryDelete(Path.Combine(folder, name))) removed++;
            }
            if (removed > 0) ServerLog.Log($"[secrets] pruned {removed} old backup(s)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[secrets] could not prune old backups: {ex.GetType().Name}");
        }
    }

    /// <summary>A crash between staging and the rename leaves a <c>.tmp</c>: this instance's, over an hour old, go.</summary>
    private void SweepStaging()
    {
        string? folder;
        lock (_gate) folder = _settings.Folder;
        if (folder is null) return;
        try
        {
            if (!Directory.Exists(folder)) return;
            var cutoff = _time.GetUtcNow() - StaleStaging;
            foreach (var p in Directory.EnumerateFiles(folder, SecretBackupFile.Prefix(Instance, Machine) + "*" + SecretBackupFile.Extension + ".tmp").Take(100))
                if (File.GetLastWriteTimeUtc(p) < cutoff.UtcDateTime) TryDelete(p);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[secrets] could not sweep backup staging files: {ex.GetType().Name}");
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[secrets] could not remove a backup file: {ex.GetType().Name}");
            return false;
        }
    }

    // --- backup.json --------------------------------------------------------------------------

    private static SecretBackupSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new SecretBackupSettings();
            if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("backup settings too large");
            return JsonSerializer.Deserialize<SecretBackupSettings>(File.ReadAllBytes(path), SecretBackupFile.Json) ?? new SecretBackupSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            ServerLog.Log($"[secrets] backup settings could not be read; starting without a folder: {ex.GetType().Name}");
            return new SecretBackupSettings();
        }
    }

    private void SaveLocked() => SecretKeyProtectors.WriteAtomically(_settingsPath, JsonSerializer.SerializeToUtf8Bytes(_settings, SecretBackupFile.Json));

    private void TrySaveLocked()
    {
        try { SaveLocked(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[secrets] could not record the backup state: {ex.GetType().Name}");
        }
    }

    private static SecretBackupSettings Clone(SecretBackupSettings s) =>
        JsonSerializer.Deserialize<SecretBackupSettings>(JsonSerializer.SerializeToUtf8Bytes(s, SecretBackupFile.Json), SecretBackupFile.Json)!;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _debounce?.Dispose();
        }
        _daily.Dispose();
    }
}
