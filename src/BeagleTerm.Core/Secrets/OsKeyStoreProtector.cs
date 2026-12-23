using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Secrets;

/// <summary>
/// One program run for a key store: its exit code and standard output. The key only ever travels on
/// standard input or output, never on a command line (a command line is readable by every process).
/// </summary>
internal delegate (int ExitCode, string Stdout) KeyStoreRun(string program, IReadOnlyList<string> args, string? stdin, TimeSpan timeout);

internal static class KeyStoreProcess
{
    /// <summary>Generous for a keyring that has to unlock, bounded so a daemon never hangs on one.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static readonly KeyStoreRun Real = static (program, args, stdin, timeout) =>
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(program))
        {
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{program} did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (stdin is not null) p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        if (!p.WaitForExit(timeout))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, "");
        }
        return (p.ExitCode, stdout.Wait(timeout) ? stdout.Result : "");
    };
}

/// <summary>An OS store for one small secret, addressed by an account string.</summary>
internal interface IOsKeyStore
{
    /// <summary>The word Settings shows (<c>keychain</c>, <c>libsecret</c>).</summary>
    string Kind { get; }

    /// <summary>Whether the store can be used now (its tool exists; on Linux, a session bus).</summary>
    bool IsAvailable();

    /// <summary>Stores <paramref name="secret"/> under <paramref name="account"/>; false when the store refused.</summary>
    bool Store(string account, string secret);

    /// <summary>The secret, or null when it is not there or the store did not answer.</summary>
    string? Lookup(string account);
}

/// <summary>
/// macOS: the login keychain, through <c>security</c>. A store goes through <c>security -i</c>, which
/// reads its command from standard input, so the key is not on any command line.
/// </summary>
internal sealed class MacKeychainStore(KeyStoreRun run) : IOsKeyStore
{
    internal const string Service = "BeagleTerm secrets vault";
    private const string Tool = "/usr/bin/security";

    public string Kind => "keychain";

    public bool IsAvailable() => File.Exists(Tool);

    public bool Store(string account, string secret) =>
        // `-U` updates an existing item. The account is hex and the secret base64: neither needs quoting.
        run(Tool, ["-i"], $"add-generic-password -U -a {account} -s \"{Service}\" -w {secret}\n", KeyStoreProcess.Timeout).ExitCode == 0;

    public string? Lookup(string account)
    {
        var (code, stdout) = run(Tool, ["find-generic-password", "-a", account, "-s", Service, "-w"], null, KeyStoreProcess.Timeout);
        return code == 0 ? stdout.Trim() : null;
    }
}

/// <summary>
/// Linux: the desktop keyring (GNOME Keyring, KWallet) through the Secret Service, by <c>secret-tool</c>,
/// which reads a stored secret from standard input. Only with a session bus: a daemon started over SSH
/// usually has none, and there the file is the honest answer.
/// </summary>
internal sealed class LibsecretStore(KeyStoreRun run, Func<string, string?> env) : IOsKeyStore
{
    internal const string Service = "beagleterm-vault";

    public string Kind => "libsecret";

    public bool IsAvailable()
    {
        if (string.IsNullOrEmpty(env("DBUS_SESSION_BUS_ADDRESS"))
            && !(env("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && File.Exists(Path.Combine(runtime, "bus"))))
            return false;
        return FindOnPath("secret-tool") is not null;
    }

    private string? FindOnPath(string name)
    {
        foreach (var dir in (env("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public bool Store(string account, string secret) =>
        run("secret-tool", ["store", "--label=BeagleTerm secrets vault key", "service", Service, "account", account],
            secret, KeyStoreProcess.Timeout).ExitCode == 0;

    public string? Lookup(string account)
    {
        var (code, stdout) = run("secret-tool", ["lookup", "service", Service, "account", account], null, KeyStoreProcess.Timeout);
        return code == 0 && stdout.Length > 0 ? stdout.Trim() : null;
    }
}

/// <summary>
/// macOS / Linux: the vault key lives in the OS key store, and the vault directory holds only a marker
/// (<c>vault.key.os</c>, naming the store) saying so. Decided once, when the vault is created:
/// <list type="bullet">
/// <item>An existing <c>vault.key</c> file keeps being used — a vault made before this, or where no
/// store answered. It is not migrated: moving a key is the one step that can lose a vault.</item>
/// <item>A marker means the key is in the store. If the store does not answer, the vault does not
/// open (a locked keyring, no session bus); a new key would orphan every secret in it.</item>
/// <item>Neither: a new vault. The store is used when it is available and gives back what was put in
/// it; otherwise the owner-only file, which Settings says plainly.</item>
/// </list>
/// <see cref="Kind"/> and <see cref="IsOsProtected"/> describe what was actually used, read after
/// <see cref="LoadOrCreateKey"/>.
/// </summary>
internal sealed class OsKeyStoreProtector(IOsKeyStore store, Action<string>? log = null) : ISecretKeyProtector
{
    internal const string MarkerName = "vault.key.os";
    private readonly OwnerOnlyFileKeyProtector _file = new();
    private bool _usedStore;

    public string Kind => _usedStore ? store.Kind : _file.Kind;
    public bool IsOsProtected => _usedStore;

    /// <summary>The store's account: the vault directory, hashed (so instances differ and nothing needs quoting).</summary>
    internal static string AccountFor(string vaultDirectory) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(vaultDirectory)))).ToLowerInvariant()[..32];

    public byte[] LoadOrCreateKey(string vaultDirectory)
    {
        var filePath = Path.Combine(vaultDirectory, "vault.key");
        var markerPath = Path.Combine(vaultDirectory, MarkerName);
        if (File.Exists(filePath)) return _file.LoadOrCreateKey(vaultDirectory);

        var account = AccountFor(vaultDirectory);
        if (File.Exists(markerPath))
        {
            var stored = store.Lookup(account)
                ?? throw new CryptographicException($"the vault key is in the {store.Kind} key store, which did not answer");
            _usedStore = true;
            return Decode(stored);
        }

        if (store.IsAvailable())
        {
            var key = SecretKeyProtectors.NewKey();
            var encoded = Convert.ToBase64String(key);
            // Read back before relying on it: a store that accepts and forgets would lose the vault.
            if (store.Store(account, encoded) && store.Lookup(account) == encoded)
            {
                SecretKeyProtectors.WriteAtomically(markerPath, Encoding.UTF8.GetBytes(store.Kind + "\n"));
                _usedStore = true;
                return key;
            }
            log?.Invoke($"[secrets] the {store.Kind} key store did not keep the key; using an owner-only key file");
        }
        return _file.LoadOrCreateKey(vaultDirectory);
    }

    private static byte[] Decode(string stored)
    {
        var key = Convert.FromBase64String(stored);
        if (key.Length != 32) throw new CryptographicException("the stored vault key is not a 256-bit key");
        return key;
    }
}
