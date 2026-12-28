using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell.Network;

/// <summary>
/// Provides network connection listing, interface enumeration, ping, traceroute, and port testing.
/// All async methods accept CancellationToken and return error-safe results.
/// </summary>
public sealed class NetworkService
{
    /// <summary>
    /// Lists network connections with optional filtering by state, protocol, process, and port.
    /// </summary>
    public async Task<ConnectionEntry[]> GetConnectionsAsync(
        string? state = null,
        string? protocol = null,
        string? process = null,
        int? port = null,
        NetworkSortField sort = NetworkSortField.LocalAddress,
        bool descending = false,
        CancellationToken ct = default)
    {
        var (stdout, _, exitCode) = await ProcessRunner.RunAsync(
            "ss", "-tunap", ct).ConfigureAwait(false);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return [];

        var entries = ParseSsConnections(stdout);

        if (state is not null)
        {
            var targetState = ParseConnectionState(state);
            entries = entries.Where(e => e.State == targetState).ToList();
        }

        if (protocol is not null)
            entries = entries.Where(e =>
                e.Protocol.ToString().Equals(protocol, StringComparison.OrdinalIgnoreCase)).ToList();

        if (process is not null)
            entries = entries.Where(e =>
                e.ProcessName?.Contains(process, StringComparison.OrdinalIgnoreCase) ?? false).ToList();

        if (port.HasValue)
            entries = entries.Where(e =>
                e.LocalPort == port.Value || e.RemotePort == port.Value).ToList();

        return SortConnections(entries, sort, descending).ToArray();
    }

    /// <summary>
    /// Lists listening sockets with optional filtering by port, protocol, and process name.
    /// </summary>
    public async Task<ListenerEntry[]> GetListenersAsync(
        int? port = null,
        string? protocol = null,
        string? process = null,
        CancellationToken ct = default)
    {
        var listeners = await ListListenersAsync(ct).ConfigureAwait(false);

        if (port.HasValue)
            listeners = listeners.Where(e => e.Port == port.Value).ToList();

        if (protocol is not null)
            listeners = listeners.Where(e =>
                e.Protocol.ToString().Equals(protocol, StringComparison.OrdinalIgnoreCase)).ToList();

        if (process is not null)
            listeners = listeners.Where(e =>
                e.ProcessName?.Contains(process, StringComparison.OrdinalIgnoreCase) ?? false).ToList();

        return listeners.ToArray();
    }

    /// <summary>
    /// The listening TCP sockets with their processes: <see cref="GetListenersAsync"/> without the UDP half, which a
    /// caller that only forwards TCP would otherwise pay a second <c>ss</c> for.
    /// </summary>
    public async Task<ListenerEntry[]> GetTcpListenersAsync(CancellationToken ct = default) =>
        (await ListListenersAsync(ct, includeUdp: false).ConfigureAwait(false)).ToArray();

    /// <summary>
    /// The listening TCP sockets as the kernel's own tables list them (Linux), without process names; null where
    /// they cannot be read. One question to the kernel and no process started: what a poller reads to tell whether
    /// anything changed before it pays for <see cref="GetTcpListenersAsync"/>.
    /// </summary>
    public static IReadOnlyList<ListenerEntry>? ReadKernelTcpListeners() =>
        OperatingSystem.IsLinux() ? ProcNetListeners.ReadTcp() : null;

    /// <summary>
    /// Every listening socket: from <c>ss</c>, which also names the owning process; on Linux,
    /// from <c>/proc/net</c> when <c>ss</c> cannot run.
    ///
    /// <para>
    /// <c>ss</c> is iproute2, which minimal hosts and container images routinely lack. Without it
    /// <c>Process.Start</c> threw, the port watcher's snapshot caught that as "no listeners", and
    /// remote port detection never reported anything on such a host — silently. The kernel's own
    /// tables are always there; they cannot name the process, which is all the fallback loses.
    /// </para>
    /// </summary>
    private static async Task<List<ListenerEntry>> ListListenersAsync(CancellationToken ct, bool includeUdp = true)
    {
        var listeners = new List<ListenerEntry>();
        try
        {
            var tcpTask = ProcessRunner.RunAsync("ss", "-tlnp", ct);
            var udpTask = includeUdp ? ProcessRunner.RunAsync("ss", "-ulnp", ct) : Task.FromResult((Stdout: "", Stderr: "", ExitCode: 1));
            await Task.WhenAll(tcpTask, udpTask).ConfigureAwait(false);

            var (tcpOut, _, tcpExit) = tcpTask.Result;
            var (udpOut, _, udpExit) = udpTask.Result;
            if (tcpExit == 0 || !OperatingSystem.IsLinux())
            {
                if (tcpExit == 0 && !string.IsNullOrWhiteSpace(tcpOut))
                    listeners.AddRange(ParseSsListeners(tcpOut, isTcp: true));
                if (udpExit == 0 && !string.IsNullOrWhiteSpace(udpOut))
                    listeners.AddRange(ParseSsListeners(udpOut, isTcp: false));
                return listeners;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && OperatingSystem.IsLinux())
        {
            // ss is not installed (or would not start): read the kernel tables below.
        }

        listeners.AddRange(ProcNetListeners.Read()
            .Where(e => includeUdp || e.Protocol is NetworkProtocol.Tcp or NetworkProtocol.Tcp6)
            .Select(e => e with { ServiceName = GetWellKnownServiceName(e.Port) }));
        return listeners;
    }

    /// <summary>
    /// Enumerates all network interfaces with addresses, speed, and traffic statistics.
    /// </summary>
    public Task<InterfaceEntry[]> GetInterfacesAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            var entries = new List<InterfaceEntry>(interfaces.Length);

            foreach (var iface in interfaces)
            {
                ct.ThrowIfCancellationRequested();

                var props = iface.GetIPProperties();
                string? ipv4 = null;
                string? ipv6 = null;

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        ipv4 ??= addr.Address.ToString();
                    else if (addr.Address.AddressFamily == AddressFamily.InterNetworkV6)
                        ipv6 ??= addr.Address.ToString();
                }

                var mac = iface.GetPhysicalAddress();
                var macStr = mac.GetAddressBytes().Length > 0
                    ? string.Join(":", mac.GetAddressBytes().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))
                    : null;

                var (bytesSent, bytesReceived, packetsSent, packetsReceived,
                    errorsIn, errorsOut, dropsIn, dropsOut) = ReadInterfaceStats(iface);

                entries.Add(new InterfaceEntry
                {
                    Name = iface.Name,
                    MacAddress = macStr,
                    IPv4Address = ipv4,
                    IPv6Address = ipv6,
                    Speed = iface.Speed > 0 ? iface.Speed : null,
                    Mtu = TryGetMtu(props),
                    BytesSent = bytesSent,
                    BytesReceived = bytesReceived,
                    PacketsSent = packetsSent,
                    PacketsReceived = packetsReceived,
                    ErrorsIn = errorsIn,
                    ErrorsOut = errorsOut,
                    DropsIn = dropsIn,
                    DropsOut = dropsOut,
                    IsUp = iface.OperationalStatus == OperationalStatus.Up,
                    MediaType = iface.NetworkInterfaceType.ToString(),
                });
            }

            return entries.ToArray();
        }, ct);
    }

    private static int? TryGetMtu(IPInterfaceProperties props)
    {
        try { return props.GetIPv4Properties()?.Mtu; }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>
    /// Sends ICMP echo requests to a target and returns per-ping results.
    /// </summary>
    public async Task<PingResult[]> TestConnectionAsync(
        string target,
        int count = 4,
        int timeout = 5000,
        int packetSize = 32,
        CancellationToken ct = default)
    {
        var results = new List<PingResult>(count);
        var buffer = new byte[packetSize];

        using var pinger = new Ping();

        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var reply = await pinger.SendPingAsync(target, timeout, buffer).ConfigureAwait(false);

                results.Add(new PingResult
                {
                    Target = target,
                    Address = reply.Address?.ToString(),
                    RoundtripMs = reply.Status == IPStatus.Success ? reply.RoundtripTime : null,
                    Ttl = reply.Options?.Ttl,
                    Success = reply.Status == IPStatus.Success,
                    Sequence = i + 1,
                    PacketSize = packetSize,
                });
            }
            catch (PingException)
            {
                results.Add(new PingResult
                {
                    Target = target,
                    Success = false,
                    Sequence = i + 1,
                    PacketSize = packetSize,
                });
            }
        }

        return results.ToArray();
    }

    /// <summary>
    /// Performs a traceroute by sending ICMP echo requests with incrementing TTL values.
    /// </summary>
    public async Task<TraceHop[]> TraceRouteAsync(
        string target,
        int maxHops = 30,
        int timeout = 5000,
        CancellationToken ct = default)
    {
        var hops = new List<TraceHop>(maxHops);
        var hopAddresses = new List<IPAddress?>(maxHops);
        var buffer = new byte[32];

        using var pinger = new Ping();

        for (var ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();

            var options = new PingOptions(ttl, dontFragment: true);

            try
            {
                var reply = await pinger.SendPingAsync(target, timeout, buffer, options).ConfigureAwait(false);

                string? address = null;
                IPAddress? hopAddress = null;
                double? roundtrip = null;
                var timedOut = false;

                if (reply.Status == IPStatus.Success || reply.Status == IPStatus.TtlExpired)
                {
                    hopAddress = reply.Address;
                    address = reply.Address?.ToString();
                    roundtrip = reply.RoundtripTime;
                }
                else
                {
                    timedOut = true;
                }

                hops.Add(new TraceHop
                {
                    HopNumber = ttl,
                    Address = address,
                    RoundtripMs = roundtrip,
                    TimedOut = timedOut,
                });
                hopAddresses.Add(hopAddress);

                if (reply.Status == IPStatus.Success)
                    break;
            }
            catch (PingException)
            {
                hops.Add(new TraceHop
                {
                    HopNumber = ttl,
                    TimedOut = true,
                });
                hopAddresses.Add(null);
            }
        }

        // Names are resolved AFTER the trace, all at once, each bounded. They used to be looked up
        // inline with the synchronous Dns.GetHostEntry: a blocked thread-pool thread per hop, and
        // a router with no PTR record (most of them) cost the resolver's full timeout — seconds —
        // before the next probe was even sent, so a 15-hop trace spent most of its time in DNS.
        var names = await ResolveHopNamesAsync(hopAddresses, ReverseLookupTimeout,
            static address => Dns.GetHostEntryAsync(address), ct).ConfigureAwait(false);
        for (var i = 0; i < hops.Count; i++)
        {
            if (names[i] is { } name)
                hops[i] = hops[i] with { Hostname = name };
        }

        return hops.ToArray();
    }

    /// <summary>
    /// Tests whether a TCP port is reachable on a given host.
    /// </summary>
    public async Task<PortTestResult> TestPortAsync(
        string host,
        int port,
        string protocol = "tcp",
        int timeout = 5000,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var isOpen = false;

        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            isOpen = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout, not caller cancellation
        }
        catch (SocketException)
        {
            // Connection refused or unreachable
        }

        sw.Stop();

        return new PortTestResult
        {
            Host = host,
            Port = port,
            IsOpen = isOpen,
            Protocol = protocol,
            ServiceName = GetWellKnownServiceName(port),
            ResponseTimeMs = isOpen ? sw.Elapsed.TotalMilliseconds : null,
        };
    }


    internal static List<ConnectionEntry> ParseSsConnections(string output)
    {
        var entries = new List<ConnectionEntry>();
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            // Skip header line
            if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Netid", StringComparison.OrdinalIgnoreCase))
                continue;

            // ss -tunap output columns: Netid State Recv-Q Send-Q Local Address:Port Peer Address:Port Process
            // With -t/-u the Netid column may be present or absent depending on version.
            // When both -t and -u are used, Netid is present: tcp/udp
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
                continue;

            // Detect whether Netid column is present by checking if first token is a protocol name
            int offset;
            string netid;
            if (IsProtocolToken(parts[0]))
            {
                netid = parts[0];
                offset = 1;
            }
            else
            {
                // No Netid column; infer from address format later
                netid = "tcp";
                offset = 0;
            }

            if (parts.Length < offset + 5)
                continue;

            var stateStr = parts[offset];
            // Skip Recv-Q (offset+1) and Send-Q (offset+2)
            var localEndpoint = parts[offset + 3];
            var peerEndpoint = parts[offset + 4];

            var (localAddr, localPort) = ParseSsEndpoint(localEndpoint);
            var (remoteAddr, remotePort) = ParseSsEndpoint(peerEndpoint);

            if (localPort < 0)
                continue;

            var protocol = MapNetidToProtocol(netid, localAddr);
            var connectionState = MapSsState(stateStr);

            int? pid = null;
            string? processName = null;

            pid = ExtractPidFromUsers(line);
            if (pid.HasValue)
                processName = GetProcessName(pid.Value);

            entries.Add(new ConnectionEntry
            {
                Protocol = protocol,
                LocalAddress = localAddr,
                LocalPort = localPort,
                RemoteAddress = remoteAddr == "*" || remoteAddr == "0.0.0.0" || remoteAddr == "::" ? null : remoteAddr,
                RemotePort = remotePort <= 0 ? null : remotePort,
                State = connectionState,
                ProcessId = pid,
                ProcessName = processName,
            });
        }

        return entries;
    }

    internal static List<ListenerEntry> ParseSsListeners(string output, bool isTcp)
    {
        var entries = new List<ListenerEntry>();
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Netid", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
                continue;

            // With single-protocol flags (-t or -u), Netid column is typically absent
            int offset;
            string netid;
            if (IsProtocolToken(parts[0]))
            {
                netid = parts[0];
                offset = 1;
            }
            else
            {
                netid = isTcp ? "tcp" : "udp";
                offset = 0;
            }

            if (parts.Length < offset + 4)
                continue;

            // Skip State (offset), Recv-Q (offset+1), Send-Q (offset+2)
            var localEndpoint = parts[offset + 3];

            var (addr, port) = ParseSsEndpoint(localEndpoint);
            if (port < 0)
                continue;

            var protocol = MapNetidToProtocol(netid, addr);

            int? pid = null;
            string? processName = null;

            pid = ExtractPidFromUsers(line);
            if (pid.HasValue)
                processName = GetProcessName(pid.Value);

            entries.Add(new ListenerEntry
            {
                Protocol = protocol,
                Address = addr,
                Port = port,
                ProcessId = pid,
                ProcessName = processName,
                ServiceName = GetWellKnownServiceName(port),
            });
        }

        return entries;
    }

    private static (string Address, int Port) ParseSsEndpoint(string endpoint)
    {
        // Formats: addr:port, [addr]:port, *:port, [::]:port, [::1]:port
        if (endpoint == "*:*")
            return ("*", -1);

        var lastColon = endpoint.LastIndexOf(':');
        if (lastColon < 0)
            return (endpoint, -1);

        var portStr = endpoint[(lastColon + 1)..];
        var addrPart = endpoint[..lastColon];

        if (portStr == "*")
            return (addrPart.Trim('[', ']'), -1);

        if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            return (addrPart.Trim('[', ']'), -1);

        // Strip brackets from IPv6
        var addr = addrPart.Trim('[', ']');
        return (addr, port);
    }

    private static bool IsProtocolToken(string token)
    {
        return token is "tcp" or "udp" or "tcp6" or "udp6"
            or "TCP" or "UDP" or "TCP6" or "UDP6";
    }

    private static NetworkProtocol MapNetidToProtocol(string netid, string address)
    {
        var lower = netid.ToLowerInvariant();

        if (lower == "tcp6" || (lower == "tcp" && address.Contains(':')))
            return NetworkProtocol.Tcp6;
        if (lower == "udp6" || (lower == "udp" && address.Contains(':')))
            return NetworkProtocol.Udp6;
        if (lower == "udp")
            return NetworkProtocol.Udp;

        return NetworkProtocol.Tcp;
    }

    private static ConnectionState MapSsState(string state)
    {
        return state.ToUpperInvariant() switch
        {
            "ESTAB" or "ESTABLISHED" => ConnectionState.Established,
            "LISTEN" => ConnectionState.Listen,
            "TIME-WAIT" => ConnectionState.TimeWait,
            "CLOSE-WAIT" => ConnectionState.CloseWait,
            "FIN-WAIT-1" => ConnectionState.FinWait1,
            "FIN-WAIT-2" => ConnectionState.FinWait2,
            "SYN-SENT" => ConnectionState.SynSent,
            "SYN-RECV" => ConnectionState.SynReceived,
            "LAST-ACK" => ConnectionState.LastAck,
            "CLOSING" => ConnectionState.Closing,
            "UNCONN" => ConnectionState.Unknown, // UDP unconnected
            _ => ConnectionState.Unknown,
        };
    }

    private static ConnectionState ParseConnectionState(string input)
    {
        return input.ToLowerInvariant() switch
        {
            "listen" or "listening" => ConnectionState.Listen,
            "established" or "estab" => ConnectionState.Established,
            "timewait" or "time-wait" or "time_wait" => ConnectionState.TimeWait,
            "closewait" or "close-wait" or "close_wait" => ConnectionState.CloseWait,
            "finwait1" or "fin-wait-1" or "fin_wait1" => ConnectionState.FinWait1,
            "finwait2" or "fin-wait-2" or "fin_wait2" => ConnectionState.FinWait2,
            "synsent" or "syn-sent" or "syn_sent" => ConnectionState.SynSent,
            "synreceived" or "syn-recv" or "syn_received" => ConnectionState.SynReceived,
            "lastack" or "last-ack" or "last_ack" => ConnectionState.LastAck,
            "closing" => ConnectionState.Closing,
            _ => ConnectionState.Unknown,
        };
    }

    /// <summary>
    /// The pid in an <c>ss -p</c> line's process column: <c>users:(("name",pid=NNN,fd=N))</c>.
    /// Read from the whole line, not from one space-split token: a process name with a space in
    /// it (<c>"Web Content"</c>, <c>"tmux: server"</c>) split the column, the token that started
    /// with <c>users:</c> ended before <c>pid=</c>, and the connection lost its process. The pid
    /// is the one after the first name's closing quote, so a name containing <c>pid=</c> is not
    /// read as one.
    /// </summary>
    internal static int? ExtractPidFromUsers(string line)
    {
        var users = line.IndexOf("users:((", StringComparison.Ordinal);
        if (users < 0)
            return null;

        var pidIdx = line.IndexOf("\",pid=", users, StringComparison.Ordinal);
        if (pidIdx < 0)
            return null;

        var start = pidIdx + 6;
        var end = start;
        while (end < line.Length && char.IsAsciiDigit(line[end]))
            end++;

        if (end == start)
            return null;

        return int.TryParse(line.AsSpan(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            ? pid
            : null;
    }

    private static string? GetProcessName(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>How long one hop's reverse lookup may take before the hop is reported unnamed.</summary>
    internal static readonly TimeSpan ReverseLookupTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Reverse-resolves every hop address concurrently, each lookup bounded by
    /// <paramref name="perLookupTimeout"/>; a hop whose lookup fails, times out, or returns only
    /// the address itself has no name. Each distinct address is looked up once (a trace often
    /// repeats a router). Cancellation of <paramref name="ct"/> propagates.
    /// </summary>
    internal static async Task<string?[]> ResolveHopNamesAsync(
        IReadOnlyList<IPAddress?> addresses,
        TimeSpan perLookupTimeout,
        Func<IPAddress, Task<IPHostEntry>> resolve,
        CancellationToken ct)
    {
        var lookups = new Dictionary<IPAddress, Task<string?>>();
        foreach (var address in addresses)
        {
            if (address is not null && !lookups.ContainsKey(address))
                lookups[address] = LookupAsync(address);
        }

        await Task.WhenAll(lookups.Values).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var names = new string?[addresses.Count];
        for (var i = 0; i < addresses.Count; i++)
        {
            if (addresses[i] is { } address)
                names[i] = lookups[address].Result;
        }
        return names;

        async Task<string?> LookupAsync(IPAddress address)
        {
            try
            {
                var entry = await resolve(address).WaitAsync(perLookupTimeout, ct).ConfigureAwait(false);
                return entry.HostName != address.ToString() ? entry.HostName : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null; // rethrown once, above, after every lookup has settled
            }
            catch
            {
                return null;
            }
        }
    }

    private static string? GetWellKnownServiceName(int port)
    {
        return port switch
        {
            20 => "FTP-Data",
            21 => "FTP",
            22 => "SSH",
            23 => "Telnet",
            25 => "SMTP",
            53 => "DNS",
            67 => "DHCP",
            68 => "DHCP",
            80 => "HTTP",
            110 => "POP3",
            143 => "IMAP",
            443 => "HTTPS",
            465 => "SMTPS",
            587 => "SMTP",
            993 => "IMAPS",
            995 => "POP3S",
            1433 => "MSSQL",
            1521 => "Oracle",
            3306 => "MySQL",
            3389 => "RDP",
            5432 => "PostgreSQL",
            5672 => "AMQP",
            6379 => "Redis",
            8080 => "HTTP-Alt",
            8443 => "HTTPS-Alt",
            9200 => "Elasticsearch",
            27017 => "MongoDB",
            _ => null,
        };
    }

    private static IEnumerable<ConnectionEntry> SortConnections(
        List<ConnectionEntry> entries, NetworkSortField sort, bool descending)
    {
        IOrderedEnumerable<ConnectionEntry> ordered = sort switch
        {
            NetworkSortField.LocalAddress => entries.OrderBy(e => e.LocalAddress, StringComparer.OrdinalIgnoreCase),
            NetworkSortField.RemoteAddress => entries.OrderBy(e => e.RemoteAddress ?? "", StringComparer.OrdinalIgnoreCase),
            NetworkSortField.Protocol => entries.OrderBy(e => e.Protocol),
            NetworkSortField.State => entries.OrderBy(e => e.State),
            NetworkSortField.Process => entries.OrderBy(e => e.ProcessName ?? "", StringComparer.OrdinalIgnoreCase),
            NetworkSortField.Port => entries.OrderBy(e => e.LocalPort),
            _ => entries.OrderBy(e => e.LocalAddress, StringComparer.OrdinalIgnoreCase),
        };

        return descending ? ordered.Reverse() : ordered;
    }

    #pragma warning disable CA1416 // Platform-specific APIs guarded by try-catch
    private static (long BytesSent, long BytesReceived, long PacketsSent, long PacketsReceived,
        long ErrorsIn, long ErrorsOut, long DropsIn, long DropsOut) ReadInterfaceStats(NetworkInterface iface)
    {
        // Individual properties may throw PlatformNotSupportedException on some OS/interface combinations
        var stats = iface.GetIPStatistics();

        long bytesSent = 0, bytesReceived = 0;
        long packetsSent = 0, packetsReceived = 0;
        long errorsIn = 0, errorsOut = 0;
        long dropsIn = 0, dropsOut = 0;

        try { bytesSent = stats.BytesSent; } catch { /* unsupported on platform */ }
        try { bytesReceived = stats.BytesReceived; } catch { /* unsupported on platform */ }
        try { packetsSent = stats.UnicastPacketsSent; } catch { /* unsupported on platform */ }
        try { packetsReceived = stats.UnicastPacketsReceived; } catch { /* unsupported on platform */ }
        try { packetsSent += stats.NonUnicastPacketsSent; } catch { /* unsupported on linux */ }
        try { packetsReceived += stats.NonUnicastPacketsReceived; } catch { /* unsupported on linux */ }
        try { errorsIn = stats.IncomingPacketsWithErrors; } catch { /* unsupported on platform */ }
        try { errorsOut = stats.OutgoingPacketsWithErrors; } catch { /* unsupported on platform */ }
        try { dropsIn = stats.IncomingPacketsDiscarded; } catch { /* unsupported on platform */ }
        try { dropsOut = stats.OutgoingPacketsDiscarded; } catch { /* unsupported on macOS */ }

        return (bytesSent, bytesReceived, packetsSent, packetsReceived,
            errorsIn, errorsOut, dropsIn, dropsOut);
    }
    #pragma warning restore CA1416

}
