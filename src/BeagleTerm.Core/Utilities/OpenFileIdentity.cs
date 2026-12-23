using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.Core.Utilities;

/// <summary>
/// Which file an open handle reads, whatever its length and times are by now: the volume, the file's number on it and when
/// it was made. The number alone is not enough, a file system gives a deleted file's number to the next one made; so where
/// it does not record when a file was made (NFS, some mounts) there is no identity, and nothing may be concluded.
/// </summary>
internal static class OpenFileIdentity
{
    /// <summary>An opaque word, equal only for the same file; null when this system cannot tell.</summary>
    public static string? Of(SafeFileHandle file)
    {
        try
        {
            var id = OperatingSystem.IsWindows() ? Windows(file)
                : OperatingSystem.IsLinux() ? Linux(file)
                : OperatingSystem.IsMacOS() ? Mac(file) : null;
            return id is null ? null : Convert.ToHexStringLower(SHA256.HashData(id).AsSpan(0, 16));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    private static byte[]? Linux(SafeFileHandle file)
    {
        const uint wanted = 0x100 | 0x800; // STATX_INO | STATX_BTIME
        var buf = new byte[256];
        if (statx(file, "", 0x1000 /* AT_EMPTY_PATH */, wanted, buf) != 0) return null;
        if ((BitConverter.ToUInt32(buf, 0) & wanted) != wanted) return null;
        // stx_ino, stx_btime (seconds and nanoseconds), stx_dev_major and stx_dev_minor.
        return [.. buf[32..40], .. buf[80..92], .. buf[136..144]];
    }

    private static byte[]? Mac(SafeFileHandle file)
    {
        var buf = new byte[256];
        var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? mac_fstat(file, buf) : mac_fstat64(file, buf);
        // st_dev, st_ino, st_birthtimespec: zero where the file system records none.
        return rc != 0 || BitConverter.ToInt64(buf, 80) == 0 ? null : [.. buf[0..4], .. buf[8..16], .. buf[80..96]];
    }

    private static byte[]? Windows(SafeFileHandle file)
    {
        var buf = new byte[52]; // BY_HANDLE_FILE_INFORMATION
        if (!GetFileInformationByHandle(file, buf)) return null;
        // FAT numbers a file by its place in the folder, and Windows gives one made again under the same name the old creation time.
        var system = new char[32];
        if (!GetVolumeInformationByHandleW(file, null, 0, 0, 0, 0, system, system.Length)
            || new string(system).TrimEnd('\0') is not ("NTFS" or "ReFS")) return null;
        // ftCreationTime, dwVolumeSerialNumber, nFileIndexHigh and nFileIndexLow.
        return BitConverter.ToInt64(buf, 44) == 0 ? null : [.. buf[4..12], .. buf[28..32], .. buf[44..52]];
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, char[]? name, int nameChars, nint serial, nint component,
        nint flags, [Out] char[] system, int systemChars);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle fd, string path, int flags, uint mask, byte[] buf);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int mac_fstat(SafeFileHandle fd, byte[] buf);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int mac_fstat64(SafeFileHandle fd, byte[] buf);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, byte[] info);
}
