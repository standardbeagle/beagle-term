using System.Management.Automation;
using System.Runtime.InteropServices;
using Microsoft.PowerShell.Commands;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.PowerShell;

/// <summary>
/// A file or folder on Windows that is no link of any kind, which is nearly every row of a listing. PowerShell's
/// <c>Mode</c>, <c>LinkType</c> and .NET's <c>LinkTarget</c> each open the file to find that out; here it is opened once.
/// The answers are the ones those members give. Anything else (a link, a file that cannot be opened, a member the user's
/// own type data replaced, another system) is not answered here and is read as usual.
/// </summary>
internal sealed class UnlinkedFile
{
    private readonly PSObject _file;

    private UnlinkedFile(PSObject file) => _file = file;

    /// <summary>Null when <paramref name="file"/> is a link, or may be one.</summary>
    internal static UnlinkedFile? Of(PSObject file)
    {
        if (!OperatingSystem.IsWindows() || file.BaseObject is not FileSystemInfo info) return null;
        try
        {
            // The attributes came with the folder's listing. A file that is gone has every bit set, this one too.
            var attributes = info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
            // A folder cannot have a second hard link.
            return (attributes & FileAttributes.Directory) != 0 || HasOneName(info.FullName) ? new UnlinkedFile(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>The value of <paramref name="member"/> where it follows from the file being no link.</summary>
    internal bool TryRead(PSPropertyInfo member, out object? value)
    {
        value = null;
        switch (member.Name)
        {
            case "Mode" when IsPowerShells(member, typeof(FileSystemProvider)):
                value = FileSystemProvider.ModeWithoutHardLink(_file);
                return true;
            case "LinkType" when IsPowerShells(member, typeof(InternalSymbolicLinkLinkCodeMethods)):
            case "LinkTarget" when member.MemberType == PSMemberTypes.Property:
                return true;
            default:
                return false;
        }
    }

    private static bool IsPowerShells(PSPropertyInfo member, Type owner) =>
        member is PSCodeProperty { GetterCodeReference: { } getter } && getter.DeclaringType == owner;

    private static bool HasOneName(string path)
    {
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        // No access is asked for: the file's contents are not touched, and one that is in use opens too.
        using var handle = CreateFileW(path, 0, shareAll, 0, openExisting, backupSemantics | openReparsePoint, 0);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks == 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}
