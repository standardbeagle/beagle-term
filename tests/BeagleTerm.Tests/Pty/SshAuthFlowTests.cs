using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Every way a connection can authenticate, and what each hands the SSH client. Two routes:
/// the explicit-credentials route (a key that needs a passphrase, asked for up front) and the
/// config route (everything else, with the prompter serving a password on demand).
/// </summary>
public sealed class SshAuthFlowTests : IDisposable
{
    private readonly List<string> _files = [];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-auth-" + Guid.NewGuid().ToString("N"));

    public SshAuthFlowTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string EncryptedKey(string name = "enc")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path,
        [
            "-----BEGIN RSA PRIVATE KEY-----",
            "Proc-Type: 4,ENCRYPTED",
            "DEK-Info: AES-256-CBC,00000000000000000000000000000000",
            "-----END RSA PRIVATE KEY-----"
        ]);
        _files.Add(path);
        return path;
    }

    private string PlainKey(string name = "plain")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path, ["-----BEGIN OPENSSH PRIVATE KEY-----", "AAAA", "-----END OPENSSH PRIVATE KEY-----"]);
        return path;
    }

    private static WorkspaceTransportConfig Config(SshAuthMethod method, params string[] keys) => new()
    {
        Hostname = "build.example.test",
        Username = "deploy",
        AuthMethod = method,
        IdentityFiles = keys.Length == 0 ? null : keys
    };

    private static Func<string, Task<string>> Answers(List<string> asked, string answer = "secret") => prompt =>
    {
        asked.Add(prompt);
        return Task.FromResult(answer);
    };

    private static string[] Kinds(SshClientSettings s) => s.Credentials.Select(c => c.GetType().Name).ToArray();

    // ---- explicit-credentials route -------------------------------------------------------

    [Fact]
    public async Task AnEncryptedKey_IsAskedForItsPassphrase_ByPath_AndTheAgentStaysAvailable()
    {
        var key = EncryptedKey();
        var asked = new List<string>();

        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, key), Answers(asked));

        Assert.NotNull(settings);
        Assert.Equal([$"Passphrase for {key}:"], asked);
        Assert.Equal([nameof(PrivateKeyCredential), nameof(SshAgentCredentials)], Kinds(settings));
        Assert.Equal("deploy", settings.UserName);
        Assert.Equal("build.example.test", settings.HostName);
    }

    [Fact]
    public async Task OnlyTheEncryptedKeysAreAsked_AndEveryNamedKeyIsOffered_InTheOrderNamed()
    {
        var plain = PlainKey();
        var enc = EncryptedKey();
        var asked = new List<string>();

        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.Agent, plain, enc), Answers(asked));

        Assert.NotNull(settings);
        Assert.Equal([$"Passphrase for {enc}:"], asked);
        Assert.Equal(
            [nameof(PrivateKeyCredential), nameof(PrivateKeyCredential), nameof(SshAgentCredentials)],
            Kinds(settings));
    }

    [Fact]
    public async Task TwoEncryptedKeys_AreEachAsked_InTheOrderNamed()
    {
        var a = EncryptedKey("a");
        var b = EncryptedKey("b");
        var asked = new List<string>();

        await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, a, b), Answers(asked));

        Assert.Equal([$"Passphrase for {a}:", $"Passphrase for {b}:"], asked);
    }

    [Fact]
    public async Task ACertificateBesideTheKey_IsOfferedBeforeTheBareKey()
    {
        var key = EncryptedKey();
        File.WriteAllText(key + "-cert.pub", "ssh-ed25519-cert-v01@openssh.com AAAA");

        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, key), Answers([]));

        Assert.NotNull(settings);
        Assert.Equal(
            [nameof(CertificateCredential), nameof(PrivateKeyCredential), nameof(SshAgentCredentials)],
            Kinds(settings));
    }

    [Fact]
    public async Task AKeyFileThatIsMissing_IsSkipped_NotFatal()
    {
        var enc = EncryptedKey();
        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, Path.Combine(_dir, "gone"), enc), Answers([]));

        Assert.NotNull(settings);
        Assert.Equal([nameof(PrivateKeyCredential), nameof(SshAgentCredentials)], Kinds(settings));
    }

    [Fact]
    public async Task UnencryptedKeys_NeedNoUpFrontPrompt_SoTheConfigRouteServesThem()
    {
        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, PlainKey()),
            _ => throw new InvalidOperationException("prompted for a key that has no passphrase"));

        Assert.Null(settings);
    }

    [Fact]
    public async Task WithNoWayToAsk_AnEncryptedKeyTakesTheConfigRoute()
    {
        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.KeyFile, EncryptedKey()), (Func<string, Task<string>>?)null);

        Assert.Null(settings);
    }

    [Fact]
    public async Task NoNamedKeys_MeansNothingToAskUpFront()
    {
        Assert.Null(await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.Agent), _ => throw new InvalidOperationException("prompted")));
    }

    [Fact]
    public async Task AJumpHost_ForcesTheConfigRoute_EvenForAnEncryptedKey()
    {
        // Explicit settings read no config, so they cannot route through a bastion.
        var config = Config(SshAuthMethod.KeyFile, EncryptedKey()) with { ProxyJump = "bastion" };

        Assert.Null(await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            config, _ => throw new InvalidOperationException("prompted")));
    }

    [Fact]
    public async Task APasswordOnlyPolicy_NeverUsesTheExplicitRoute()
    {
        // Even with an encrypted key named: the policy offers no key, so none is asked about.
        Assert.Null(await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            Config(SshAuthMethod.Password, EncryptedKey()), _ => throw new InvalidOperationException("prompted")));
    }

    [Fact]
    public async Task APassphrasePromptThatFails_FailsTheBuild_RatherThanConnectingWithoutTheKey()
    {
        var key = EncryptedKey();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                Config(SshAuthMethod.KeyFile, key),
                _ => throw new InvalidOperationException("dialog closed")));

        Assert.Equal("dialog closed", ex.Message);
    }

    // ---- config route ---------------------------------------------------------------------

    [Fact]
    public async Task OnTheConfigRoute_APasswordRequest_IsAskedOnDemand_NamingUserAndHost()
    {
        var asked = new List<string>();
        var settings = SshSettingsBuilder.Build(
            Config(SshAuthMethod.Password), CredentialPrompter.FromLegacy(Answers(asked, "hunter2")));

        Assert.NotNull(settings.PasswordPrompt);
        // Nothing is asked until the server asks.
        Assert.Empty(asked);

        var password = await settings.PasswordPrompt!(default, CancellationToken.None);

        Assert.Equal("hunter2", password);
        Assert.Equal(["Password for deploy@build.example.test:"], asked);
    }

    [Fact]
    public void OnTheConfigRoute_APasswordPrompt_WithoutAUsername_NamesTheHostAlone()
    {
        var asked = new List<string>();
        var config = Config(SshAuthMethod.Password) with { Username = null };
        var settings = SshSettingsBuilder.Build(config, CredentialPrompter.FromLegacy(Answers(asked)));

        _ = settings.PasswordPrompt!(default, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Assert.Equal(["Password for build.example.test:"], asked);
    }

    [Fact]
    public void OnTheConfigRoute_WithNoPrompter_NothingCanBeAsked_AndTheConnectCeilingIsUnchanged()
    {
        var without = SshSettingsBuilder.Build(Config(SshAuthMethod.Password), null);
        var with = SshSettingsBuilder.Build(Config(SshAuthMethod.Password), CredentialPrompter.FromLegacy(Answers([])));

        Assert.Null(without.PasswordPrompt);
        // A person answering needs longer than the machine's own ceiling.
        Assert.True(with.ConnectTimeout > without.ConnectTimeout);
    }

    [Theory]
    [InlineData(SshAuthMethod.Agent)]
    [InlineData(SshAuthMethod.KeyFile)]
    [InlineData(SshAuthMethod.Password)]
    public void EveryPolicy_RecordsFirstSeenHostKeys_AndRefusesAChangedOne(SshAuthMethod method)
    {
        var settings = SshSettingsBuilder.Build(Config(method), null);

        Assert.Equal("accept-new", settings.Options![SshConfigOption.StrictHostKeyChecking].FirstValue);
        Assert.NotNull(settings.HostAuthentication);
    }

    [Fact]
    public void AKeyFilePolicy_WithoutNamedKeys_StillForbidsPasswords_ButPinsNoIdentity()
    {
        var options = SshSettingsBuilder.Build(Config(SshAuthMethod.KeyFile), null).Options!;

        Assert.Equal("no", options[SshConfigOption.PasswordAuthentication].FirstValue);
        Assert.False(options.ContainsKey(SshConfigOption.IdentitiesOnly));
        Assert.False(options.ContainsKey(SshConfigOption.IdentityFile));
    }

    [Fact]
    public void AJumpHost_IsHandedToTheClient_ResolvedFromTheProfile()
    {
        var config = Config(SshAuthMethod.Agent) with { ProxyJump = "ops@bastion.example.test:2222" };

        var options = SshSettingsBuilder.Build(config, null).Options!;

        Assert.Equal("ops@bastion.example.test:2222", options[SshConfigOption.ProxyJump].FirstValue);
    }

    [Fact]
    public void NoJumpHost_LeavesTheOptionUnset()
    {
        Assert.False(SshSettingsBuilder.Build(Config(SshAuthMethod.Agent), null).Options!.ContainsKey(SshConfigOption.ProxyJump));
    }
}
