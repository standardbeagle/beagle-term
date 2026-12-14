using Xunit;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.Tests.Pty;

public class TransportConfigTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("local")]
    public void Parse_LocalOrEmpty_ReturnsNull(string? input)
    {
        Assert.Null(TransportConfig.Parse(input));
    }

    [Fact]
    public void Parse_SshUri_BasicUserHost()
    {
        var config = TransportConfig.Parse("ssh://alice@example.com") as SshTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("example.com", config.Hostname);
        Assert.Equal("alice", config.Username);
        Assert.Equal(22, config.Port);
    }

    [Fact]
    public void Parse_SshUri_WithPort()
    {
        var config = TransportConfig.Parse("ssh://bob@myhost:2222") as SshTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("myhost", config.Hostname);
        Assert.Equal("bob", config.Username);
        Assert.Equal(2222, config.Port);
    }

    [Fact]
    public void Parse_SshUri_HostOnly()
    {
        var config = TransportConfig.Parse("ssh://server.local") as SshTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("server.local", config.Hostname);
        Assert.Null(config.Username);
        Assert.Equal(22, config.Port);
    }

    [Fact]
    public void Parse_SshUri_IPv6()
    {
        var config = TransportConfig.Parse("ssh://user@[::1]:22") as SshTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("::1", config.Hostname);
        Assert.Equal("user", config.Username);
        Assert.Equal(22, config.Port);
    }

    [Fact]
    public void Parse_BareUserAtHost_InterpretedAsSsh()
    {
        var config = TransportConfig.Parse("deploy@prod-server") as SshTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("prod-server", config.Hostname);
        Assert.Equal("deploy", config.Username);
        Assert.Equal(22, config.Port);
    }

    [Fact]
    public void Parse_DockerUri_Basic()
    {
        var config = TransportConfig.Parse("docker://my-container") as DockerTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("my-container", config.Container);
    }

    [Fact]
    public void Parse_DockerUri_TrailingSlash()
    {
        var config = TransportConfig.Parse("docker://webapp/") as DockerTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("webapp", config.Container);
    }

    [Fact]
    public void Parse_DockerUri_EmptyContainer_Throws()
    {
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse("docker://"));
    }

    [Fact]
    public void Parse_WslUri_WithDistro()
    {
        var config = TransportConfig.Parse("wsl://Ubuntu") as WslTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("Ubuntu", config.Distro);
    }

    [Fact]
    public void Parse_WslUri_DefaultDistro()
    {
        var config = TransportConfig.Parse("wsl://") as WslTransportConfig;
        Assert.NotNull(config);
        Assert.Null(config.Distro);
    }

    [Fact]
    public void Parse_WorkspaceUri_BasicUserHost()
    {
        var config = TransportConfig.Parse("workspace://alice@devbox") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("devbox", config.Hostname);
        Assert.Equal("alice", config.Username);
        Assert.Equal(22, config.Port);
        Assert.Null(config.ServerVersion);
    }

    [Fact]
    public void Parse_WorkspaceUri_WithPort()
    {
        var config = TransportConfig.Parse("workspace://bob@myhost:2222") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("myhost", config.Hostname);
        Assert.Equal("bob", config.Username);
        Assert.Equal(2222, config.Port);
    }

    [Fact]
    public void Parse_WorkspaceUri_HostOnly()
    {
        var config = TransportConfig.Parse("workspace://server.local") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("server.local", config.Hostname);
        Assert.Null(config.Username);
        Assert.Equal(22, config.Port);
    }

    [Fact]
    public void Parse_WorkspaceUri_DefaultsSshAuthAgent()
    {
        var config = TransportConfig.Parse("workspace://user@host") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal(SshAuthMethod.Agent, config.AuthMethod);
        Assert.Null(config.IdentityFiles);
    }

    [Fact]
    public void Parse_UnknownScheme_Throws()
    {
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse("ftp://server"));
    }

    [Fact]
    public void Parse_CaseInsensitiveScheme()
    {
        Assert.IsType<SshTransportConfig>(TransportConfig.Parse("SSH://host.test"));
        Assert.IsType<DockerTransportConfig>(TransportConfig.Parse("DOCKER://box"));
        Assert.IsType<WslTransportConfig>(TransportConfig.Parse("WSL://Ubuntu"));
        Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("WORKSPACE://host.test"));
    }

    [Theory]
    [InlineData("ssh://user@host:0")]
    [InlineData("ssh://user@host:99999")]
    [InlineData("ssh://user@host:-1")]
    public void Parse_SshUri_InvalidPort_Throws(string input)
    {
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse(input));
    }

    [Fact]
    public void Parse_WorkspaceUri_IPv6()
    {
        var config = TransportConfig.Parse("workspace://admin@[::1]:8022") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("::1", config.Hostname);
        Assert.Equal("admin", config.Username);
        Assert.Equal(8022, config.Port);
    }

    [Fact]
    public void Parse_WorkspaceUri_DefaultAuthMethod()
    {
        var config = TransportConfig.Parse("workspace://user@host") as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal(SshAuthMethod.Agent, config.AuthMethod);
        Assert.Null(config.IdentityFiles);
        Assert.Null(config.ServerVersion);
    }

    [Theory]
    [InlineData("workspace://user@host:0")]
    [InlineData("workspace://user@host:99999")]
    [InlineData("workspace://user@host:-1")]
    public void Parse_WorkspaceUri_InvalidPort_Throws(string input)
    {
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse(input));
    }

    #region SSH Config Integration

    private static string WriteTempConfig(string content)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Parse_BareAlias_ResolvesViaSshConfig()
    {
        var config = WriteTempConfig("""
            Host devbox
              HostName 10.0.0.5
              User alice
              Port 2222
            """);
        try
        {
            var result = TransportConfig.Parse("devbox", config) as SshTransportConfig;
            Assert.NotNull(result);
            Assert.Equal("10.0.0.5", result!.Hostname);
            Assert.Equal("alice", result.Username);
            Assert.Equal(2222, result.Port);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Parse_BareAlias_NoConfig_Throws()
    {
        var bogusPath = "/tmp/nonexistent-ssh-config-" + Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse("devbox", bogusPath));
    }

    [Fact]
    public void Parse_SshAlias_EnrichedBySshConfig()
    {
        var config = WriteTempConfig("""
            Host myserver
              HostName real.server.com
              User deploy
              Port 3022
              IdentityFile ~/.ssh/id_deploy
            """);
        try
        {
            var result = TransportConfig.Parse("ssh://myserver", config) as SshTransportConfig;
            Assert.NotNull(result);
            Assert.Equal("real.server.com", result!.Hostname);
            Assert.Equal("deploy", result.Username);
            Assert.Equal(3022, result.Port);
            Assert.NotNull(result.IdentityFiles);
            Assert.Single(result.IdentityFiles!);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Parse_WorkspaceAlias_EnrichedBySshConfig()
    {
        var config = WriteTempConfig("""
            Host devbox
              HostName 10.0.0.5
              User alice
              Port 2222
            """);
        try
        {
            var result = TransportConfig.Parse("workspace://devbox", config) as WorkspaceTransportConfig;
            Assert.NotNull(result);
            Assert.Equal("10.0.0.5", result!.Hostname);
            Assert.Equal("alice", result.Username);
            Assert.Equal(2222, result.Port);
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Parse_ExplicitPort_OverridesSshConfig()
    {
        var config = WriteTempConfig("""
            Host myserver
              HostName real.server.com
              Port 3022
            """);
        try
        {
            var result = TransportConfig.Parse("ssh://user@myserver:4444", config) as SshTransportConfig;
            Assert.NotNull(result);
            Assert.Equal("real.server.com", result!.Hostname);
            Assert.Equal(4444, result.Port); // explicit wins
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Parse_ExplicitUser_OverridesSshConfig()
    {
        var config = WriteTempConfig("""
            Host myserver
              HostName real.server.com
              User configuser
            """);
        try
        {
            var result = TransportConfig.Parse("ssh://explicituser@myserver", config) as SshTransportConfig;
            Assert.NotNull(result);
            Assert.Equal("explicituser", result!.Username); // explicit wins
        }
        finally
        {
            File.Delete(config);
        }
    }

    [Fact]
    public void Parse_IdentityFiles_PopulatedFromSshConfig()
    {
        var config = WriteTempConfig("""
            Host myserver
              HostName real.server.com
              IdentityFile ~/.ssh/id_ed25519
              IdentityFile ~/.ssh/id_rsa
            """);
        try
        {
            var result = TransportConfig.Parse("ssh://myserver", config) as SshTransportConfig;
            Assert.NotNull(result);
            Assert.NotNull(result!.IdentityFiles);
            Assert.Equal(2, result.IdentityFiles!.Count);
        }
        finally
        {
            File.Delete(config);
        }
    }

    #endregion

    #region FromProfile

    [Fact]
    public void FromProfile_LocalProfile_ReturnsNull()
    {
        var profile = MakeProfile("local");
        Assert.Null(TransportConfigProfileFactory.FromProfile(profile));
    }

    [Fact]
    public void FromProfile_SshProfile_ReturnsTheSessionServerConfig()
    {
        var profile = MakeProfile("ssh") with
        {
            Hostname = "server.example.com",
            Port = 2222,
            Username = "deploy",
            AuthMethod = "keyfile",
            IdentityFiles = "~/.ssh/id_ed25519;~/.ssh/id_rsa",
        };

        var config = TransportConfigProfileFactory.FromProfile(profile) as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("server.example.com", config.Hostname);
        Assert.Equal(2222, config.Port);
        Assert.Equal("deploy", config.Username);
        Assert.Equal(SshAuthMethod.KeyFile, config.AuthMethod);
        Assert.NotNull(config.IdentityFiles);
        Assert.Equal(2, config.IdentityFiles!.Count);
        Assert.Equal("~/.ssh/id_ed25519", config.IdentityFiles[0]);
        Assert.Equal("~/.ssh/id_rsa", config.IdentityFiles[1]);
    }

    [Fact]
    public void FromProfile_SshProfile_DefaultAuthMethod()
    {
        var profile = MakeProfile("ssh") with { AuthMethod = null };
        var config = TransportConfigProfileFactory.FromProfile(profile) as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal(SshAuthMethod.Agent, config.AuthMethod);
    }

    [Fact]
    public void FromProfile_SshProfile_NoHostname_Throws()
    {
        var profile = MakeProfile("ssh") with { Hostname = null };
        Assert.Throws<ArgumentException>(() => TransportConfigProfileFactory.FromProfile(profile));
    }

    [Fact]
    public void FromProfile_WslProfile_ReturnsWslTransportConfig()
    {
        var profile = MakeProfile("wsl") with { Distro = "Ubuntu" };
        var config = TransportConfigProfileFactory.FromProfile(profile) as WslTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("Ubuntu", config.Distro);
    }

    [Fact]
    public void FromProfile_WslProfile_NullDistro()
    {
        var profile = MakeProfile("wsl") with { Distro = null };
        var config = TransportConfigProfileFactory.FromProfile(profile) as WslTransportConfig;
        Assert.NotNull(config);
        Assert.Null(config.Distro);
    }

    [Fact]
    public void FromProfile_DockerProfile_ReturnsDockerTransportConfig()
    {
        var profile = MakeProfile("docker") with { Container = "my-container" };
        var config = TransportConfigProfileFactory.FromProfile(profile) as DockerTransportConfig;
        Assert.NotNull(config);
        Assert.Equal("my-container", config.Container);
    }

    [Fact]
    public void FromProfile_DockerProfile_NoContainer_Throws()
    {
        var profile = MakeProfile("docker") with { Container = null };
        Assert.Throws<ArgumentException>(() => TransportConfigProfileFactory.FromProfile(profile));
    }

    [Fact]
    public void FromProfile_UnknownKind_Throws()
    {
        var profile = MakeProfile("ftp");
        Assert.Throws<ArgumentException>(() => TransportConfigProfileFactory.FromProfile(profile));
    }

    [Fact]
    public void FromProfile_NullProfile_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => TransportConfigProfileFactory.FromProfile(null!));
    }

    [Fact]
    public void FromProfile_SshProfile_NullIdentityFiles()
    {
        var profile = MakeProfile("ssh") with { IdentityFiles = null };
        var config = TransportConfigProfileFactory.FromProfile(profile) as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Null(config.IdentityFiles);
    }

    [Fact]
    public void FromProfile_SshProfile_PasswordAuthMethod()
    {
        var profile = MakeProfile("ssh") with { AuthMethod = "password" };
        var config = TransportConfigProfileFactory.FromProfile(profile) as WorkspaceTransportConfig;
        Assert.NotNull(config);
        Assert.Equal(SshAuthMethod.Password, config.AuthMethod);
    }

    // ---- Scheme / port strictness (isolated: explicit SSH config path, never the user's) ----

    private static string WriteSshConfig(string text)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, text);
        return path;
    }

    [Theory]
    [InlineData("ftp://server")]
    [InlineData("http://google.com")]
    [InlineData("ftp://user@server")]
    public void Parse_UnknownScheme_IsNotResolvedAsAliasEvenWithCatchAllHostBlock(string uri)
    {
        var cfg = WriteSshConfig("Host *\n  User anyone\n");
        try
        {
            Assert.Throws<ArgumentException>(() => TransportConfig.Parse(uri, cfg));
        }
        finally { File.Delete(cfg); }
    }

    [Theory]
    [InlineData("ssh://host:abc")]
    [InlineData("ssh://host:")]
    [InlineData("ssh://host:0")]
    [InlineData("ssh://host:70000")]
    [InlineData("workspace://u@host:22x")]
    [InlineData("user@host:-1")]
    [InlineData("ssh://[::1]:xyz")]
    public void Parse_MalformedPort_Throws(string uri)
    {
        var cfg = Path.Combine(Path.GetTempPath(), "beagle-no-such-ssh-config-" + Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => TransportConfig.Parse(uri, cfg));
    }

    [Fact]
    public void Parse_ExplicitPort22_IsNotOverriddenBySshConfig()
    {
        var cfg = WriteSshConfig("Host box\n  HostName 10.0.0.5\n  Port 2222\n");
        try
        {
            var explicit22 = Assert.IsType<SshTransportConfig>(TransportConfig.Parse("ssh://box:22", cfg));
            Assert.Equal(22, explicit22.Port);

            var unspecified = Assert.IsType<SshTransportConfig>(TransportConfig.Parse("ssh://box", cfg));
            Assert.Equal(2222, unspecified.Port);
        }
        finally { File.Delete(cfg); }
    }

    // ---- Who decides the port: the URI, then ~/.ssh/config, then 22 ----

    [Theory]
    // Named by the URI: pinned, whatever the config says (ssh -p).
    [InlineData("workspace://me@box:4444", "Host box\n  HostName 10.0.0.5\n  Port 2222\n", 4444, false, "me@10.0.0.5:4444")]
    [InlineData("workspace://me@box:22", "Host box\n  HostName 10.0.0.5\n  Port 2222\n", 22, false, "me@10.0.0.5:22")]
    // Named by the alias's Host block: pinned to it, as before.
    [InlineData("workspace://me@box", "Host box\n  HostName 10.0.0.5\n  Port 2222\n", 2222, false, "me@10.0.0.5:2222")]
    // Named nowhere the parse reads — a Match block, an Include — so 22 is only a placeholder and
    // the connect must leave the port to the SSH client's own reading of the config.
    [InlineData("workspace://me@box", "Host box\n  HostName 10.0.0.5\nMatch host 10.0.0.5\n  Port 2200\n", 22, true, "me@10.0.0.5")]
    [InlineData("workspace://me@box", "Include conf.d/*\n", 22, true, "me@box")]
    [InlineData("workspace://me@box", "", 22, true, "me@box")]
    public void Parse_ThePortIsPinnedOnlyWhenSomethingNamedIt(
        string uri, string sshConfig, int port, bool defaulted, string destination)
    {
        var cfg = WriteSshConfig(sshConfig);
        try
        {
            var config = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(uri, cfg));

            Assert.Equal(port, config.Port);
            Assert.Equal(defaulted, config.PortIsDefaulted);
            Assert.Equal(destination, SshDestinationBuilder.Build(config));
            // Identity always carries a port (the parse-time one), so one named destination is
            // one connection key whether or not the connect leaves the port to the config.
            Assert.EndsWith($":{port}", config.ConnectionKey);
        }
        finally { File.Delete(cfg); }
    }

    [Fact]
    public void Uri_OfAPlaceholderPort_LeavesItOut_SoParsingItBackStillLeavesItToTheConfig()
    {
        var cfg = WriteSshConfig("Include conf.d/*\n");
        try
        {
            var config = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://me@box", cfg));
            Assert.Equal("workspace://me@box", config.Uri);

            var reparsed = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(config.Uri!, cfg));
            Assert.Equal(config, reparsed);
        }
        finally { File.Delete(cfg); }
    }

    [Fact]
    public void BareAlias_WithNoPortInItsHostBlock_LeavesThePortToTheConfig()
    {
        var cfg = WriteSshConfig("Host box\n  HostName 10.0.0.5\n");
        try
        {
            var config = Assert.IsType<SshTransportConfig>(TransportConfig.Parse("box", cfg));
            Assert.True(config.PortIsDefaulted);
            Assert.Equal($"{Environment.UserName}@10.0.0.5", SshDestinationBuilder.Build(config));
        }
        finally { File.Delete(cfg); }
    }

    [Fact]
    public void Destination_BracketsAnIPv6Literal_SoAnOmittedPortIsNotReadFromTheAddress()
    {
        Assert.Equal("me@[::1]", SshDestinationBuilder.Build(
            new WorkspaceTransportConfig { Hostname = "::1", Username = "me", PortIsDefaulted = true }));
        Assert.Equal("me@[::1]:8022", SshDestinationBuilder.Build(
            new WorkspaceTransportConfig { Hostname = "::1", Username = "me", Port = 8022 }));
    }

    [Fact]
    public void HandBuiltConfig_PinsItsPort()
        => Assert.Equal("me@box:22", SshDestinationBuilder.Build(
            new WorkspaceTransportConfig { Hostname = "box", Username = "me" }));

    [Theory]
    // Imported from ~/.ssh/config with no Port found: the same placeholder Parse makes.
    [InlineData("box", 22, true)]
    [InlineData("box", 2222, false)]
    // Made by hand: the user's port, pinned even when it is 22.
    [InlineData(null, 22, false)]
    public void FromProfile_TreatsAnImportedPlaceholderPortAsParseDoes(string? sshConfigHost, int port, bool defaulted)
    {
        var profile = MakeProfile("ssh") with { SshConfigHost = sshConfigHost, Port = port };
        var config = Assert.IsType<WorkspaceTransportConfig>(TransportConfigProfileFactory.FromProfile(profile));
        Assert.Equal(defaulted, config.PortIsDefaulted);
        var host = sshConfigHost ?? "example.com";
        Assert.Equal(defaulted ? $"workspace://user@{host}" : $"workspace://user@{host}:{port}", config.Uri);
    }

    private static ConnectionProfile MakeProfile(string transportKind)
    {
        var now = DateTime.UtcNow;
        return new ConnectionProfile
        {
            Id = "test-id",
            Name = "Test",
            TransportKind = transportKind,
            Hostname = "example.com",
            Port = 22,
            Username = "user",
            Container = "test-container",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    #endregion

    [Theory]
    [InlineData("workspace://beagle@192.168.1.20", "beagle@192.168.1.20")]
    [InlineData("workspace://beagle@box.lan:2222", "beagle@box.lan:2222")]
    [InlineData("workspace://beagle@box.lan:22", "beagle@box.lan")]
    [InlineData("workspace://[fe80::1]", "[fe80::1]")]
    public void ARecentRowNamesTheLogin_NeverTheUri(string uri, string expected)
    {
        var missing = Path.Combine(Path.GetTempPath(), "beagle-no-ssh-config-" + Guid.NewGuid().ToString("N"));
        var label = BeagleTerm.App.Handlers.ProfileMessageHandler.RecentLabel(uri, missing);
        Assert.Equal(expected, label);
        Assert.DoesNotContain("://", label);
    }

    [Fact]
    public void ARecentRowNamesAnSshConfigHostByItsAlias()
    {
        var config = Path.Combine(Path.GetTempPath(), "beagle-ssh-config-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(config, "Host buildbox\n  HostName 10.0.0.9\n  User beagle\n");
        try
        {
            Assert.Equal("buildbox", BeagleTerm.App.Handlers.ProfileMessageHandler.RecentLabel("workspace://buildbox", config));
        }
        finally { File.Delete(config); }
    }
}
