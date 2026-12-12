using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// The recovery key, the backup file and restoring it (docs/design/secrets/SPEC.md §4.4). Private vaults in
/// temp directories; nothing here touches the process-wide lease cache.
/// </summary>
public sealed class SecretRecoveryBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-backup-tests", Guid.NewGuid().ToString("N"));
    private const string Canary = "canary-backup-5d1e7a9c3b2f";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Dir(string name) => Path.Combine(_root, name);

    /// <summary>
    /// A second "machine": its own OS wrap, nothing like the file protector — the key XOR'd with a pad that only
    /// this protector knows, in a file of its own name. A backup must not depend on either wrap.
    /// </summary>
    private sealed class OtherMachineProtector : ISecretKeyProtector
    {
        private static readonly byte[] Pad = SHA256.HashData("other machine's OS secret"u8.ToArray());
        public string Kind => "other-os";
        public bool IsOsProtected => true;

        public byte[] LoadOrCreateKey(string dir)
        {
            var path = Path.Combine(dir, "vault.key.other-os");
            if (File.Exists(path)) return Xor(File.ReadAllBytes(path));
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(path, Xor(key));
            return key;
        }

        private static byte[] Xor(byte[] b) => b.Select((x, i) => (byte)(x ^ Pad[i])).ToArray();
    }

    private static SecretVault OpenA(string dir, TimeProvider? time = null) => SecretVault.Open(dir, new OwnerOnlyFileKeyProtector(), time);

    /// <summary>A vault with a confirmed recovery key; returns the key as the user wrote it down.</summary>
    private static string WithRecoveryKey(SecretVault vault)
    {
        var (id, key, _) = vault.BeginRecovery();
        vault.ConfirmRecovery(id, RecoveryKey.LastGroup(key));
        return key;
    }

    // --- The recovery key -------------------------------------------------------------------------

    [Fact]
    public void RecoveryKey_IsEightGroupsOfSeven_AndParsesBack()
    {
        var bytes = RecoveryKey.Generate();
        var text = RecoveryKey.Format(bytes);
        var groups = text.Split('-');
        Assert.Equal(8, groups.Length);
        Assert.All(groups, g => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{7}$", g));
        Assert.Null(RecoveryKey.TryParse(text, out var back));
        Assert.Equal(bytes, back);
    }

    [Fact]
    public void RecoveryKey_ParseForgivesCaseSpacingAndMisreadLetters()
    {
        // Find a key whose text has a 1 and a 0, so the I/L/O readings are exercised.
        byte[] bytes;
        string text;
        do
        {
            bytes = RecoveryKey.Generate();
            text = RecoveryKey.Format(bytes);
        } while (!text.Contains('1') || !text.Contains('0'));
        var sloppy = text.ToLowerInvariant().Replace("-", "  ").Replace('1', 'l').Replace('0', 'O');
        Assert.Null(RecoveryKey.TryParse(sloppy, out var back));
        Assert.Equal(bytes, back);
    }

    [Fact]
    public void RecoveryKey_AnySingleCharacterTypo_IsCaughtByTheCheck()
    {
        var bytes = Enumerable.Range(0, 32).Select(i => (byte)(i * 37 + 11)).ToArray();
        var text = RecoveryKey.Format(bytes).Replace("-", "");
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        for (var pos = 0; pos < text.Length; pos++)
        {
            var wrong = alphabet[(alphabet.IndexOf(text[pos]) + 1 + pos % 30) % 32];
            var typo = text[..pos] + wrong + text[(pos + 1)..];
            var problem = RecoveryKey.TryParse(typo, out var key);
            // The last character's low bits are padding-free here (280 bits = 56 × 5), so every change is a different key.
            Assert.NotNull(problem);
            Assert.Contains("typo", problem);
            Assert.Empty(key);
        }
    }

    [Theory]
    [InlineData("", "56 characters")]
    [InlineData("ABCDEFG-ABCDEFG", "56 characters")]
    [InlineData("ABCDEFG-ABCDEF!", "only letters")]
    [InlineData(null, "Enter the recovery key")]
    public void RecoveryKey_ShapeProblems_AreNamed(string? input, string expected)
    {
        Assert.Contains(expected, RecoveryKey.TryParse(input, out _));
    }

    [Fact]
    public void RecoveryKey_LastGroupConfirmation_IsCaseInsensitive_AndExact()
    {
        var text = RecoveryKey.Format(RecoveryKey.Generate());
        var last = RecoveryKey.LastGroup(text);
        Assert.True(RecoveryKey.LastGroupMatches(text, last.ToLowerInvariant()));
        Assert.False(RecoveryKey.LastGroupMatches(text, last[..6]));
        Assert.False(RecoveryKey.LastGroupMatches(text, text.Split('-')[0]));
        Assert.False(RecoveryKey.LastGroupMatches(text, null));
    }

    [Fact]
    public void RecoveryWrap_UnwrapsOnlyWithItsOwnKey()
    {
        var vaultKey = RandomNumberGenerator.GetBytes(32);
        var rk = RecoveryKey.Generate();
        var wrap = RecoveryWrap.Create(vaultKey, rk, DateTimeOffset.UtcNow);
        Assert.True(wrap.IsWellFormed());
        Assert.True(wrap.IsFor(rk));
        Assert.Equal(vaultKey, wrap.TryUnwrap(rk));

        var other = RecoveryKey.Generate();
        Assert.False(wrap.IsFor(other));
        Assert.Null(wrap.TryUnwrap(other));

        var tampered = Convert.FromBase64String(wrap.Wrapped);
        tampered[0] ^= 1;
        wrap.Wrapped = Convert.ToBase64String(tampered);
        Assert.Null(wrap.TryUnwrap(rk));
        wrap.Salt = "short";
        Assert.False(wrap.IsWellFormed());
    }

    [Fact]
    public void Confirm_RefusesAWrongLastGroup_AndAnExpiredKey_AndChangesNothing()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z"));
        var vault = OpenA(Dir("a"), time);
        var (id, key, _) = vault.BeginRecovery();
        var ex = Assert.Throws<SecretBackupException>(() => vault.ConfirmRecovery(id, "AAAAAAA"));
        Assert.Equal(SecretBackupException.BadRecoveryKey, ex.Reason);
        Assert.Null(vault.Recovery);

        time.Advance(SecretVault.PendingRecoveryLifetime + TimeSpan.FromSeconds(1));
        Assert.Throws<SecretBackupException>(() => vault.ConfirmRecovery(id, RecoveryKey.LastGroup(key)));
        Assert.Null(vault.Recovery);
        Assert.False(File.Exists(Path.Combine(Dir("a"), "vault.recovery.json")));
    }

    [Fact]
    public void RecoveryKey_IsStoredNowhere_OnlyItsWrap()
    {
        var vault = OpenA(Dir("a"));
        var key = WithRecoveryKey(vault);
        Assert.NotNull(OpenA(Dir("a")).Recovery); // survives reopen
        Assert.Null(RecoveryKey.TryParse(key, out var raw));
        foreach (var file in Directory.EnumerateFiles(Dir("a")))
        {
            var bytes = File.ReadAllBytes(file);
            var text = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain(key.Replace("-", ""), text);
            Assert.DoesNotContain(Convert.ToBase64String(raw), text);
            Assert.False(bytes.AsSpan().IndexOf(raw) >= 0, $"raw recovery key bytes in {Path.GetFileName(file)}");
        }
    }

    [Fact]
    public void Regenerating_ReplacesTheWrap_OldBackupsStillNeedTheOldKey()
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary, scopes: ["local"]);
        var oldKey = WithRecoveryKey(vault);
        var oldBackup = vault.CreateBackup("default", "PC-A", DateTimeOffset.UtcNow).File;
        var newKey = WithRecoveryKey(vault);
        Assert.NotEqual(oldKey, newKey);

        var ex = Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(oldBackup, newKey));
        Assert.Equal(SecretBackupException.WrongRecoveryKey, ex.Reason);
        Assert.Single(SecretVault.OpenBackup(oldBackup, oldKey).Secrets);
        var newBackup = vault.CreateBackup("default", "PC-A", DateTimeOffset.UtcNow).File;
        Assert.Single(SecretVault.OpenBackup(newBackup, newKey).Secrets);
    }

    // --- The backup file --------------------------------------------------------------------------

    [Fact]
    public void Backup_WithoutARecoveryKey_IsRefused()
    {
        var ex = Assert.Throws<SecretBackupException>(() => OpenA(Dir("a")).CreateBackup("default", "PC", DateTimeOffset.UtcNow));
        Assert.Equal(SecretBackupException.NoRecoveryKey, ex.Reason);
    }

    [Fact]
    public void Backup_RoundTrips_AndShowsNothingButItsHeader()
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary, aliases: ["OPENAI_KEY"], description: "personal", scopes: ["local", "hosts:*"]);
        vault.Put("GITHUB_TOKEN", "ghp_second-value-1234567", delivery: "on-request");
        var key = WithRecoveryKey(vault);
        var sealedBackup = vault.CreateBackup("default", "PC-A", DateTimeOffset.Parse("2026-12-11T09:00:00Z"));
        vault.VerifyBackup(sealedBackup.File, sealedBackup);

        var text = Encoding.UTF8.GetString(sealedBackup.File);
        Assert.DoesNotContain(Canary, text);
        Assert.DoesNotContain("OPENAI_API_KEY", text); // names and scopes are inside the payload too
        Assert.DoesNotContain("hosts:*", text);
        Assert.DoesNotContain("protection", text);
        // The OS wrap (here: the key file) is not in the backup in any form.
        var osWrap = File.ReadAllBytes(Path.Combine(Dir("a"), "vault.key"));
        Assert.DoesNotContain(Convert.ToBase64String(osWrap), text);

        var header = JsonNode.Parse(text)!;
        Assert.Equal("beagleterm-secrets-backup", header["format"]!.GetValue<string>());
        Assert.Equal(1, header["version"]!.GetValue<int>());
        Assert.Equal("default", header["instance"]!.GetValue<string>());
        Assert.Equal("PC-A", header["machine"]!.GetValue<string>());
        Assert.Equal(2, header["secretCount"]!.GetValue<int>());

        var opened = SecretVault.OpenBackup(sealedBackup.File, key);
        var openai = opened.Secrets.Single(s => s.Name == "OPENAI_API_KEY");
        Assert.Equal(Canary, openai.Value);
        Assert.Equal(new[] { "OPENAI_KEY" }, openai.Aliases);
        Assert.Equal(new[] { "local", "hosts:*" }, openai.Scopes);
        Assert.Equal("personal", openai.Description);
        Assert.Equal("on-request", opened.Secrets.Single(s => s.Name == "GITHUB_TOKEN").Delivery);
    }

    [Fact]
    public void Backup_TakenOnOneMachine_RestoresOnAnotherWithADifferentOsWrap()
    {
        var a = OpenA(Dir("machine-a"));
        a.Put("OPENAI_API_KEY", Canary, scopes: ["local", "host:beagle@buildhost3:22"]);
        a.Put("B2_APPLICATION_KEY", "b2-application-key-value-99", delivery: "on-request");
        var key = WithRecoveryKey(a);
        var backup = a.CreateBackup("default", "PC-A", DateTimeOffset.UtcNow).File;

        // Machine B: another directory, another OS wrap, an empty vault.
        var b = SecretVault.Open(Dir("machine-b"), new OtherMachineProtector());
        var opened = SecretVault.OpenBackup(backup, key);
        var outcome = b.Restore(opened, null, null);
        Assert.Equal(new[] { "B2_APPLICATION_KEY", "OPENAI_API_KEY" }, outcome.Added.Order(StringComparer.Ordinal));
        Assert.Equal("adopted", outcome.Recovery);

        // Reopened from disk under B's own wrap, the values are there and the scopes came along.
        var reopened = SecretVault.Open(Dir("machine-b"), new OtherMachineProtector());
        var lease = Assert.Single(reopened.LeasesFor("beagle@buildhost3:22", DateTimeOffset.MaxValue));
        Assert.Equal(Canary, lease.Value);
        Assert.DoesNotContain(Canary, File.ReadAllText(Path.Combine(Dir("machine-b"), "vault.json")));

        // B's own backups open with the SAME recovery key the user already keeps.
        var fromB = reopened.CreateBackup("default", "PC-B", DateTimeOffset.UtcNow).File;
        Assert.Equal(2, SecretVault.OpenBackup(fromB, key).Secrets.Count);
        // ...and a vault with the file protector cannot be opened with B's files (the wraps really differ).
        Assert.False(File.Exists(Path.Combine(Dir("machine-b"), "vault.key")));
    }

    [Fact]
    public void Open_NamesAWrongKey_ATypo_AndADamagedFile_Differently()
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary);
        var key = WithRecoveryKey(vault);
        var file = vault.CreateBackup("default", "PC", DateTimeOffset.UtcNow).File;

        Assert.Equal(SecretBackupException.WrongRecoveryKey,
            Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(file, RecoveryKey.Format(RecoveryKey.Generate()))).Reason);
        var typo = (key[0] == 'A' ? 'B' : 'A') + key[1..];
        Assert.Equal(SecretBackupException.BadRecoveryKey,
            Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(file, typo)).Reason);

        var node = JsonNode.Parse(file)!;
        var cipher = Convert.FromBase64String(node["payload"]!["cipher"]!.GetValue<string>());
        cipher[cipher.Length / 2] ^= 0x40;
        node["payload"]!["cipher"] = Convert.ToBase64String(cipher);
        var damaged = Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(Encoding.UTF8.GetBytes(node.ToJsonString()), key));
        Assert.Equal(SecretBackupException.BadBackup, damaged.Reason);
        Assert.DoesNotContain(Canary, damaged.Message);
    }

    [Theory]
    [InlineData("machine", "SOMEONE-ELSE")]
    [InlineData("instance", "work")]
    [InlineData("createdAt", "2020-01-01T00:00:00+00:00")]
    public void EditingAnyHeaderField_FailsTheTag(string field, string value)
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary);
        var key = WithRecoveryKey(vault);
        var node = JsonNode.Parse(vault.CreateBackup("default", "PC", DateTimeOffset.UtcNow).File)!;
        node[field] = value;
        var ex = Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(Encoding.UTF8.GetBytes(node.ToJsonString()), key));
        Assert.Equal(SecretBackupException.BadBackup, ex.Reason);
    }

    [Fact]
    public void ACountThatDoesNotMatchThePayload_IsRefused()
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary);
        var key = WithRecoveryKey(vault);
        var node = JsonNode.Parse(vault.CreateBackup("default", "PC", DateTimeOffset.UtcNow).File)!;
        node["secretCount"] = 5; // also covered by the tag, but the refusal must be bad-backup either way
        Assert.Equal(SecretBackupException.BadBackup,
            Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(Encoding.UTF8.GetBytes(node.ToJsonString()), key)).Reason);
    }

    [Fact]
    public void ATruncatedFile_IsRefusedAsBadBackup_AtEveryLength()
    {
        var vault = OpenA(Dir("a"));
        vault.Put("OPENAI_API_KEY", Canary);
        var key = WithRecoveryKey(vault);
        var file = vault.CreateBackup("default", "PC", DateTimeOffset.UtcNow).File;
        for (var len = 0; len < file.Length; len += Math.Max(1, file.Length / 97))
        {
            var ex = Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(file[..len], key));
            Assert.Equal(SecretBackupException.BadBackup, ex.Reason);
        }
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{\"format\":\"something-else\",\"version\":1}")]
    [InlineData("{\"format\":\"beagleterm-secrets-backup\",\"version\":99}")]
    [InlineData("{\"format\":\"beagleterm-secrets-backup\",\"version\":1,\"secretCount\":1}")]
    [InlineData("{\"format\":\"beagleterm-secrets-backup\",\"version\":1,\"secretCount\":999999999,\"recovery\":{},\"payload\":{}}")]
    [InlineData("{\"format\":[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]}")]
    public void HostileFiles_AreRefusedAsBadBackup(string content)
    {
        var key = RecoveryKey.Format(RecoveryKey.Generate());
        var ex = Assert.Throws<SecretBackupException>(() => SecretVault.OpenBackup(Encoding.UTF8.GetBytes(content), key));
        Assert.Equal(SecretBackupException.BadBackup, ex.Reason);
    }

    [Fact]
    public void AnOversizedFile_IsRefusedBeforeItIsParsed()
    {
        var huge = new byte[SecretBackupFile.MaxBytes + 1];
        huge.AsSpan().Fill((byte)' ');
        var ex = Assert.Throws<SecretBackupException>(() => SecretBackupFile.Parse(huge));
        Assert.Contains("too large", ex.Message);
    }

    // --- Merging --------------------------------------------------------------------------------

    private (SecretVault Local, SecretVault.OpenedBackup Backup) LocalAndBackup(FakeTimeProvider time)
    {
        var remote = OpenA(Dir("from"), time);
        remote.Put("ONLY_IN_BACKUP", "only-in-backup-value");
        remote.Put("SAME_BOTH", "same-value-in-both-1");
        remote.Put("DIFFERS", "backup-side-value-22");
        var key = WithRecoveryKey(remote);
        var file = remote.CreateBackup("default", "PC-A", time.GetUtcNow()).File;

        var local = SecretVault.Open(Dir("to"), new OtherMachineProtector(), time);
        local.Put("SAME_BOTH", "same-value-in-both-1");
        time.Advance(TimeSpan.FromMinutes(5));
        local.Put("DIFFERS", "local-side-value-333"); // changed later here: local is newer
        local.Put("ONLY_HERE", "only-here-value-4444");
        return (local, SecretVault.OpenBackup(file, key));
    }

    [Fact]
    public void Plan_SaysNewSameAndConflict_WithWhichIsNewer()
    {
        var (local, backup) = LocalAndBackup(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z")));
        var plan = local.PlanRestore(backup).ToDictionary(p => p.Name);
        Assert.Equal(SecretVault.StatusNew, plan["ONLY_IN_BACKUP"].Status);
        Assert.Equal(SecretVault.StatusSame, plan["SAME_BOTH"].Status);
        Assert.Equal(SecretVault.StatusConflict, plan["DIFFERS"].Status);
        Assert.Equal("local", plan["DIFFERS"].Newer);
        Assert.False(plan.ContainsKey("ONLY_HERE"));
    }

    [Fact]
    public void Restore_WithAnUndecidedConflict_NamesIt_AndChangesNothing()
    {
        var (local, backup) = LocalAndBackup(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z")));
        var before = File.ReadAllBytes(Path.Combine(Dir("to"), "vault.json"));
        var ex = Assert.Throws<SecretBackupException>(() => local.Restore(backup, "ask", null));
        Assert.Equal(SecretBackupException.Conflicts, ex.Reason);
        Assert.Equal(new[] { "DIFFERS" }, ex.Names);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Dir("to"), "vault.json")));
        Assert.Null(local.Get("ONLY_IN_BACKUP"));
    }

    [Fact]
    public void Restore_KeepNewer_KeepsTheLaterLocalValue_AndNeverDeletes()
    {
        var (local, backup) = LocalAndBackup(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z")));
        var outcome = local.Restore(backup, "newer", null);
        Assert.Equal(new[] { "ONLY_IN_BACKUP" }, outcome.Added);
        Assert.Empty(outcome.Replaced);
        Assert.Equal(new[] { "DIFFERS" }, outcome.KeptLocal);
        Assert.Equal(new[] { "SAME_BOTH" }, outcome.Same);
        var values = local.LeasesFor("local", DateTimeOffset.MaxValue).ToDictionary(l => l.Name, l => l.Value);
        Assert.Equal("local-side-value-333", values["DIFFERS"]);
        Assert.Equal("only-in-backup-value", values["ONLY_IN_BACKUP"]);
        Assert.Equal("only-here-value-4444", values["ONLY_HERE"]);
        Assert.Equal("adopted", outcome.Recovery); // the local vault had no recovery key: it takes the one typed
    }

    [Fact]
    public void Restore_PerSecretChoice_TakesTheBackupsValue_AndItsTimestamps()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-11T09:00:00Z"));
        var (local, backup) = LocalAndBackup(time);
        var backupUpdated = backup.Secrets.Single(s => s.Name == "DIFFERS").UpdatedAt;
        var outcome = local.Restore(backup, "ask", new Dictionary<string, string> { ["DIFFERS"] = "backup" });
        Assert.Equal(new[] { "DIFFERS" }, outcome.Replaced);
        Assert.Equal(backupUpdated, local.Get("DIFFERS")!.UpdatedAt);
        Assert.Empty(local.Get("DIFFERS")!.LastUsed); // another machine's bookkeeping is not carried over (read before leasing records one)
        Assert.Equal("backup-side-value-22", local.LeasesFor("local", DateTimeOffset.MaxValue).Single(l => l.Name == "DIFFERS").Value);
    }

    [Fact]
    public void Restore_ThatWouldMakeTwoSecretsSetOneVariable_IsRefusedWhole()
    {
        var remote = OpenA(Dir("from"));
        remote.Put("ANTHROPIC_API_KEY", "anthropic-value-12345", aliases: ["CLAUDE_API_KEY"]);
        remote.Put("UNRELATED_KEY", "unrelated-value-12345");
        var key = WithRecoveryKey(remote);
        var opened = SecretVault.OpenBackup(remote.CreateBackup("default", "A", DateTimeOffset.UtcNow).File, key);

        var local = SecretVault.Open(Dir("to"), new OtherMachineProtector());
        local.Put("CLAUDE_KEY", "local-claude-value-123", aliases: ["CLAUDE_API_KEY"]);
        Assert.Throws<ArgumentException>(() => local.Restore(opened, "backup", null));
        Assert.Null(local.Get("UNRELATED_KEY"));
        Assert.Null(local.Get("ANTHROPIC_API_KEY"));
    }

    [Fact]
    public void Restore_IntoAVaultWithItsOwnRecoveryKey_KeepsThatKey()
    {
        var remote = OpenA(Dir("from"));
        remote.Put("A_KEY", "a-key-value-123456");
        var key = WithRecoveryKey(remote);
        var opened = SecretVault.OpenBackup(remote.CreateBackup("default", "A", DateTimeOffset.UtcNow).File, key);

        var local = SecretVault.Open(Dir("to"), new OtherMachineProtector());
        WithRecoveryKey(local);
        var localId = local.Recovery!.KeyId;
        Assert.Equal("kept", local.Restore(opened, null, null).Recovery);
        Assert.Equal(localId, local.Recovery!.KeyId);
    }

    // --- File names and retention ------------------------------------------------------------------

    [Fact]
    public void FileNames_ParseBack_AndForeignNamesDoNot()
    {
        var at = DateTimeOffset.Parse("2026-12-11T09:08:07Z");
        var prefix = SecretBackupFile.Prefix("default", "PC A/1");
        var name = SecretBackupFile.FileName("default", "PC A/1", at);
        Assert.StartsWith("beagleterm-secrets-default-PC_A_1-20261211-090807Z", name);
        Assert.Equal(at, SecretBackupFile.TimeOf(name, prefix));
        Assert.Equal(at, SecretBackupFile.TimeOf(name.Replace("Z.btbackup", "Z-2.btbackup"), prefix));
        Assert.Null(SecretBackupFile.TimeOf("beagleterm-secrets-work-PC_A_1-20261211-090807Z.btbackup", prefix));
        Assert.Null(SecretBackupFile.TimeOf(prefix + "notadate.btbackup", prefix));
        Assert.Null(SecretBackupFile.TimeOf(name + ".tmp", prefix));
    }

    [Fact]
    public void Retention_KeepsTheNewestTen_AndOnePerWeekForEightWeeks()
    {
        var now = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
        // One backup a day for 100 days, newest first.
        var files = Enumerable.Range(0, 100).Select(d => ($"f{d:D3}", now - TimeSpan.FromDays(d) - TimeSpan.FromHours(1))).ToList();
        var pruned = SecretBackupService.ToPrune(files, now).ToHashSet();
        var kept = files.Select(f => f.Item1).Where(n => !pruned.Contains(n)).ToList();

        Assert.All(Enumerable.Range(0, 10), d => Assert.Contains($"f{d:D3}", kept));
        // One in each of weeks 2..8 beyond the newest ten (days 14, 21, ... 49 start each window's newest).
        foreach (var d in new[] { 14, 21, 28, 35, 42, 49 }) Assert.Contains($"f{d:D3}", kept);
        Assert.True(kept.Count <= SecretBackupService.KeepNewest + SecretBackupService.KeepWeeks);
        Assert.DoesNotContain("f099", kept);
        Assert.DoesNotContain("f060", kept);
    }

    [Fact]
    public void Retention_OfAFewFiles_DeletesNothing()
    {
        var now = DateTimeOffset.UtcNow;
        var files = Enumerable.Range(0, 4).Select(i => ($"f{i}", now - TimeSpan.FromHours(i))).ToList();
        Assert.Empty(SecretBackupService.ToPrune(files, now));
    }
}
