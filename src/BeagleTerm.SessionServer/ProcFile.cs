using System.Buffers.Text;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Reads the small files under <c>/proc</c> that the daemon looks at every second, into a buffer the caller owns: no
/// stream, no string, and a process that has gone is an answer (-1) instead of an exception. With a dozen terminals on
/// a host of 800 processes the string readers this replaces made 4 MB of garbage a second.
/// </summary>
internal static class ProcFile
{
    /// <summary>Room for any <c>stat</c> line: 52 numbers and a name of at most 64 bytes.</summary>
    internal const int StatBytes = 2048;

    /// <summary>Fills <paramref name="buffer"/> from <c>{root}/{pid}/{name}</c>; the bytes read, or -1 when it cannot be read.</summary>
    internal static int Read(string root, int pid, ReadOnlySpan<byte> name, Span<byte> buffer)
    {
        if (OperatingSystem.IsWindows()) return ReadManaged(Path.Combine(root, pid.ToString(CultureInfo.InvariantCulture), Encoding.ASCII.GetString(name)), buffer);
        Span<byte> path = stackalloc byte[512];
        if (!Encoding.UTF8.TryGetBytes(root, path, out var at) || at + 1 + 11 + 1 + name.Length + 1 > path.Length) return -1;
        path[at++] = (byte)'/';
        Utf8Formatter.TryFormat(pid, path[at..], out var digits);
        at += digits;
        path[at++] = (byte)'/';
        name.CopyTo(path[at..]);
        path[at + name.Length] = 0;

        var fd = open(ref MemoryMarshal.GetReference(path), ReadOnlyCloseOnExec);
        if (fd < 0) return -1;
        try
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var n = (int)read(fd, ref MemoryMarshal.GetReference(buffer[total..]), buffer.Length - total);
                if (n == 0) break;
                if (n > 0) { total += n; continue; }
                if (Marshal.GetLastPInvokeError() != Interrupted) return -1; // ESRCH: it exited between the two calls
            }
            return total;
        }
        finally { _ = close(fd); }
    }

    /// <summary>Windows has no <c>/proc</c>: only a tree laid out like one is read there (the tests').</summary>
    private static int ReadManaged(string path, Span<byte> buffer)
    {
        try
        {
            using var file = File.OpenHandle(path);
            return RandomAccess.Read(file, buffer, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// <summary>The process ids under <paramref name="root"/>, without a string for each entry.</summary>
    internal static IEnumerable<int> Pids(string root) =>
        new FileSystemEnumerable<int>(root, (ref FileSystemEntry e) => int.Parse(e.FileName))
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => int.TryParse(e.FileName, out _) && e.IsDirectory,
        };

    private static readonly int ReadOnlyCloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private const int Interrupted = 4;

    [DllImport("libc", SetLastError = true)] private static extern int open(ref byte path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, ref byte buffer, nint count);
    [DllImport("libc")] private static extern int close(int fd);
}

/// <summary>
/// The fields of one <c>/proc/&lt;pid&gt;/stat</c> line the daemon uses. <paramref name="OwnTicks"/> is utime + stime,
/// <paramref name="ReapedTicks"/> cutime + cstime, <paramref name="Flags"/> the kernel's PF_* bits.
/// </summary>
internal readonly record struct ProcStat(char State, int ParentPid, int Group, ulong OwnTicks, ulong ReapedTicks, long Start, long RssPages, uint Flags = 0)
{
    /// <summary>The stat of <paramref name="pid"/> on this host, or null when it cannot be read.</summary>
    internal static ProcStat? Of(int pid, string root = "/proc")
    {
        if (pid <= 0) return null;
        Span<byte> line = stackalloc byte[ProcFile.StatBytes];
        return ProcFile.Read(root, pid, "stat"u8, line) is > 0 and var n ? Parse(line[..n]) : null;
    }

    /// <summary>
    /// <c>pid (comm) state ppid …</c> — comm may hold spaces and parentheses, so fields are counted from the LAST ')'.
    /// Null for a line that does not reach the resident size (field 24) or holds something else than numbers. Pure.
    /// </summary>
    internal static ProcStat? Parse(ReadOnlySpan<byte> line)
    {
        var close = line.LastIndexOf((byte)')');
        if (close < 0) return null;
        char state = default;
        int parent = 0, group = 0;
        ulong own = 0, reaped = 0;
        long start = 0, rss = 0;
        uint flags = 0;
        var field = 3;
        foreach (var part in line[(close + 1)..].Split((byte)' '))
        {
            var token = line[(close + 1)..][part];
            if (token.IsEmpty) continue;
            var ok = true;
            switch (field)
            {
                case 3: ok = token.Length == 1; state = (char)token[0]; break;
                case 4: ok = Whole(token, out parent); break;
                case 5: ok = Whole(token, out group); break;
                case 9: ok = Utf8Parser.TryParse(token, out flags, out var cf) && cf == token.Length; break;
                case 14 or 15: ok = Utf8Parser.TryParse(token, out ulong t, out var ct) && ct == token.Length; own += t; break;
                // Signed in the kernel's own format.
                case 16 or 17: ok = Utf8Parser.TryParse(token, out long r, out var cr) && cr == token.Length; reaped += (ulong)Math.Max(0, r); break;
                case 22: ok = Utf8Parser.TryParse(token, out start, out var cs) && cs == token.Length; break;
                case 24: return Utf8Parser.TryParse(token.TrimEnd((byte)'\n'), out rss, out _) ? new ProcStat(state, parent, group, own, reaped, start, rss, flags) : null;
            }
            if (!ok) return null;
            field++;
        }
        return null;
    }

    private static bool Whole(ReadOnlySpan<byte> token, out int value) =>
        Utf8Parser.TryParse(token, out value, out var used) && used == token.Length;
}
