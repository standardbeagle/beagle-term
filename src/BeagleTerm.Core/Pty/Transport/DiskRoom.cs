using System.Globalization;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The room a download may use on the disk it writes to: what is free, less a reserve the computer keeps. Asked before a
/// download starts and again while it writes, by single files and folders alike.
/// </summary>
internal sealed class DiskRoom
{
    /// <summary>Always left free, so a download of any size cannot fill the system disk to zero.</summary>
    internal const long Reserve = 256L * 1024 * 1024;

    private readonly Func<long> _free;

    /// <param name="path">A path on the disk to be written; it need not exist yet.</param>
    /// <param name="free">Replaces the disk's own answer (tests pretend it is full).</param>
    public DiskRoom(string path, Func<long>? free = null) => _free = free ?? (() => FreeAt(path));

    /// <summary>Free bytes now, or -1 when the system does not say: the write itself then says if the disk fills.</summary>
    public long Free => _free();

    /// <summary>False when <paramref name="bytes"/> more would leave less than the reserve; <paramref name="free"/> is what is there now.</summary>
    public bool HasRoomFor(long bytes, out long free)
    {
        free = Free;
        return free < 0 || bytes <= free - Reserve;
    }

    /// <summary>"3 GB and 1 GB is free (256 MB is always kept free)", the end of both refusals' sentence.</summary>
    internal static string Describe(long needed, long free)
        => $"{FormatBytes(needed)} and {FormatBytes(Math.Max(0, free))} is free " +
           $"({FormatBytes(Reserve)} is always kept free)";

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0
            ? $"{bytes} B"
            : value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static long FreeAt(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            // On Unix a drive is named by any path on it: the root would answer for "/" when Downloads is another disk.
            // A folder that does not exist yet is on its nearest existing parent's disk.
            while (!Directory.Exists(full) && Path.GetDirectoryName(full) is { Length: > 0 } parent) full = parent;
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    /// <summary>
    /// The write failure a full disk (or quota) produces: ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL / ERROR_DISK_QUOTA_EXCEEDED
    /// on Windows, ENOSPC / EDQUOT on Unix, whose IOException carries the raw errno.
    /// </summary>
    internal static bool IsDiskFull(Exception ex)
    {
        if (ex is not IOException io) return false;
        if (OperatingSystem.IsWindows()) return (io.HResult & 0xFFFF) is 0x70 or 0x27 or 1295;
        return io.HResult == 28 || io.HResult == (OperatingSystem.IsMacOS() ? 69 : 122);
    }
}
