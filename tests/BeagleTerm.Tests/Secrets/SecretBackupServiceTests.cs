using System.Security.Cryptography;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// Writing backups to the user's folder and the after-backup hook (docs/design/secrets/SPEC.md §4.4, §4.5).
/// The hook tests start real shells (pwsh on Windows, /bin/sh elsewhere); leases live in a private cache,
/// never the process-wide one.
/// </summary>
public sealed class SecretBackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-backup-svc", Guid.NewGuid().ToString("N"));
    private readonly string _vaultDir;
    private readonly string _folder;
    private const string HookSecretValue = "b2-hook-canary-7c4e1a9d";
    private const string OtherSecretValue = "unlisted-canary-3f8b2e6a";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    public SecretBackupServiceTests()
    {
        _vaultDir = Path.Combine(_root, "vault");
        _folder = Path.Combine(_root, "OneDrive", "Backups");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Alerts
    {
        public List<(string Key, string Title, string Body)> Posted { get; } = [];
        public List<string> Cleared { get; } = [];
    }

    private (SecretVault Vault, SecretBackupService Service, Alerts Alerts, SecretLeaseCache Cache) Build(TimeProvider? time = null,
        bool recovery = true)
    {
        var vault = SecretVault.Open(_vaultDir, new OwnerOnlyFileKeyProtector(), time);
        vault.Put("OPENAI_API_KEY", "openai-canary-value-1");
        if (recovery)
        {
            var (id, key, _) = vault.BeginRecovery();
            vault.ConfirmRecovery(id, RecoveryKey.LastGroup(key));
        }
        var cache = new SecretLeaseCache();
        cache.Lease([
            new SecretLease("B2_APPLICATION_KEY", ["B2_KEY_ALIAS"], HookSecretValue, SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease("UNLISTED_KEY", [], OtherSecretValue, SecretDelivery.Auto, DateTimeOffset.MaxValue),
        ], replace: true);
        var service = new SecretBackupService(vault, _vaultDir, "test", "PC-A", cache, Path.Combine(_root, "logs", "hook.log"), time);
        var alerts = new Alerts();
        service.Alert = (k, t, b) => alerts.Posted.Add((k, t, b));
        service.ClearAlert = alerts.Cleared.Add;
        return (vault, service, alerts, cache);
    }

    private string[] Backups() => Directory.GetFiles(_folder, "*.btbackup");

    // --- Writing --------------------------------------------------------------------------------

    [Fact]
    public async Task Backup_IsWrittenVerifiedAndNamed_WithNoLeftovers()
    {
        var (_, service, alerts, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        var result = await service.RunAsync("manual");

        Assert.True(result.Ok, result.Message);
        var file = Assert.Single(Backups());
        Assert.StartsWith("beagleterm-secrets-test-PC-A-", Path.GetFileName(file));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        var state = service.Snapshot();
        Assert.Equal(Path.GetFileName(file), state.LastFile);
        Assert.NotNull(state.LastSuccessAt);
        Assert.Null(state.LastFailure);
        Assert.Contains(SecretBackupService.AlertBackup, alerts.Cleared);
        Assert.DoesNotContain("openai-canary-value-1", File.ReadAllText(file));
    }

    [Fact]
    public async Task NoRecoveryKey_IsAFailureShownOnce_AndNoFileIsWritten()
    {
        var (_, service, alerts, _) = Build(recovery: false);
        using var _s = service;
        service.Configure(_folder);
        var first = await service.RunAsync("manual");
        var second = await service.RunAsync("daily");

        Assert.False(first.Ok);
        Assert.Equal(SecretBackupException.NoRecoveryKey, first.Failure);
        Assert.Equal(SecretBackupException.NoRecoveryKey, service.Snapshot().LastFailure);
        Assert.Empty(Backups());
        Assert.False(second.Ok);
        Assert.Single(alerts.Posted); // once per run of failures, not once per attempt
    }

    [Fact]
    public async Task AFolderThatVanished_Fails_LoudlyOnce_AndTheNextSuccessClearsIt()
    {
        var (_, service, alerts, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        Directory.Delete(_folder, recursive: true);

        var r = await service.RunAsync("change");
        Assert.Equal("folder-missing", r.Failure);
        Assert.False(Directory.Exists(_folder)); // never created for the user
        await service.RunAsync("change");
        Assert.Single(alerts.Posted, a => a.Key == SecretBackupService.AlertBackup);

        Directory.CreateDirectory(_folder);
        Assert.True((await service.RunAsync("manual")).Ok);
        Assert.Null(service.Snapshot().LastFailure);
        Assert.Contains(SecretBackupService.AlertBackup, alerts.Cleared);
    }

    [Fact]
    public void Configure_RefusesARelativeOrMissingFolder()
    {
        var (_, service, _, _) = Build();
        using var _s = service;
        Assert.Throws<ArgumentException>(() => service.Configure("relative/folder"));
        Assert.Throws<ArgumentException>(() => service.Configure(Path.Combine(_root, "nope")));
        Assert.Null(service.Snapshot().Folder);
    }

    [Fact]
    public async Task Changes_AreDebounced_IntoOneBackup()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z"));
        var (_, service, _, _) = Build(time);
        using var _s = service;
        service.Configure(_folder);
        service.NotifyChanged();
        time.Advance(TimeSpan.FromSeconds(3));
        service.NotifyChanged();
        time.Advance(TimeSpan.FromSeconds(3));
        service.NotifyChanged();
        Assert.Empty(Backups());

        time.Advance(SecretBackupService.Debounce);
        await service.Last.WaitAsync(Bound);
        Assert.Single(Backups());
    }

    [Fact]
    public async Task ADailyBackup_RunsWhenTheLastIsADayOld()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z"));
        var (_, service, _, _) = Build(time);
        using var _s = service;
        service.Configure(_folder);
        Assert.True((await service.RunAsync("manual")).Ok);

        time.Advance(TimeSpan.FromHours(23));
        Assert.Single(Backups());
        time.Advance(TimeSpan.FromHours(2));
        await service.Last.WaitAsync(Bound);
        Assert.Equal(2, Backups().Length);
    }

    [Fact]
    public async Task Retention_PrunesOnlyThisInstanceAndMachinesFiles()
    {
        var (_, service, _, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        var now = DateTimeOffset.UtcNow;
        for (var d = 1; d <= 40; d++)
            File.WriteAllText(Path.Combine(_folder, SecretBackupFile.FileName("test", "PC-A", now - TimeSpan.FromDays(d))), "old");
        var foreign = Path.Combine(_folder, SecretBackupFile.FileName("default", "PC-A", now - TimeSpan.FromDays(90)));
        var otherMachine = Path.Combine(_folder, SecretBackupFile.FileName("test", "PC-B", now - TimeSpan.FromDays(90)));
        var unrelated = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(foreign, "x");
        File.WriteAllText(otherMachine, "x");
        File.WriteAllText(unrelated, "x");

        Assert.True((await service.RunAsync("manual")).Ok);
        var ours = Directory.GetFiles(_folder, SecretBackupFile.Prefix("test", "PC-A") + "*.btbackup");
        Assert.InRange(ours.Length, SecretBackupService.KeepNewest, SecretBackupService.KeepNewest + SecretBackupService.KeepWeeks);
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(otherMachine));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void AStaleStagingFile_IsSweptAtStart_AndAFreshOneIsLeft()
    {
        var (_, first, _, _) = Build();
        first.Configure(_folder);
        first.Dispose();
        var stale = Path.Combine(_folder, SecretBackupFile.FileName("test", "PC-A", DateTimeOffset.UtcNow) + ".tmp");
        var fresh = Path.Combine(_folder, SecretBackupFile.FileName("test", "PC-A", DateTimeOffset.UtcNow.AddSeconds(5)) + ".tmp");
        File.WriteAllText(stale, "half");
        File.WriteAllText(fresh, "half");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromHours(3));

        var (_, second, _, _) = Build();
        using var _s = second;
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    // --- The hook ---------------------------------------------------------------------------------

    private static string WriteEnvTo(string file) => OperatingSystem.IsWindows()
        ? $"Get-ChildItem env: | ForEach-Object {{ \"$($_.Name)=$($_.Value)\" }} | Set-Content -Encoding utf8 -LiteralPath '{file}'"
        : $"env > '{file}'";

    private static Dictionary<string, string> ReadEnv(string file) =>
        File.ReadAllLines(file).Where(l => l.Contains('=')).Select(l => l.Split('=', 2))
            .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task Hook_GetsTheBackupsContext_InEnvironmentVariables_AndOnlyItsListedSecrets()
    {
        var (_, service, _, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        var envFile = Path.Combine(_root, "hook-env.txt");
        service.SetHook(WriteEnvTo(envFile), ["B2_APPLICATION_KEY"], null);

        var backup = await service.RunAsync("change");
        Assert.True(backup.Ok, backup.Message);
        var hook = await service.LastHook!.WaitAsync(Bound);
        Assert.True(hook.Ok, hook.Message);

        var env = ReadEnv(envFile);
        var path = Path.Combine(_folder, backup.File!);
        Assert.Equal(path, env["BEAGLE_BACKUP_FILE"]);
        Assert.Equal(_folder, env["BEAGLE_BACKUP_DIR"]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), env["BEAGLE_BACKUP_SHA256"]);
        Assert.Equal("test", env["BEAGLE_BACKUP_INSTANCE"]);
        Assert.Equal("PC-A", env["BEAGLE_BACKUP_MACHINE"]);
        Assert.Equal("1", env["BEAGLE_BACKUP_FORMAT_VERSION"]);
        Assert.Equal("change", env["BEAGLE_BACKUP_REASON"]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", env["BEAGLE_BACKUP_CREATED_AT"]);
        // The listed secret, under its name and alias; nothing it did not list; no decrypted vault value.
        Assert.Equal(HookSecretValue, env["B2_APPLICATION_KEY"]);
        Assert.Equal(HookSecretValue, env["B2_KEY_ALIAS"]);
        Assert.False(env.ContainsKey("UNLISTED_KEY"));
        Assert.DoesNotContain(env.Values, v => v.Contains(OtherSecretValue) || v.Contains("openai-canary-value-1"));
    }

    [Fact]
    public async Task Hook_DoesNotRun_AfterAFailedBackup()
    {
        var (_, service, _, _) = Build(recovery: false);
        using var _s = service;
        service.Configure(_folder);
        service.SetHook(OperatingSystem.IsWindows() ? "exit 0" : "true", [], null);
        Assert.False((await service.RunAsync("manual")).Ok);
        Assert.Null(service.LastHook);
        Assert.Equal(0, service.Hook.Started);
    }

    [Fact]
    public async Task HookFailure_IsRecorded_Alerted_AndItsOutputLoggedRedacted()
    {
        var (_, service, alerts, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        var command = OperatingSystem.IsWindows()
            ? "Write-Output \"uploading with $env:B2_APPLICATION_KEY\"; [Console]::Error.WriteLine('bucket refused'); exit 3"
            : "echo \"uploading with $B2_APPLICATION_KEY\"; echo 'bucket refused' >&2; exit 3";
        service.SetHook(command, ["B2_APPLICATION_KEY"], null);

        Assert.True((await service.RunAsync("manual")).Ok);
        var r = await service.LastHook!.WaitAsync(Bound);
        Assert.False(r.Ok);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("exit 3", r.Message);

        var st = service.Snapshot().HookState;
        Assert.Equal("exit", st.LastOutcome);
        Assert.Equal(3, st.LastExitCode);
        Assert.NotNull(st.LastFailureAt);
        Assert.Contains(alerts.Posted, a => a.Key == SecretBackupService.AlertHook && a.Body.Contains("exit 3"));

        var log = service.Hook.Tail();
        Assert.Contains("bucket refused", log);
        Assert.Contains("‹secret:B2_APPLICATION_KEY›", log);
        Assert.DoesNotContain(HookSecretValue, log);
        Assert.DoesNotContain(HookSecretValue, File.ReadAllText(Path.Combine(_root, "logs", "hook.log")));

        // A later success records it and takes the notice down.
        service.SetHook(OperatingSystem.IsWindows() ? "exit 0" : "true", [], null);
        var test = await service.TestHookAsync().WaitAsync(Bound);
        Assert.True(test.Ok);
        Assert.Equal("test", test.Run.Reason);
        Assert.Equal("ok", service.Snapshot().HookState.LastOutcome);
        Assert.Contains(SecretBackupService.AlertHook, alerts.Cleared);
    }

    [Fact]
    public async Task Hook_ThatNamesASecretNotHeld_DoesNotStart()
    {
        var (_, service, _, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        var marker = Path.Combine(_root, "ran.txt");
        service.SetHook(OperatingSystem.IsWindows() ? $"Set-Content -LiteralPath '{marker}' x" : $"touch '{marker}'", ["DO_SPACES_SECRET"], null);
        Assert.True((await service.RunAsync("manual")).Ok);
        var r = await service.LastHook!.WaitAsync(Bound);
        Assert.Equal("missing-secret", r.Outcome);
        Assert.Contains("DO_SPACES_SECRET", r.Message);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Hook_ThatOverrunsItsTimeout_IsKilled_AndReportedAsATimeout()
    {
        var (_, service, _, _) = Build();
        using var _s = service;
        service.Configure(_folder);
        service.SetHook(OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 120" : "sleep 120", [], null);
        service.Hook.TimeoutOverride = TimeSpan.FromSeconds(1);
        Assert.True((await service.RunAsync("manual")).Ok);
        var r = await service.LastHook!.WaitAsync(Bound);
        Assert.False(r.Ok);
        Assert.Equal("timeout", r.Outcome);
        Assert.Null(r.ExitCode);
        Assert.Equal("timeout", service.Snapshot().HookState.LastOutcome);
    }

    [Fact]
    public async Task Hook_Coalesces_BackupsThatLandWhileItRuns_IntoOneMoreRunWithTheNewestFile()
    {
        var settings = new SecretBackupHookSettings { Command = OperatingSystem.IsWindows() ? "Start-Sleep -Seconds 2" : "sleep 2" };
        var done = new List<SecretBackupHookResult>();
        var hook = new SecretBackupHook(() => settings, new SecretLeaseCache(), null, TimeProvider.System, r => { lock (done) done.Add(r); });
        SecretBackupHookRun Run(int n) => new(Path.Combine(_folder, $"b{n}.btbackup"), _folder, "00", DateTimeOffset.UtcNow, "test", "PC-A", "change");

        var first = hook.Enqueue(Run(1));
        var queued = Enumerable.Range(2, 4).Select(n => hook.Enqueue(Run(n))).ToList();
        var results = await Task.WhenAll(queued.Prepend(first)).WaitAsync(Bound);

        Assert.Equal(2, hook.Started);
        Assert.EndsWith("b1.btbackup", results[0].Run.File);
        Assert.All(results.Skip(1), r => Assert.EndsWith("b5.btbackup", r.Run.File));
        Assert.Equal(2, done.Count);
    }
}
