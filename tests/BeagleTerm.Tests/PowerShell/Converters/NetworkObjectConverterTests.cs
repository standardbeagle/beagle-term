using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class NetworkObjectConverterTests
{
    private readonly NetworkObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleConnectionEntry_ReturnsConnectionEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleConnectionEntry", new
        {
            Protocol = "TCP",
            LocalAddress = "192.168.1.100",
            LocalPort = "443",
            RemoteAddress = "10.0.0.1",
            RemotePort = "54321",
            State = "ESTABLISHED",
            ProcessName = "chrome"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ConnectionEntry, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleListenerEntry_ReturnsListenerEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleListenerEntry", new
        {
            Protocol = "TCP",
            Address = "0.0.0.0",
            Port = "8080",
            ProcessName = "node",
            ServiceName = "http"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ListenerEntry, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleInterfaceEntry_ReturnsInterfaceEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleInterfaceEntry", new
        {
            Name = "eth0",
            IPv4Address = "192.168.1.100",
            MacAddress = "00:11:22:33:44:55",
            Speed = "1 Gbps",
            BytesSent = "1024000",
            BytesReceived = "2048000",
            IsUp = "True"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.InterfaceEntry, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeaglePingResult_ReturnsPingResultKind_AndWidget()
    {
        var psObject = CreatePsObject("BeaglePingResult", new
        {
            Sequence = "1",
            Target = "8.8.8.8",
            RoundtripMs = "15.2",
            Ttl = "64",
            Success = "True"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.PingResult, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleTraceHop_ReturnsTraceHopKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleTraceHop", new
        {
            HopNumber = "3",
            Address = "10.0.0.1",
            Hostname = "router.local",
            RoundtripMs = "5.5"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.TraceHop, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeaglePortTestResult_ReturnsPortTestResultKind_AndWidget()
    {
        var psObject = CreatePsObject("BeaglePortTestResult", new
        {
            Host = "example.com",
            Port = "443",
            IsOpen = "True",
            Protocol = "TCP",
            ServiceName = "https",
            ResponseTimeMs = "25.3"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.PortTestResult, result.Kind);
        Assert.Equal("networkGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_UnknownTypeName_ReturnsNull()
    {
        var psObject = CreatePsObject("SomeOtherType", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Display Names ----

    [Fact]
    public void TryConvert_ConnectionEntry_DisplayName_Format()
    {
        var psObject = CreatePsObject("BeagleConnectionEntry", new
        {
            Protocol = "TCP",
            LocalAddress = "192.168.1.1",
            LocalPort = "80",
            RemoteAddress = "10.0.0.1",
            RemotePort = "12345",
            State = "ESTABLISHED",
            ProcessName = "nginx"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("TCP", result.DisplayName);
        Assert.Contains("192.168.1.1:80", result.DisplayName);
        Assert.Contains("10.0.0.1:12345", result.DisplayName);
    }

    [Fact]
    public void TryConvert_ListenerEntry_DisplayName_WithProcess()
    {
        var psObject = CreatePsObject("BeagleListenerEntry", new
        {
            Protocol = "TCP",
            Address = "0.0.0.0",
            Port = "3000",
            ProcessName = "node",
            ServiceName = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("TCP", result.DisplayName);
        Assert.Contains("0.0.0.0:3000", result.DisplayName);
        Assert.Contains("node", result.DisplayName);
    }

    [Fact]
    public void TryConvert_InterfaceEntry_DisplayName_WithIPv4()
    {
        var psObject = CreatePsObject("BeagleInterfaceEntry", new
        {
            Name = "wlan0",
            IPv4Address = "192.168.1.50",
            MacAddress = "AA:BB:CC:DD:EE:FF",
            Speed = "100 Mbps",
            BytesSent = "0",
            BytesReceived = "0",
            IsUp = "True"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("wlan0", result.DisplayName);
        Assert.Contains("192.168.1.50", result.DisplayName);
    }

    [Fact]
    public void TryConvert_PingResult_DisplayName_WithTime()
    {
        var psObject = CreatePsObject("BeaglePingResult", new
        {
            Sequence = "5",
            Target = "google.com",
            RoundtripMs = "12.5",
            Ttl = "64",
            Success = "True"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("google.com", result.DisplayName);
        Assert.Contains("12.5ms", result.DisplayName);
    }

    [Fact]
    public void TryConvert_PingResult_DisplayName_Timeout()
    {
        var psObject = CreatePsObject("BeaglePingResult", new
        {
            Sequence = "3",
            Target = "unreachable.host",
            RoundtripMs = (string?)null,
            Ttl = "",
            Success = "False"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("unreachable.host", result.DisplayName);
        Assert.Contains("timeout", result.DisplayName);
    }

    [Fact]
    public void TryConvert_TraceHop_DisplayName_WithTime()
    {
        var psObject = CreatePsObject("BeagleTraceHop", new
        {
            HopNumber = "2",
            Address = "192.168.0.1",
            Hostname = "gateway",
            RoundtripMs = "2.3"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("hop 2", result.DisplayName);
        Assert.Contains("2.3ms", result.DisplayName);
    }

    [Fact]
    public void TryConvert_PortTestResult_DisplayName_OpenWithService()
    {
        var psObject = CreatePsObject("BeaglePortTestResult", new
        {
            Host = "server.local",
            Port = "22",
            IsOpen = "True",
            Protocol = "TCP",
            ServiceName = "ssh",
            ResponseTimeMs = "5.0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("server.local:22", result.DisplayName);
        Assert.Contains("OPEN", result.DisplayName);
        Assert.Contains("ssh", result.DisplayName);
    }

    [Fact]
    public void TryConvert_PortTestResult_DisplayName_Closed()
    {
        var psObject = CreatePsObject("BeaglePortTestResult", new
        {
            Host = "server.local",
            Port = "9999",
            IsOpen = "False",
            Protocol = "TCP",
            ServiceName = (string?)null,
            ResponseTimeMs = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("server.local:9999", result.DisplayName);
        Assert.Contains("CLOSED", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_ConnectionEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleConnectionEntry", new
        {
            Protocol = "TCP",
            LocalAddress = "",
            LocalPort = "",
            RemoteAddress = "",
            RemotePort = "",
            State = "",
            ProcessName = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Protocol");
        Assert.Contains(result.Columns, c => c.Name == "LocalAddress");
        Assert.Contains(result.Columns, c => c.Name == "LocalPort");
        Assert.Contains(result.Columns, c => c.Name == "RemoteAddress");
        Assert.Contains(result.Columns, c => c.Name == "RemotePort");
        Assert.Contains(result.Columns, c => c.Name == "State");
        Assert.Contains(result.Columns, c => c.Name == "ProcessName");
    }

    [Fact]
    public void TryConvert_InterfaceEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleInterfaceEntry", new
        {
            Name = "eth0",
            IPv4Address = "",
            MacAddress = "",
            Speed = "",
            BytesSent = "0",
            BytesReceived = "0",
            IsUp = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "IPv4Address");
        Assert.Contains(result.Columns, c => c.Name == "MacAddress");
        Assert.Contains(result.Columns, c => c.Name == "Speed");
        Assert.Contains(result.Columns, c => c.Name == "BytesSent");
        Assert.Contains(result.Columns, c => c.Name == "BytesReceived");
        Assert.Contains(result.Columns, c => c.Name == "IsUp");
    }

}
