using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One command's terminal: a pseudo-terminal the daemon opens itself, with NO process of its own, that each program of
/// the command that needs a terminal runs on in turn (<see cref="SessionHostTerminal"/>). <c>clear &amp;&amp; htop</c> is two
/// programs on one screen, as in any terminal; a <c>for</c> loop's <c>vim</c>s share it the same way.
/// <para>
/// Presented as an <see cref="IPtyConnection"/>, so everything downstream - <see cref="ManagedProcess"/>, its screen
/// emulator, <c>process.attach</c>, input, resize - is the PTY path every other terminal takes. It "exits" when its command
/// ends (<see cref="Close"/>), with the status of the last program that ran on it.
/// </para>
/// <para>
/// Each program is started as <c>sh -c 'exec setsid -c "$@" &lt;tty &gt;tty 2&gt;&amp;1'</c>: a new session whose controlling
/// terminal and foreground process group is the slave, so the line discipline's Ctrl+C, Ctrl+Z and window-size changes
/// reach it as they would in a terminal emulator. The <c>sh</c> .NET starts is not a process-group leader, so
/// <c>setsid</c> does not fork and the program keeps that pid: its exit status is the program's (128+N for a signal),
/// and a stop is <c>kill(-pid)</c>. The daemon holds the slave open between programs, so the master never reads EOF
/// while the command runs. Linux only (util-linux or busybox <c>setsid -c</c>); elsewhere <see cref="TryOpen"/> says no
/// and ps-bash runs the program on pipes as before.
/// </para>
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class CommandTerminal : IPtyConnection
{
    private readonly int _master;
    private readonly int _slave;
    private readonly FileStream _reader;
    private readonly FileStream _writer;
    private readonly ManualResetEventSlim _closed = new(false);
    private volatile int _pid = -1;
    private int _exitCode;
    private int _state; // 0 open, 1 closed, 2 disposed

    private CommandTerminal(int master, int slave, string slavePath)
    {
        _master = master;
        _slave = slave;
        SlavePath = slavePath;
        // Two descriptors, one per direction: a FileStream is not safe for a read and a write at once.
        _reader = new FileStream(new SafeFileHandle(master, ownsHandle: false), FileAccess.Read, 1, isAsync: false);
        _writer = new FileStream(new SafeFileHandle(Dup(master), ownsHandle: true), FileAccess.Write, 1, isAsync: false);
    }

    /// <summary>The slave device each program opens as its stdin, stdout and stderr (<c>/dev/pts/N</c>).</summary>
    public string SlavePath { get; }

    /// <summary>A new terminal of <paramref name="cols"/> x <paramref name="rows"/>, or null where none can be made.</summary>
    public static CommandTerminal? TryOpen(int cols, int rows, Action<string>? log = null)
    {
        if (!OperatingSystem.IsLinux() || SetsidPath is null) return null;
        int master = -1, slave = -1;
        try
        {
            master = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
            if (master < 0 || grantpt(master) != 0 || unlockpt(master) != 0)
                throw new IOException($"posix_openpt: errno {Marshal.GetLastPInvokeError()}");
            var name = new byte[128];
            if (ptsname_r(master, name, (nuint)name.Length) != 0) throw new IOException("ptsname_r failed");
            var path = System.Text.Encoding.ASCII.GetString(name, 0, Array.IndexOf(name, (byte)0));
            slave = open(path, O_RDWR | O_NOCTTY | O_CLOEXEC);
            if (slave < 0) throw new IOException($"open {path}: errno {Marshal.GetLastPInvokeError()}");
            var terminal = new CommandTerminal(master, slave, path);
            terminal.Resize(cols, rows);
            return terminal;
        }
        catch (Exception ex)
        {
            if (slave >= 0) close(slave);
            if (master >= 0) close(master);
            log?.Invoke($"command terminal: cannot open one ({ex.Message}); programs run on pipes");
            return null;
        }
    }

    /// <summary><c>setsid</c> where it is, once; null when the host has none (the terminal is then never offered).</summary>
    internal static string? SetsidPath { get; } = new[] { "/usr/bin/setsid", "/bin/setsid", "/usr/sbin/setsid", "/sbin/setsid" }
        .FirstOrDefault(File.Exists);

    /// <summary>
    /// Runs <paramref name="path"/> on this terminal and returns its exit status; blocks until it ends. A cancel of
    /// <paramref name="stop"/> ends its process group: SIGTERM, then SIGKILL after <paramref name="grace"/>.
    /// </summary>
    public int Run(string path, IReadOnlyList<string> args, string? cwd, IReadOnlyDictionary<string, string?> environment,
        CancellationToken stop, TimeSpan grace)
    {
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        // $1 is the tty: a shell variable, never exported, so the program's environment does not carry it.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("t=$1; shift; exec \"$0\" -c \"$@\" <\"$t\" >\"$t\" 2>&1");
        psi.ArgumentList.Add(SetsidPath!);
        psi.ArgumentList.Add(SlavePath);
        psi.ArgumentList.Add(path);
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Home when none (or a missing one) was named, never the daemon's own working directory (/).
        psi.WorkingDirectory = !string.IsNullOrEmpty(cwd) && Directory.Exists(cwd) ? cwd : BeagleTerm.Utilities.LaunchDirectory.ForChildren();
        psi.Environment.Clear();
        foreach (var (k, v) in environment) if (v is not null) psi.Environment[k] = v;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"cannot start {path}");
        _pid = process.Id;
        try
        {
            using var onStop = stop.Register(() => Signal(process.Id, SIGTERM));
            while (!process.WaitForExit(200))
            {
                if (stop.IsCancellationRequested && !process.WaitForExit((int)grace.TotalMilliseconds))
                {
                    Signal(process.Id, SIGKILL);
                    process.WaitForExit();
                    break;
                }
            }
            process.WaitForExit();
            return _exitCode = process.ExitCode;
        }
        finally { _pid = -1; }
    }

    /// <summary>The command has ended: the terminal "exits" with the last program's status, and its output drains.</summary>
    public void Close()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
        // Closing the slave lets the master read EOF/EIO once the last program's output is read: the pump ends there.
        close(_slave);
        _closed.Set();
        ProcessExited?.Invoke(this, PipeProcessConnection.MakeExitedArgs(_exitCode));
    }

    private static void Signal(int pid, int sig)
    {
        // The program leads its own session and process group (setsid): the group takes the signal, children included.
        BeagleTerm.Utilities.UnixSignal.SendToGroupOrProcess(pid, sig);
    }

    public Stream ReaderStream => _reader;
    public Stream WriterStream => _writer;
    public int Pid => _pid;
    public int ExitCode => _exitCode;
    public event EventHandler<PtyExitedEventArgs>? ProcessExited;

    public bool WaitForExit(int milliseconds) => _closed.Wait(milliseconds);

    public void Resize(int cols, int rows)
    {
        if (Volatile.Read(ref _state) == 2 || cols <= 0 || rows <= 0) return;
        var size = new WinSize { Rows = (ushort)rows, Cols = (ushort)cols };
        ioctl(_master, TIOCSWINSZ, ref size);
    }

    /// <summary>Resize with the window's pixel size (<see cref="PtyWinsize"/>). False when nothing was set.</summary>
    internal bool Resize(int cols, int rows, ushort xPixels, ushort yPixels)
    {
        if (Volatile.Read(ref _state) == 2 || cols <= 0 || rows <= 0) return false;
        var size = new WinSize { Rows = (ushort)rows, Cols = (ushort)cols, XPixel = xPixels, YPixel = yPixels };
        return ioctl(_master, TIOCSWINSZ, ref size) == 0;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the master. Throws <see cref="ObjectDisposedException"/> once disposed. Only for
    /// a caller a dispose waits for (the read loop's end) or a call that is harmless on a closed number.
    /// </summary>
    internal bool WithMaster(Func<int, bool> action)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == 2, this);
        return action(_master);
    }

    /// <summary>The foreground process group of the terminal (<c>tcgetpgrp</c> on the master), or -1.</summary>
    internal int ForegroundGroup()
    {
        if (Volatile.Read(ref _state) == 2) return -1;
        return tcgetpgrp(_master);
    }

    public void Kill()
    {
        if (_pid is var pid and > 0) Signal(pid, SIGKILL);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, 2) == 2) return;
        Kill();
        if (!_closed.IsSet) { close(_slave); _closed.Set(); }
        try { _writer.Dispose(); } catch { }
        try { _reader.Dispose(); } catch { }
        close(_master);
    }

    private static int Dup(int fd)
    {
        var copy = fcntl(fd, F_DUPFD_CLOEXEC, 0);
        if (copy < 0) throw new IOException($"dup: errno {Marshal.GetLastPInvokeError()}");
        return copy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    private const int O_RDWR = 2, O_NOCTTY = 0x100, O_CLOEXEC = 0x80000, F_DUPFD_CLOEXEC = 1030;
    private const int SIGKILL = BeagleTerm.Utilities.UnixSignal.SIGKILL, SIGTERM = BeagleTerm.Utilities.UnixSignal.SIGTERM;
    private const ulong TIOCSWINSZ = 0x5414;

    [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ptsname_r(int fd, byte[] buf, nuint len);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int tcgetpgrp(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int cmd, int arg);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, ulong request, ref WinSize size);
}
