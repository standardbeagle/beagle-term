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
internal sealed class SecretVault
{
    private const string FileName = "vault.json";
    private const int FormatVersion = 1;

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

    public ISecretKeyProtector Protector { get; }

    private SecretVault(string directory, ISecretKeyProtector protector, byte[] key, TimeProvider time)
    {
        _directory = directory;
        _path = Path.Combine(directory, FileName);
        Protector = protector;
        _key = key;
        _time = time;
    }

    /// <summary>Opens (or creates) the vault in <paramref name="directory"/>, owner-only.</summary>
    public static SecretVault Open(string directory, ISecretKeyProtector protector, TimeProvider? time = null)
    {
        BeagleTerm.Utilities.PrivateDirectory.Ensure(directory);
        var vault = new SecretVault(directory, protector, protector.LoadOrCreateKey(directory), time ?? TimeProvider.System);
        vault.Load();
        return vault;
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
    public SecretMetadata Put(string name, string value, string? envName = null, string? description = null,
        string? delivery = null, IReadOnlyList<string>? scopes = null)
        => PutAll([new PutItem(name, value, envName, description, delivery, scopes)])[0];

    /// <summary>One secret for <see cref="PutAll"/>.</summary>
    public sealed record PutItem(string Name, string Value, string? EnvName = null, string? Description = null,
        string? Delivery = null, IReadOnlyList<string>? Scopes = null);

    /// <summary>
    /// Stores every item or none: each is validated before anything changes, the changes are made
    /// on copies, and one save commits them. A failure anywhere (a rule, the seal, the write) leaves
    /// the vault — in memory and on disk — as it was. A per-item loop of <see cref="Put"/> left the
    /// secrets before a failure stored and the rest not, which a caller told "failed" cannot see.
    /// </summary>
    public IReadOnlyList<SecretMetadata> PutAll(IReadOnlyList<PutItem> items)
    {
        foreach (var i in items)
        {
            if (!SecretRules.IsValidName(i.Name)) throw new ArgumentException("name must be a valid environment variable name");
            if (SecretRules.ValueProblem(i.Value) is { } problem) throw new ArgumentException(problem);
            Validate(i.EnvName, i.Description, i.Delivery, i.Scopes);
        }

        lock (_gate)
        {
            var before = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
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
                        Apply(entry, i.EnvName, i.Description, i.Delivery, i.Scopes);
                    }
                    else
                    {
                        entry = new Entry
                        {
                            Name = i.Name,
                            EnvName = i.EnvName ?? i.Name,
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
                SaveLocked();
            }
            catch
            {
                _entries.Clear();
                foreach (var kv in before) _entries[kv.Key] = kv.Value;
                throw;
            }
            return items.Select(i => _entries[i.Name].ToMetadata()).ToList();
        }
    }

    /// <summary>Changes metadata only. Null leaves a field as it is; the value is untouched.</summary>
    public SecretMetadata? Update(string name, string? envName = null, string? description = null,
        string? delivery = null, IReadOnlyList<string>? scopes = null)
    {
        Validate(envName, description, delivery, scopes);
        lock (_gate)
        {
            if (!_entries.TryGetValue(name, out var entry)) return null;
            Apply(entry, envName, description, delivery, scopes);
            entry.UpdatedAt = _time.GetUtcNow();
            SaveLocked();
            var result = entry.ToMetadata();
            return result;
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
    /// The one path a value leaves the vault by.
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
                    new SecretLease(entry.Name, entry.EnvName, entry.Open(_key), entry.Delivery, expiresAt),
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

    private static void Validate(string? envName, string? description, string? delivery, IReadOnlyList<string>? scopes)
    {
        if (envName is not null && !SecretRules.IsValidName(envName)) throw new ArgumentException("envName must be a valid environment variable name");
        if (description is { Length: > SecretRules.MaxDescriptionChars }) throw new ArgumentException("description is too long");
        if (delivery is not null && !SecretDelivery.IsValid(delivery)) throw new ArgumentException("delivery must be 'auto' or 'on-request'");
        if (scopes is not null)
        {
            if (scopes.Count > SecretRules.MaxScopes) throw new ArgumentException("too many scopes");
            foreach (var s in scopes)
                if (!SecretPolicy.IsValidScope(s)) throw new ArgumentException("scopes must be 'local', 'hosts:*' or 'host:<connection key>'");
        }
    }

    private static void Apply(Entry entry, string? envName, string? description, string? delivery, IReadOnlyList<string>? scopes)
    {
        if (envName is not null) entry.EnvName = envName;
        if (description is not null) entry.Description = string.IsNullOrWhiteSpace(description) ? null : description;
        if (delivery is not null) entry.Delivery = delivery;
        if (scopes is not null) entry.Scopes = scopes.Distinct(StringComparer.Ordinal).ToList();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        var file = JsonSerializer.Deserialize<VaultFile>(File.ReadAllBytes(_path), Json)
            ?? throw new InvalidDataException("vault file is empty");
        if (file.Version != FormatVersion) throw new InvalidDataException($"vault format {file.Version} is not supported");
        foreach (var entry in file.Secrets ?? [])
            if (SecretRules.IsValidName(entry.Name)) _entries[entry.Name] = entry;
    }

    private void SaveLocked()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new VaultFile { Version = FormatVersion, Protection = Protector.Kind, Secrets = [.. _entries.Values] }, Json);
        SecretKeyProtectors.WriteAtomically(_path, bytes);
    }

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
        public string EnvName { get; set; } = "";
        public string? Description { get; set; }
        public string Delivery { get; set; } = SecretDelivery.Auto;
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

        public SecretMetadata ToMetadata() => new(Name, EnvName, Description, Delivery, Scopes.ToList(),
            CreatedAt, UpdatedAt, RotatedAt, new Dictionary<string, DateTimeOffset>(LastUsed), ValueLength);
    }
}
