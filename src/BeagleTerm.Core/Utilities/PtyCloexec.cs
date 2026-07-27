using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.Utilities;

/// <summary>
/// Marks a PTY master file descriptor close-on-exec (FD_CLOEXEC).
///
/// Porta.Pty 1.0.7 never sets FD_CLOEXEC on the controller (master) fd it opens
/// via forkpty(). Without it, every subsequently forked shell inherits the
/// master fds of *all other live sessions*. The inherited copy keeps the slave
/// side open, so when a session ends its reader never sees EOF and
/// <c>ReaderStream.ReadAsync</c> hangs forever (observed: 6.5h test hang, orphan
/// shells holding foreign /dev/ptmx fds).
///
/// The upstream-correct fix is fcntl(F_SETFD, FD_CLOEXEC) on the parent branch
/// immediately after forkpty(). We can't patch the native lib without vendoring,
/// so we apply CLOEXEC to each master fd as soon as Porta.Pty hands it back. This
/// closes the leak for every spawn that happens after this one. A small residual
/// window remains between forkpty() inside SpawnAsync and this call if two spawns
/// race; spawns are effectively serialized per session manager, so in practice it
/// does not trigger.
///
/// Porta.Pty's ReaderStream/WriterStream are both <c>PtyStream : FileStream</c>
/// wrapping the same controller fd in a non-owning SafeFileHandle, so the fd is
/// reachable via <see cref="FileStream.SafeFileHandle"/>.
/// </summary>
public static class PtyCloexec
{
    private const int F_GETFD = 1;
    private const int F_SETFD = 2;
    private const int FD_CLOEXEC = 1;

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);

    /// <summary>
    /// Sets FD_CLOEXEC on the master fd backing <paramref name="ptyStream"/>
    /// (a Porta.Pty ReaderStream or WriterStream). No-op on non-Unix platforms
    /// (Windows ConPTY uses HANDLE inheritance lists, not fds) and when the
    /// stream is not a fd-backed FileStream.
    /// </summary>
    /// <returns>true if CLOEXEC was set; false if skipped or the syscall failed.</returns>
    public static bool TryMarkCloexec(Stream? ptyStream)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return false;
        if (ptyStream is not FileStream fs)
            return false;

        SafeFileHandle handle = fs.SafeFileHandle;
        if (handle.IsInvalid || handle.IsClosed)
            return false;

        int fd = (int)handle.DangerousGetHandle();
        int flags = fcntl(fd, F_GETFD, 0);
        if (flags < 0)
            return false;
        if ((flags & FD_CLOEXEC) != 0)
            return true; // already set

        return fcntl(fd, F_SETFD, flags | FD_CLOEXEC) == 0;
    }
}
