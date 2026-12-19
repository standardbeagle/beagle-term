using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// How a host named by <c>~/.ssh/config</c> authenticates has ONE answer
/// (<see cref="SshHostConfig.ImpliedAuthMethod"/>), and every producer of a config for that host
/// asks it. The profile import used to decide on its own that a <c>Host</c> block naming an
/// <c>IdentityFile</c> was a key-file profile while a parse of the same alias said agent, so the
/// host watch connected the imported profile under one policy and the desktop's own connect to
/// that host was refused by <see cref="WorkspaceConnectionManager.AuthPolicyConflict"/>
/// ("already open using a key file") — the window said the host was connected and the desktop sat
/// at "No active processes".
///
/// <para>The conflict check itself is NOT loosened: two different credentials on one connection
/// are still refused (the last two tests).</para>
/// </summary>
public sealed class SshConfigAuthPolicyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-ssh-auth-policy-").FullName;
    private readonly string _store;
    private readonly SessionStore _sessionStore;
    private readonly ConnectionProfileService _profiles;

    public SshConfigAuthPolicyTests()
    {
        _store = Path.Combine(_dir, "sessions.db");
        _sessionStore = new SessionStore(TempStore.Migrated(_store));
        _profiles = new ConnectionProfileService(_sessionStore);
    }

    public void Dispose()
    {
        _sessionStore.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Key(string name) => Path.Combine(_dir, name);

    /// <summary>A config with one alias whose block names <paramref name="keyPath"/>.</summary>
    private string ConfigNaming(string keyPath)
    {
        var path = Path.Combine(_dir, "config");
        File.WriteAllText(path, $"Host demo-box\n  HostName 10.20.30.40\n  User demo\n  IdentityFile {keyPath}\n");
        return path;
    }

    private ConnectionProfile ImportedProfile(string configPath)
    {
        _profiles.SyncSshConfigProfiles(configPath);
        return Assert.Single(_profiles.GetAll(), p => p.SshConfigHost == "demo-box");
    }

    private static WorkspaceTransportConfig FromProfile(ConnectionProfile profile)
        => Assert.IsType<WorkspaceTransportConfig>(TransportConfigProfileFactory.FromProfile(profile));

    private static WorkspaceTransportConfig Parse(string uri, string configPath)
        => Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(uri, configPath));

    [Fact]
    public void AnImportedProfileAndTheDesktopsConnectToItsAlias_AskForOnePolicy_AndShareAConnection()
    {
        var config = ConfigNaming(Key("demo_ed25519"));
        var viaProfile = FromProfile(ImportedProfile(config));
        // The desktop's connect: the profile's own URI, reparsed through the same config.
        var viaDesktop = Parse(viaProfile.Uri!, config);

        Assert.Equal(viaProfile.ConnectionKey, viaDesktop.ConnectionKey);
        Assert.Equal(SshHostConfig.ImpliedAuthMethod, viaProfile.AuthMethod);
        Assert.Equal(viaProfile.AuthMethod, viaDesktop.AuthMethod);
        Assert.Equal(viaProfile.IdentityFiles, viaDesktop.IdentityFiles);

        // Whichever opened first, the other joins it.
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(viaProfile, viaDesktop));
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(viaDesktop, viaProfile));
    }

    [Fact]
    public void AProfileAnEarlierBuildImportedAsKeyFile_ConnectsUnderTheBlocksPolicy()
    {
        // What the old import stored, and what sits in a database until the user imports again.
        var config = ConfigNaming(Key("demo_ed25519"));
        var stale = ImportedProfile(config) with { AuthMethod = "keyfile" };

        var viaProfile = FromProfile(stale);
        var viaDesktop = Parse("workspace://demo-box", config);

        Assert.Equal(SshAuthMethod.Agent, viaProfile.AuthMethod);
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(viaProfile, viaDesktop));
        Assert.Null(WorkspaceConnectionManager.AuthPolicyConflict(viaDesktop, viaProfile));
    }

    [Fact]
    public void ABareAliasAndAWorkspaceUriForIt_AreTheSamePolicy()
    {
        var config = ConfigNaming(Key("demo_ed25519"));

        var ws = Parse("workspace://demo-box", config);
        var ssh = Assert.IsType<SshTransportConfig>(TransportConfig.Parse("demo-box", config));

        Assert.Equal(SshHostConfig.ImpliedAuthMethod, ws.AuthMethod);
        Assert.Equal(SshHostConfig.ImpliedAuthMethod, ssh.AuthMethod);
        Assert.Equal(ws.IdentityFiles, ssh.IdentityFiles);
    }

    [Fact]
    public void AManualKeyFileProfileIsStillItsOwnPolicy_AndRefusesTheConfigsAgentConnect()
    {
        // A hand-made key-file profile is the user's choice (IdentitiesOnly, no password): it is
        // carried as saved, and a connect under the config's own choices is a different policy —
        // even naming the same file.
        var keyPath = Key("demo_ed25519");
        var config = ConfigNaming(keyPath);
        var manual = FromProfile(new ConnectionProfile
        {
            Id = "manual", Name = "demo by hand", TransportKind = "ssh",
            Hostname = "10.20.30.40", Port = 22, Username = "demo",
            AuthMethod = "keyfile", IdentityFiles = keyPath,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        var viaDesktop = Parse("workspace://demo@10.20.30.40:22", config) with
        {
            IdentityFiles = [keyPath],
        };

        Assert.Equal(SshAuthMethod.KeyFile, manual.AuthMethod);
        Assert.NotNull(WorkspaceConnectionManager.AuthPolicyConflict(manual, viaDesktop));
        Assert.NotNull(WorkspaceConnectionManager.AuthPolicyConflict(viaDesktop, manual));
    }

    [Fact]
    public void ADifferentKeyThanTheOpenConnectionsIsStillRefused()
    {
        var openWithOne = FromProfile(ImportedProfile(ConfigNaming(Key("first_key"))));
        var askingWithAnother = Parse("workspace://demo-box", ConfigNaming(Key("second_key")));

        Assert.Equal(openWithOne.ConnectionKey, askingWithAnother.ConnectionKey);
        var refusal = WorkspaceConnectionManager.AuthPolicyConflict(openWithOne, askingWithAnother);
        Assert.NotNull(refusal);
        Assert.Contains("disconnect it before connecting", refusal);
    }
}
