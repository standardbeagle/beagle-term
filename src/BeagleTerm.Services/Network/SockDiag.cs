using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace BeagleTerm.PowerShell.Network;

/// <summary>
/// The listening TCP sockets, and who holds one connection's end, asked of the Linux kernel directly
/// (<c>NETLINK_SOCK_DIAG</c>, what <c>ss</c> uses).
///
/// <para>
/// <c>/proc/net/tcp</c> has no filter: reading it walks the kernel's whole connection table, which is sized by the
/// machine's memory and not by its connections. Measured on a 47 GB host with 140 connections, the two files cost
/// 21 ms a read; the port watcher read them every 1.5 s for each window, and that was most of an idle daemon's CPU.
/// This asks for listening sockets only and costs 0.3 ms on the same host.
/// </para>
/// <para>
/// Null whenever the kernel does not answer in full (WSL 1, a sandbox without netlink, a table that changed during
/// the dump): the caller then reads <c>/proc/net</c>, which has the same rows.
/// </para>
/// </summary>
public static class SockDiag
{
    /// <summary>One listening socket. <paramref name="Inode"/> is what <c>/proc/&lt;pid&gt;/fd</c> names it by.</summary>
    public readonly record struct Listener(bool V6, IPAddress Address, int Port, ulong Inode);

    private const int AfInet = 2, AfInet6 = 10, AfNetlink = 16, SockRaw = 3, SockCloExec = 0x80000, NetlinkSockDiag = 4;
    private const int SolSocket = 1, SoRcvTimeo = 20;
    private const ushort SockDiagByFamily = 20, NlmsgDone = 3, NlmDumpInterrupted = 0x10;
    private const ushort Request = 1, RequestDump = 0x301; // NLM_F_REQUEST, and with NLM_F_DUMP
    private const int HeaderBytes = 16, RequestBytes = HeaderBytes + 56, MessageBytes = 72;
    private const byte IpProtoTcp = 6;
    private const uint ListenState = 1u << 10; // TCP_LISTEN
    private const int BufferBytes = 64 * 1024;

    /// <summary>Every listening TCP socket, IPv4 then IPv6; null when the kernel cannot be asked this way.</summary>
    public static List<Listener>? ListeningTcp() => Ask((fd, buffer) =>
    {
        var found = new List<Listener>();
        return Dump(fd, AfInet, buffer, found) && Dump(fd, AfInet6, buffer, found) ? found : null;
    });

    /// <summary>
    /// The user and inode of the socket at the <paramref name="local"/> end of one IPv4 connection of this host. The kernel
    /// looks that one up, however many there are; a client that uses an IPv6 socket for it is found as well. Null when
    /// there is none, or the kernel cannot be asked this way: the two are not told apart (<c>-ENOENT</c> is also what a
    /// kernel without the TCP part says).
    /// </summary>
    public static (uint Uid, ulong Inode)? HolderOf(IPEndPoint local, IPEndPoint remote)
    {
        if (!IsIpv4(local) || !IsIpv4(remote)) return null;
        return Ask<(uint, ulong)?>((fd, buffer) =>
        {
            var request = NewRequest(buffer, AfInet, Request, states: uint.MaxValue);
            WriteEnds(request, local, remote);
            request.Slice(HeaderBytes + 48, 8).Fill(0xFF); // INET_DIAG_NOCOOKIE
            if (send(fd, buffer, RequestBytes, 0) != RequestBytes) return null;
            var n = (int)recv(fd, buffer, BufferBytes, 0);
            return n <= 0 ? null : ParseHolder(buffer.AsSpan(0, n), local, remote);
        });
    }

    private static bool IsIpv4(IPEndPoint end) =>
        end.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork || end.Address.IsIPv4MappedToIPv6;

    /// <summary>The one socket of an answer to <see cref="HolderOf"/>; null for an error, or for another socket: with no such
    /// connection the kernel names whoever listens on the local port. Pure.</summary>
    internal static (uint Uid, ulong Inode)? ParseHolder(ReadOnlySpan<byte> answer, IPEndPoint local, IPEndPoint remote)
    {
        if (answer.Length < HeaderBytes + MessageBytes || MemoryMarshal.Read<ushort>(answer[4..]) != SockDiagByFamily
            || MemoryMarshal.Read<uint>(answer[8..]) != AfInet) return null;
        var body = answer[HeaderBytes..];
        if (BinaryPrimitives.ReadUInt16BigEndian(body[4..]) != local.Port || BinaryPrimitives.ReadUInt16BigEndian(body[6..]) != remote.Port)
            return null;
        return (MemoryMarshal.Read<uint>(body[64..]), MemoryMarshal.Read<uint>(body[68..]));
    }

    private static void WriteEnds(Span<byte> request, IPEndPoint local, IPEndPoint remote)
    {
        var id = request[(HeaderBytes + 8)..]; // struct inet_diag_sockid, in network order
        BinaryPrimitives.WriteUInt16BigEndian(id, (ushort)local.Port);
        BinaryPrimitives.WriteUInt16BigEndian(id[2..], (ushort)remote.Port);
        local.Address.MapToIPv4().TryWriteBytes(id[4..], out _);
        remote.Address.MapToIPv4().TryWriteBytes(id[20..], out _);
    }

    private static T? Ask<T>(Func<int, byte[], T?> question)
    {
        if (!OperatingSystem.IsLinux()) return default;
        var fd = socket(AfNetlink, SockRaw | SockCloExec, NetlinkSockDiag);
        if (fd < 0) return default;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            // The kernel answers from the send itself; the limit is for a sandbox that accepts one and says nothing.
            var limit = new TimeVal { Seconds = 1 };
            return setsockopt(fd, SolSocket, SoRcvTimeo, ref limit, Marshal.SizeOf<TimeVal>()) != 0 ? default : question(fd, buffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _ = close(fd);
        }
    }

    /// <summary>The request every question starts from, written into the front of <paramref name="buffer"/>.</summary>
    private static Span<byte> NewRequest(byte[] buffer, byte family, ushort flags, uint states)
    {
        var request = buffer.AsSpan(0, RequestBytes);
        request.Clear();
        MemoryMarshal.Write(request, (uint)RequestBytes);
        MemoryMarshal.Write(request[4..], SockDiagByFamily);
        MemoryMarshal.Write(request[6..], flags);
        MemoryMarshal.Write(request[8..], (uint)family); // the sequence number its answers carry
        request[HeaderBytes] = family;
        request[HeaderBytes + 1] = IpProtoTcp;
        MemoryMarshal.Write(request[(HeaderBytes + 4)..], states);
        return request;
    }

    private static bool Dump(int fd, byte family, byte[] buffer, List<Listener> found)
    {
        NewRequest(buffer, family, RequestDump, ListenState);
        if (send(fd, buffer, RequestBytes, 0) != RequestBytes) return false;
        while (true)
        {
            var n = (int)recv(fd, buffer, BufferBytes, 0);
            if (n <= 0) return false;
            if (Parse(buffer.AsSpan(0, n), family, found) is { } done) return done;
        }
    }

    /// <summary>
    /// Adds one datagram's sockets to <paramref name="found"/>. Null when more follow, true at the end of the dump,
    /// false when it cannot be used. Pure.
    /// </summary>
    internal static bool? Parse(ReadOnlySpan<byte> datagram, uint sequence, List<Listener> found)
    {
        while (datagram.Length >= HeaderBytes)
        {
            var length = MemoryMarshal.Read<uint>(datagram);
            var type = MemoryMarshal.Read<ushort>(datagram[4..]);
            var flags = MemoryMarshal.Read<ushort>(datagram[6..]);
            if (length < HeaderBytes || length > datagram.Length) return false;
            if (MemoryMarshal.Read<uint>(datagram[8..]) != sequence || (flags & NlmDumpInterrupted) != 0) return false;
            // The end carries the dump's own result: 0, or a negative errno when it broke off (no module for TCP: -ENOENT).
            if (type == NlmsgDone) return length >= HeaderBytes + 4 && MemoryMarshal.Read<int>(datagram[HeaderBytes..]) >= 0;
            if (type != SockDiagByFamily) return false; // NLMSG_ERROR: not supported, or not allowed
            // struct inet_diag_msg: family, state, timer, retrans; ports and addresses in network order; … uid, inode.
            var body = datagram[HeaderBytes..(int)length];
            if (body.Length < MessageBytes) return false;
            var v6 = body[0] == AfInet6;
            var port = BinaryPrimitives.ReadUInt16BigEndian(body[4..]);
            found.Add(new Listener(v6, new IPAddress(body.Slice(8, v6 ? 16 : 4)), port, MemoryMarshal.Read<uint>(body[68..])));
            var next = ((int)length + 3) & ~3;
            datagram = next >= datagram.Length ? [] : datagram[next..];
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal
    {
        public nint Seconds;
        public nint Microseconds;
    }

    [DllImport("libc", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] private static extern int setsockopt(int fd, int level, int name, ref TimeVal value, int length);
    [DllImport("libc", SetLastError = true)] private static extern nint send(int fd, byte[] buffer, nint length, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint recv(int fd, byte[] buffer, nint length, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
}
