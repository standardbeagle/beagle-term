using BeagleTerm.Secrets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The vault's recovery key, its backups and restoring one (SPEC §4.4). Here rather than in a service
/// because each of them needs the vault key, which never leaves this class.
/// </summary>
internal sealed partial class SecretVault
{
    private const string RecoveryFileName = "vault.recovery.json";

    /// <summary>How long a generated key waits for the user to confirm they saved it.</summary>
    internal static TimeSpan PendingRecoveryLifetime = TimeSpan.FromMinutes(10);

    private RecoveryWrap? _recovery;
    private PendingRecovery? _pending;

    /// <summary>A generated key the user has seen and not yet confirmed. Memory only; zeroed when it goes.</summary>
    private sealed class PendingRecovery(string id, byte[] key, string formatted, DateTimeOffset expiresAt)
    {
        public string Id { get; } = id;
        public byte[] Key { get; } = key;
        public string Formatted { get; } = formatted;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
    }

    /// <summary>The recovery wrap in force, or null when no recovery key is set.</summary>
    public RecoveryWrap? Recovery
    {
        get { lock (_gate) return _recovery; }
    }

    private string RecoveryPath => Path.Combine(_directory, RecoveryFileName);

    private void LoadRecovery()
    {
        if (!File.Exists(RecoveryPath)) return;
        try
        {
            var info = new FileInfo(RecoveryPath);
            if (info.Length > 64 * 1024) throw new InvalidDataException("recovery file is too large");
            var wrap = JsonSerializer.Deserialize<RecoveryWrap>(File.ReadAllBytes(RecoveryPath), SecretBackupFile.Json);
            if (wrap is null || !wrap.IsWellFormed()) throw new InvalidDataException("recovery file is malformed");
            _recovery = wrap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Settings then shows "no recovery key" and backups stop with that reason — loudly, not silently.
            ServerLog.Log($"[secrets] the recovery wrap could not be read; treating the vault as having no recovery key: {ex.GetType().Name}");
        }
    }

    // --- The recovery key ---------------------------------------------------------------------

    /// <summary>
    /// Makes a new recovery key and holds it, unconfirmed, for <see cref="PendingRecoveryLifetime"/>.
    /// Nothing changes on disk until <see cref="ConfirmRecovery"/>; a second call replaces the first.
    /// </summary>
    public (string PendingId, string Formatted, DateTimeOffset ExpiresAt) BeginRecovery()
    {
        lock (_gate)
        {
            DropPendingLocked();
            var key = RecoveryKey.Generate();
            var pending = new PendingRecovery("rk-" + Guid.NewGuid().ToString("N"), key, RecoveryKey.Format(key),
                _time.GetUtcNow() + PendingRecoveryLifetime);
            _pending = pending;
            return (pending.Id, pending.Formatted, pending.ExpiresAt);
        }
    }

    public void CancelRecovery(string? pendingId)
    {
        lock (_gate)
        {
            if (_pending is { } p && p.Id == pendingId) DropPendingLocked();
        }
    }

    /// <summary>
    /// Commits the pending key once the user retyped its last group: the vault key gets its recovery
    /// wrap (staged, read back and unwrapped before it counts), replacing any earlier one.
    /// </summary>
    public RecoveryWrap ConfirmRecovery(string? pendingId, string? lastGroup)
    {
        lock (_gate)
        {
            if (_pending is not { } p || p.Id != pendingId || p.ExpiresAt <= _time.GetUtcNow())
            {
                if (_pending is { } stale && stale.ExpiresAt <= _time.GetUtcNow()) DropPendingLocked();
                throw new SecretBackupException(SecretBackupException.BadRecoveryKey,
                    "That recovery key is no longer waiting to be confirmed; make a new one");
            }
            if (!RecoveryKey.LastGroupMatches(p.Formatted, lastGroup))
                throw new SecretBackupException(SecretBackupException.BadRecoveryKey,
                    "That is not the key's last group. Check the copy you saved and type its last 7 characters");
            var wrap = RecoveryWrap.Create(_key, p.Key, _time.GetUtcNow());
            SaveRecoveryLocked(wrap, p.Key);
            DropPendingLocked();
            ServerLog.Log($"[secrets] a new recovery key is set (key {RecoveryKey.ShortId(wrap.KeyId)})");
            return wrap;
        }
    }

    private void DropPendingLocked()
    {
        if (_pending is { } p) CryptographicOperations.ZeroMemory(p.Key);
        _pending = null;
    }

    /// <summary>Stage, verify (read back and unwrap to this vault's key), swap; anything else restores the previous file.</summary>
    private void SaveRecoveryLocked(RecoveryWrap wrap, ReadOnlySpan<byte> recoveryKey)
    {
        var previous = File.Exists(RecoveryPath) ? File.ReadAllBytes(RecoveryPath) : null;
        try
        {
            SecretKeyProtectors.WriteAtomically(RecoveryPath, JsonSerializer.SerializeToUtf8Bytes(wrap, SecretBackupFile.Json));
            var back = JsonSerializer.Deserialize<RecoveryWrap>(File.ReadAllBytes(RecoveryPath), SecretBackupFile.Json);
            var unwrapped = back?.TryUnwrap(recoveryKey);
            var ok = unwrapped is not null && CryptographicOperations.FixedTimeEquals(unwrapped, _key);
            if (unwrapped is not null) CryptographicOperations.ZeroMemory(unwrapped);
            if (!ok) throw new InvalidDataException("the recovery wrap did not read back");
            _recovery = back;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"[secrets] could not save the recovery wrap, rolling back: {ex.GetType().Name}");
            try
            {
                if (previous is null) File.Delete(RecoveryPath);
                else SecretKeyProtectors.WriteAtomically(RecoveryPath, previous);
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            {
                ServerLog.Log($"[secrets] recovery wrap rollback FAILED: {rollback.GetType().Name}");
            }
            throw new SecretBackupException("save-failed", "The recovery key could not be saved on this computer; nothing changed");
        }
        finally
        {
            try { if (File.Exists(RecoveryPath + ".tmp")) File.Delete(RecoveryPath + ".tmp"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logged by the next write */ }
        }
    }

    // --- Backups ------------------------------------------------------------------------------

    /// <summary>A sealed backup and what verifying it must find.</summary>
    internal sealed record SealedBackup(byte[] File, byte[] PayloadHash, RecoveryWrap Recovery, int SecretCount, DateTimeOffset CreatedAt);

    /// <summary>The whole vault as one backup file, in memory. Throws <c>no-recovery-key</c> without a recovery wrap.</summary>
    public SealedBackup CreateBackup(string instance, string machine, DateTimeOffset createdAt)
    {
        lock (_gate)
        {
            var recovery = _recovery ?? throw new SecretBackupException(SecretBackupException.NoRecoveryKey,
                "Set up a recovery key first: a backup cannot be opened anywhere without one");
            var plain = JsonSerializer.SerializeToUtf8Bytes(
                new VaultFile { Version = FormatVersion, Secrets = [.. _entries.Values.OrderBy(e => e.Name, StringComparer.Ordinal)] }, Json);
            try
            {
                var file = SecretBackupFile.Seal(instance, machine, createdAt, _entries.Count, recovery, _key, plain);
                return new SealedBackup(file, SHA256.HashData(plain), recovery, _entries.Count, createdAt);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    /// <summary>
    /// Throws unless <paramref name="written"/> (read back from disk) opens with this vault's key to
    /// exactly what <paramref name="expected"/> sealed, under the recovery wrap it was sealed with.
    /// </summary>
    public void VerifyBackup(byte[] written, SealedBackup expected)
    {
        var file = SecretBackupFile.Parse(written);
        if (!expected.Recovery.SameAs(file.Recovery) || file.SecretCount != expected.SecretCount)
            throw new InvalidDataException("the backup's header differs from what was written");
        byte[] plain;
        lock (_gate) plain = file.OpenPayload(_key);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(plain), expected.PayloadHash))
                throw new InvalidDataException("the backup's payload differs from what was written");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    // --- Restore ------------------------------------------------------------------------------

    /// <summary>Zeroes the recovery key an <see cref="OpenedBackup"/> carries; call when done with it.</summary>
    public static void Forget(OpenedBackup? backup)
    {
        if (backup is not null) CryptographicOperations.ZeroMemory(backup.RecoveryKeyBytes);
    }

    /// <summary>One secret read out of a backup: its record (metadata, sealed under the BACKUP's key) and its value.</summary>
    internal sealed record BackupSecret(string Name, IReadOnlyList<string> Aliases, string? Description, string Delivery,
        IReadOnlyList<string> Scopes, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? RotatedAt, string Value);

    /// <summary>A backup, opened: where it came from and every secret in it.</summary>
    internal sealed record OpenedBackup(SecretBackupFile Header, IReadOnlyList<BackupSecret> Secrets, byte[] RecoveryKeyBytes);

    /// <summary>
    /// Opens a backup with a recovery key typed by the user: the key's check, the key's id against the
    /// backup's, the wrap, the payload, then every record against the vault's own rules. Needs no vault —
    /// a host without one opens a backup to relay it (SPEC §4.4, "from another host").
    /// </summary>
    public static OpenedBackup OpenBackup(byte[] fileBytes, string? recoveryKeyText)
    {
        if (RecoveryKey.TryParse(recoveryKeyText, out var rk) is { } problem)
            throw new SecretBackupException(SecretBackupException.BadRecoveryKey, problem);
        try
        {
            return OpenBackup(fileBytes, rk);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(rk);
            throw;
        }
    }

    private static OpenedBackup OpenBackup(byte[] fileBytes, byte[] rk)
    {
        var header = SecretBackupFile.Parse(fileBytes);
        var backupKey = header.UnwrapVaultKey(rk);
        byte[]? plain = null;
        try
        {
            plain = header.OpenPayload(backupKey);
            VaultFile? payload;
            try
            {
                payload = JsonSerializer.Deserialize<VaultFile>(plain, SecretBackupFile.Json);
            }
            catch (JsonException)
            {
                throw SecretBackupException.Damaged();
            }
            if (payload is null || payload.Version is not (FormatVersion or LegacyFormatVersion)
                || (payload.Secrets?.Count ?? 0) != header.SecretCount)
                throw SecretBackupException.Damaged();

            var secrets = new List<BackupSecret>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in payload.Secrets ?? [])
            {
                if (!SecretRules.IsValidName(e.Name) || !seen.Add(e.Name)) throw SecretBackupException.Damaged();
                e.Upgrade();
                string value;
                try
                {
                    Validate(e.Name, e.Aliases, null, e.Description, e.Delivery, e.Scopes);
                    if (e.Cipher.Length > SecretRules.MaxValueBytes * 2 || e.Tag.Length > 64 || e.Nonce.Length > 64)
                        throw SecretBackupException.Damaged();
                    value = e.Open(backupKey);
                }
                catch (Exception ex) when (ex is ArgumentException or CryptographicException or FormatException)
                {
                    throw new SecretBackupException(SecretBackupException.BadBackup,
                        $"The backup's record for {e.Name} cannot be restored by this BeagleTerm; nothing was restored");
                }
                if (SecretRules.ValueProblem(value) is not null) throw SecretBackupException.Damaged();
                secrets.Add(new BackupSecret(e.Name, [.. e.Aliases ?? []], e.Description, e.Delivery, [.. e.Scopes],
                    e.CreatedAt, e.UpdatedAt, e.RotatedAt, value));
            }
            return new OpenedBackup(header, secrets, rk);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(backupKey);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>What a restore would do to one secret.</summary>
    internal sealed record RestoreItem(string Name, string Status, DateTimeOffset BackupUpdatedAt, DateTimeOffset? LocalUpdatedAt, string? Newer);

    public const string StatusNew = "new";
    public const string StatusSame = "same";
    public const string StatusConflict = "conflict";

    /// <summary>
    /// Per secret: <c>new</c> (not here), <c>same</c> (value and metadata identical — the value compared in
    /// constant time), or <c>conflict</c>, with which side was changed later.
    /// </summary>
    public IReadOnlyList<RestoreItem> PlanRestore(OpenedBackup backup)
    {
        lock (_gate) return PlanLocked(backup);
    }

    private List<RestoreItem> PlanLocked(OpenedBackup backup)
    {
        var plan = new List<RestoreItem>();
        foreach (var b in backup.Secrets.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            if (!_entries.TryGetValue(b.Name, out var local))
            {
                plan.Add(new RestoreItem(b.Name, StatusNew, b.UpdatedAt, null, null));
                continue;
            }
            var same = SameValue(local.Open(_key), b.Value)
                && (local.Aliases ?? []).SequenceEqual(b.Aliases, StringComparer.Ordinal)
                && local.Scopes.SequenceEqual(b.Scopes, StringComparer.Ordinal)
                && local.Delivery == b.Delivery && (local.Description ?? "") == (b.Description ?? "");
            plan.Add(same
                ? new RestoreItem(b.Name, StatusSame, b.UpdatedAt, local.UpdatedAt, null)
                : new RestoreItem(b.Name, StatusConflict, b.UpdatedAt, local.UpdatedAt, b.UpdatedAt > local.UpdatedAt ? "backup" : "local"));
        }
        return plan;
    }

    private static bool SameValue(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        try
        {
            return CryptographicOperations.FixedTimeEquals(x, y);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(x);
            CryptographicOperations.ZeroMemory(y);
        }
    }

    /// <summary>What a restore did.</summary>
    internal sealed record RestoreOutcome(IReadOnlyList<string> Added, IReadOnlyList<string> Replaced, IReadOnlyList<string> KeptLocal,
        IReadOnlyList<string> Same, string Recovery);

    /// <summary>
    /// Merges <paramref name="backup"/> in. A conflict is decided by <paramref name="choices"/>
    /// (<c>backup</c> / <c>local</c>), else by <paramref name="onConflict"/> (<c>newer</c>, <c>local</c>,
    /// <c>backup</c>); <c>ask</c> with an undecided one throws <c>conflicts</c> naming them, and nothing
    /// changes. All or nothing; never deletes a secret the backup lacks. Values are re-sealed under THIS
    /// vault's key. Adopts the recovery key when this vault has none.
    /// </summary>
    /// <param name="names">When given, the only secrets it may add or replace: any other refuses it.</param>
    /// <param name="checkOnly">Only refuses what a restore would refuse now, and says what it would do: nothing changes.</param>
    public RestoreOutcome Restore(OpenedBackup backup, string? onConflict, IReadOnlyDictionary<string, string>? choices,
        IReadOnlyList<string>? names = null, bool checkOnly = false)
    {
        onConflict ??= "ask";
        if (onConflict is not ("ask" or "newer" or "local" or "backup"))
            throw new ArgumentException("onConflict must be ask, newer, local or backup");
        lock (_gate)
        {
            var plan = PlanLocked(backup);
            var take = new List<string>();
            var added = new List<string>();
            var keep = new List<string>();
            var undecided = new List<string>();
            foreach (var item in plan)
            {
                switch (item.Status)
                {
                    case StatusNew:
                        take.Add(item.Name);
                        added.Add(item.Name);
                        break;
                    case StatusConflict:
                        var choice = choices is not null && choices.TryGetValue(item.Name, out var c) ? c
                            : onConflict == "newer" ? item.Newer
                            : onConflict == "ask" ? null : onConflict;
                        if (choice == "backup") take.Add(item.Name);
                        else if (choice == "local") keep.Add(item.Name);
                        else undecided.Add(item.Name);
                        break;
                }
            }
            if (undecided.Count > 0)
                throw new SecretBackupException(SecretBackupException.Conflicts,
                    $"Choose which to keep for {string.Join(", ", undecided)}: the backup's or this computer's", undecided);
            if (names is not null && take.Except(names, StringComparer.Ordinal).ToList() is { Count: > 0 } others)
                throw new SecretBackupException(SecretBackupException.Conflicts,
                    $"The restore would also change {string.Join(", ", others)}, which it was not asked for", others);

            RestoreOutcome Outcome(string recovery) => new(added, take.Except(added).ToList(), keep,
                plan.Where(p => p.Status == StatusSame).Select(p => p.Name).ToList(), recovery);

            var before = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            void PutBack()
            {
                _entries.Clear();
                foreach (var kv in before) _entries[kv.Key] = kv.Value;
            }
            var bySecret = backup.Secrets.ToDictionary(s => s.Name, StringComparer.Ordinal);
            try
            {
                foreach (var name in take)
                {
                    var b = bySecret[name];
                    var entry = new Entry
                    {
                        Name = b.Name,
                        Aliases = [.. b.Aliases],
                        Description = b.Description,
                        Delivery = b.Delivery,
                        Scopes = [.. b.Scopes],
                        CreatedAt = b.CreatedAt,
                        UpdatedAt = b.UpdatedAt,
                        RotatedAt = b.RotatedAt,
                    };
                    entry.Seal(_key, b.Value);
                    _entries[name] = entry;
                }
                if (take.Count > 0) ThrowOnNewConflictLocked(before.Values, take);
                if (checkOnly)
                {
                    PutBack();
                    return Outcome(KeptRecoveryLocked(backup) ?? "adopted");
                }
                if (take.Count > 0) SaveLocked();
            }
            catch
            {
                PutBack();
                throw;
            }

            var recovery = AdoptRecoveryLocked(backup);
            ServerLog.Log($"[secrets] restored a backup: {added.Count} added, {take.Count - added.Count} replaced, " +
                $"{keep.Count} kept, recovery {recovery}");
            return Outcome(recovery);
        }
    }

    /// <summary>
    /// <c>adopted</c>: this vault had no recovery key and now has the one the user just typed;
    /// <c>same</c>: it already had that one; <c>kept</c>: it has a different one, which stays;
    /// <c>not-adopted</c>: adopting failed (the restore still stands; Settings offers to set one up).
    /// </summary>
    private string AdoptRecoveryLocked(OpenedBackup backup)
    {
        if (KeptRecoveryLocked(backup) is { } kept) return kept;
        try
        {
            SaveRecoveryLocked(RecoveryWrap.Create(_key, backup.RecoveryKeyBytes, backup.Header.Recovery?.CreatedAt ?? _time.GetUtcNow()),
                backup.RecoveryKeyBytes);
            return "adopted";
        }
        catch (SecretBackupException)
        {
            return "not-adopted";
        }
    }

    /// <summary><c>same</c> or <c>kept</c> when this vault has a recovery key, which stays; null when it has none.</summary>
    private string? KeptRecoveryLocked(OpenedBackup backup) =>
        _recovery is not { } current ? null : current.IsFor(backup.RecoveryKeyBytes) ? "same" : "kept";
}
