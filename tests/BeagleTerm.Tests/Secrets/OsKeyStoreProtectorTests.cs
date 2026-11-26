using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// The vault key in the macOS keychain / Linux keyring (SPEC §4.2), with the store faked: no test
/// touches a real keyring. What matters is that an existing vault always opens, a key is never on a
/// command line, and a store that does not answer never quietly becomes a new key.
/// </summary>
public sealed class OsKeyStoreProtectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-oskey-tests", Guid.NewGuid().ToString("N"));

    public OsKeyStoreProtectorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeStore(bool available = true, bool keeps = true) : IOsKeyStore
    {
        public readonly Dictionary<string, string> Items = new();
        public bool Answers = true;
        public string Kind => "libsecret";
        public bool IsAvailable() => available;
        public bool Store(string account, string secret)
        {
            if (keeps) Items[account] = secret;
            return true;
        }
        public string? Lookup(string account) => Answers && Items.TryGetValue(account, out var v) ? v : null;
    }

    [Fact]
    public void NewVault_PutsTheKeyInTheStore_AndOpensFromItAgain()
    {
        var store = new FakeStore();
        var first = new OsKeyStoreProtector(store);
        var key = first.LoadOrCreateKey(_dir);
        Assert.Equal("libsecret", first.Kind);
        Assert.True(first.IsOsProtected);
        Assert.False(File.Exists(Path.Combine(_dir, "vault.key")));
        Assert.True(File.Exists(Path.Combine(_dir, OsKeyStoreProtector.MarkerName)));

        var again = new OsKeyStoreProtector(store);
        Assert.Equal(key, again.LoadOrCreateKey(_dir));
    }

    [Fact]
    public void AnExistingKeyFile_KeepsBeingUsed_AndIsNotMigrated()
    {
        var fileKey = new OwnerOnlyFileKeyProtector().LoadOrCreateKey(_dir);
        var store = new FakeStore();
        var p = new OsKeyStoreProtector(store);
        Assert.Equal(fileKey, p.LoadOrCreateKey(_dir));
        Assert.Equal("file", p.Kind);
        Assert.False(p.IsOsProtected);
        Assert.Empty(store.Items);
    }

    [Theory]
    [InlineData(false, true)]   // no store here (an SSH-started daemon without a session bus)
    [InlineData(true, false)]   // a store that accepts and forgets
    public void NoUsableStore_FallsBackToTheFile_AndSaysSo(bool available, bool keeps)
    {
        var p = new OsKeyStoreProtector(new FakeStore(available, keeps));
        p.LoadOrCreateKey(_dir);
        Assert.Equal("file", p.Kind);
        Assert.False(p.IsOsProtected);
        Assert.True(File.Exists(Path.Combine(_dir, "vault.key")));
        Assert.False(File.Exists(Path.Combine(_dir, OsKeyStoreProtector.MarkerName)));
    }

    [Fact]
    public void AStoreThatStopsAnswering_RefusesToOpen_RatherThanMintANewKey()
    {
        var store = new FakeStore();
        new OsKeyStoreProtector(store).LoadOrCreateKey(_dir);
        store.Answers = false;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => new OsKeyStoreProtector(store).LoadOrCreateKey(_dir));
        Assert.False(File.Exists(Path.Combine(_dir, "vault.key")));
    }

    private const string Secret = "c2VjcmV0LWtleS1iYXNlNjQ=";

    [Fact]
    public void Libsecret_SendsTheKeyOnStdin_NeverOnTheCommandLine()
    {
        var calls = new List<(string Program, IReadOnlyList<string> Args, string? Stdin)>();
        KeyStoreRun run = (program, args, stdin, _) =>
        {
            calls.Add((program, args, stdin));
            return args[0] == "lookup" ? (0, Secret + "\n") : (0, "");
        };
        var store = new LibsecretStore(run, _ => null);
        Assert.True(store.Store("acct", Secret));
        Assert.Equal(Secret, store.Lookup("acct"));
        Assert.Equal("secret-tool", calls[0].Program);
        Assert.Equal(Secret, calls[0].Stdin);
        Assert.All(calls, c => Assert.DoesNotContain(c.Args, a => a.Contains(Secret)));
    }

    [Fact]
    public void Libsecret_NeedsASessionBus()
    {
        Assert.False(new LibsecretStore((_, _, _, _) => (0, ""), _ => null).IsAvailable());
    }

    [Fact]
    public void Keychain_SendsTheKeyOnStdin_NeverOnTheCommandLine()
    {
        var calls = new List<(IReadOnlyList<string> Args, string? Stdin)>();
        KeyStoreRun run = (_, args, stdin, _) =>
        {
            calls.Add((args, stdin));
            return args[0] == "find-generic-password" ? (0, Secret + "\n") : (0, "");
        };
        var store = new MacKeychainStore(run);
        Assert.True(store.Store("acct", Secret));
        Assert.Equal(Secret, store.Lookup("acct"));
        Assert.Equal(["-i"], calls[0].Args);
        Assert.Contains(Secret, calls[0].Stdin);
        Assert.All(calls, c => Assert.DoesNotContain(c.Args, a => a.Contains(Secret)));
    }

    [Fact]
    public void Accounts_DifferPerVaultDirectory_AndNeedNoQuoting()
    {
        var a = OsKeyStoreProtector.AccountFor("/home/u/.config/beagleterm/secrets");
        var b = OsKeyStoreProtector.AccountFor("/home/u/.config/beagleterm/instances/dev/secrets");
        Assert.NotEqual(a, b);
        Assert.Matches("^[0-9a-f]{32}$", a);
    }
}
