using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>Which file or folder it is, whatever its path: a bind mount or a second name has another path, and its real path is its own.</summary>
internal readonly record struct FileIdentity(ulong Device, ulong Inode);

/// <summary>What <c>lstat</c> says of a file, with what .NET does not show. A link is looked at itself, never followed.</summary>
/// <param name="Allocated">What it takes up on the disk.</param>
/// <param name="ChangedAt">The later of when its content and when its name, mode or owner changed.</param>
internal readonly record struct FileFacts(ulong Inode, ulong Device, uint Uid, uint Links, ushort Mode, long Size, long Allocated, long ModifiedNs, DateTimeOffset ChangedAt)
{
    public bool IsFolder => (Mode & 0xF000) == 0x4000;
    public bool IsLink => (Mode & 0xF000) == 0xA000;
    public bool IsFile => (Mode & 0xF000) == 0x8000;

    public FileIdentity Identity => new(Device, Inode);

    /// <summary>The same file with the same content, as far as its facts tell.</summary>
    public bool SameAs(FileFacts other) => (Inode, Device, Size, ModifiedNs) == (other.Inode, other.Device, other.Size, other.ModifiedNs);

    /// <summary>Null when there is none of that name.</summary>
    /// <param name="follow">Looks at what a link leads to instead, without asking the server of a network file system, which may never answer.</param>
    /// <exception cref="IOException">It can't be looked at.</exception>
    public static FileFacts? Of(string path, bool follow = false)
    {
        const uint wanted = 0x7FF; // STATX_BASIC_STATS
        var buf = new byte[256];
        if (statx(-100 /* AT_FDCWD */, path, follow ? 0x4000 /* AT_STATX_DONT_SYNC */ : 0x100 /* AT_SYMLINK_NOFOLLOW */, wanted, buf) != 0)
            return Marshal.GetLastPInvokeError() is 2 or 20 /* ENOENT, ENOTDIR */ ? null : throw Failed("looked at");
        var (modified, changed) = (Time(buf, 112), Time(buf, 96));
        return new FileFacts(BitConverter.ToUInt64(buf, 32), BitConverter.ToUInt64(buf, 136), BitConverter.ToUInt32(buf, 20), BitConverter.ToUInt32(buf, 16),
            BitConverter.ToUInt16(buf, 28), BitConverter.ToInt64(buf, 40), BitConverter.ToInt64(buf, 48) * 512, modified,
            DateTimeOffset.UnixEpoch.AddTicks(Math.Max(modified, changed) / 100));
    }

    private static long Time(byte[] buf, int at) => BitConverter.ToInt64(buf, at) * 1_000_000_000 + BitConverter.ToUInt32(buf, at + 8);

    /// <summary>The user this server runs as.</summary>
    public static uint Me => geteuid();

    /// <summary>Gives a file a second name.</summary>
    /// <exception cref="IOException"/>
    public static void Link(string path, string second)
    {
        if (link(path, second) != 0) throw Failed("linked");
    }

    /// <summary>Gives a file, a folder or a link another name, and never takes the name of something that is there.</summary>
    /// <exception cref="IOException"/>
    public static void Rename(string from, string to)
    {
        if (renameat2(-100, from, -100, to, 1 /* RENAME_NOREPLACE */) == 0) return;
        // A file system that can't promise it says EINVAL.
        if (Marshal.GetLastPInvokeError() != 22 || Of(to) is not null || rename(from, to) != 0) throw Failed("renamed");
    }

    /// <summary>Returns once the names in a folder are on the disk.</summary>
    /// <exception cref="IOException"/>
    public static void SyncFolder(string folder)
    {
        var fd = open(folder, 0x80000 /* O_CLOEXEC */);
        if (fd < 0) throw Failed("synced");
        try { if (fsync(fd) != 0) throw Failed("synced"); }
        finally { _ = close(fd); }
    }

    private static IOException Failed(string what) => new($"a file could not be {what}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buf);
    [DllImport("libc", SetLastError = true)]
    private static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string second);
    [DllImport("libc", SetLastError = true)]
    private static extern int renameat2(int fromDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, int toDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);
    [DllImport("libc")]
    private static extern int close(int fd);
    [DllImport("libc")]
    private static extern uint geteuid();
}
