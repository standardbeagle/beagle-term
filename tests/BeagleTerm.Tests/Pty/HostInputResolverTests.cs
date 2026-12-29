using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The Host box's reading of what a person types. Pure: the SSH config is passed in, so nothing
/// here reads a developer's ~/.ssh.
/// </summary>
public class HostInputResolverTests
{
    private static readonly IReadOnlyList<(string Alias, SshHostConfig Config)> Hosts =
    [
        ("build4", new SshHostConfig { HostName = "10.0.0.4", User = "ci", Port = 2204 }),
        ("nas", new SshHostConfig { HostName = "192.168.1.20" }),
        ("bare", new SshHostConfig()),
    ];

    private static HostInputResolution R(string text) => HostInputResolver.Resolve(text, Hosts, "andy");

    [Fact]
    public void AnAddressAloneConnectsAsTheLocalUser_AndSaysSo()
    {
        var r = R("10.0.0.7");
        Assert.Null(r.Error);
        Assert.Equal("workspace", r.Kind);
        Assert.Equal("workspace://andy@10.0.0.7", r.Uri);
        Assert.Equal("andy", r.User);
        Assert.True(r.UserIsDefault);
        Assert.Equal(22, r.Port);
        Assert.True(r.PortIsDefault);
        Assert.Equal("none", r.Match);
        Assert.Equal("10.0.0.7", r.SuggestedName);
    }

    [Theory]
    [InlineData("mosh://beagle@10.0.0.7:2222", "mosh://beagle@10.0.0.7:2222", "10.0.0.7", 2222)]
    [InlineData("MOSH://build4", "mosh://build4", "10.0.0.4", 2204)]
    public void AMoshAddressIsReadAsSshIs(string text, string uri, string host, int port)
    {
        var r = R(text);
        Assert.Null(r.Error);
        Assert.Equal(("mosh", uri, host, port), (r.Kind, r.Uri, r.Host, r.Port));
    }

    [Fact]
    public void UserAtHostColonPortIsReadWhole()
    {
        var r = R("beagle@10.0.0.7:2222");
        Assert.Equal("workspace://beagle@10.0.0.7:2222", r.Uri);
        Assert.Equal("beagle", r.User);
        Assert.False(r.UserIsDefault);
        Assert.Equal(2222, r.Port);
        Assert.False(r.PortIsDefault);
    }

    [Fact]
    public void AnAliasGoesThroughItsHostBlock_WithTheBlocksUserAndPort()
    {
        var r = R("build4");
        Assert.Equal("workspace://build4", r.Uri);
        Assert.Equal("10.0.0.4", r.Host);
        Assert.Equal("ci", r.User);
        Assert.False(r.UserIsDefault);
        Assert.Equal(2204, r.Port);
        Assert.Equal("build4", r.Alias);
        Assert.Equal("alias", r.Match);
    }

    [Fact]
    public void AnAliasIsMatchedWithoutRegardToCase() => Assert.Equal("build4", R("BUILD4").Alias);

    [Fact]
    public void TheAddressABlockPointsAtFindsTheBlock()
    {
        var r = R("192.168.1.20");
        Assert.Equal("nas", r.Alias);
        Assert.Equal("hostname", r.Match);
        Assert.Equal("workspace://nas", r.Uri);
        Assert.True(r.UserIsDefault);
        Assert.Equal("andy", r.User);
    }

    [Fact]
    public void AnAddressWithAPortTheBlockDoesNotUse_IsALiteralHost()
    {
        var r = R("10.0.0.4:22");
        Assert.Null(r.Alias);
        Assert.Equal("workspace://andy@10.0.0.4:22", r.Uri);
        // No port typed is port 22, as ssh would use: not the block's 2204.
        Assert.Null(R("10.0.0.4").Alias);
        Assert.Equal("build4", R("10.0.0.4:2204").Alias);
    }

    [Fact]
    public void AnAddressSeveralBlocksPointAt_OnTheSamePort_PicksNone()
    {
        IReadOnlyList<(string, SshHostConfig)> twins =
        [
            ("as-root", new SshHostConfig { HostName = "10.0.0.8", User = "root" }),
            ("as-ci", new SshHostConfig { HostName = "10.0.0.8", User = "ci" }),
        ];
        var r = HostInputResolver.Resolve("10.0.0.8", twins, "andy");
        Assert.Null(r.Alias);
        Assert.Equal("workspace://andy@10.0.0.8", r.Uri);
    }

    [Fact]
    public void AUserTypedBeforeAnAliasOverridesTheBlocksUser()
    {
        var r = R("root@build4");
        Assert.Equal("workspace://root@build4", r.Uri);
        Assert.Equal("root", r.User);
    }

    [Theory]
    [InlineData("ssh://beagle@10.0.0.7:2222", "workspace://beagle@10.0.0.7:2222")]
    [InlineData("workspace://beagle@10.0.0.7", "workspace://beagle@10.0.0.7")]
    [InlineData("ssh beagle@10.0.0.7", "workspace://beagle@10.0.0.7")]
    [InlineData("ssh -p 2222 beagle@10.0.0.7", "workspace://beagle@10.0.0.7:2222")]
    [InlineData("ssh -l beagle 10.0.0.7", "workspace://beagle@10.0.0.7")]
    [InlineData("  10.0.0.7  ", "workspace://andy@10.0.0.7")]
    public void URIsAndPastedSshCommandsAreRead(string typed, string uri) => Assert.Equal(uri, R(typed).Uri);

    [Fact]
    public void IPv6IsBracketedInTheUri()
    {
        Assert.Equal("workspace://andy@[fe80::1]", R("fe80::1").Uri);
        var r = R("me@[fe80::1]:2200");
        Assert.Equal("workspace://me@[fe80::1]:2200", r.Uri);
        Assert.Equal("fe80::1", r.Host);
    }

    [Fact]
    public void WslAndRemotingUrisPassThrough()
    {
        var wsl = R("wsl://Ubuntu-24.04");
        Assert.Equal("wsl", wsl.Kind);
        Assert.Equal("wsl://Ubuntu-24.04", wsl.Uri);
        Assert.Equal("uri", wsl.Match);
        Assert.Equal("psremote", R("psremote://srv01").Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://host")]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    [InlineData("@host")]
    [InlineData("two words")]
    [InlineData("ssh -i key host")]
    [InlineData("ssh host uptime")]
    [InlineData("ssh -p 22 host:2222")]
    [InlineData("ho$t")]
    [InlineData("[fe80::1")]
    [InlineData("bad user@host")]
    public void WhatCannotBeConnectedToSaysWhy(string typed)
    {
        var r = R(typed);
        Assert.NotNull(r.Error);
        Assert.Null(r.Uri);
    }

    [Fact]
    public void ABlockWithNoHostNameReachesItsAlias()
    {
        var r = R("bare");
        Assert.Equal("bare", r.Host);
        Assert.Equal("workspace://bare", r.Uri);
    }

    [Fact]
    public void TheUriItGivesParsesToTheSameHostAndUser()
    {
        // What the box shows is what is connected to: the URI goes through the transport's own parse.
        var r = HostInputResolver.Resolve("beagle@10.0.0.7:2222", [], "andy");
        var config = Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse(r.Uri, sshConfigPath: Path.Combine(Path.GetFullPath("/nonexistent"), "no-such-ssh-config-" + Guid.NewGuid())));
        Assert.Equal("10.0.0.7", config.Hostname);
        Assert.Equal("beagle", config.Username);
        Assert.Equal(2222, config.Port);
    }
}
