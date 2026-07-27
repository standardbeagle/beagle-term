namespace BeagleTerm.PowerShell.Network;

/// <summary>
/// TCP/UDP connection state as reported by ss
/// </summary>
public enum ConnectionState
{
    Listen,
    Established,
    TimeWait,
    CloseWait,
    FinWait1,
    FinWait2,
    SynSent,
    SynReceived,
    LastAck,
    Closing,
    Unknown,
}

/// <summary>
/// Network protocol family
/// </summary>
public enum NetworkProtocol
{
    Tcp,
    Udp,
    Tcp6,
    Udp6,
}

/// <summary>
/// Field to sort connection listings by
/// </summary>
public enum NetworkSortField
{
    LocalAddress,
    RemoteAddress,
    Protocol,
    State,
    Process,
    Port,
}

/// <summary>
/// An active network connection with optional process and byte-counter metadata
/// </summary>
public record ConnectionEntry
{
    public required NetworkProtocol Protocol { get; init; }
    public required string LocalAddress { get; init; }
    public required int LocalPort { get; init; }
    public string? RemoteAddress { get; init; }
    public int? RemotePort { get; init; }
    public ConnectionState State { get; init; }
    public int? ProcessId { get; init; }
    public string? ProcessName { get; init; }
    public long? BytesSent { get; init; }
    public long? BytesReceived { get; init; }
}

/// <summary>
/// A listening socket bound to an address and port
/// </summary>
public record ListenerEntry
{
    public required NetworkProtocol Protocol { get; init; }
    public required string Address { get; init; }
    public required int Port { get; init; }
    public int? ProcessId { get; init; }
    public string? ProcessName { get; init; }
    public string? ServiceName { get; init; }
}

/// <summary>
/// A network interface with its addresses, link speed, and traffic counters
/// </summary>
public record InterfaceEntry
{
    public required string Name { get; init; }
    public string? MacAddress { get; init; }
    public string? IPv4Address { get; init; }
    public string? IPv6Address { get; init; }
    public long? Speed { get; init; }
    public int? Mtu { get; init; }
    public long BytesSent { get; init; }
    public long BytesReceived { get; init; }
    public long PacketsSent { get; init; }
    public long PacketsReceived { get; init; }
    public long ErrorsIn { get; init; }
    public long ErrorsOut { get; init; }
    public long DropsIn { get; init; }
    public long DropsOut { get; init; }
    public bool IsUp { get; init; }
    public string? MediaType { get; init; }
}

/// <summary>
/// Result of a single ICMP echo request
/// </summary>
public record PingResult
{
    public required string Target { get; init; }
    public string? Address { get; init; }
    public double? RoundtripMs { get; init; }
    public int? Ttl { get; init; }
    public required bool Success { get; init; }
    public int Sequence { get; init; }
    public int PacketSize { get; init; } = 32;
}

/// <summary>
/// A single hop in a traceroute
/// </summary>
public record TraceHop
{
    public required int HopNumber { get; init; }
    public string? Address { get; init; }
    public string? Hostname { get; init; }
    public double? RoundtripMs { get; init; }
    public bool TimedOut { get; init; }
}

/// <summary>
/// Result of a TCP port reachability test
/// </summary>
public record PortTestResult
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required bool IsOpen { get; init; }
    public string Protocol { get; init; } = "tcp";
    public string? ServiceName { get; init; }
    public double? ResponseTimeMs { get; init; }
}
