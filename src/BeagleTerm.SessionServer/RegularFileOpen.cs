using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.SessionServer;

/// <summary>The path names something that is not a regular file (a FIFO, a socket, a write-only FIFO nobody reads).</summary>
internal sealed class NotARegularFileException() : IOException("Path is not a regular file");

/// <summary>
/// Opens an EXISTING file without ever blocking on what it turns out to be. A FIFO (any user can
/// <c>mkfifo</c> one where the daemon reads: a worktree, a templates folder) made <c>open(2)</c> wait,
/// synchronously, until a writer or reader appeared — a request's chain and a thread-pool thread stuck
/// for good. On Unix the open is non-blocking and an unseekable result (FIFO, socket) is refused; a
/// regular file ignores <c>O_NONBLOCK</c>. Windows has no such files in a directory tree.
///
/// <para>
/// Seekable is not the same as regular: a character device such as <c>/dev/null</c> seeks. A caller
/// that must read only regular files also refuses what it cannot measure (a zero length, a directory);
/// see <c>AgentTemplateStore</c>. Shared by <c>GitRpcHandler</c> and the template store so the flag
/// constants and the rule live once.
/// </para>
/// </summary>
internal static class RegularFileOpen
{
    public static SafeFileHandle Open(string fullPath, FileAccess access, FileShare windowsShare, FileOptions windowsOptions)
    {
        if (OperatingSystem.IsWindows())
            return File.OpenHandle(fullPath, FileMode.Open, access, windowsShare, windowsOptions);

        var mac = OperatingSystem.IsMacOS();
        int nonBlock = mac ? 0x4 : 0x800, cloExec = mac ? 0x1000000 : 0x80000, noCtty = mac ? 0x20000 : 0x100;
        var flags = (access == FileAccess.Read ? 0 : 1) | nonBlock | cloExec | noCtty;
        var fd = open(fullPath, flags);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            // ENXIO: a write-only open of a FIFO nobody reads. Not a regular file either.
            if (errno == 6) throw new NotARegularFileException();
            throw new IOException($"open failed (errno {errno})");
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (lseek(fd, 0, 1 /* SEEK_CUR */) < 0)
        {
            handle.Dispose();
            throw new NotARegularFileException();
        }
        return handle;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern long lseek(int fd, long offset, int whence);
}
