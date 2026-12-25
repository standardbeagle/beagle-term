using System.Globalization;
using System.Net;

namespace BeagleTerm.PowerShell.Network;

/// <summary>
/// Listening sockets read from the kernel's <c>/proc/net/{tcp,tcp6,udp,udp6}</c> tables — what
/// <c>ss</c> itself reads, for hosts that do not have <c>ss</c>. See
/// <c>NetworkService.ListListenersAsync</c>.
/// </summary>
internal static class ProcNetListeners
{
    /// <summary><c>st</c> of a listening TCP socket (TCP_LISTEN).</summary>
    private const string TcpListen = "0A";

    /// <summary><c>st</c> of an unconnected UDP socket — what <c>ss -ul</c> lists (TCP_CLOSE).</summary>
    private const string UdpUnconnected = "07";

    public static IEnumerable<ListenerEntry> Read()
    {
        foreach (var (file, protocol) in new[]
                 {
                     ("/proc/net/tcp", NetworkProtocol.Tcp), ("/proc/net/tcp6", NetworkProtocol.Tcp6),
                     ("/proc/net/udp", NetworkProtocol.Udp), ("/proc/net/udp6", NetworkProtocol.Udp6),
                 })
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }          // no IPv6 on this host, for one
            catch (UnauthorizedAccessException) { continue; }
            foreach (var entry in Parse(text, protocol))
                yield return entry;
        }
    }

    /// <summary>
    /// The listening TCP sockets only (both families), or null when they cannot be read. What the port watcher reads
    /// every poll to tell whether anything changed, so it asks the kernel for just those (<see cref="SockDiag"/>) and
    /// reads the two tables only where that is not possible.
    /// </summary>
    public static List<ListenerEntry>? ReadTcp() => FromKernel(SockDiag.ListeningTcp()) ?? ReadTcpTables();

    /// <summary>The kernel's answer as entries, one per address and port as <see cref="Parse"/> gives them.</summary>
    private static List<ListenerEntry>? FromKernel(List<SockDiag.Listener>? listeners) =>
        listeners?.DistinctBy(l => (l.V6, l.Address, l.Port)).Select(l => new ListenerEntry
        {
            Protocol = l.V6 ? NetworkProtocol.Tcp6 : NetworkProtocol.Tcp, Address = l.Address.ToString(), Port = l.Port,
        }).ToList();

    /// <summary><see cref="ReadTcp"/> from <c>/proc/net/tcp</c> and <c>tcp6</c>.</summary>
    internal static List<ListenerEntry>? ReadTcpTables()
    {
        List<ListenerEntry>? all = null;
        foreach (var (file, protocol) in new[] { ("/proc/net/tcp", NetworkProtocol.Tcp), ("/proc/net/tcp6", NetworkProtocol.Tcp6) })
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }          // no IPv6 on this host, for one
            catch (UnauthorizedAccessException) { continue; }
            (all ??= []).AddRange(Parse(text, protocol));
        }
        return all;
    }

    /// <summary>Parses one <c>/proc/net</c> table. Pure, so it is tested without a Linux host.</summary>
    public static List<ListenerEntry> Parse(string table, NetworkProtocol protocol)
    {
        var wanted = protocol is NetworkProtocol.Tcp or NetworkProtocol.Tcp6 ? TcpListen : UdpUnconnected;
        var entries = new List<ListenerEntry>();
        var seen = new HashSet<(string, int)>();
        foreach (var line in table.Split('\n'))
        {
            // sl local_address rem_address st ... — the header's first field is "sl".
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || parts[0] == "sl") continue;
            if (!string.Equals(parts[3], wanted, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryParseEndpoint(parts[1], out var address, out var port) && seen.Add((address, port)))
            {
                entries.Add(new ListenerEntry { Protocol = protocol, Address = address, Port = port });
            }
        }
        return entries;
    }

    /// <summary>
    /// <c>ADDR:PORT</c> in hex. The address is the kernel's in-memory bytes printed one 32-bit
    /// word at a time, so each word is little-endian on the hosts this runs on; the port is
    /// plain big-endian hex.
    /// </summary>
    internal static bool TryParseEndpoint(string hex, out string address, out int port)
    {
        address = "";
        port = 0;
        var colon = hex.IndexOf(':');
        if (colon < 0) return false;
        if (!int.TryParse(hex.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out port))
            return false;

        var addrHex = hex[..colon];
        if (addrHex.Length is not (8 or 32)) return false;
        var bytes = new byte[addrHex.Length / 2];
        for (var word = 0; word < addrHex.Length / 8; word++)
        {
            for (var b = 0; b < 4; b++)
            {
                // Byte b of the word is printed at position (3 - b) of its 8 hex digits.
                if (!byte.TryParse(addrHex.AsSpan(word * 8 + (3 - b) * 2, 2), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out bytes[word * 4 + b]))
                    return false;
            }
        }
        address = new IPAddress(bytes).ToString();
        return true;
    }
}
