using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using Xunit;

namespace BeagleTerm.Tests.Pty;

[Collection("ProcessEnvironment")] // mutates BEAGLETERM_SSH_CONFIG / BEAGLETERM_SSH_KNOWN_HOSTS
public sealed class SshIsolationTests : IDisposable
{
    private readonly string? _oldConfig = Environment.GetEnvironmentVariable("BEAGLETERM_SSH_CONFIG");
    private readonly string? _oldKnownHosts = Environment.GetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS");
    private readonly TestTempDir _dir = TestTempDir.Create("ssh-isolation");

    /// <summary>An empty file in this test's directory (what GetTempFileName used to hand out).</summary>
    private string EmptyFile(string name)
    {
        var path = _dir.File(name);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void Parse_UsesEnvironmentConfigOverrideForAliasResolution()
    {
        var configPath = EmptyFile("config");
        File.WriteAllText(configPath, "Host isolated-fixture\n  HostName 127.0.0.1\n  Port 2232\n  User testuser\n");
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_CONFIG", configPath);

        var config = Assert.IsType<SshTransportConfig>(TransportConfig.Parse("isolated-fixture"));

        Assert.Equal("127.0.0.1", config.Hostname);
        Assert.Equal(2232, config.Port);
        Assert.Equal("testuser", config.Username);
    }

    [Fact]
    public async Task ExplicitSettings_UseOnlyEnvironmentKnownHosts()
    {
        var keyPath = EmptyFile("id_rsa");
        var knownHostsPath = EmptyFile("known_hosts");
        File.WriteAllText(keyPath, "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n-----END RSA PRIVATE KEY-----\n");
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS", knownHostsPath);
        var config = new SshTransportConfig
        {
            Hostname = "127.0.0.1",
            Username = "testuser",
            AuthMethod = SshAuthMethod.KeyFile,
            IdentityFiles = [keyPath]
        };

        var settings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(config, _ => Task.FromResult("passphrase"));

        Assert.NotNull(settings);
        Assert.Equal([Path.GetFullPath(knownHostsPath)], settings.UserKnownHostsFilePaths);
        Assert.Empty(settings.GlobalKnownHostsFilePaths);
    }

    [Fact]
    public void ConfigSettings_UseOnlyEnvironmentConfigAndKnownHosts()
    {
        var configPath = EmptyFile("config");
        var knownHostsPath = EmptyFile("known_hosts");
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_CONFIG", configPath);
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS", knownHostsPath);

        var settings = SshSettingsBuilder.Build(new SshTransportConfig { Hostname = "fixture" }, null);

        Assert.Equal([Path.GetFullPath(configPath)], settings.ConfigFilePaths);
        Assert.Equal(Path.GetFullPath(knownHostsPath), settings.Options[SshConfigOption.UserKnownHostsFile].FirstValue);
        Assert.Equal(OperatingSystem.IsWindows() ? "NUL" : "/dev/null", settings.Options[SshConfigOption.GlobalKnownHostsFile].FirstValue);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_CONFIG", _oldConfig);
        Environment.SetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS", _oldKnownHosts);
        _dir.Dispose();
    }
}
