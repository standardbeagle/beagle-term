using System.Net;
using System.Net.Sockets;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>Which computer a localhost port is on: the terminal's, and never this one in the place of one that is not known.</summary>
public sealed class HostPortsTests
{
    private readonly SessionTransportRegistry _registry = new();
    private readonly HostPorts _ports;

    public HostPortsTests()
    {
        var local = new FakeBridgeManager();
        _ports = new HostPorts(new SessionManagerBridgeResolver(local,
            new TransportResolver(new BridgeManagerSet(new FakeBridgeManager(), new FakeBridgeManager(), local)), _registry), _registry, new WorkspaceConnectionManager());
    }

    private HostPort? FindOn(string uri)
    {
        _registry.Register("sm-1", TransportConfig.Parse(uri)!);
        return _ports.Find("sm-1", 5173);
    }

    /// <summary>
    /// A server on <paramref name="address"/>. 127.0.0.1 is asked first, so for a server on ::1 its port is held there, with
    /// nothing listening: another program with the same number would answer in the server's place.
    /// </summary>
    private static (TcpListener Listener, Socket? Held) ListenOn(IPAddress address)
    {
        for (var tries = 0; ; tries++)
        {
            var listener = new TcpListener(address, 0);
            listener.Start();
            if (address.Equals(IPAddress.Loopback)) return (listener, null);
            var held = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                held.Bind(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port));
                return (listener, held);
            }
            catch (SocketException) when (tries < 20)
            {
                held.Dispose();
                listener.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task NoId_IsThisComputer_WhicheverLoopbackTheServerListensOn(string address)
    {
        var (server, held) = ListenOn(IPAddress.Parse(address));
        using var listener = server;
        using var _ = held;
        var found = _ports.Find(null, ((IPEndPoint)listener.LocalEndpoint).Port)!;
        Assert.Null(found.Host);
        using var hang = TestTimeouts.HangToken();
        await using var stream = await found.OpenAsync(hang.Token);
        using var accepted = await listener.AcceptTcpClientAsync(hang.Token);
        await accepted.GetStream().WriteAsync("x"u8.ToArray(), hang.Token);
        Assert.Equal('x', stream.ReadByte());
    }

    [Theory]
    [InlineData("sm-of-another-start")]
    [InlineData("host:me@box:22")]
    public void AnIdThatIsNotKnown_IsNotThisComputer(string id) => Assert.Null(_ports.Find(id, 5173));

    [Theory]
    [InlineData("psremote://ops@srv01?transport=wsman")]
    [InlineData("ssh://me@box")]
    [InlineData("docker://web")]
    public void AComputerWhosePortsCannotBeReached_IsNotThisComputer(string uri) => Assert.Null(FindOn(uri));

    [Fact]
    public void Wsl_SharesTheLocalhostOfThisComputer() => Assert.Null(FindOn("wsl://Ubuntu")!.Host);

    [Fact]
    public async Task AnotherComputer_IsReachedByItsOwnConnection_OrNotAtAll()
    {
        // Something listens here on the same number: it must not be what answers.
        using var here = new TcpListener(IPAddress.Loopback, 0);
        here.Start();
        const string Uri = "workspace://nobody@host-ports-test.invalid";
        _registry.Register("sm-2", TransportConfig.Parse(Uri)!);
        var found = _ports.Find("sm-2", ((IPEndPoint)here.LocalEndpoint).Port)!;
        Assert.Equal(TransportConfig.Parse(Uri)!.ConnectionKey, found.Host);
        await Assert.ThrowsAsync<IOException>(async () => await found.OpenAsync(CancellationToken.None));
        Assert.False(here.Pending());
    }
}
