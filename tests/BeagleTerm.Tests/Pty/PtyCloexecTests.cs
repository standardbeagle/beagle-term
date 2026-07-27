using System.Runtime.InteropServices;
using BeagleTerm.Utilities;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Verifies PtyCloexec sets FD_CLOEXEC on a fd-backed FileStream — the property
/// that stops Porta.Pty master fds from leaking into shells forked for other
/// sessions. Uses a plain pipe(2) (which leaves CLOEXEC clear) as a stand-in for
/// the PTY master fd so the test is deterministic and needs no real PTY spawn.
/// </summary>
public class PtyCloexecTests
{
    private const int F_GETFD = 1;
    private const int FD_CLOEXEC = 1;

    [DllImport("libc", SetLastError = true)]
    private static extern int pipe(int[] fds);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [SkippableFact]
    public void TryMarkCloexec_SetsCloexec_OnFdThatLacksIt()
    {
        // fcntl/pipe semantics are Unix-only; the cloexec fix is a no-op elsewhere. Use a VISIBLE
        // skip (not a silent early return that reports green with zero assertions on Windows/CI).
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "fcntl/pipe are Unix-only — cloexec is a no-op on this OS");

        var fds = new int[2];
        Assert.Equal(0, pipe(fds)); // plain pipe(2): both fds have CLOEXEC clear
        try
        {
            // Precondition: the read fd starts WITHOUT close-on-exec, exactly like
            // the Porta.Pty master fd we are fixing.
            Assert.Equal(0, fcntl(fds[0], F_GETFD, 0) & FD_CLOEXEC);

            using var fs = new FileStream(
                new SafeFileHandle((IntPtr)fds[0], ownsHandle: false), FileAccess.Read);

            Assert.True(PtyCloexec.TryMarkCloexec(fs));

            // Postcondition: close-on-exec is now set, so a future fork+exec will
            // not inherit this fd.
            Assert.NotEqual(0, fcntl(fds[0], F_GETFD, 0) & FD_CLOEXEC);
        }
        finally
        {
            close(fds[0]);
            close(fds[1]);
        }
    }

    [SkippableFact]
    public void TryMarkCloexec_IsIdempotent_WhenCloexecAlreadySet()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "fcntl/pipe are Unix-only — cloexec is a no-op on this OS");

        var fds = new int[2];
        Assert.Equal(0, pipe(fds));
        try
        {
            using var fs = new FileStream(
                new SafeFileHandle((IntPtr)fds[0], ownsHandle: false), FileAccess.Read);

            Assert.True(PtyCloexec.TryMarkCloexec(fs)); // sets it
            Assert.True(PtyCloexec.TryMarkCloexec(fs)); // already set → still true
            Assert.NotEqual(0, fcntl(fds[0], F_GETFD, 0) & FD_CLOEXEC);
        }
        finally
        {
            close(fds[0]);
            close(fds[1]);
        }
    }

    [Fact]
    public void TryMarkCloexec_ReturnsFalse_ForNonFdStreamOrNull()
    {
        Assert.False(PtyCloexec.TryMarkCloexec(null));
        Assert.False(PtyCloexec.TryMarkCloexec(new MemoryStream()));
    }
}
