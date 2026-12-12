using System.Security.Cryptography;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// The vault's E2E test unlock (<see cref="SecretKeyProtectors.ForInstance"/>): a passphrase in place of the OS,
/// honoured only on the <c>e2e</c> instance with the switch set. The environment is passed in, never set.
/// </summary>
public sealed class SecretE2eUnlockTests : IDisposable
{
    private const string Passphrase = "beagle-e2e-test-vault-not-a-secret";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-e2e-unlock", Guid.NewGuid().ToString("N"));

    public SecretE2eUnlockTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static Func<string, string?> Env(string? passphrase) =>
        name => name == SecretKeyProtectors.E2ePassphraseVariable ? passphrase : null;

    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [InlineData("work")]
    [InlineData("e2e-other")]
    [InlineData("E2E")]
    public void TheSwitch_IsRefusedOnAnyOtherInstance_AndSaysSo(string instance)
    {
        var log = new List<string>();
        var protector = SecretKeyProtectors.ForInstance(instance, Env(Passphrase), log.Add);
        Assert.IsNotType<PassphraseKeyProtector>(protector);
        Assert.NotEqual("passphrase", protector.Kind);
        Assert.Contains(log, l => l.Contains("ignored") && l.Contains(instance));
        Assert.DoesNotContain(log, l => l.Contains(Passphrase));
    }

    [Fact]
    public void WithoutTheSwitch_TheE2eInstanceUsesThePlatform()
    {
        var log = new List<string>();
        Assert.IsNotType<PassphraseKeyProtector>(SecretKeyProtectors.ForInstance("e2e", Env(null), log.Add));
        Assert.IsNotType<PassphraseKeyProtector>(SecretKeyProtectors.ForInstance("e2e", Env(""), log.Add));
        Assert.DoesNotContain(log, l => l.Contains("TEST UNLOCK"));
    }

    [Fact]
    public void OnTheE2eInstance_TheSwitchUnlocksWithThePassphrase_AndLogsItWithoutTheValue()
    {
        var log = new List<string>();
        var protector = SecretKeyProtectors.ForInstance("e2e", Env(Passphrase), log.Add);
        Assert.IsType<PassphraseKeyProtector>(protector);
        Assert.Equal("passphrase", protector.Kind);
        Assert.False(protector.IsOsProtected);
        Assert.Single(log, l => l.Contains("TEST UNLOCK"));
        Assert.DoesNotContain(log, l => l.Contains(Passphrase));
    }

    [Fact]
    public void ThePassphraseWrap_RoundTrips_AndAWrongPassphraseIsRefusedWithoutTouchingTheFile()
    {
        var key = new PassphraseKeyProtector(Passphrase).LoadOrCreateKey(_dir);
        Assert.Equal(32, key.Length);
        var path = Path.Combine(_dir, PassphraseKeyProtector.FileName);
        var stored = File.ReadAllBytes(path);
        Assert.False(stored.AsSpan().IndexOf(key) >= 0, "the vault key is stored in the clear");
        Assert.False(System.Text.Encoding.UTF8.GetString(stored).Contains(Passphrase));

        Assert.Equal(key, new PassphraseKeyProtector(Passphrase).LoadOrCreateKey(_dir));
        Assert.ThrowsAny<CryptographicException>(() => new PassphraseKeyProtector("another passphrase").LoadOrCreateKey(_dir));
        Assert.Equal(stored, File.ReadAllBytes(path));
    }

    [Fact]
    public void AVaultUnderTheTestUnlock_StoresAndReopens()
    {
        var vault = SecretVault.Open(_dir, new PassphraseKeyProtector(Passphrase));
        vault.Put("E2E_KEY", "e2e-value-1234567890");
        var reopened = SecretVault.Open(_dir, new PassphraseKeyProtector(Passphrase));
        Assert.Equal("e2e-value-1234567890", reopened.LeasesFor("local", DateTimeOffset.MaxValue).Single().Value);
        Assert.Equal("passphrase", reopened.Protector.Kind);
    }
}
