using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A workspace typed by hand at an address (<c>workspace://dev@192.0.2.7</c>) is labelled by the
/// <c>~/.ssh/config</c> alias whose <c>HostName</c> is that address — the name the user knows the
/// machine by — and only labelled: its connection key, URI and destination stay on the address.
/// </summary>
public class AddressKnownAsTests
{
    private static T WithConfig<T>(string config, Func<string, T> body)
    {
        var dir = Directory.CreateTempSubdirectory("beagle-known-as-").FullName;
        try
        {
            var cfg = Path.Combine(dir, "config");
            File.WriteAllText(cfg, config);
            return body(cfg);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AnAddressWithAnAliasIsLabelledByTheAlias_AndKeyedByTheAddress()
    {
        var ws = WithConfig("Host buildbox\n  HostName 192.0.2.7\n  User dev\n",
            cfg => Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://dev@192.0.2.7", cfg)));

        Assert.Equal("buildbox", ws.KnownAs);
        Assert.Equal("buildbox", ws.HostLabel);
        Assert.Equal("dev@192.0.2.7:22", ws.ConnectionKey);
        Assert.Equal("workspace://dev@192.0.2.7", ws.Uri);
        Assert.Null(ws.HostAlias);
        Assert.Equal("192.0.2.7", ws.Hostname);
        // With no name reported by the host's daemon, the computer is the alias, never the address.
        Assert.Equal("buildbox", ws.ComputerNameFor(null));
    }

    [Fact]
    public void AnAddressNoAliasNamesKeepsTheAddress()
    {
        var ws = WithConfig("Host otherbox\n  HostName 192.0.2.8\n",
            cfg => Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://dev@192.0.2.7", cfg)));
        Assert.Null(ws.KnownAs);
        Assert.Equal("192.0.2.7", ws.HostLabel);
    }

    [Fact]
    public void AnAliasForAnotherUserOrPortIsADifferentLogin()
    {
        WithConfig("Host rootbox\n  HostName 192.0.2.7\n  User root\nHost sshbox\n  HostName 192.0.2.7\n  Port 2222\n", cfg =>
        {
            Assert.Null(Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://dev@192.0.2.7:22", cfg)).KnownAs);
            Assert.Equal("sshbox", Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://dev@192.0.2.7:2222", cfg)).KnownAs);
            return 0;
        });
    }

    [Fact]
    public void AWildcardOrDottedAliasIsNotAName()
    {
        var ws = WithConfig("Host *.lan\n  HostName 192.0.2.7\nHost box.example.com\n  HostName 192.0.2.7\n",
            cfg => Assert.IsType<WorkspaceTransportConfig>(TransportConfig.Parse("workspace://dev@192.0.2.7", cfg)));
        Assert.Null(ws.KnownAs);
    }
}
