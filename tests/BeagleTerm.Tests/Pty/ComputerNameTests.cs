using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The one rule for what a computer is called (<see cref="ComputerName"/>,
/// <see cref="TransportConfig.ComputerNameFor"/>): the name the host reports for itself, else the
/// alias it was reached by, else the address — so the same machine is never <c>100.64.0.12</c> in
/// one place and <c>basehub</c> in another.
/// </summary>
public sealed class ComputerNameTests
{
    [Fact]
    public void Current_IsANameNotAnAddress()
    {
        var name = ComputerName.Current;
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.False(ComputerName.IsAddress(name));
        Assert.DoesNotContain('.', name);
    }

    [Theory]
    [InlineData("basehub", "basehub")]
    [InlineData("  buildhost3.tailnet.ts.net ", "buildhost3")]
    [InlineData("BASEBOX", "BASEBOX")]
    [InlineData("100.64.0.12", "100.64.0.12")]
    [InlineData("fe80::1", "fe80::1")]
    [InlineData("localhost", null)]
    [InlineData("localhost.localdomain", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    [InlineData("bad name", null)]
    [InlineData("a/b", null)]
    public void Normalize_KeepsTheNameAPersonReads(string? reported, string? expected)
        => Assert.Equal(expected, ComputerName.Normalize(reported));

    [Theory]
    [InlineData("100.64.0.12", true)]
    [InlineData("[::1]", true)]
    [InlineData("fe80::1", true)]
    [InlineData("1234", false)]
    [InlineData("buildhost3", false)]
    [InlineData(null, false)]
    public void IsAddress_IsAnIpLiteral(string? host, bool expected) => Assert.Equal(expected, ComputerName.IsAddress(host));

    // --- TransportConfig.ComputerNameFor: one decision per kind ----------------------------------

    [Fact]
    public void Ssh_NamesTheComputerByWhatItsDaemonReported_NotTheAddress()
    {
        var hub = new WorkspaceTransportConfig { Hostname = "100.64.0.12", Username = "beagle", Port = 22 };
        Assert.Equal("basehub", hub.ComputerNameFor("basehub"));
        Assert.Equal("basehub", hub.ComputerNameFor("basehub.tailnet.ts.net"));
    }

    [Fact]
    public void Ssh_WithNoReportedName_FallsBackToTheAlias_ThenTheAddress()
    {
        var aliased = new WorkspaceTransportConfig { Hostname = "100.64.0.20", HostAlias = "buildhost3", Username = "b", Port = 22 };
        var bare = new WorkspaceTransportConfig { Hostname = "100.64.0.20", Username = "b", Port = 22 };
        Assert.Equal("buildhost3", aliased.ComputerNameFor(null));
        Assert.Equal("buildhost3", aliased.ComputerNameFor("localhost"));
        Assert.Equal("100.64.0.20", bare.ComputerNameFor(null));
        // A daemon that "reports" an address names nothing better than the alias.
        Assert.Equal("buildhost3", aliased.ComputerNameFor("10.0.0.4"));
    }

    [Fact]
    public void Local_IsThisComputer_WhateverTheDaemonSays()
        => Assert.Equal(ComputerName.Current, new LocalTransportConfig().ComputerNameFor("something-else"));

    [Fact]
    public void Wsl_IsNamedAfterTheComputerItRunsOn()
    {
        Assert.Equal($"{ComputerName.Current} (WSL Ubuntu-24.04)", new WslTransportConfig { Distro = "Ubuntu-24.04" }.ComputerNameFor("whatever-wsl-conf-says"));
        Assert.Equal($"{ComputerName.Current} (WSL)", new WslTransportConfig().ComputerNameFor(null));
    }

    [Fact]
    public void PsRemote_IsTheRemoteHost_NotTheLocalDaemonThatHoldsIt()
    {
        var config = Assert.IsType<PsRemoteTransportConfig>(TransportConfig.Parse("psremote://admin@winsrv01"));
        Assert.Equal("winsrv01", config.ComputerNameFor(ComputerName.Current));
    }

    [Fact]
    public void Docker_IsTheContainer()
        => Assert.Equal("web", new DockerTransportConfig { Container = "web" }.ComputerNameFor("3f2a9c1b0d4e"));

    // --- What the daemon said -------------------------------------------------------------------

    [Theory]
    [InlineData("""{ "hostName": "basehub", "env": { "hostname": "OLD" } }""", "basehub")]
    [InlineData("""{ "env": { "hostname": "BASEHUB" } }""", "BASEHUB")]
    [InlineData("""{ "sessionManagerId": "sm-1" }""", null)]
    [InlineData("""{ "hostName": 7 }""", null)]
    [InlineData("""null""", null)]
    public void ReportedHostName_ReadsHostName_ElseAnOlderDaemonsEnv(string json, string? expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, SmConnectHandler.ReportedHostName(doc.RootElement));
    }
}
