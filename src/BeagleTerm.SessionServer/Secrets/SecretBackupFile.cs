using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// A refusal about a backup file or a recovery key: an allowlisted <see cref="Reason"/> and a message
/// written for the user. Never a value, never an exception's own text.
/// </summary>
internal sealed class SecretBackupException(string reason, string message, IReadOnlyList<string>? names = null) : Exception(message)
{
    public string Reason { get; } = reason;

    /// <summary>The secrets the refusal is about (names only), e.g. the conflicts a restore needs decided.</summary>
    public IReadOnlyList<string> Names { get; } = names ?? [];

    public const string BadBackup = "bad-backup";
    public const string BadRecoveryKey = "bad-recovery-key";
    public const string WrongRecoveryKey = "wrong-recovery-key";
    public const string NoRecoveryKey = "no-recovery-key";
    public const string Conflicts = "conflicts";

    public static SecretBackupException Damaged() =>
        new(BadBackup, "The backup file is damaged or was changed; nothing was restored");
}

/// <summary>
/// The backup file's envelope (SPEC §4.4): a clear header, the recovery wrap, and the vault's records
/// sealed under a subkey of the vault key with the header as associated data. What the payload holds
/// is <see cref="SecretVault"/>'s business; this type only seals, opens and bounds it.
/// </summary>
internal sealed class SecretBackupFile
{
    public const string FormatName = "beagleterm-secrets-backup";
    public const int Version = 1;
    public const string Extension = ".btbackup";

    /// <summary>
    /// The largest file written or read, checked before a byte is parsed. A vault that would not fit is
    /// refused at write time (<c>too-large</c>), never written short.
    /// </summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>The most secrets one backup may say it holds.</summary>
    public const int MaxSecrets = 2000;

    private static readonly byte[] PayloadInfo = "BeagleTerm backup payload v1"u8.ToArray();

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        MaxDepth = 16,
    };

    public string Format { get; set; } = FormatName;
    [JsonPropertyName("version")] public int FormatVersion { get; set; } = Version;
    public string Instance { get; set; } = "";
    public string Machine { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public int SecretCount { get; set; }
    public RecoveryWrap? Recovery { get; set; }
    public SealedPayload? Payload { get; set; }

    internal sealed class SealedPayload
    {
        public string Nonce { get; set; } = "";
        public string Cipher { get; set; } = "";
        public string Tag { get; set; } = "";
    }

    /// <summary>Seals <paramref name="plain"/> (the records) into a complete file.</summary>
    public static byte[] Seal(string instance, string machine, DateTimeOffset createdAt, int secretCount, RecoveryWrap recovery,
        ReadOnlySpan<byte> vaultKey, ReadOnlySpan<byte> plain)
    {
        var file = new SecretBackupFile
        {
            Instance = instance,
            Machine = machine,
            CreatedAt = createdAt,
            SecretCount = secretCount,
            Recovery = recovery,
        };
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        var key = PayloadKey(vaultKey);
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, file.AssociatedData());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        file.Payload = new SealedPayload
        {
            Nonce = Convert.ToBase64String(nonce),
            Cipher = Convert.ToBase64String(cipher),
            Tag = Convert.ToBase64String(tag),
        };
        return JsonSerializer.SerializeToUtf8Bytes(file, Json);
    }

    /// <summary>
    /// Reads and bounds a file: size first, then shape, then every field's length. Throws
    /// <see cref="SecretBackupException"/> (<c>bad-backup</c>) for anything else; never decrypts.
    /// </summary>
    public static SecretBackupFile Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
            throw new SecretBackupException(SecretBackupException.BadBackup,
                bytes.Length == 0 ? "The backup file is empty" : "That file is too large to be a BeagleTerm backup");
        SecretBackupFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SecretBackupFile>(bytes, Json);
        }
        catch (JsonException)
        {
            throw new SecretBackupException(SecretBackupException.BadBackup, "That file is not a BeagleTerm secrets backup (or it is cut short)");
        }
        if (file is null || file.Format != FormatName)
            throw new SecretBackupException(SecretBackupException.BadBackup, "That file is not a BeagleTerm secrets backup");
        if (file.FormatVersion != Version)
            throw new SecretBackupException(SecretBackupException.BadBackup,
                "This backup was written by a newer BeagleTerm; update this one to restore it");
        if (file.Recovery is null || !file.Recovery.IsWellFormed() || file.Payload is not { } p
            || file.SecretCount is < 0 or > MaxSecrets
            || file.Instance.Length > 128 || file.Machine.Length > 128
            || !RecoveryWrap.IsBase64Of(p.Nonce, AesGcm.NonceByteSizes.MaxSize)
            || !RecoveryWrap.IsBase64Of(p.Tag, AesGcm.TagByteSizes.MaxSize)
            || p.Cipher.Length > MaxBytes || p.Cipher.Length % 4 != 0)
            throw SecretBackupException.Damaged();
        return file;
    }

    /// <summary>The records, opened with the vault key this backup was sealed under. Throws <c>bad-backup</c> on a failed tag.</summary>
    public byte[] OpenPayload(ReadOnlySpan<byte> vaultKey)
    {
        var p = Payload ?? throw SecretBackupException.Damaged();
        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(p.Cipher);
        }
        catch (FormatException)
        {
            throw SecretBackupException.Damaged();
        }
        var plain = new byte[cipher.Length];
        var key = PayloadKey(vaultKey);
        try
        {
            using var aes = new AesGcm(key, AesGcm.TagByteSizes.MaxSize);
            aes.Decrypt(Convert.FromBase64String(p.Nonce), cipher, Convert.FromBase64String(p.Tag), plain, AssociatedData());
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw SecretBackupException.Damaged();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// The vault key under <paramref name="recoveryKey"/>: "a different key" when the ids differ (constant
    /// time), "damaged" when they match and the tag still fails.
    /// </summary>
    public byte[] UnwrapVaultKey(ReadOnlySpan<byte> recoveryKey)
    {
        var wrap = Recovery ?? throw SecretBackupException.Damaged();
        if (!wrap.IsFor(recoveryKey))
            throw new SecretBackupException(SecretBackupException.WrongRecoveryKey,
                $"This backup was made with a different recovery key (Key {RecoveryKey.ShortId(wrap.KeyId)}, " +
                $"created {ViewerFormatsBook.Here.Day(wrap.CreatedAt)}); nothing was restored");
        return wrap.TryUnwrap(recoveryKey) ?? throw SecretBackupException.Damaged();
    }

    /// <summary>Every header field in a fixed rendering, so none can be edited without failing the payload's tag.</summary>
    private byte[] AssociatedData() => Encoding.UTF8.GetBytes(string.Join('\n',
        Format, FormatVersion, Instance, Machine, CreatedAt.UtcDateTime.ToString("O"), SecretCount, Recovery?.Canonical() ?? ""));

    private static byte[] PayloadKey(ReadOnlySpan<byte> vaultKey)
    {
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, key, [], PayloadInfo);
        return key;
    }

    /// <summary>A label safe in a file name: letters, digits, <c>-</c> and <c>_</c>, at most 40.</summary>
    public static string Label(string? s)
    {
        var sb = new StringBuilder();
        foreach (var c in s ?? "")
        {
            if (sb.Length >= 40) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    /// <summary><c>beagleterm-secrets-&lt;instance&gt;-&lt;machine&gt;-</c>: this instance and machine's files, and only theirs.</summary>
    public static string Prefix(string instance, string machine) => $"beagleterm-secrets-{Label(instance)}-{Label(machine)}-";

    public static string FileName(string instance, string machine, DateTimeOffset at) =>
        $"{Prefix(instance, machine)}{at.UtcDateTime:yyyyMMdd-HHmmss}Z{Extension}";

    /// <summary>When a file of this prefix was written, from its name; null for a name this build did not write.</summary>
    public static DateTimeOffset? TimeOf(string fileName, string prefix)
    {
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(Extension, StringComparison.Ordinal)) return null;
        var stamp = fileName[prefix.Length..^Extension.Length];
        // A same-second second backup carries a suffix: yyyyMMdd-HHmmssZ-2.
        var dash = stamp.IndexOf("Z-", StringComparison.Ordinal);
        if (dash >= 0)
        {
            if (!int.TryParse(stamp[(dash + 2)..], out var n) || n < 2 || n > 99) return null;
            stamp = stamp[..(dash + 1)];
        }
        return DateTimeOffset.TryParseExact(stamp, "yyyyMMdd-HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t)
            ? t : null;
    }
}
