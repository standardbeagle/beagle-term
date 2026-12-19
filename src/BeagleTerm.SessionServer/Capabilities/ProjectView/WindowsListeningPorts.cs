using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>
/// The TCP ports each process listens on, on Windows: <c>GetExtendedTcpTable</c> with
/// <c>TCP_TABLE_OWNER_PID_LISTENER</c>, for IPv4 and IPv6 — the Windows counterpart of the <c>/proc/net/tcp</c> +
/// <c>/proc/&lt;pid&gt;/fd</c> reading <see cref="ProcessTreeProbe"/> does on Linux. One call per family per
/// snapshot, no handle on any process, so it costs the same whatever the host runs.
///
/// <para>
/// The parse is pure and runs on every OS (the tables are fixed little-endian layouts); only <see cref="Read"/>
/// calls Windows. Bounded: a table larger than <see cref="MaxTableBytes"/> is not read, and its entry count is
/// checked against the bytes the call returned before a row is touched.
/// </para>
/// </summary>
internal static class WindowsListeningPorts
{
    internal const int MaxTableBytes = 4 * 1024 * 1024;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint MibTcpStateListen = 2;
    private const uint ErrorInsufficientBuffer = 122;
    internal const int Row4Bytes = 24;  // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, owningPid
    internal const int Row6Bytes = 56;  // MIB_TCP6ROW_OWNER_PID: localAddr[16], scope, localPort, remoteAddr[16], scope, remotePort, state, owningPid

    /// <summary>Every listening port by owning process id, or null where the table cannot be read (not Windows).</summary>
    public static Dictionary<int, IReadOnlyList<int>>? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var rows = new List<(int Pid, int Port)>();
        var any = false;
        foreach (var (family, v6) in new[] { (AfInet, false), (AfInet6, true) })
        {
            if (Table(family) is not { } buffer) continue;
            any = true;
            rows.AddRange(Parse(buffer, v6));
        }
        return any ? ByPid(rows) : null;
    }

    /// <summary>The listening rows of one <c>GetExtendedTcpTable</c> buffer: (owning pid, local port). Pure.</summary>
    internal static List<(int Pid, int Port)> Parse(ReadOnlySpan<byte> table, bool ipv6)
    {
        var rows = new List<(int, int)>();
        if (table.Length < 4) return rows;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        var size = ipv6 ? Row6Bytes : Row4Bytes;
        // Never trust the count past the bytes that were written.
        var fits = (table.Length - 4) / size;
        if (count > fits) count = (uint)fits;
        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * size, size);
            uint state, portField, pid;
            if (ipv6)
            {
                portField = BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
                state = BinaryPrimitives.ReadUInt32LittleEndian(row[48..]);
                pid = BinaryPrimitives.ReadUInt32LittleEndian(row[52..]);
            }
            else
            {
                state = BinaryPrimitives.ReadUInt32LittleEndian(row);
                portField = BinaryPrimitives.ReadUInt32LittleEndian(row[8..]);
                pid = BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
            }
            if (state != MibTcpStateListen || pid == 0 || pid > int.MaxValue) continue;
            // The port is in network byte order in the low 16 bits of the DWORD.
            var port = (int)(((portField & 0xFF) << 8) | ((portField >> 8) & 0xFF));
            if (port > 0) rows.Add(((int)pid, port));
        }
        return rows;
    }

    /// <summary>Rows grouped by pid, each pid's ports distinct and in order. Pure.</summary>
    internal static Dictionary<int, IReadOnlyList<int>> ByPid(IEnumerable<(int Pid, int Port)> rows) =>
        rows.GroupBy(r => r.Pid).ToDictionary(g => g.Key, g => (IReadOnlyList<int>)g.Select(r => r.Port).Distinct().Order().ToList());

    private static byte[]? Table(int family)
    {
        // Sized by asking; the table can grow between the two calls, so ask again (a few times) if it did.
        uint size = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0) is var first
            && first != ErrorInsufficientBuffer && first != 0) return null;
        for (var attempt = 0; attempt < 4 && size is > 0 and <= MaxTableBytes; attempt++)
        {
            var asked = size;
            var native = Marshal.AllocHGlobal((int)asked);
            try
            {
                var result = GetExtendedTcpTable(native, ref size, false, family, TcpTableOwnerPidListener, 0);
                if (result == 0)
                {
                    var buffer = new byte[asked];
                    Marshal.Copy(native, buffer, 0, buffer.Length);
                    return buffer;
                }
                if (result != ErrorInsufficientBuffer) return null;
            }
            finally { Marshal.FreeHGlobal(native); }
        }
        return null;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);
}
