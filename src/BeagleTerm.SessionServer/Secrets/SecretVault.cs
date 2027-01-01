using BeagleTerm.Secrets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The user's secrets, at rest, on THIS computer (SPEC §4). Only the local daemon opens one: a
/// remote daemon is the source of truth for its host's sessions, not a keeper of the user's keys.
/// </summary>
/// <remarks>
/// <para>
/// One file, <c>vault.json</c>: names and metadata in the clear (so the UI can list what exists
/// without decrypting), each value sealed with AES-256-GCM under the vault key, the secret's name as
/// associated data (a ciphertext cannot be moved to another name). The vault key itself is wrapped by
/// <see cref="ISecretKeyProtector"/>. Writes replace-rename, so a crash never leaves half a vault.
/// </para>
/// <para>
/// Thread-safe: every member takes one lock. Values are decrypted only on the paths that hand one out
/// (<see cref="LeasesFor"/>), never to list.
/// </para>
/// </remarks>
internal sealed partial class SecretVault
{
    private const string FileName = "vault.json";

    /// <summary>
    /// 2: a secret carries <c>aliases</c>. 1 carried one <c>envName</c>; a version 1 file is still read
    /// (forever — a rolled-back migration leaves one on disk) and is rewritten as 2 when opened.
    /// </summary>
    internal const int FormatVersion = 2;

    private const int LegacyFormatVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly byte[] _key;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private readonly Func<byte[], byte[]>? _migrationWriteFilter;

    public ISecretKeyProtector Protector { get; }

    private SecretVault(string directory, ISecretKeyProtector protector, byte[] key, TimeProvider time,
        Func<byte[], byte[]>? migrationWriteFilter)
    {
        _directory = directory;
        _path = Path.Combine(directory, FileName);
        Protector = protector;
        _key = key;
        _time = time;
        _migrationWriteFilter = migrationWriteFilter;
    }

    /// <summary>Opens (or creates) the vault in <paramref name="directory"/>, owner-only.</summary>
    /// <param name="migrationWriteFilter">
    /// Tests only: what the format migration writes passes through it, so a test can make the write fail
    /// or come back different and see the migration roll back.
    /// </param>
    public static SecretVault Open(string directory, ISecretKeyProtector protector, TimeProvider? time = null,
        Func<byte[], byte[]>? migrationWriteFilter = null)
    {
        BeagleTerm.Utilities.PrivateDirectory.Ensure(directory);
        var vault = new SecretVault(directory, protector, protector.LoadOrCreateKey(directory), time ?? TimeProvider.System,
            migrationWriteFilter);
        vault.Load();
        vault.LoadRecovery();
        return vault;
    }

    /// <summary>What the last <see cref="Open"/> did about the file's format (tests, and the log).</summary>
    internal MigrationOutcome Migration { get; private set; } = MigrationOutcome.None;

    internal enum MigrationOutcome { None, Migrated, RolledBack, Deferred }

    /// <summary>
    /// Every pair of stored secrets that would set the same variable on a host both are allowed on.
    /// Saving refuses to make one; a vault from before aliases can hold one (a secret whose old
    /// variable was another's name), and this is how Settings shows it.
    /// </summary>
    public IReadOnlyList<SecretVariableConflict> Conflicts()
    {
        lock (_gate) return ConflictsLocked(_entries.Values, changed: null);
    }

    public IReadOnlyList<SecretMetadata> List()
    {
        lock (_gate) return _entries.Values.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => e.ToMetadata()).ToList();
    }

    public SecretMetadata? Get(string name)
    {
        lock (_gate) return _entries.TryGetValue(name, out var e) ? e.ToMetadata() : null;
    }

    /// <summary>
    /// Creates a secret, or replaces an existing one's value (a rotation) and any metadata given.
    /// Throws <see cref="ArgumentException"/> for input the rules refuse; the message names the field.
    /// </summary>
    /// <param name="aliases">The other variables it is set as; null keeps an existing secret's.</param>
    /// <param name="legacyEnvName">An older client's single <c>envName</c>: added as an alias unless it is the name.</param>
    public SecretMetadata Put(string name, string value, IReadOnlyList<string>? aliases = null, string? description = null,
        string? delivery = null, IReadOnlyList<string>? scopes = null, string? legacyEnvName = null)
        => PutAll([new PutItem(name, value, aliases, description, delivery, scopes, legacyEnvName)])[0];

    /// <summary>A store met secrets it was not to replace; nothing was stored.</summary>
    public sealed class SecretsExistException(IReadOnlyList<string> names) : Exception("already in the vault")
    {
        public IReadOnlyList<string> Names { get; } = names;
    }

    /// <summary>One secret for <see cref="PutAll"/>.</summary>
    public sealed record PutItem(string Name, string Value, IReadOnlyList<string>? Aliases = null, string? Description = null,
        string? Delivery = null, IReadOnlyList<string>? Scopes = null, string? LegacyEnvName = null);

    /// <summary>
    /// Stores every item or none: each is validated before anything changes, the changes are made
    /// on copies, and one save commits them. A failure anywhere (a rule, the seal, the write) leaves
    /// the vault — in memory and on disk — as it was. A per-item loop of <see cref="Put"/> left the
    /// secrets before a failure stored and the rest not, which a caller told "failed" cannot see.
    /// </summary>
    /// <param name="mayReplace">The stored secrets this may replace; null is all. Any other one there is refuses the whole store
    /// (<see cref="SecretsExistException"/>), decided under the same lock as the change.</param>
    /// <param name="checkOnly">Only refuses what a store would refuse now: nothing is stored, and the result is empty.</param>
    public IReadOnlyList<SecretMetadata> PutAll(IReadOnlyList<PutItem> items, IReadOnlyCollection<string>? mayReplace = null, bool checkOnly = false)
    {
        foreach (var i in items)
        {
            if (!SecretRules.IsValidName(i.Name)) throw new ArgumentException("name must be a valid environment variable name");
            if (SecretRules.ValueProblem(i.Value) is { } problem) throw new ArgumentException(problem);
            Validate(i.Name, i.Aliases, i.LegacyEnvName, i.Description, i.Delivery, i.Scopes);
        }

        lock (_gate)
        {
            if (mayReplace is not null && items.Select(i => i.Name).Where(n => _entries.ContainsKey(n) && !mayReplace.Contains(n)).ToList()
                is { Count: > 0 } kept) throw new SecretsExistException(kept);
            var before = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            void PutBack()
            {
                _entries.Clear();
                foreach (var kv in before) _entries[kv.Key] = kv.Value;
            }
            try
            {
                var now = _time.GetUtcNow();
                foreach (var i in items)
                {
                    Entry entry;
                    if (_entries.TryGetValue(i.Name, out var existing))
                    {
                        // A copy, never the stored object: rollback restores the originals.
                        entry = existing.Copy();
                        entry.Seal(_key, i.Value);
                        entry.UpdatedAt = now;
                        entry.RotatedAt = now;
                        Apply(entry, i.Aliases, i.LegacyEnvName, i.Description, i.Delivery, i.Scopes);
                    }
                    else
                    {
                        entry = new Entry
                        {
                            Name = i.Name,
                            Aliases = [.. SecretVariables.Normalize(i.Name,
                                [.. i.Aliases ?? [], .. SecretVariables.FromLegacyEnvName(i.Name, i.LegacyEnvName)])],
                            Description = string.IsNullOrWhiteSpace(i.Description) ? null : i.Description,
                            Delivery = i.Delivery ?? SecretDelivery.Auto,
                            Scopes = (i.Scopes ?? [SecretPolicy.Local]).Distinct(StringComparer.Ordinal).ToList(),
                            CreatedAt = now,
                            UpdatedAt = now,
                        };
                        entry.Seal(_key, i.Value);
                    }
                    _entries[i.Name] = entry;
                }
                ThrowOnNewConflictLocked(before.Values, items.Select(i => i.Name));
                if (checkOnly)
                {
                    PutBack();
                    return [];
                }
                SaveLocked();
            }
            catch
            {
                PutBack();
                throw;
            }
            return items.Select(i => _entries[i.Name].ToMetadata()).ToList();
        }
    }

    /// <summary>
    /// Changes metadata only. Null leaves a field as it is; the value is untouched. A change that would
    /// make two secrets set one variable on a shared host is refused, and nothing changes.
    /// </summary>
    public SecretMetadata? Update(string name, IReadOnlyList<string>? aliases = null, string? description = null,
        string? delivery = null, IReadOnlyList<string>? scopes = null, string? legacyEnvName = null)
    {
        Validate(name, aliases, legacyEnvName, description, delivery, scopes);
        lock (_gate)
        {
            if (!_entries.TryGetValue(name, out var existing)) return null;
            var entry = existing.Copy();
            Apply(entry, aliases, legacyEnvName, description, delivery, scopes);
            entry.UpdatedAt = _time.GetUtcNow();
            var before = _entries.Values.ToList();
            _entries[name] = entry;
            try
            {
                ThrowOnNewConflictLocked(before, [name]);
                SaveLocked();
            }
            catch
            {
                _entries[name] = existing;
                throw;
            }
            return entry.ToMetadata();
        }
    }

    /// <summary>
    /// How <paramref name="names"/> are handed to new terminals, and nothing else about them. All or nothing: with a
    /// name the vault lacks (<c>Missing</c>) no secret changes. <c>Unchanged</c> already had this delivery.
    /// </summary>
    public (IReadOnlyList<string> Changed, IReadOnlyList<string> Unchanged, IReadOnlyList<string> Missing) SetDelivery(
        IReadOnlyList<string> names, string delivery, string? forHost = null)
    {
        if (!SecretDelivery.IsValid(delivery)) throw new ArgumentException(SecretDelivery.Choices);
        lock (_gate)
        {
            var missing = names.Where(n => !_entries.TryGetValue(n, out var e)
                || (forHost is not null && !SecretPolicy.Allows(e.Scopes, forHost))).ToList();
            if (missing.Count > 0) return ([], [], missing);
            var changed = names.Where(n => _entries[n].Delivery != delivery).ToList();
            if (changed.Count == 0) return ([], names, []);
            var before = changed.Select(n => _entries[n]).ToList();
            try
            {
                foreach (var name in changed)
                {
                    var entry = _entries[name].Copy();
                    entry.Delivery = delivery;
                    entry.UpdatedAt = _time.GetUtcNow();
                    _entries[name] = entry;
                }
                SaveLocked();
            }
            catch
            {
                foreach (var entry in before) _entries[entry.Name] = entry;
                throw;
            }
            return (changed, names.Except(changed, StringComparer.Ordinal).ToList(), []);
        }
    }

    public bool Delete(string name)
    {
        lock (_gate)
        {
            if (!_entries.Remove(name)) return false;
            SaveLocked();
        }
        return true;
    }

    /// <summary>
    /// The secrets <paramref name="connectionKey"/> may have, decrypted, as leases that expire at
    /// <paramref name="expiresAt"/> — and records the delivery in <c>lastUsed</c> (SPEC §4.3).
    /// A value leaves the vault for a host only here; for a login, by <see cref="CredentialValue"/>.
    /// </summary>
    public IReadOnlyList<SecretLease> LeasesFor(string connectionKey, DateTimeOffset expiresAt) =>
        GrantsFor(connectionKey, expiresAt).Select(g => g.Lease).ToList();

    /// <summary>
    /// <see cref="LeasesFor"/>, saying of each whether only <c>hosts:*</c> covers the host — the ones
    /// the GUI asks the user about before lending (SPEC §6.2). Records last use for every grant: the
    /// value has left the vault for the GUI either way.
    /// </summary>
    public IReadOnlyList<SecretGrant> GrantsFor(string connectionKey, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            var grants = new List<SecretGrant>();
            var now = _time.GetUtcNow();
            foreach (var entry in _entries.Values.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (!SecretPolicy.Allows(entry.Scopes, connectionKey)) continue;
                grants.Add(new SecretGrant(
                    new SecretLease(entry.Name, [.. entry.Aliases ?? []], entry.Open(_key), entry.Delivery, expiresAt),
                    !SecretPolicy.AllowsExplicitly(entry.Scopes, connectionKey)));
                entry.LastUsed[connectionKey] = now;
            }
            if (grants.Count > 0) TrySaveLocked();
            return grants;
        }
    }

    /// <summary>
    /// The value of the secret <paramref name="name"/> for a credential the daemon itself presents
    /// (a <c>psremote://</c> connect), or null when there is no such secret or it is not scoped to
    /// any of <paramref name="connectionKeys"/>. Only an EXPLICIT host scope counts: a password
    /// handed to a remote host's authentication is never covered by the <c>hosts:*</c> wildcard.
    /// The value goes no further than the remoting credential; it is not leased or lent.
    /// </summary>
    public string? CredentialValue(string name, IReadOnlyList<string> connectionKeys)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(name, out var entry)) return null;
            var key = connectionKeys.FirstOrDefault(k => SecretPolicy.AllowsExplicitly(entry.Scopes, k));
            if (key is null) return null;
            entry.LastUsed[key] = _time.GetUtcNow();
            TrySaveLocked();
            return entry.Open(_key);
        }
    }

    private static void Validate(string name, IReadOnlyList<string>? aliases, string? legacyEnvName, string? description,
        string? delivery, IReadOnlyList<string>? scopes)
    {
        if (aliases is not null) SecretVariables.Normalize(name, aliases);
        if (legacyEnvName is not null && !SecretRules.IsValidName(legacyEnvName)) throw new ArgumentException("envName must be a valid environment variable name");
        if (description is { Length: > SecretRules.MaxDescriptionChars }) throw new ArgumentException("description is too long");
        if (delivery is not null && !SecretDelivery.IsValid(delivery)) throw new ArgumentException(SecretDelivery.Choices);
        if (scopes is not null)
        {
            if (scopes.Count > SecretRules.MaxScopes) throw new ArgumentException("too many scopes");
            foreach (var s in scopes)
                if (!SecretPolicy.IsValidScope(s)) throw new ArgumentException("scopes must be 'local', 'hosts:*' or 'host:<connection key>'");
        }
    }

    private static void Apply(Entry entry, IReadOnlyList<string>? aliases, string? legacyEnvName, string? description,
        string? delivery, IReadOnlyList<string>? scopes)
    {
        // An older client's envName adds itself: replacing the list with it would drop aliases the user
        // set in a newer window, and saving an unchanged form must not lose anything.
        if (aliases is not null || legacyEnvName is not null)
            entry.Aliases = [.. SecretVariables.Normalize(entry.Name,
                [.. aliases ?? entry.Aliases ?? [], .. SecretVariables.FromLegacyEnvName(entry.Name, legacyEnvName)])];
        if (description is not null) entry.Description = string.IsNullOrWhiteSpace(description) ? null : description;
        if (delivery is not null) entry.Delivery = delivery;
        if (scopes is not null) entry.Scopes = scopes.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The conflicts among <paramref name="entries"/>, or only those involving <paramref name="changed"/>.</summary>
    private static List<SecretVariableConflict> ConflictsLocked(IEnumerable<Entry> entries, IReadOnlySet<string>? changed)
    {
        var list = entries.OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        var conflicts = new List<SecretVariableConflict>();
        for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                var (a, b) = (list[i], list[j]);
                if (changed is not null && !changed.Contains(a.Name) && !changed.Contains(b.Name)) continue;
                if (!SecretPolicy.Overlaps(a.Scopes, b.Scopes)) continue;
                conflicts.AddRange(SecretVariables.Conflicts([
                    (a.Name, SecretVariables.Of(a.Name, a.Aliases ?? [])),
                    (b.Name, SecretVariables.Of(b.Name, b.Aliases ?? [])),
                ]));
            }
        return conflicts;
    }

    /// <summary>
    /// Save-time half of the rule (<see cref="SecretVariables"/>): a change may not make a secret set a
    /// variable another secret sets on a host both are allowed on. A conflict that was already there
    /// before the change — a vault from before aliases — does not block it; the user can still edit
    /// either secret (to fix it, or anything else), only not add a collision.
    /// </summary>
    private void ThrowOnNewConflictLocked(IEnumerable<Entry> before, IEnumerable<string> changed)
    {
        var set = changed.ToHashSet(StringComparer.Ordinal);
        var existing = ConflictsLocked(before, set).ToHashSet();
        if (ConflictsLocked(_entries.Values, set).FirstOrDefault(c => !existing.Contains(c)) is { } c)
            throw new ArgumentException($"{c.Secret} and {c.Other} would both set {c.Variable} on a host both are allowed on");
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        var original = File.ReadAllBytes(_path);
        var file = JsonSerializer.Deserialize<VaultFile>(original, Json)
            ?? throw new InvalidDataException("vault file is empty");
        if (file.Version is not (FormatVersion or LegacyFormatVersion))
            throw new InvalidDataException($"vault format {file.Version} is not supported");
        foreach (var entry in file.Secrets ?? [])
        {
            if (!SecretRules.IsValidName(entry.Name)) continue;
            entry.Upgrade();
            _entries[entry.Name] = entry;
        }
        if (file.Version == LegacyFormatVersion) MigrateLocked(original);
    }

    /// <summary>
    /// Rewrites a version 1 file as version 2 (an <c>envName</c> that differs from the name becomes the
    /// one alias). Stage, verify, swap, roll back: the new file is written beside the old and renamed
    /// over it, read back and compared field for field with what was migrated — every sealed value
    /// byte-identical, every name and alias as expected — and anything else puts the original bytes
    /// back. Any failure leaves the secrets in memory migrated and the file as it was; it is read the
    /// same way next time, and the next save writes version 2. Nothing is left behind.
    /// </summary>
    private void MigrateLocked(byte[] original)
    {
        var tmp = _path + ".tmp";
        try
        {
            // Room for the staged copy beside the original (the copy is about the original's size).
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_path))!).AvailableFreeSpace;
            if (free < original.Length * 2L + 64 * 1024)
            {
                Migration = MigrationOutcome.Deferred;
                ServerLog.Log($"[secrets] vault migration to format {FormatVersion} deferred: too little free space");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Cannot say how much room there is; the write below fails cleanly if there is none.
            ServerLog.Log($"[secrets] could not check free space before the vault migration: {ex.GetType().Name}");
        }

        try
        {
            var bytes = Serialize();
            SecretKeyProtectors.WriteAtomically(_path, _migrationWriteFilter?.Invoke(bytes) ?? bytes);
            VerifyMigrated(File.ReadAllBytes(_path));
            Migration = MigrationOutcome.Migrated;
            ServerLog.Log($"[secrets] vault migrated to format {FormatVersion} ({_entries.Count} secret(s))");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Migration = MigrationOutcome.RolledBack;
            ServerLog.Log($"[secrets] vault migration to format {FormatVersion} failed, rolling back: {ex.GetType().Name}");
            try
            {
                if (!File.Exists(_path) || !File.ReadAllBytes(_path).AsSpan().SequenceEqual(original))
                    SecretKeyProtectors.WriteAtomically(_path, original);
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            {
                ServerLog.Log($"[secrets] vault migration rollback FAILED: {rollback.GetType().Name}");
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"[secrets] could not remove the vault's staging file: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>Throws unless <paramref name="written"/> is exactly the migrated vault.</summary>
    private void VerifyMigrated(byte[] written)
    {
        var file = JsonSerializer.Deserialize<VaultFile>(written, Json) ?? throw new InvalidDataException("migrated vault is empty");
        if (file.Version != FormatVersion) throw new InvalidDataException("migrated vault has the wrong format");
        var back = (file.Secrets ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
        if (back.Count != _entries.Count) throw new InvalidDataException("migrated vault lost a secret");
        foreach (var e in _entries.Values)
        {
            if (!back.TryGetValue(e.Name, out var b)
                || b.Nonce != e.Nonce || b.Cipher != e.Cipher || b.Tag != e.Tag || b.ValueLength != e.ValueLength
                || !(b.Aliases ?? []).SequenceEqual(e.Aliases ?? [], StringComparer.Ordinal)
                || b.EnvName is not null
                || !b.Scopes.SequenceEqual(e.Scopes, StringComparer.Ordinal))
                throw new InvalidDataException("migrated vault differs from what was migrated");
        }
    }

    private void SaveLocked() => SecretKeyProtectors.WriteAtomically(_path, Serialize());

    private byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(
        new VaultFile { Version = FormatVersion, Protection = Protector.Kind, Secrets = [.. _entries.Values] }, Json);

    /// <summary>Bookkeeping only (<c>lastUsed</c>): a failed write must not fail the delivery it records.</summary>
    private void TrySaveLocked()
    {
        try { SaveLocked(); }
        catch (Exception ex) { ServerLog.Log($"[secrets] could not record last use: {ex.GetType().Name}"); }
    }

    private sealed class VaultFile
    {
        public int Version { get; set; }
        public string? Protection { get; set; }
        public List<Entry>? Secrets { get; set; }
    }

    /// <summary>One persisted secret. The value exists here only as ciphertext.</summary>
    private sealed class Entry
    {
        public string Name { get; set; } = "";

        /// <summary>The other variables it is set as (format 2). Null only in a format 1 record before <see cref="Upgrade"/>.</summary>
        public List<string>? Aliases { get; set; }

        /// <summary>Format 1's one variable. Read, folded into <see cref="Aliases"/>, and never written again.</summary>
        public string? EnvName { get; set; }
        public string? Description { get; set; }

        /// <summary>
        /// Kept as on a lease (<see cref="SecretDelivery.ToWire"/>): a BeagleTerm from before <c>auto-agents</c> that opens
        /// this file, or a backup of it, reads <c>auto</c>, not a word it refuses.
        /// </summary>
        [JsonIgnore]
        public string Delivery
        {
            get => SecretDelivery.FromWire(KeptDelivery, Agents == true);
            set => (KeptDelivery, Agents) = SecretDelivery.ToWire(value);
        }

        [JsonPropertyName("delivery")]
        public string KeptDelivery { get; set; } = SecretDelivery.Auto;

        public bool? Agents { get; set; }
        public List<string> Scopes { get; set; } = [];
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? RotatedAt { get; set; }
        public Dictionary<string, DateTimeOffset> LastUsed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Nonce { get; set; } = "";
        public string Cipher { get; set; } = "";
        public string Tag { get; set; } = "";
        public int ValueLength { get; set; }

        /// <summary>A copy that shares nothing mutable with this entry.</summary>
        public Entry Copy()
        {
            var c = (Entry)MemberwiseClone();
            c.Scopes = [.. Scopes];
            c.Aliases = [.. Aliases ?? []];
            c.LastUsed = new Dictionary<string, DateTimeOffset>(LastUsed, StringComparer.OrdinalIgnoreCase);
            return c;
        }

        public void Seal(byte[] key, string value)
        {
            var plain = Encoding.UTF8.GetBytes(value);
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
                var cipher = new byte[plain.Length];
                var tag = new byte[AesGcm.TagByteSizes.MaxSize];
                using var aes = new AesGcm(key, tag.Length);
                aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(Name));
                Nonce = Convert.ToBase64String(nonce);
                Cipher = Convert.ToBase64String(cipher);
                Tag = Convert.ToBase64String(tag);
                ValueLength = value.Length;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        public string Open(byte[] key)
        {
            var cipher = Convert.FromBase64String(Cipher);
            var tag = Convert.FromBase64String(Tag);
            var plain = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(key, tag.Length);
                aes.Decrypt(Convert.FromBase64String(Nonce), cipher, tag, plain, Encoding.UTF8.GetBytes(Name));
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        /// <summary>
        /// A record as read, in format 2's shape: a format 1 <c>envName</c> that differs from the name is
        /// the one alias — what it always set stays set, and the name is set as well. Aliases a newer file
        /// carries that no longer pass the rules are dropped rather than refusing the whole vault.
        /// </summary>
        public void Upgrade()
        {
            var aliases = Aliases ?? [.. SecretVariables.FromLegacyEnvName(Name, EnvName)];
            Aliases = aliases.Where(SecretRules.IsValidName).Where(a => a != Name).Distinct(StringComparer.Ordinal)
                .Take(SecretVariables.MaxAliases).ToList();
            EnvName = null;
        }

        public SecretMetadata ToMetadata() => new(Name, [.. Aliases ?? []], Description, Delivery, Scopes.ToList(),
            CreatedAt, UpdatedAt, RotatedAt, new Dictionary<string, DateTimeOffset>(LastUsed), ValueLength);
    }
}
