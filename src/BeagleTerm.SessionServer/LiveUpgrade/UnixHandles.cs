using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Porta.Pty;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// The Unix calls a live upgrade needs and .NET does not expose: passing descriptors between
/// processes (<c>SCM_RIGHTS</c>), opening a pidfd for a child, and the raw read/write/signal calls
/// the adopted terminal makes (docs/design/live-upgrade.md).
/// </summary>
/// <remarks>
/// Linux only in this phase. The <c>msghdr</c>/<c>cmsghdr</c> layouts below are Linux's (the same on
/// x64 and arm64); macOS packs both differently and has no <c>SOCK_SEQPACKET</c> for Unix sockets, which
/// is why the handover's preflight refuses it until it has its own framing.
/// </remarks>
[SupportedOSPlatform("linux")]
internal static class UnixHandles
{
    internal const int SolSocket = 1;
    internal const int ScmRights = 1;
    internal const int SoPeerCred = 17;
    internal const int MsgCmsgCloexec = 0x40000000;
    internal const int MsgNoSignal = 0x4000;
    internal const int FGetFd = 1, FSetFd = 2, FGetFl = 3, FSetFl = 4;
    internal const int FdCloexec = 1;
    internal const int ONonblock = 0x800;
    internal const int EIntr = 4, EAgain = 11, EIo = 5, ESrch = 3, EChild = 10;
    internal const int SigHup = 1, SigKill = 9;
    internal const int WNoHang = 1;

    /// <summary>The most descriptors one message carries: below the kernel's <c>SCM_MAX_FD</c> (253).</summary>
    internal const int MaxFdsPerMessage = 200;

    private const long SysPidfdOpen = 434;      // the same number on x86_64 and aarch64
    private const long SysPidfdSendSignal = 424;
    private const nuint PidfdGetInfo = (3u << 30) | (64u << 16) | (0xFFu << 8) | 11; // _IOWR(PIDFS_IOCTL_MAGIC, 11, struct pidfd_info)
    private const ulong PidfdInfoExit = 1 << 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public IntPtr Base;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr
    {
        public IntPtr Name;
        public uint NameLen;
        public IntPtr Iov;
        public nuint IovLen;
        public IntPtr Control;
        public nuint ControlLen;
        public int Flags;
    }

    /// <summary>The kernel's <c>struct pidfd_info</c> as it first was (64 bytes); later ones only grew.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct PidfdInfo
    {
        [FieldOffset(0)] public ulong Mask;
        [FieldOffset(60)] public int ExitStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UCred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [DllImport("libc", SetLastError = true)] private static extern nint sendmsg(int fd, ref MsgHdr msg, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint recvmsg(int fd, ref MsgHdr msg, int flags);
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number, long a1, long a2, long a3, long a4);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, ref PidfdInfo info);
    [DllImport("libc", SetLastError = true)] internal static extern int fcntl(int fd, int cmd, int arg);
    [DllImport("libc", SetLastError = true)] internal static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] internal static extern int dup(int fd);
    [DllImport("libc", SetLastError = true)] internal static extern nint read(int fd, ref byte buffer, nuint count);
    [DllImport("libc", SetLastError = true)] internal static extern nint write(int fd, ref byte buffer, nuint count);
    [DllImport("libc", SetLastError = true)] internal static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] internal static extern int waitpid(int pid, out int status, int options);
    [DllImport("libc", SetLastError = true)] private static extern int getsockopt(int fd, int level, int name, out UCred value, ref uint length);
    [DllImport("libc", SetLastError = true)] internal static extern uint getuid();

    internal static int LastError => Marshal.GetLastPInvokeError();

    /// <summary>A pidfd for <paramref name="pid"/>, or -1 (errno in <see cref="LastError"/>).</summary>
    internal static int PidfdOpen(int pid) => (int)syscall(SysPidfdOpen, pid, 0, 0, 0);

    /// <summary>Signals the process a pidfd names: never a reused pid.</summary>
    internal static int PidfdSendSignal(int pidfd, int signal) => (int)syscall(SysPidfdSendSignal, pidfd, signal, 0, 0);

    /// <summary>What a pidfd can say of how its process ended.</summary>
    internal enum ExitWord
    {
        /// <summary>Not yet: it runs, or it has ended and its parent has not collected it.</summary>
        NotYet,
        /// <summary>Its wait status is known.</summary>
        Told,
        /// <summary>
        /// The kernel no longer finds the process. For good on an older kernel; on a newer one only in the moment the parent
        /// collects it, when the next question is answered.
        /// </summary>
        Gone,
        /// <summary>Never: this kernel tells only the parent (before Linux 6.15).</summary>
        Never,
    }

    /// <summary>
    /// The wait status of the process a pidfd names, asked by whoever holds the pidfd, its parent or not (Linux 6.15+,
    /// <c>PIDFD_INFO_EXIT</c>). The kernel has it once the process has been collected, and keeps it while the pidfd is open.
    /// </summary>
    internal static ExitWord PidfdExitStatus(int pidfd, out int status)
    {
        var info = new PidfdInfo { Mask = PidfdInfoExit };
        int answer;
        do answer = ioctl(pidfd, PidfdGetInfo, ref info);
        while (answer != 0 && LastError == EIntr);
        status = info.ExitStatus;
        if (answer != 0) return LastError == ESrch ? ExitWord.Gone : ExitWord.Never;
        return (info.Mask & PidfdInfoExit) != 0 ? ExitWord.Told : ExitWord.NotYet;
    }

    /// <summary>A wait status as an exit code and the signal, if one ended it: then the code is a shell's, 128 and the signal.</summary>
    internal static (int Code, int Signal) FromWaitStatus(int status) =>
        (status & 0x7f) is var signal and not 0 ? (128 + signal, signal) : ((status >> 8) & 0xff, 0);

    /// <summary>Whether this kernel has pidfds (5.3+), which an adopted terminal's exit watch needs.</summary>
    internal static bool HasPidfd()
    {
        var fd = PidfdOpen(Environment.ProcessId);
        if (fd < 0) return false;
        close(fd);
        return true;
    }

    internal static void SetCloexec(int fd)
    {
        var flags = fcntl(fd, FGetFd, 0);
        if (flags >= 0) fcntl(fd, FSetFd, flags | FdCloexec);
    }

    internal static bool SetNonBlocking(int fd)
    {
        var flags = fcntl(fd, FGetFl, 0);
        return flags >= 0 && fcntl(fd, FSetFl, flags | ONonblock) == 0;
    }

    /// <summary>The peer of a connected Unix socket, as the kernel reports it (<c>SO_PEERCRED</c>).</summary>
    internal static UCred? PeerCredentials(int socketFd)
    {
        uint length = (uint)Marshal.SizeOf<UCred>();
        return getsockopt(socketFd, SolSocket, SoPeerCred, out var cred, ref length) == 0 ? cred : null;
    }

    private static int CmsgAlign(int length) => (length + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
    private static int CmsgHeader => CmsgAlign(IntPtr.Size + 8); // size_t len + int level + int type
    private static int CmsgSpace(int dataLength) => CmsgHeader + CmsgAlign(dataLength);

    /// <summary>
    /// Sends <paramref name="fds"/> with a four-byte count as the message body, so the receiver knows
    /// how many to expect even if the kernel dropped some (it truncates, setting <c>MSG_CTRUNC</c>).
    /// </summary>
    internal static void SendFds(int socketFd, IReadOnlyList<int> fds, Action waitWritable)
    {
        if (fds.Count is 0 or > MaxFdsPerMessage) throw new ArgumentOutOfRangeException(nameof(fds));
        var controlLength = CmsgSpace(fds.Count * sizeof(int));
        var control = Marshal.AllocHGlobal(controlLength);
        var body = Marshal.AllocHGlobal(4);
        var iov = Marshal.AllocHGlobal(Marshal.SizeOf<IoVec>());
        try
        {
            for (var i = 0; i < controlLength; i++) Marshal.WriteByte(control, i, 0);
            // struct cmsghdr { size_t cmsg_len; int cmsg_level; int cmsg_type; } then the fds.
            Marshal.WriteIntPtr(control, 0, (IntPtr)(CmsgHeader + fds.Count * sizeof(int)));
            Marshal.WriteInt32(control, IntPtr.Size, SolSocket);
            Marshal.WriteInt32(control, IntPtr.Size + 4, ScmRights);
            for (var i = 0; i < fds.Count; i++) Marshal.WriteInt32(control, CmsgHeader + i * sizeof(int), fds[i]);
            Marshal.WriteInt32(body, 0, fds.Count);
            Marshal.StructureToPtr(new IoVec { Base = body, Len = 4 }, iov, false);
            var msg = new MsgHdr { Iov = iov, IovLen = 1, Control = control, ControlLen = (nuint)controlLength };
            while (true)
            {
                var sent = sendmsg(socketFd, ref msg, MsgNoSignal);
                if (sent >= 0) return;
                var error = LastError;
                if (error == EIntr) continue;
                // .NET puts a socket it has done async I/O on into non-blocking mode.
                if (error == EAgain) { waitWritable(); continue; }
                throw new IOException($"sendmsg(SCM_RIGHTS) failed: errno {error}");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(iov);
            Marshal.FreeHGlobal(body);
            Marshal.FreeHGlobal(control);
        }
    }

    /// <summary>
    /// Receives one <see cref="SendFds"/> message. Every descriptor arrives close-on-exec. Throws if
    /// fewer arrived than were sent — and closes the ones that did, so nothing leaks into this process.
    /// </summary>
    internal static int[] ReceiveFds(int socketFd, int expected, Action waitReadable)
    {
        if (expected is <= 0 or > MaxFdsPerMessage) throw new ArgumentOutOfRangeException(nameof(expected));
        var controlLength = CmsgSpace(expected * sizeof(int));
        var control = Marshal.AllocHGlobal(controlLength);
        var body = Marshal.AllocHGlobal(4);
        var iov = Marshal.AllocHGlobal(Marshal.SizeOf<IoVec>());
        try
        {
            for (var i = 0; i < controlLength; i++) Marshal.WriteByte(control, i, 0);
            Marshal.WriteInt32(body, 0, 0);
            Marshal.StructureToPtr(new IoVec { Base = body, Len = 4 }, iov, false);
            var msg = new MsgHdr { Iov = iov, IovLen = 1, Control = control, ControlLen = (nuint)controlLength };
            nint got;
            while (true)
            {
                got = recvmsg(socketFd, ref msg, MsgCmsgCloexec);
                if (got >= 0) break;
                var error = LastError;
                if (error == EIntr) continue;
                if (error == EAgain) { waitReadable(); continue; }
                break;
            }
            if (got < 0) throw new IOException($"recvmsg(SCM_RIGHTS) failed: errno {LastError}");
            if (got == 0) throw new EndOfStreamException("the handover socket closed before the descriptors arrived");

            var received = new List<int>();
            if (msg.ControlLen >= (nuint)CmsgHeader)
            {
                var length = (int)Marshal.ReadIntPtr(control, 0);
                var level = Marshal.ReadInt32(control, IntPtr.Size);
                var type = Marshal.ReadInt32(control, IntPtr.Size + 4);
                if (level == SolSocket && type == ScmRights)
                {
                    var count = (length - CmsgHeader) / sizeof(int);
                    for (var i = 0; i < count; i++) received.Add(Marshal.ReadInt32(control, CmsgHeader + i * sizeof(int)));
                }
            }
            var announced = Marshal.ReadInt32(body, 0);
            if (received.Count != expected || announced != expected)
            {
                foreach (var fd in received) close(fd);
                throw new IOException($"expected {expected} descriptors, the message announced {announced} and carried {received.Count}");
            }
            return received.ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(iov);
            Marshal.FreeHGlobal(body);
            Marshal.FreeHGlobal(control);
        }
    }
}

/// <summary>
/// Porta.Pty's shared epoll poller (<c>Porta.Pty.Unix.PtyPoller</c>), reached by reflection so an
/// adopted terminal reads with exactly the machinery a spawned one does: a pending read holds no
/// thread, and cancelling it cancels the wait, never a read already under way. Pinned to the
/// Porta.Pty version in the project file by <c>LiveUpgradeBindingTests</c>; when it does not bind,
/// <see cref="IsBound"/> is false and the handover's preflight refuses rather than fall back to
/// reads that cannot be stopped.
/// </summary>
internal static class PortaPoller
{
    private static readonly Type? PollerType = typeof(IPtyConnection).Assembly.GetType("Porta.Pty.Unix.PtyPoller");
    private static readonly object? Instance = PollerType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
    private static readonly Func<int, CancellationToken, Task>? Readable = Bind("WaitReadableAsync");
    private static readonly Func<int, CancellationToken, Task>? Writable = Bind("WaitWritableAsync");
    private static readonly MethodInfo? UnregisterMethod = PollerType?.GetMethod("Unregister", BindingFlags.Instance | BindingFlags.NonPublic);

    private static Func<int, CancellationToken, Task>? Bind(string name)
    {
        if (Instance is null) return null;
        var method = PollerType!.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, [typeof(int), typeof(CancellationToken)]);
        return method is null ? null : (Func<int, CancellationToken, Task>)Delegate.CreateDelegate(typeof(Func<int, CancellationToken, Task>), Instance, method);
    }

    internal static bool IsBound => Readable is not null && Writable is not null && UnregisterMethod is not null;

    internal static Task WaitReadableAsync(int fd, CancellationToken ct) => Readable!(fd, ct);
    internal static Task WaitWritableAsync(int fd, CancellationToken ct) => Writable!(fd, ct);

    internal static void Unregister(int fd)
    {
        try { UnregisterMethod?.Invoke(Instance, [fd]); }
        catch (Exception ex) { ServerLog.Log($"live-upgrade: poller unregister of fd {fd} failed: {ex.GetType().Name}"); }
    }
}
