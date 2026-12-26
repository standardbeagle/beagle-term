using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace BeagleTerm.Secrets;

/// <summary>
/// Wraps the vault's own key so the vault file alone is useless (SPEC §4.2). The vault key is a
/// random 256-bit AES-GCM key; what this protects is that key, never a secret directly.
/// </summary>
internal interface ISecretKeyProtector
{
    /// <summary>A word for Settings: how the key is protected at rest (<c>dpapi</c>, <c>file</c>).</summary>
    string Kind { get; }

    /// <summary>Whether the protection is the operating system's (a stolen file cannot be opened elsewhere).</summary>
    bool IsOsProtected { get; }

    /// <summary>Loads the vault key, creating and storing a new one the first time.</summary>
    byte[] LoadOrCreateKey(string vaultDirectory);

    /// <summary>Deletes a key that is kept outside <paramref name="directory"/>: who empties the folder does not find it there.</summary>
    void DeleteKey(string directory) { }
}

internal static class SecretKeyProtectors
{
    /// <summary>
    /// The strongest protector this platform has without asking the user anything. Shared by the daemon's secrets
    /// vault and the web host's push keys (each wraps its own key, addressed by its own directory); it lives in
    /// Core so both use the one implementation. <paramref name="log"/> hears a key store that did not keep a key.
    /// </summary>
    public static ISecretKeyProtector ForPlatform(Action<string>? log = null) =>
        OperatingSystem.IsWindows() ? new DpapiKeyProtector()
        : OperatingSystem.IsMacOS() ? new OsKeyStoreProtector(new MacKeychainStore(KeyStoreProcess.Real), log)
        : OperatingSystem.IsLinux() ? new OsKeyStoreProtector(new LibsecretStore(KeyStoreProcess.Real, Environment.GetEnvironmentVariable), log)
        : new OwnerOnlyFileKeyProtector();

    /// <summary>The E2E test switch: a passphrase that wraps the vault key in place of the OS (never for a real user).</summary>
    internal const string E2ePassphraseVariable = "BEAGLE_E2E_VAULT_PASSPHRASE";

    /// <summary>The only instance the test switch is honoured on.</summary>
    internal const string E2eInstance = "e2e";

    /// <summary>
    /// The protector for the local daemon's vault. That is <see cref="ForPlatform"/>, except for one test switch.
    /// The Windows E2E boxes run the backend under a key-authenticated SSH logon, and DPAPI refuses that logon
    /// ("Access is denied"), so no vault opened there. With <see cref="E2ePassphraseVariable"/> set AND the instance
    /// named <c>e2e</c>, the vault key is wrapped with that passphrase instead (<see cref="PassphraseKeyProtector"/>),
    /// in the e2e instance's own vault directory.
    /// On any other instance the switch is refused: logged and ignored, and the platform's protection is used. Its
    /// use is logged once, never its value. Like <c>BEAGLE_AUTO_REPLACE_SERVER</c>, never set it for a real user.
    /// </summary>
    internal static ISecretKeyProtector ForInstance(string instance, Func<string, string?> getenv, Action<string>? log = null)
    {
        var passphrase = getenv(E2ePassphraseVariable);
        if (string.IsNullOrEmpty(passphrase)) return ForPlatform(log);
        if (!string.Equals(instance, E2eInstance, StringComparison.Ordinal))
        {
            log?.Invoke($"[secrets] {E2ePassphraseVariable} is set but ignored: the test unlock is only for the '{E2eInstance}' instance, not '{instance}'");
            return ForPlatform(log);
        }
        log?.Invoke($"[secrets] TEST UNLOCK: the '{E2eInstance}' instance's vault key is wrapped with {E2ePassphraseVariable}, not the OS (E2E only)");
        return new PassphraseKeyProtector(passphrase);
    }

    internal static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Writes beside, flushed to the disk, and renames over, so neither a crash nor a power cut leaves a truncated key behind.</summary>
    internal static void WriteAtomically(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write);
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        else
        {
            using (var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// Windows: the key is wrapped by DPAPI in the CurrentUser scope — only this Windows account on this
/// machine can unwrap it, with no prompt while the user is logged in. P/Invoke rather than the
/// <c>ProtectedData</c> package: one call each way does not justify a dependency (and a lockfile entry
/// for every RID).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DpapiKeyProtector(string fileName = DpapiKeyProtector.VaultFileName) : ISecretKeyProtector
{
    private const string VaultFileName = "vault.key.dpapi";
    private static readonly byte[] Entropy = "BeagleTerm.SecretVault.v1"u8.ToArray();

    public string Kind => "dpapi";
    public bool IsOsProtected => true;

    public byte[] LoadOrCreateKey(string vaultDirectory)
    {
        var path = Path.Combine(vaultDirectory, fileName);
        if (File.Exists(path)) return Unprotect(File.ReadAllBytes(path));
        var key = SecretKeyProtectors.NewKey();
        SecretKeyProtectors.WriteAtomically(path, Protect(key));
        return key;
    }

    private static byte[] Protect(byte[] data) => Call(data, protect: true);
    private static byte[] Unprotect(byte[] data) => Call(data, protect: false);

    private static byte[] Call(byte[] data, bool protect)
    {
        var input = new DataBlob();
        var entropy = new DataBlob();
        var output = new DataBlob();
        var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            input.cbData = data.Length;
            input.pbData = dataHandle.AddrOfPinnedObject();
            entropy.cbData = Entropy.Length;
            entropy.pbData = entropyHandle.AddrOfPinnedObject();
            const int CryptProtectUiForbidden = 0x1;
            var ok = protect
                ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output);
            if (!ok) throw new CryptographicException($"DPAPI {(protect ? "protect" : "unprotect")} failed ({Marshal.GetLastWin32Error()})");
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            dataHandle.Free();
            entropyHandle.Free();
            if (output.pbData != IntPtr.Zero)
            {
                // The unwrapped key must not linger in a freed native buffer.
                var zeros = new byte[output.cbData];
                Marshal.Copy(zeros, 0, output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

/// <summary>
/// Everywhere without an OS key store wired yet: the key in a file only this user can read (0600, in a
/// 0700 directory). Honest about what that is — anyone who can read the user's files can open the
/// vault — so Settings shows it (<see cref="IsOsProtected"/> false). On macOS and Linux it is what
/// <see cref="OsKeyStoreProtector"/> falls back to when no key store answers (SPEC §4.2).
/// </summary>
internal sealed class OwnerOnlyFileKeyProtector : ISecretKeyProtector
{
    private const string FileName = "vault.key";

    public string Kind => "file";
    public bool IsOsProtected => false;

    public byte[] LoadOrCreateKey(string vaultDirectory)
    {
        var path = Path.Combine(vaultDirectory, FileName);
        if (File.Exists(path))
        {
            var key = File.ReadAllBytes(path);
            if (key.Length != 32) throw new CryptographicException("vault key file is not a 256-bit key");
            return key;
        }
        var created = SecretKeyProtectors.NewKey();
        SecretKeyProtectors.WriteAtomically(path, created);
        return created;
    }
}

/// <summary>
/// Wraps the vault key with a passphrase: AES-256-GCM under PBKDF2-HMAC-SHA256 (600,000 iterations, random 16-byte
/// salt), stored as <c>vault.key.passphrase</c>. Only <see cref="SecretKeyProtectors.ForInstance"/> builds one, for the
/// E2E instance's test unlock. It is not the Argon2id passphrase wrap SPEC §4.2 describes for machines with no OS key
/// store, which is not built (Argon2id is not in the BCL). A wrong passphrase fails the tag check, and the key file is
/// never replaced on a failed unwrap.
/// </summary>
internal sealed class PassphraseKeyProtector : ISecretKeyProtector
{
    internal const string FileName = "vault.key.passphrase";
    internal const int Iterations = 600_000;
    private const int Version = 1;
    private static readonly byte[] Aad = "BeagleTerm vault passphrase wrap v1"u8.ToArray();
    private readonly string _passphrase;

    public PassphraseKeyProtector(string passphrase)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        _passphrase = passphrase;
    }

    public string Kind => "passphrase";
    public bool IsOsProtected => false;

    public byte[] LoadOrCreateKey(string vaultDirectory)
    {
        var path = Path.Combine(vaultDirectory, FileName);
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            // version(1) salt(16) nonce(12) tag(16) wrapped(32)
            if (bytes.Length != 1 + 16 + 12 + 16 + 32 || bytes[0] != Version)
                throw new CryptographicException("vault passphrase key file is not a version-1 wrap");
            var kek = Kek(bytes.AsSpan(1, 16));
            try
            {
                var key = new byte[32];
                using var gcm = new AesGcm(kek, 16);
                gcm.Decrypt(bytes.AsSpan(17, 12), bytes.AsSpan(45, 32), bytes.AsSpan(29, 16), key, Aad);
                return key;
            }
            finally { CryptographicOperations.ZeroMemory(kek); }
        }
        var created = SecretKeyProtectors.NewKey();
        var file = new byte[1 + 16 + 12 + 16 + 32];
        file[0] = Version;
        RandomNumberGenerator.Fill(file.AsSpan(1, 16));
        RandomNumberGenerator.Fill(file.AsSpan(17, 12));
        var newKek = Kek(file.AsSpan(1, 16));
        try
        {
            using var gcm = new AesGcm(newKek, 16);
            gcm.Encrypt(file.AsSpan(17, 12), created, file.AsSpan(45, 32), file.AsSpan(29, 16), Aad);
        }
        finally { CryptographicOperations.ZeroMemory(newKek); }
        SecretKeyProtectors.WriteAtomically(path, file);
        return created;
    }

    private byte[] Kek(ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(System.Text.Encoding.UTF8.GetBytes(_passphrase), salt, Iterations, HashAlgorithmName.SHA256, 32);
}
