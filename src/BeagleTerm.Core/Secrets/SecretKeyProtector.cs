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

    internal static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Writes beside and renames over, so a crash never leaves a truncated key behind.</summary>
    internal static void WriteAtomically(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(tmp, bytes);
        }
        else
        {
            using (var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
                fs.Write(bytes);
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
internal sealed class DpapiKeyProtector : ISecretKeyProtector
{
    private const string FileName = "vault.key.dpapi";
    private static readonly byte[] Entropy = "BeagleTerm.SecretVault.v1"u8.ToArray();

    public string Kind => "dpapi";
    public bool IsOsProtected => true;

    public byte[] LoadOrCreateKey(string vaultDirectory)
    {
        var path = Path.Combine(vaultDirectory, FileName);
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
