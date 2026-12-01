using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.PowerShell;

/// <summary>
/// NTFS directory junctions (mount-point reparse points), which any user may make — unlike a
/// symbolic link, which needs a privilege. .NET has no API for them.
/// </summary>
internal static class WindowsJunction
{
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    /// <summary>
    /// Makes <paramref name="junctionPath"/> (which must not exist) a junction to the existing
    /// directory <paramref name="targetDirectory"/>. False, leaving nothing behind, when it cannot
    /// (not NTFS, a network share, no rights).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool TryCreate(string junctionPath, string targetDirectory)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (!Directory.Exists(target)) return false;
        try
        {
            Directory.CreateDirectory(junctionPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var ok = false;
        try
        {
            using var handle = CreateFileW(junctionPath, GenericWrite, 0, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) return false;
            var buffer = MountPointBuffer(target);
            ok = DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
            return ok;
        }
        finally
        {
            if (!ok) TryRemove(junctionPath);
        }
    }

    /// <summary>
    /// Removes the junction itself, never what it points at: a reparse point is deleted as a link.
    /// A plain directory is left alone (it is not one of ours).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void TryRemove(string junctionPath)
    {
        try
        {
            var info = new DirectoryInfo(junctionPath);
            if (!info.Exists) return;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !info.EnumerateFileSystemInfos().Any())
                info.Delete(recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>REPARSE_DATA_BUFFER for a mount point: substitute name <c>\??\target</c>, print name <c>target</c>.</summary>
    internal static byte[] MountPointBuffer(string target)
    {
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        // Both names are NUL-terminated in the path buffer; the lengths exclude the terminator.
        var pathBufferLength = substitute.Length + 2 + print.Length + 2;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(IoReparseTagMountPoint);
            writer.Write((ushort)(8 + pathBufferLength)); // ReparseDataLength: the four offsets/lengths + the path buffer
            writer.Write((ushort)0);                      // Reserved
            writer.Write((ushort)0);                      // SubstituteNameOffset
            writer.Write((ushort)substitute.Length);      // SubstituteNameLength
            writer.Write((ushort)(substitute.Length + 2)); // PrintNameOffset
            writer.Write((ushort)print.Length);           // PrintNameLength
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
        }
        return stream.ToArray();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[] lpInBuffer,
        int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);
}
