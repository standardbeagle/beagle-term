using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The one rule for what a computer is called (<see cref="ComputerName"/>,
/// <see cref="TransportConfig.ComputerNameFor"/>): the name the host reports for itself, else the
/// alias it was reached by, else the address — so the same machine is never <c>100.69.135.95</c> in
/// one place and <c>beagle-inspiron</c> in another.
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
    [InlineData("beagle-inspiron", "beagle-inspiron")]
    [InlineData("  build3.tailnet.ts.net ", "build3")]
    [InlineData("BEAGLE-AB", "BEAGLE-AB")]
    [InlineData("100.69.135.95", "100.69.135.95")]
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
    [InlineData("100.69.135.95", true)]
    [InlineData("[::1]", true)]
    [InlineData("fe80::1", true)]
    [InlineData("1234", false)]
    [InlineData("build3", false)]
    [InlineData(null, false)]
    public void IsAddress_IsAnIpLiteral(string? host, bool expected) => Assert.Equal(expected, ComputerName.IsAddress(host));

    // --- TransportConfig.ComputerNameFor: one decision per kind ----------------------------------

    [Fact]
    public void Ssh_NamesTheComputerByWhatItsDaemonReported_NotTheAddress()
    {
        var hub = new WorkspaceTransportConfig { Hostname = "100.69.135.95", Username = "beagle", Port = 22 };
        Assert.Equal("beagle-inspiron", hub.ComputerNameFor("beagle-inspiron"));
        Assert.Equal("beagle-inspiron", hub.ComputerNameFor("beagle-inspiron.tailnet.ts.net"));
    }

    [Fact]
    public void Ssh_WithNoReportedName_FallsBackToTheAlias_ThenTheAddress()
    {
        var aliased = new WorkspaceTransportConfig { Hostname = "100.87.26.14", HostAlias = "build3", Username = "b", Port = 22 };
        var bare = new WorkspaceTransportConfig { Hostname = "100.87.26.14", Username = "b", Port = 22 };
        Assert.Equal("build3", aliased.ComputerNameFor(null));
        Assert.Equal("build3", aliased.ComputerNameFor("localhost"));
        Assert.Equal("100.87.26.14", bare.ComputerNameFor(null));
        // A daemon that "reports" an address names nothing better than the alias.
        Assert.Equal("build3", aliased.ComputerNameFor("10.0.0.4"));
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
    [InlineData("""{ "hostName": "beagle-inspiron", "env": { "hostname": "OLD" } }""", "beagle-inspiron")]
    [InlineData("""{ "env": { "hostname": "BEAGLE-INSPIRON" } }""", "BEAGLE-INSPIRON")]
    [InlineData("""{ "sessionManagerId": "sm-1" }""", null)]
    [InlineData("""{ "hostName": 7 }""", null)]
    [InlineData("""null""", null)]
    public void ReportedHostName_ReadsHostName_ElseAnOlderDaemonsEnv(string json, string? expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, SmConnectHandler.ReportedHostName(doc.RootElement));
    }
}
