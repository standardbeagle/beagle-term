using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Tmds.Ssh;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A saved SSH profile's policy reaches the SSH client the connect builds. A connect used to be
/// served by a reparse of the profile's URI (<c>workspace://user@host:22</c>), which carries no
/// auth method, no identity files and no alias: a key-file profile whose key lives outside the
/// default search paths, and a password-only profile, both arrived as agent connects to the
/// resolved address. These pin the profile → config → settings chain the connect now uses.
///
/// <para>Every config is a temp file pointed at by <c>BEAGLETERM_SSH_CONFIG</c>; the user's own
/// <c>~/.ssh</c> is never read or written (security requirement 4).</para>
/// </summary>
[Collection("ProcessEnvironment")] // sets BEAGLETERM_SSH_CONFIG
public sealed class ProfileConnectPolicyTests : IDisposable
{
    private readonly string? _oldConfig = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable);
    private readonly TestTempDir _dirTmp = TestTempDir.Create("profile-policy");
    private string _dir => _dirTmp.Path;
    private readonly List<RejectingLoopbackPort> _ports = [];

    public ProfileConnectPolicyTests()
    {
        // An empty config of the test's own: nothing from the developer's ~/.ssh/config applies.
        UseConfig("");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, _oldConfig);
        foreach (var port in _ports) port.Dispose();
        _dirTmp.Dispose();
    }

    private void UseConfig(string text)
    {
        var path = Path.Combine(_dir, "config");
        File.WriteAllText(path, text.Replace("\r\n", "\n"));
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, path);
    }

    private int ClosedPort()
    {
        var port = new RejectingLoopbackPort();
        _ports.Add(port);
        return port.Port;
    }

    private static ConnectionProfile Profile(Func<ConnectionProfile, ConnectionProfile>? tweak = null)
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = "p1",
            Name = "Build box",
            TransportKind = "ssh",
            Hostname = "build.example.test",
            Port = 22,
            Username = "deploy",
            CreatedAt = now,
            UpdatedAt = now,
        };
        return tweak is null ? profile : tweak(profile);
    }

    private static WorkspaceTransportConfig ConfigFor(ConnectionProfile profile)
        => Assert.IsType<WorkspaceTransportConfig>(TransportConfigProfileFactory.FromProfile(profile));

    private static string? Option(SshConfigSettings settings, SshConfigOption option)
        => settings.Options is { } options && options.TryGetValue(option, out var value) ? value.FirstValue : null;

    /// <summary>
    /// A host is listed under what a parse of its URI makes of the Host block. A profile made by hand that names the alias
    /// knows no user of its own, and an import that drops the alias's profile runs when the block is already gone: either
    /// way the web host's list (<see cref="RememberedHosts"/>) must forget the host the listing recorded.
    /// </summary>
    [Fact]
    public void AnAliasHost_IsForgottenWithItsLastProfile_AndRememberedOnceConnectedAgain()
    {
        const string block = "Host devbox\n  HostName 100.64.0.9\n  User me\n  Port 2222\n";
        using var store = TempStore.Create();
        var hosts = new RememberedHosts(store);
        var profiles = new ConnectionProfileService(store);

        UseConfig(block);
        var byHand = Profile(p => p with { Hostname = "devbox", Username = null });
        var listed = TransportConfig.Parse(ConfigFor(byHand).Uri)!;
        Assert.NotEqual(ConfigFor(byHand).ConnectionKey, listed.ConnectionKey);
        hosts.Listed(listed, hasDesktops: true);
        hosts.ForgetWithoutProfile([byHand], []);
        hosts.Listed(listed, hasDesktops: true);
        Assert.Empty(hosts.Uris());

        hosts.Opened(byHand);
        hosts.Listed(listed, hasDesktops: true);
        Assert.Single(hosts.Uris());
        hosts.Listed(listed, hasDesktops: false);

        profiles.SyncSshConfigProfiles();
        var before = profiles.GetAll();
        hosts.Listed(TransportConfig.Parse("workspace://devbox")!, hasDesktops: true);
        Assert.Single(hosts.Uris());
        UseConfig("Host other\n  HostName 100.64.0.8\n");
        profiles.SyncSshConfigProfiles();
        hosts.ForgetWithoutProfile(before, profiles.GetAll());
        Assert.Empty(hosts.Uris());
    }

    [Fact]
    public void AKeyFileProfile_HandsTheClientItsCustomKey_AndOnlyThatKey()
    {
        // Outside every default search path (~/.ssh/id_*), which is the case that needs naming.
        var key = Path.Combine(_dir, "keys", "deploy-ed25519");
        var config = ConfigFor(Profile(p => p with { AuthMethod = "keyfile", IdentityFiles = key }));

        var settings = SshSettingsBuilder.Build(config, null);

        Assert.Equal([key], settings.Options![SshConfigOption.IdentityFile].Values);
        Assert.Equal("yes", Option(settings, SshConfigOption.IdentitiesOnly));
        Assert.Equal("no", Option(settings, SshConfigOption.PasswordAuthentication));
        Assert.Equal("deploy@build.example.test:22", SshDestinationBuilder.Build(config));
    }

    [Fact]
    public void APasswordOnlyProfile_OffersNoKey()
    {
        var config = ConfigFor(Profile(p => p with { AuthMethod = "password" }));

        var settings = SshSettingsBuilder.Build(config, null);

        Assert.Equal(SshAuthMethod.Password, config.AuthMethod);
        Assert.Equal("no", Option(settings, SshConfigOption.PubkeyAuthentication));
        Assert.Equal("password", Option(settings, SshConfigOption.PreferredAuthentications));
        Assert.Null(Option(settings, SshConfigOption.IdentityFile));
        Assert.Null(Option(settings, SshConfigOption.PasswordAuthentication));
    }

    [Fact]
    public async Task APasswordOnlyProfile_NeverAsksForAKeysPassphraseUpFront()
    {
        // An encrypted key named on a password profile is not part of its policy; the explicit-
        // credentials path (which offers every listed key) must not take over.
        var config = ConfigFor(Profile(p => p with { AuthMethod = "password", IdentityFiles = Path.Combine(_dir, "nope") }));

        var explicitSettings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
            config, _ => throw new InvalidOperationException("prompted"));

        Assert.Null(explicitSettings);
    }

    [Fact]
    public void AnAgentProfile_LeavesTheConfigsOwnChoicesAlone()
    {
        var settings = SshSettingsBuilder.Build(ConfigFor(Profile()), null);

        Assert.Null(Option(settings, SshConfigOption.PubkeyAuthentication));
        Assert.Null(Option(settings, SshConfigOption.PreferredAuthentications));
        Assert.Null(Option(settings, SshConfigOption.IdentitiesOnly));
        Assert.Null(Option(settings, SshConfigOption.PasswordAuthentication));
    }

    /// <summary>
    /// Tmds.Ssh reads ForwardAgent and ForwardX11 from the config since 0.25. The daemon outlives the
    /// connection, so a forwarded agent in its environment would be a dead socket in every terminal.
    /// </summary>
    [Fact]
    public void TheConfigsAgentAndX11Forwarding_AreSwitchedOff()
    {
        var settings = SshSettingsBuilder.Build(ConfigFor(Profile()), null);

        Assert.Equal("no", Option(settings, SshConfigOption.ForwardAgent));
        Assert.Equal("no", Option(settings, SshConfigOption.ForwardX11));
    }

    [Fact]
    public void AnImportedAlias_ConnectsToItsHostName_AndKeepsTheAliasAsProvenance()
    {
        var config = ConfigFor(Profile(p => p with { SshConfigHost = "box", Hostname = "10.20.30.40" }));

        // The destination is the resolved address (Tmds.Ssh throws on directives an alias block
        // may carry), the identity is the address, and the alias rides beside them.
        Assert.Equal("deploy@10.20.30.40", SshDestinationBuilder.Build(config));
        Assert.Equal("deploy@box:22", config.ConnectionKey);
        Assert.Equal("box", config.HostAlias);
        Assert.Equal("workspace://deploy@box", config.Uri); // a reparse resolves the alias again, keeping its route
    }

    [Fact]
    public void AHandMadeProfile_HasNoAlias()
    {
        Assert.Null(ConfigFor(Profile()).HostAlias);
        // An alias that IS its own HostName names nothing beyond the host.
        Assert.Null(ConfigFor(Profile(p => p with { SshConfigHost = "build.example.test" })).HostAlias);
    }

    /// <summary>
    /// <c>ssh box</c> evaluates <c>Match originalhost box</c> as true. The connect hands Tmds.Ssh
    /// the resolved address, which would read it as false and take the other route; the alias
    /// decides it instead. Driven through a real connect against loopback ports that reset, so the
    /// error says which port the config chose.
    /// </summary>
    [Theory]
    [InlineData("box", true)]
    [InlineData(null, false)]
    public async Task MatchOriginalHost_IsDecidedAgainstTheAlias(string? alias, bool expectAliasRoute)
    {
        var aliasPort = ClosedPort();
        var hostPort = ClosedPort();
        UseConfig(
            "Match originalhost box\n" +
            $"    Port {aliasPort}\n" +
            "Host 127.0.0.1\n" +
            $"    Port {hostPort}\n");

        var config = ConfigFor(Profile(p => p with { SshConfigHost = alias, Hostname = "127.0.0.1", Username = "nobody" }))
            // A hand-made profile pins its port; let the config choose it, as an imported one does.
            with { PortIsDefaulted = true };

        var settings = SshSettingsBuilder.Build(config, null);
        settings.ConnectTimeout = TimeSpan.FromSeconds(10);
        using var client = new SshClient(SshDestinationBuilder.Build(config), settings);

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => client.ConnectAsync().WaitAsync(TestTimeouts.Hang));

        Assert.Null(WorkspaceConnection.DescribeUnsupportedConfig(ex));
        Assert.Equal(expectAliasRoute ? aliasPort : hostPort, AttemptedPort(ex));
    }

    private static int AttemptedPort(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var info = e.GetType().GetProperty("ConnectionInfo")?.GetValue(e);
            if (info?.GetType().GetProperty("Port")?.GetValue(info) is int port) return port;
        }
        Assert.Fail($"no connection info on {ex}");
        return -1;
    }
}
