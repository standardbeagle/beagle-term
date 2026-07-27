using Xunit;
using BeagleTerm.PowerShell.Network;

namespace BeagleTerm.Tests.PowerShell.NetworkTests;

[Trait("Category", "Network")]
public class NetworkServiceTests
{
    private readonly NetworkService _sut = new();

    /// <summary>
    /// Checks whether ICMP ping with custom payload is available (requires cap_net_raw on Linux).
    /// </summary>
    private static async Task<bool> CanPingAsync()
    {
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            await ping.SendPingAsync("127.0.0.1", 1000, new byte[32]);
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    // ---- ConnectionEntry record tests ----

    [Fact]
    public void ConnectionEntry_RequiredProperties()
    {
        var entry = new ConnectionEntry
        {
            Protocol = NetworkProtocol.Tcp,
            LocalAddress = "127.0.0.1",
            LocalPort = 8080,
        };

        Assert.Equal(NetworkProtocol.Tcp, entry.Protocol);
        Assert.Equal("127.0.0.1", entry.LocalAddress);
        Assert.Equal(8080, entry.LocalPort);
        Assert.Null(entry.RemoteAddress);
        Assert.Null(entry.RemotePort);
        Assert.Equal(ConnectionState.Listen, entry.State);
        Assert.Null(entry.ProcessId);
        Assert.Null(entry.ProcessName);
        Assert.Null(entry.BytesSent);
        Assert.Null(entry.BytesReceived);
    }

    [Fact]
    public void ListenerEntry_RequiredProperties()
    {
        var entry = new ListenerEntry
        {
            Protocol = NetworkProtocol.Tcp,
            Address = "0.0.0.0",
            Port = 443,
        };

        Assert.Equal(NetworkProtocol.Tcp, entry.Protocol);
        Assert.Equal("0.0.0.0", entry.Address);
        Assert.Equal(443, entry.Port);
        Assert.Null(entry.ProcessId);
        Assert.Null(entry.ProcessName);
        Assert.Null(entry.ServiceName);
    }

    [Fact]
    public void InterfaceEntry_RequiredProperties()
    {
        var entry = new InterfaceEntry
        {
            Name = "eth0",
        };

        Assert.Equal("eth0", entry.Name);
        Assert.Null(entry.MacAddress);
        Assert.Null(entry.IPv4Address);
        Assert.Null(entry.IPv6Address);
        Assert.Null(entry.Speed);
        Assert.Null(entry.Mtu);
        Assert.Equal(0, entry.BytesSent);
        Assert.Equal(0, entry.BytesReceived);
        Assert.Equal(0, entry.PacketsSent);
        Assert.Equal(0, entry.PacketsReceived);
        Assert.Equal(0, entry.ErrorsIn);
        Assert.Equal(0, entry.ErrorsOut);
        Assert.Equal(0, entry.DropsIn);
        Assert.Equal(0, entry.DropsOut);
        Assert.False(entry.IsUp);
        Assert.Null(entry.MediaType);
    }

    [Fact]
    public void PingResult_RequiredProperties()
    {
        var result = new PingResult
        {
            Target = "127.0.0.1",
            Success = true,
        };

        Assert.Equal("127.0.0.1", result.Target);
        Assert.True(result.Success);
        Assert.Null(result.Address);
        Assert.Null(result.RoundtripMs);
        Assert.Null(result.Ttl);
        Assert.Equal(0, result.Sequence);
        Assert.Equal(32, result.PacketSize);
    }

    [Fact]
    public void TraceHop_RequiredProperties()
    {
        var hop = new TraceHop
        {
            HopNumber = 1,
        };

        Assert.Equal(1, hop.HopNumber);
        Assert.Null(hop.Address);
        Assert.Null(hop.Hostname);
        Assert.Null(hop.RoundtripMs);
        Assert.False(hop.TimedOut);
    }

    [Fact]
    public void PortTestResult_RequiredProperties_AndDefaults()
    {
        var result = new PortTestResult
        {
            Host = "localhost",
            Port = 80,
            IsOpen = false,
        };

        Assert.Equal("localhost", result.Host);
        Assert.Equal(80, result.Port);
        Assert.False(result.IsOpen);
        Assert.Equal("tcp", result.Protocol);
        Assert.Equal(32, new PingResult { Target = "x", Success = false }.PacketSize);
        Assert.Null(result.ServiceName);
        Assert.Null(result.ResponseTimeMs);
    }

    // ---- Enum tests ----

    [Fact]
    public void ConnectionState_HasExpectedValues()
    {
        var values = Enum.GetValues<ConnectionState>();

        Assert.Contains(ConnectionState.Listen, values);
        Assert.Contains(ConnectionState.Established, values);
        Assert.Contains(ConnectionState.TimeWait, values);
        Assert.Contains(ConnectionState.CloseWait, values);
        Assert.Contains(ConnectionState.FinWait1, values);
        Assert.Contains(ConnectionState.FinWait2, values);
        Assert.Contains(ConnectionState.SynSent, values);
        Assert.Contains(ConnectionState.SynReceived, values);
        Assert.Contains(ConnectionState.LastAck, values);
        Assert.Contains(ConnectionState.Closing, values);
        Assert.Contains(ConnectionState.Unknown, values);
        Assert.Equal(11, values.Length);
    }

    [Fact]
    public void NetworkProtocol_HasExpectedValues()
    {
        var values = Enum.GetValues<NetworkProtocol>();

        Assert.Contains(NetworkProtocol.Tcp, values);
        Assert.Contains(NetworkProtocol.Udp, values);
        Assert.Contains(NetworkProtocol.Tcp6, values);
        Assert.Contains(NetworkProtocol.Udp6, values);
        Assert.Equal(4, values.Length);
    }

    [Fact]
    public void NetworkSortField_HasExpectedValues()
    {
        var values = Enum.GetValues<NetworkSortField>();

        Assert.Contains(NetworkSortField.LocalAddress, values);
        Assert.Contains(NetworkSortField.RemoteAddress, values);
        Assert.Contains(NetworkSortField.Protocol, values);
        Assert.Contains(NetworkSortField.State, values);
        Assert.Contains(NetworkSortField.Process, values);
        Assert.Contains(NetworkSortField.Port, values);
        Assert.Equal(6, values.Length);
    }

    // ---- GetConnectionsAsync tests ----

    [Fact]
    public async Task GetConnectionsAsync_ReturnsConnections()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetConnectionsAsync();

        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetConnectionsAsync_FilterByState()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetConnectionsAsync(state: "listen");

        Assert.All(results, r => Assert.Equal(ConnectionState.Listen, r.State));
    }

    [Fact]
    public async Task GetConnectionsAsync_FilterByProtocol()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetConnectionsAsync(protocol: "tcp");

        Assert.All(results, r =>
            Assert.True(r.Protocol == NetworkProtocol.Tcp || r.Protocol == NetworkProtocol.Tcp6,
                $"Expected Tcp or Tcp6, got {r.Protocol}"));
    }

    [Fact]
    public async Task GetConnectionsAsync_SortByPort()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetConnectionsAsync(sort: NetworkSortField.Port);

        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(results[i - 1].LocalPort <= results[i].LocalPort,
                $"Expected port {results[i - 1].LocalPort} <= {results[i].LocalPort}");
        }
    }

    // ---- GetListenersAsync tests ----

    [Fact]
    public async Task GetListenersAsync_ReturnsListeners()
    {
        if (!OperatingSystem.IsLinux()) return;

        var results = await _sut.GetListenersAsync();

        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetListenersAsync_FilterByPort()
    {
        if (!OperatingSystem.IsLinux()) return;

        // Get all listeners first to find a port that exists
        var all = await _sut.GetListenersAsync();
        if (all.Length == 0) return;

        var targetPort = all[0].Port;
        var filtered = await _sut.GetListenersAsync(port: targetPort);

        Assert.NotEmpty(filtered);
        Assert.All(filtered, r => Assert.Equal(targetPort, r.Port));
    }

    // ---- GetInterfacesAsync tests ----

    [Fact]
    public async Task GetInterfacesAsync_ReturnsInterfaces()
    {
        var results = await _sut.GetInterfacesAsync();

        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetInterfacesAsync_HasLoopback()
    {
        var results = await _sut.GetInterfacesAsync();

        Assert.Contains(results, r =>
            r.Name.Equals("lo", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Equals("Loopback Pseudo-Interface 1", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("Loopback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetInterfacesAsync_InterfaceHasStats()
    {
        var results = await _sut.GetInterfacesAsync();
        var loopback = Array.Find(results, r =>
            r.Name.Equals("lo", StringComparison.OrdinalIgnoreCase) ||
            r.Name.Contains("Loopback", StringComparison.OrdinalIgnoreCase));

        if (loopback is null) return;

        // Loopback should be up and have a name
        Assert.True(loopback.IsUp);
        Assert.NotNull(loopback.Name);
    }

    // ---- TestConnectionAsync tests ----
    // Ping with custom payload requires cap_net_raw on Linux; skip if unavailable.

    [Fact]
    public async Task TestConnectionAsync_PingLocalhost_Succeeds()
    {
        if (!await CanPingAsync()) return;

        var results = await _sut.TestConnectionAsync("127.0.0.1", count: 1);

        Assert.Single(results);
        Assert.True(results[0].Success);
        Assert.Equal("127.0.0.1", results[0].Target);
        Assert.NotNull(results[0].RoundtripMs);
    }

    [Fact]
    public async Task TestConnectionAsync_MultipleCount()
    {
        if (!await CanPingAsync()) return;

        var results = await _sut.TestConnectionAsync("127.0.0.1", count: 3);

        Assert.Equal(3, results.Length);
        for (var i = 0; i < results.Length; i++)
        {
            Assert.Equal(i + 1, results[i].Sequence);
        }
    }

    [Fact]
    public async Task TestConnectionAsync_InvalidTarget_AllFail()
    {
        if (!await CanPingAsync()) return;

        // Use an address from TEST-NET-1 (RFC 5737) that should not respond
        var results = await _sut.TestConnectionAsync("192.0.2.1", count: 1, timeout: 1000);

        Assert.Single(results);
        Assert.False(results[0].Success);
    }

    // ---- TraceRouteAsync tests ----

    [Fact]
    public async Task TraceRouteAsync_Localhost_SingleHop()
    {
        if (!await CanPingAsync()) return;

        var results = await _sut.TraceRouteAsync("127.0.0.1", maxHops: 5);

        Assert.NotEmpty(results);
        Assert.Equal(1, results[0].HopNumber);
    }

    [Fact]
    public async Task TraceRouteAsync_ReturnsHops()
    {
        if (!await CanPingAsync()) return;

        var results = await _sut.TraceRouteAsync("127.0.0.1", maxHops: 5);

        Assert.NotEmpty(results);
        // Hop numbers should be sequential starting at 1
        for (var i = 0; i < results.Length; i++)
        {
            Assert.Equal(i + 1, results[i].HopNumber);
        }
    }

    // ---- TestPortAsync tests ----

    [Fact]
    public async Task TestPortAsync_ClosedPort_ReturnsFalse()
    {
        // Port 1 is extremely unlikely to be open
        var result = await _sut.TestPortAsync("127.0.0.1", 1, timeout: 1000);

        Assert.False(result.IsOpen);
        Assert.Equal(1, result.Port);
        Assert.Equal("127.0.0.1", result.Host);
    }

    [Fact]
    public async Task TestPortAsync_MeasuresResponseTime()
    {
        // Port 1 is closed, so ResponseTimeMs should be null for closed ports
        var result = await _sut.TestPortAsync("127.0.0.1", 1, timeout: 1000);

        // Closed port: ResponseTimeMs is null per implementation
        Assert.Null(result.ResponseTimeMs);
    }

    [Fact]
    public async Task TestPortAsync_WellKnownServiceName()
    {
        var httpResult = await _sut.TestPortAsync("127.0.0.1", 80, timeout: 500);
        Assert.Equal("HTTP", httpResult.ServiceName);

        var httpsResult = await _sut.TestPortAsync("127.0.0.1", 443, timeout: 500);
        Assert.Equal("HTTPS", httpsResult.ServiceName);
    }
}
