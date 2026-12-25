using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.Utilities;

/// <summary>
/// Whose process is at the other end of a loopback TCP connection, by the kernel's socket table.
/// <list type="bullet">
/// <item>Linux: the kernel names the user of one connection's end when asked for it. Where it cannot be asked, or knows of
/// no such connection, <c>/proc/net/tcp</c> and <c>tcp6</c> are read, which is the host's whole table for each question.</item>
/// <item>Windows: <c>GetExtendedTcpTable</c> carries the process and when the connection was made. The process's user is read
/// from its token, and a process that started after the connection only has the id of the one that made it.</item>
/// <item>Elsewhere there is no reader.</item>
/// </list>
/// Where there is a table, a connection it does not name is <see cref="Owner.Unproven"/>, and a table that
/// cannot be read is <see cref="Owner.Unreadable"/>.
/// </summary>
internal static class LoopbackPeer
{
    internal enum Owner
    {
        /// <summary>This user's process, or (on Unix) root's.</summary>
        Ours,
        /// <summary>Not this user's process, or one whose user cannot be read.</summary>
        AnotherUsers,
        /// <summary>The table does not name the connection, or names nobody for it: it is closed already.</summary>
        Unproven,
        /// <summary>The table cannot be read, or is larger than is read.</summary>
        Unreadable,
        /// <summary>No reader on this system.</summary>
        NotChecked,
    }

    /// <summary>The owner of the client's end of a connection.</summary>
    /// <param name="client">The client's address and port (the accepted connection's remote end).</param>
    /// <param name="server">The address and port it is connected to (the accepted connection's local end).</param>
    /// <param name="ask">Linux: the kernel's answer for the socket at the first end of a connection to the second (its
    /// user and inode), or null.</param>
    /// <param name="windowsTable">Windows: the table; the system's when omitted.</param>
    public static Owner Of(IPEndPoint client, IPEndPoint server, Func<IPEndPoint, IPEndPoint, (uint Uid, ulong Inode)?> ask,
        Func<byte[]?>? windowsTable = null)
    {
        if (OperatingSystem.IsLinux())
            return ask(client, server) is { } row ? Judge(row.Uid, row.Inode, UnixStat.EffectiveUid) : OnLinux(client, server, UnixStat.EffectiveUid, ReadProcNet);
        if (OperatingSystem.IsWindows())
            return OnWindows(client, server, windowsTable ?? (() => WindowsTcpTable.Read(AfInet, TcpTableOwnerModuleConnections, MaxTableBytes)), LocalDaemonProof.RanAsThisUserAt);
        return Owner.NotChecked;
    }

    // ---- Linux ----

    /// <param name="read">One <c>/proc/net</c> table; null when this system has none.</param>
    internal static Owner OnLinux(IPEndPoint client, IPEndPoint server, uint me, Func<string, TextReader?> read)
    {
        // Twice: the kernel prints the table in pieces, and a connection that ends meanwhile can shift a row past the
        // piece being printed. A connection that is there is found the second time.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (any, wholly) = (false, true);
            foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            {
                (uint Uid, ulong Inode)? found;
                try
                {
                    using var table = read(file);
                    if (table is null) continue;
                    found = FindInProcNet(table, client, server, out var toTheEnd);
                    any = true;
                    wholly &= toTheEnd;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { wholly = false; continue; }
                if (found is not { } row) continue;
                return Judge(row.Uid, row.Inode, me);
            }
            // The row may be in the part that was not read.
            if (!any || !wholly) return Owner.Unreadable;
        }
        return Owner.Unproven;
    }

    private static Owner Judge(uint uid, ulong inode, uint me)
    {
        // No inode: no process holds the socket any more, whatever user is named beside it (0, on most kernels).
        if (inode == 0) return Owner.Unproven;
        if (uid == 0) return Owner.Ours;
        // The overflow user stands for every user this namespace has no number for, so it is nobody in particular.
        if (uid == OverflowUid) return Owner.Unproven;
        return uid == me ? Owner.Ours : Owner.AnotherUsers;
    }

    private const uint OverflowUid = 65534;
    /// <summary>Lines read of one table.</summary>
    internal const int MaxLines = 200_000;

    /// <summary>The user and inode of the client's row in one <c>/proc/net/tcp</c> or <c>tcp6</c> table, read no further than
    /// that row.</summary>
    /// <param name="toTheEnd">Whether the answer is the whole table's: false when it is longer than <see cref="MaxLines"/>.</param>
    internal static (uint Uid, ulong Inode)? FindInProcNet(TextReader table, IPEndPoint client, IPEndPoint server, out bool toTheEnd)
    {
        toTheEnd = true;
        var (theirs, ours) = (Hex(client, mapped: false), Hex(server, mapped: false));
        var (theirsMapped, oursMapped) = (Hex(client, mapped: true), Hex(server, mapped: true));
        for (var lines = 0; table.ReadLine() is { } line; lines++)
        {
            if (lines == MaxLines) { toTheEnd = false; return null; }
            if (!line.Contains(theirs, StringComparison.Ordinal) && !line.Contains(theirsMapped, StringComparison.Ordinal)) continue;
            // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ...
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10) continue;
            if (!(f[1] == theirs && f[2] == ours) && !(f[1] == theirsMapped && f[2] == oursMapped)) continue;
            if (uint.TryParse(f[7], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
                && ulong.TryParse(f[9], NumberStyles.None, CultureInfo.InvariantCulture, out var inode))
                return (uid, inode);
        }
        return null;
    }

    /// <summary><c>ADDR:PORT</c> as the kernel prints it: the address one 32-bit word at a time, in this machine's byte order.</summary>
    private static string Hex(IPEndPoint end, bool mapped)
    {
        var address = end.Address.IsIPv4MappedToIPv6 ? end.Address.MapToIPv4() : end.Address;
        var bytes = (mapped ? address.MapToIPv6() : address).GetAddressBytes();
        var words = Enumerable.Range(0, bytes.Length / 4).Select(i => BitConverter.ToUInt32(bytes, i * 4).ToString("X8", CultureInfo.InvariantCulture));
        return $"{string.Concat(words)}:{end.Port.ToString("X4", CultureInfo.InvariantCulture)}";
    }

    private static StreamReader? ReadProcNet(string file)
    {
        try { return new StreamReader(file); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; } // no IPv6 here, for one
    }

    // ---- Windows ----

    private const int AfInet = 2;
    private const int TcpTableOwnerModuleConnections = 7;
    /// <summary>Some 200,000 connections.</summary>
    private const int MaxTableBytes = 32 * 1024 * 1024;
    /// <summary>MIB_TCPTABLE_OWNER_MODULE: the count, padded to the rows' 8-byte alignment.</summary>
    internal const int HeadBytes = 8;
    /// <summary>MIB_TCPROW_OWNER_MODULE: state, localAddr, localPort, remoteAddr, remotePort, owningPid, then the 8-byte time
    /// the connection was made and 16 eight-byte module words.</summary>
    internal const int RowBytes = 160;

    /// <param name="read">The <c>TCP_TABLE_OWNER_MODULE_CONNECTIONS</c> table of IPv4; null when it cannot be read.</param>
    /// <param name="ranAsThisUserAt">Whether a process is this user's and was running at a file time; null when that cannot be read.</param>
    internal static Owner OnWindows(IPEndPoint client, IPEndPoint server, Func<byte[]?> read, Func<int, long, bool?> ranAsThisUserAt)
    {
        // Twice, as on Linux: the table is a copy of one moment.
        var seen = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (read() is not { } table) continue;
            seen = true;
            if (FindInTable(table, client, server) is not { } row) continue;
            // A user that cannot be read is not shown to be this one.
            return ranAsThisUserAt(row.Pid, row.MadeAt) == true ? Owner.Ours : Owner.AnotherUsers;
        }
        return seen ? Owner.Unproven : Owner.Unreadable;
    }

    /// <summary>The process of the client's row in an IPv4 table and when the connection was made (a file time); null when
    /// there is none, or its process is gone. Pure.</summary>
    internal static (int Pid, long MadeAt)? FindInTable(ReadOnlySpan<byte> table, IPEndPoint client, IPEndPoint server)
    {
        if (table.Length < HeadBytes) return null;
        // Never trust the count past the bytes that were written.
        var count = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(table), (uint)((table.Length - HeadBytes) / RowBytes));
        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(HeadBytes + i * RowBytes, RowBytes);
            if (!Is(row.Slice(4, 8), client) || !Is(row.Slice(12, 8), server)) continue;
            var pid = BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
            // 0: TIME_WAIT, nobody's any more.
            return pid is > 0 and <= int.MaxValue ? ((int)pid, BinaryPrimitives.ReadInt64LittleEndian(row[24..])) : null;
        }
        return null;
    }

    /// <summary>An address and a port field, both in network byte order (the port in the first two of its four bytes).</summary>
    private static bool Is(ReadOnlySpan<byte> field, IPEndPoint end)
    {
        if (end.Address.AddressFamily != AddressFamily.InterNetwork && !end.Address.IsIPv4MappedToIPv6) return false;
        Span<byte> address = stackalloc byte[4];
        return end.Address.MapToIPv4().TryWriteBytes(address, out var written) && written == 4
            && field[..4].SequenceEqual(address)
            && BinaryPrimitives.ReadUInt16BigEndian(field[4..]) == end.Port;
    }
}
