using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BeagleTerm.Utilities;

/// <summary>
/// Whether a recorded local daemon is provably this user's own, before anything is sent to its socket in its name or
/// its process is stopped. Every check must pass; one that cannot be made is a refusal, never a pass:
/// <list type="number">
/// <item>The record carries the daemon's start time, and the live process with that pid has it.</item>
/// <item>The directory the socket (and the discovery file) lives in is this user's and only this user's:
/// not a symbolic link, owned by this user, mode 0700. The one exception is the runtime root the user configured,
/// which the daemon itself accepts when it is the user's and nobody else can write in it
/// (<see cref="PrivateDirectory.EnsureSocketDirectory"/>).</item>
/// <item>The discovery file and the socket are not symbolic links and are owned by this user.</item>
/// <item>The process listening on the socket, as the kernel reports it, is that pid and runs as this user.</item>
/// </list>
/// <para>
/// Why all four. A stop used to take a discovery file at its word: any <c>beagle-term-*</c> folder in the shared temp
/// directory, created by anyone, could name any pid, and the stop then SIGKILLed that process's whole tree. The start
/// time alone does not help (another user can read it from <c>/proc</c>), and neither does the folder alone (a socket
/// can be bound anywhere the file points). Only the kernel's word on who listens ties the record to a process.
/// </para>
/// </summary>
public static class LocalDaemonProof
{
    /// <summary>What the kernel says about the listener on a socket: its pid, and whether it runs as this user.</summary>
    public readonly record struct Peer(int Pid, bool SameUser);

    /// <summary>Test seam: the listener on a socket path, instead of asking the kernel. Null = ask the kernel.</summary>
    internal static Func<string, Peer?>? PeerOverrideForTests;

    /// <summary>
    /// Null when <paramref name="endpoint"/> is provably this user's daemon; otherwise why not, in words for a person.
    /// </summary>
    /// <param name="infoPath">The discovery file the endpoint was read from, when there was one.</param>
    public static string? WhyNotOurs(LocalServerDiscovery.Endpoint endpoint, string? infoPath)
    {
        if (endpoint.StartTimeUtcTicks is not { } recorded)
            return $"pid {endpoint.Pid} has no recorded start time, so it cannot be told from a process that reused the pid";
        if (!StartTimeMatches(endpoint.Pid, recorded))
            return $"pid {endpoint.Pid} is not the recorded process (it is gone, or its start time differs)";

        var socketDir = Path.GetDirectoryName(Path.GetFullPath(endpoint.SocketPath));
        if (string.IsNullOrEmpty(socketDir)) return $"the socket path {endpoint.SocketPath} has no directory";
        if (WhyNotPrivateDirectory(socketDir) is { } dirWhy) return dirWhy;
        if (infoPath is not null)
        {
            var infoDir = Path.GetDirectoryName(Path.GetFullPath(infoPath));
            if (string.IsNullOrEmpty(infoDir)) return $"the discovery file {infoPath} has no directory";
            if (!SamePath(infoDir, socketDir) && WhyNotPrivateDirectory(infoDir) is { } infoDirWhy) return infoDirWhy;
            if (WhyNotOwnedEntry(infoPath, expectSocket: false) is { } infoWhy) return infoWhy;
        }
        // A Windows AF_UNIX socket is a reparse point whose security descriptor is not reliably readable; there the
        // owned directory and the listener's own token (below) are the proof.
        if (!OperatingSystem.IsWindows() && WhyNotOwnedEntry(endpoint.SocketPath, expectSocket: true) is { } sockWhy) return sockWhy;

        var peer = (PeerOverrideForTests ?? KernelPeer)(endpoint.SocketPath);
        if (peer is not { } p) return $"the kernel did not say who listens on {endpoint.SocketPath}";
        if (!p.SameUser) return $"the process listening on {endpoint.SocketPath} runs as another user";
        if (p.Pid != endpoint.Pid) return $"pid {p.Pid} listens on {endpoint.SocketPath}, not the recorded pid {endpoint.Pid}";
        return null;
    }

    /// <summary>
    /// Null when a client may connect to <paramref name="socketPath"/> and send it what clients send (keystrokes, file
    /// contents, the daemon's auth key, a terminal's token): the socket's directory is private
    /// (<see cref="WhyNotPrivateDirectory"/>) and, on Unix, the socket is not a link and is this user's. Otherwise why
    /// not. Called before connecting; <see cref="WhyNotSamePeer"/> after.
    /// </summary>
    /// <remarks>
    /// A daemon refuses to bind in a directory that is not private (<see cref="PrivateDirectory.EnsureSocketDirectory"/>),
    /// but its clients took the path at its word: without <c>XDG_RUNTIME_DIR</c> the directory is a predictable name in
    /// the shared temp directory, and another user who made it first had every client's traffic.
    /// </remarks>
    public static string? WhyNotSafeToConnect(string socketPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(socketPath));
        if (string.IsNullOrEmpty(dir)) return $"the socket path {socketPath} has no directory";
        if (WhyNotPrivateDirectory(dir) is { } dirWhy) return dirWhy;
        if (!OperatingSystem.IsWindows() && WhyNotOwnedEntry(socketPath, expectSocket: true) is { } sockWhy) return sockWhy;
        return null;
    }

    /// <summary>
    /// Null when the process that accepted <paramref name="connected"/> runs as this user. On Linux and macOS the kernel
    /// must say so; on Windows a peer the kernel cannot describe (an older build without <c>SIO_AF_UNIX_GETPEERPID</c>,
    /// an elevated daemon whose token is closed to us) is let through on the owned directory alone, and one it can
    /// describe as another user's is refused.
    /// </summary>
    public static string? WhyNotSamePeer(Socket connected, string socketPath)
    {
        var peer = PeerOf(connected);
        if (peer is { SameUser: false }) return $"the process listening on {socketPath} runs as another user";
        if (peer is null && !OperatingSystem.IsWindows()) return $"the kernel did not say who listens on {socketPath}";
        return null;
    }

    /// <summary>
    /// The daemon's side of <see cref="WhyNotSamePeer"/>: null when the client that connected to its socket may stay,
    /// otherwise why it is refused. A peer the kernel proves to be another user is refused always. One whose user cannot be
    /// read is let through where the socket's own ACL keeps other users out, which is everywhere BeagleTerm makes the
    /// directory (<see cref="PrivateDirectory.EnsureSocketDirectory"/>): it is an ordinary case there, an elevated window
    /// with an ordinary daemon or the reverse. Where others can reach the socket (<paramref name="openToOthers"/>: a runtime
    /// root the user chose, with grants for others), it is refused, because another ordinary user's process looks exactly
    /// like that. A Windows too old to give a peer's process id says so of everybody, which proves nothing of anybody.
    /// On Linux and macOS the 0600 socket in a 0700 directory is the check, and nothing here changes what connects.
    /// </summary>
    public static string? WhyRefuseClient(Socket accepted, Func<bool> openToOthers)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var peer = PeerOf(accepted);
        return WhyRefuseClient(peer, peer is null ? WindowsPeerPid(accepted) : null, peer is null && openToOthers());
    }

    /// <summary>The rule of <see cref="WhyRefuseClient(Socket, Func{bool})"/> over what the kernel said.</summary>
    /// <param name="peer">Null when the peer's user could not be read.</param>
    /// <param name="pid">The peer's process id when it is known though its user is not; null when the kernel gave none.</param>
    internal static string? WhyRefuseClient(Peer? peer, int? pid, bool openToOthers) => peer switch
    {
        { SameUser: false } p => $"process {p.Pid} runs as another user",
        null when pid is { } unread && openToOthers =>
            $"the user of process {unread} could not be read, and other accounts can write in the runtime directory; " +
            "remove their access to it, or set a runtime directory in your profile",
        _ => null,
    };

    /// <summary>Whether the live process <paramref name="pid"/> has the recorded start time (a fresh read).</summary>
    internal static bool StartTimeMatches(int pid, long recordedStartTicks)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            return LocalServerDiscovery.IsRecordedProcess(p, recordedStartTicks) && LocalServerDiscovery.ProcessStartTicks(pid) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Null when <paramref name="dir"/> is a directory only this user can enter (see the class summary).</summary>
    public static string? WhyNotPrivateDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
            return WindowsOwnerIsCurrentUser(dir, directory: true) switch
            {
                true => null,
                false => $"{dir} is owned by another user",
                null => $"the owner of {dir} could not be read",
            };

        if (UnixStat.Lstat(dir) is not { } st) return $"{dir} could not be examined (it is gone, or this system cannot say who owns it)";
        if (st.Type == UnixStat.FileType.Symlink)
        {
            // Only the user's own configured root may be a link (the daemon follows it there too).
            if (!PrivateDirectory.IsConfiguredRuntimeRoot(dir)) return $"{dir} is a symbolic link";
            if (UnixStat.Stat(dir) is not { } target) return $"{dir} points at something that could not be examined";
            st = target;
        }
        if (st.Type != UnixStat.FileType.Directory) return $"{dir} is not a directory";
        if (st.Uid != UnixStat.EffectiveUid) return $"{dir} is owned by another user (uid {st.Uid})";
        var perms = st.Mode & 0x1FF;
        if (perms == 0x1C0) return null; // 0700
        if (PrivateDirectory.IsConfiguredRuntimeRoot(dir) && (perms & 0x12) == 0) return null; // the user's root, no g/o write
        return $"{dir} has mode {Convert.ToString(perms, 8)}, not 0700: another user could have put files in it";
    }

    internal static string? WhyNotOwnedEntry(string path, bool expectSocket)
    {
        if (OperatingSystem.IsWindows())
            return WindowsOwnerIsCurrentUser(path, directory: false) switch
            {
                true => null,
                false => $"{path} is owned by another user",
                null => $"the owner of {path} could not be read",
            };

        if (UnixStat.Lstat(path) is not { } st) return $"{path} could not be examined";
        if (st.Type == UnixStat.FileType.Symlink) return $"{path} is a symbolic link";
        if (expectSocket && st.Type != UnixStat.FileType.Socket) return $"{path} is not a socket";
        if (!expectSocket && st.Type != UnixStat.FileType.Regular) return $"{path} is not a regular file";
        if (st.Uid != UnixStat.EffectiveUid) return $"{path} is owned by another user (uid {st.Uid})";
        return null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // ---- the kernel's word on who listens ----

    /// <summary>Connects to <paramref name="socketPath"/> and asks the kernel who accepted. Null when it cannot say.</summary>
    internal static Peer? KernelPeer(string socketPath)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();
            return PeerOf(socket);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The peer of a connected Unix socket: SO_PEERCRED (Linux), LOCAL_PEERPID + LOCAL_PEERCRED (macOS), SIO_AF_UNIX_GETPEERPID (Windows).</summary>
    internal static Peer? PeerOf(Socket socket)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var cred = new byte[12];
                if (socket.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred) < 12) return null;
                var pid = BinaryPrimitives.ReadInt32LittleEndian(cred.AsSpan(0, 4));
                var uid = BinaryPrimitives.ReadUInt32LittleEndian(cred.AsSpan(4, 4));
                return pid > 0 ? new Peer(pid, uid == UnixStat.EffectiveUid) : null;
            }
            if (OperatingSystem.IsMacOS())
            {
                var pidBuf = new byte[4];
                if (socket.GetRawSocketOption(0 /* SOL_LOCAL */, 2 /* LOCAL_PEERPID */, pidBuf) < 4) return null;
                var xucred = new byte[76]; // u_int cr_version; uid_t cr_uid; short cr_ngroups; gid_t cr_groups[16]
                if (socket.GetRawSocketOption(0 /* SOL_LOCAL */, 1 /* LOCAL_PEERCRED */, xucred) < 8) return null;
                var pid = BinaryPrimitives.ReadInt32LittleEndian(pidBuf);
                var uid = BinaryPrimitives.ReadUInt32LittleEndian(xucred.AsSpan(4, 4));
                return pid > 0 ? new Peer(pid, uid == UnixStat.EffectiveUid) : null;
            }
            if (OperatingSystem.IsWindows())
            {
                return WindowsPeerPid(socket) is { } pid && WindowsProcessUser.IsCurrentUser(pid) is { } same ? new Peer(pid, same) : null;
            }
        }
        catch
        {
            // fall through: the kernel did not say
        }
        return null;
    }

    /// <summary>The process id at the other end (<c>SIO_AF_UNIX_GETPEERPID</c>); null on a Windows that cannot say.</summary>
    [SupportedOSPlatform("windows")]
    private static int? WindowsPeerPid(Socket socket)
    {
        try
        {
            var outBuf = new byte[4];
            // Windows writes the id and reports 0 bytes returned (seen on 10.0.26300): the count says nothing. Taken as "no
            // answer", it left every peer unknown and both ends' check without effect.
            socket.IOControl(unchecked((int)0x58000100), null, outBuf);
            var pid = BinaryPrimitives.ReadInt32LittleEndian(outBuf);
            return pid > 0 ? pid : null;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { return null; }
    }

    // ---- Windows owners ----

    [SupportedOSPlatform("windows")]
    private static bool? WindowsOwnerIsCurrentUser(string path, bool directory)
    {
        try
        {
            var owner = directory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            using var me = WindowsIdentity.GetCurrent();
            if (owner is null || me.User is null) return null;
            // What the user makes while elevated is owned by Administrators, not the user, and an ordinary window must
            // still find it its own: one rule with the daemon's (WindowsOwnerOnly).
            return WindowsOwnerOnly.IsTrustedOwner(owner, me.User) || (me.Owner is { } tokenOwner && owner.Equals(tokenOwner));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a process that started at <paramref name="started"/> did so after <paramref name="at"/> (file times). Both are the
    /// wall clock's, and a start is not moved when the clock is set: so as much later as <paramref name="clock"/> has gone back,
    /// and a second, is not after. No time (0) is not before anything.
    /// </summary>
    internal static bool StartedAfter(long started, long at, WallClock clock) =>
        at > 0 && started - at > TimeSpan.TicksPerSecond + clock.WentBack(DateTime.FromFileTimeUtc(started)).Ticks;

    /// <summary>
    /// Whether <paramref name="pid"/> is this user's and already ran at <paramref name="fileTime"/>: Windows gives the id of an
    /// ended process to a new one. Null when that cannot be read. See <see cref="StartedAfter"/> for how the times compare.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool? RanAsThisUserAt(int pid, long fileTime) => WindowsProcessUser.IsCurrentUser(pid, fileTime);

    [SupportedOSPlatform("windows")]
    private static class WindowsProcessUser
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint TokenQuery = 0x0008;
        private const int TokenUserClass = 1;

        /// <summary>Whether <paramref name="pid"/> runs as this user, and did at <paramref name="ranAt"/> when one is given.
        /// Null when it cannot be read.</summary>
        public static bool? IsCurrentUser(int pid, long? ranAt = null)
        {
            var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero) return null;
            var token = IntPtr.Zero;
            try
            {
                // Through the one handle: the process whose start is read is the one whose user is.
                if (ranAt is { } at)
                {
                    if (!GetProcessTimes(process, out var started, out _, out _, out _)) return null;
                    if (StartedAfter(started, at, WallClock.System)) return false;
                }
                if (!OpenProcessToken(process, TokenQuery, out token)) return null;
                GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var needed);
                if (needed <= 0) return null;
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetTokenInformation(token, TokenUserClass, buffer, needed, out _)) return null;
                    var sidPtr = Marshal.ReadIntPtr(buffer); // TOKEN_USER.User.Sid
                    var sid = new SecurityIdentifier(sidPtr);
                    using var me = WindowsIdentity.GetCurrent();
                    return me.User is { } user && sid.Equals(user);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
                CloseHandle(process);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

/// <summary>
/// <c>lstat</c>/<c>stat</c> with the owner, type and mode .NET does not expose. Linux uses <c>statx</c> (one layout on every
/// architecture); macOS uses the 64-bit-inode <c>struct stat</c> (<c>st_mode</c> at 4, <c>st_uid</c> at 16). Null when the
/// entry is gone or the system cannot answer: the caller treats that as unproven.
/// </summary>
internal static class UnixStat
{
    public enum FileType { Other, Regular, Directory, Symlink, Socket }

    public readonly record struct Info(FileType Type, uint Uid, int Mode);

    public static uint EffectiveUid => geteuid();

    public static Info? Lstat(string path) => Query(path, follow: false);

    public static Info? Stat(string path) => Query(path, follow: true);

    private static Info? Query(string path, bool follow)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var buf = new byte[256];
                const uint wanted = 0x1 | 0x2 | 0x8; // STATX_TYPE | STATX_MODE | STATX_UID
                if (statx(-100 /* AT_FDCWD */, path, follow ? 0 : 0x100 /* AT_SYMLINK_NOFOLLOW */, wanted, buf) != 0) return null;
                if ((BitConverter.ToUInt32(buf, 0) & wanted) != wanted) return null;
                return Make(BitConverter.ToUInt16(buf, 28), BitConverter.ToUInt32(buf, 20));
            }
            if (OperatingSystem.IsMacOS())
            {
                if (Mac(path, follow) is not { } buf) return null;
                return Make(BitConverter.ToUInt16(buf, 4), BitConverter.ToUInt32(buf, 16));
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
        return null;
    }

    private static byte[]? Mac(string path, bool follow)
    {
        var buf = new byte[256];
        var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? (follow ? mac_stat(path, buf) : mac_lstat(path, buf))
            : (follow ? mac_stat64(path, buf) : mac_lstat64(path, buf));
        return rc == 0 ? buf : null;
    }

    /// <summary>macOS: the volume (<c>st_dev</c>) and the number on it (<c>st_ino</c>) of what is at this path, a link itself included.</summary>
    public static (uint Volume, ulong Number)? MacFile(string path)
        => OperatingSystem.IsMacOS() && Mac(path, follow: false) is { } buf ? (BitConverter.ToUInt32(buf, 0), BitConverter.ToUInt64(buf, 8)) : null;

    private static Info Make(int mode, uint uid)
    {
        var type = (mode & 0xF000) switch
        {
            0x8000 => FileType.Regular,
            0x4000 => FileType.Directory,
            0xA000 => FileType.Symlink,
            0xC000 => FileType.Socket,
            _ => FileType.Other,
        };
        return new Info(type, uid, mode & 0xFFF);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, string path, int flags, uint mask, byte[] buf);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int mac_lstat(string path, byte[] buf);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int mac_stat(string path, byte[] buf);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int mac_lstat64(string path, byte[] buf);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int mac_stat64(string path, byte[] buf);
}

/// <summary>
/// A client refused to connect to a local session server's socket, or to keep a connection, because nothing proved it
/// belongs to this user (<see cref="LocalDaemonProof.WhyNotSafeToConnect"/>, <see cref="LocalDaemonProof.WhyNotSamePeer"/>).
/// The message is composed here for the user: what was refused and the check that failed.
/// </summary>
public sealed class UnsafeDaemonSocketException(string socketPath, string why)
    : InvalidOperationException($"Refused to use the session server socket {socketPath}: {why}. " +
        "Remove that directory (or fix its owner and mode to 0700) and start again.")
{
    public string SocketPath { get; } = socketPath;
    public string Why { get; } = why;
}
