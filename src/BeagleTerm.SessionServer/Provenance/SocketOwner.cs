using System.Globalization;
using System.Net;

namespace BeagleTerm.SessionServer.Provenance;

/// <summary>
/// Which process on THIS host owns a TCP connection, by its local port: the other end of an ssh session. A process
/// that arrived over ssh carries <c>SSH_CLIENT="&lt;ip&gt; &lt;port&gt; &lt;sshd port&gt;"</c>; on the client host the connection
/// whose local port is <c>&lt;port&gt;</c> and whose remote port is the sshd port belongs to the ssh client that made it.
///
/// <para>Linux only: <c>/proc/net/tcp</c> and <c>tcp6</c> give the socket's inode, and the process holding a file
/// descriptor <c>socket:[inode]</c> is its owner. Only this user's processes can be read, which is every ssh client
/// a terminal of this daemon started. Windows would need <c>GetExtendedTcpTable</c>; it is not done here, and a
/// Windows daemon answers <c>unsupported</c> (docs/features/provenance.md).</para>
/// </summary>
internal static class SocketOwner
{
    /// <summary>One row of <c>/proc/net/tcp*</c>.</summary>
    internal sealed record TcpRow(IPAddress? LocalIp, int LocalPort, IPAddress? RemoteIp, int RemotePort, string State, long Inode);

    /// <summary>
    /// The two ends of an ssh connection as the server side saw them: <c>SSH_CONNECTION</c>
    /// (<c>clientIp clientPort serverIp serverPort</c>), else <c>SSH_CLIENT</c> (<c>clientIp clientPort serverPort</c>,
    /// no server address).
    /// </summary>
    internal sealed record SshEnd(string ClientIp, int ClientPort, string? ServerIp, int ServerPort)
    {
        public override string ToString() => ServerIp is null ? $"{ClientIp}:{ClientPort} -> :{ServerPort}" : $"{ClientIp}:{ClientPort} -> {ServerIp}:{ServerPort}";
    }

    internal const string Established = "01";

    /// <summary>The rows of a <c>/proc/net/tcp</c> or <c>tcp6</c> file; malformed lines are skipped.</summary>
    public static IEnumerable<TcpRow> ParseTcp(string text)
    {
        foreach (var raw in text.Split('\n').Skip(1))
        {
            var f = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 10) continue;
            if (Port(f[1]) is not { } local || Port(f[2]) is not { } remote) continue;
            if (!long.TryParse(f[9], NumberStyles.None, CultureInfo.InvariantCulture, out var inode) || inode <= 0) continue;
            yield return new TcpRow(Address(f[1]), local, Address(f[2]), remote, f[3], inode);
        }
    }

    private static int? Port(string addr)
    {
        var i = addr.LastIndexOf(':');
        return i > 0 && int.TryParse(addr.AsSpan(i + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var p) && p is >= 0 and < 65536
            ? p : null;
    }

    /// <summary>The address half of <c>HEXADDR:PORT</c>: IPv4 as one little-endian word, IPv6 as four.</summary>
    internal static IPAddress? Address(string addr)
    {
        var i = addr.LastIndexOf(':');
        if (i <= 0) return null;
        var hex = addr[..i];
        if (hex.Length is not (8 or 32)) return null;
        var bytes = new byte[hex.Length / 2];
        for (var w = 0; w < hex.Length / 8; w++)
        {
            if (!uint.TryParse(hex.AsSpan(w * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var word)) return null;
            // The kernel prints each 32-bit word in host order (little-endian on every host this runs on).
            bytes[w * 4] = (byte)word;
            bytes[w * 4 + 1] = (byte)(word >> 8);
            bytes[w * 4 + 2] = (byte)(word >> 16);
            bytes[w * 4 + 3] = (byte)(word >> 24);
        }
        var ip = new IPAddress(bytes);
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    /// <summary>Whether a row's address is <paramref name="wanted"/> (no address wanted matches any).</summary>
    internal static bool SameAddress(IPAddress? row, string? wanted) =>
        wanted is null || (row is not null && IPAddress.TryParse(wanted, out var w)
            && (w.IsIPv4MappedToIPv6 ? w.MapToIPv4() : w).Equals(row));

    /// <summary>
    /// The pid owning the established connection with local port <paramref name="localPort"/> (and remote port
    /// <paramref name="remotePort"/> when given), or null. <paramref name="procRoot"/> is a test seam.
    /// </summary>
    public static int? FindPid(SshEnd end, string procRoot = "/proc") =>
        FindPid(end.ClientPort, end.ServerPort, end.ClientIp, end.ServerIp, procRoot);

    public static int? FindPid(int localPort, int? remotePort, string? localIp = null, string? remoteIp = null, string procRoot = "/proc")
    {
        if (!OperatingSystem.IsLinux() && procRoot == "/proc") return null;
        var inodes = new HashSet<long>();
        foreach (var file in new[] { "net/tcp", "net/tcp6" })
        {
            string text;
            try { text = File.ReadAllText(Path.Combine(procRoot, file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var row in ParseTcp(text))
                if (row.LocalPort == localPort && row.State == Established && (remotePort is null || row.RemotePort == remotePort)
                    && SameAddress(row.LocalIp, localIp) && SameAddress(row.RemoteIp, remoteIp))
                    inodes.Add(row.Inode);
        }
        if (inodes.Count == 0) return null;
        var wanted = inodes.Select(i => $"socket:[{i.ToString(CultureInfo.InvariantCulture)}]").ToHashSet(StringComparer.Ordinal);

        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(procRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        foreach (var dir in dirs)
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            IEnumerable<string> fds;
            try { fds = Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            try
            {
                foreach (var fd in fds)
                {
                    string? target;
                    try { target = new FileInfo(fd).LinkTarget; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    if (target is not null && wanted.Contains(target)) return pid;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>The ssh connection a process arrived on: <c>SSH_CONNECTION</c>, else <c>SSH_CLIENT</c>; null when neither reads.</summary>
    public static SshEnd? ParseSsh(string? sshConnection, string? sshClient)
    {
        var c = (sshConnection ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (c.Length == 4 && IPAddress.TryParse(c[0], out _) && Port(c[1]) is { } cp && IPAddress.TryParse(c[2], out _) && Port(c[3]) is { } sp)
            return new SshEnd(c[0], cp, c[2], sp);
        var f = (sshClient ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return f.Length == 3 && IPAddress.TryParse(f[0], out _) && Port(f[1]) is { } p && Port(f[2]) is { } s ? new SshEnd(f[0], p, null, s) : null;

        static int? Port(string t) => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v is > 0 and < 65536 ? v : null;
    }
}
