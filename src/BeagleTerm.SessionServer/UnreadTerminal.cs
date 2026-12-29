using System.Runtime.InteropServices;
using BeagleTerm.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The two things <see cref="UnreadTyping"/> asks a terminal: whether what is typed shows right now, and, once nobody
/// holds it any more, which typed bytes it still keeps. Linux only, and only a terminal whose master this daemon holds
/// (not one a PTY host keeps). macOS would need its own ioctl numbers and has not been tried; Windows' console gives a
/// terminal's owner neither its mode nor its unread keys.
/// </summary>
internal static class UnreadTerminal
{
    // Linux termios: c_iflag, c_oflag, c_cflag, c_lflag (uint each), c_line, c_cc[32], speeds.
    private const int LocalFlags = 12, ControlCharacters = 17;
    private const uint Istrip = 0x20, Inlcr = 0x40, Igncr = 0x80, Icrnl = 0x100, Iuclc = 0x200, Iutf8 = 0x4000;
    private const uint Isig = 0x1, Icanon = 0x2, Echo = 0x8, Noflsh = 0x80, Extproc = 0x10000;
    private const int VTime = 5, VMin = 6;
    /// <summary>c_cc index and its usual key: ^C ^\ DEL ^U ^D ^Z.</summary>
    private static readonly (int Index, byte Key)[] UsualKeys =
        [(0, 0x03), (1, 0x1c), (2, 0x7f), (3, 0x15), (4, 0x04), (10, 0x1a)];
    /// <summary>VEOL and VEOL2: a second key that ends a line. None is 0, or 0xFF (Porta.Pty), which no text holds.</summary>
    private static readonly int[] ExtraLineEnds = [11, 16];

    /// <summary>What the terminal does with a key now. <see cref="TypingMode.Unknown"/> where that cannot be read.</summary>
    public static TypingMode Mode(IPtyConnection connection)
    {
        var mode = TypingMode.Unknown;
        WithMaster(connection, master =>
        {
            var termios = new byte[TermiosBytes];
            if (tcgetattr(master, termios) == 0) mode = Read(termios);
            return true;
        });
        return mode;
    }

    internal static TypingMode Read(byte[] termios)
    {
        var input = BitConverter.ToUInt32(termios, 0);
        var local = BitConverter.ToUInt32(termios, LocalFlags);
        var standard = (local & Isig) != 0 && (local & (Noflsh | Extproc)) == 0
            && (input & Icrnl) != 0 && (input & (Istrip | Inlcr | Igncr | Iuclc)) == 0
            && UsualKeys.All(k => termios[ControlCharacters + k.Index] == k.Key)
            && ExtraLineEnds.All(i => termios[ControlCharacters + i] is 0 or 0xff);
        return new TypingMode(true, (local & Icanon) != 0 && (local & Echo) != 0, standard, (input & Iutf8) != 0)
            { HidesLine = (local & (Icanon | Echo)) == Icanon };
    }

    /// <summary>
    /// The bytes the terminal still holds, a half-typed line included, and the output nobody had read (the echo of the
    /// last keys). Null when they cannot be read. ONLY for a terminal whose last holder has closed it — its master has
    /// read end of file: a program still holding it could read the same bytes. It takes them out of the terminal.
    /// </summary>
    public static (byte[] Unread, byte[] Output)? Drain(IPtyConnection connection)
    {
        (byte[], byte[])? drained = null;
        WithMaster(connection, master =>
        {
            var slave = ioctl(master, TiocgPtPeer, ReadWrite | NoCtty | NonBlock | CloseOnExec);
            if (slave < 0) return false;
            try
            {
                // A write to the master is worked off later: asking whether the other side can be read waits for that,
                // and only then is all of its echo on its way out.
                Readable(slave);
                var output = new List<byte>();
                var buffer = new byte[4096];
                while (output.Count < MostOutput && Readable(master))
                {
                    var n = read(master, buffer, (nuint)buffer.Length);
                    if (n <= 0) break;
                    output.AddRange(buffer.AsSpan(0, (int)n));
                }

                // Out of line mode, so a line without its Enter can be read too.
                var termios = new byte[TermiosBytes];
                if (tcgetattr(slave, termios) != 0) return false;
                var local = BitConverter.ToUInt32(termios, LocalFlags) & ~(Icanon | Echo | Isig);
                BitConverter.TryWriteBytes(termios.AsSpan(LocalFlags), local);
                termios[ControlCharacters + VTime] = termios[ControlCharacters + VMin] = 0;
                if (tcsetattr(slave, 0, termios) != 0) return false;

                var unread = new List<byte>();
                while (unread.Count < MostUnread)
                {
                    var n = read(slave, buffer, (nuint)buffer.Length);
                    if (n <= 0) break;
                    unread.AddRange(buffer.AsSpan(0, (int)n));
                }
                drained = (unread.ToArray(), output.ToArray());
                return true;
            }
            finally { close(slave); }
        });
        return drained;
    }

    /// <summary>How many typed bytes wait in the terminal for its program. Null when that can't be told. Takes nothing out.</summary>
    public static int? Unread(IPtyConnection connection)
    {
        int? count = null;
        WithMaster(connection, master =>
        {
            var slave = ioctl(master, TiocgPtPeer, ReadWrite | NoCtty | NonBlock | CloseOnExec);
            if (slave < 0) return false;
            try
            {
                Readable(slave); // waits for a write that is still being worked off, see Drain
                var waiting = 0;
                if (ioctl(slave, Fionread, ref waiting) != 0) return false;
                count = waiting;
                return true;
            }
            finally { close(slave); }
        });
        return count;
    }

    private const int TermiosBytes = 64, MostOutput = 1 << 20, MostUnread = 1 << 17;

    private static bool WithMaster(IPtyConnection connection, Func<int, bool> action)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            return connection switch
            {
                CommandTerminal terminal => terminal.WithMaster(action),
                LiveUpgrade.AdoptedPtyConnection adopted => adopted.WithMaster(action),
                _ => PortaDescriptor.Of(connection)?.With(action) ?? false,
            };
        }
        catch (ObjectDisposedException) { return false; }
    }

    private static bool Readable(int fd)
    {
        var asked = new PollFd { Fd = fd, Events = PollIn };
        return poll(ref asked, 1, 0) > 0 && (asked.Returned & PollIn) != 0;
    }

    private const ulong TiocgPtPeer = 0x5441, Fionread = 0x541B;
    private const int ReadWrite = 2, NoCtty = 0x100, NonBlock = 0x800, CloseOnExec = 0x80000;
    private const short PollIn = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events, Returned; }

    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, ref int value);
    [DllImport("libc", SetLastError = true)] private static extern int poll(ref PollFd fds, nuint count, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buffer, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport("libc", SetLastError = true)] private static extern int tcsetattr(int fd, int when, byte[] termios);
}
