using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// Writes a file that only the current user can read, from the moment it exists.
/// The daemon's auth key, pid file and discovery files used to be created with default
/// permissions and then narrowed with <c>SetUnixFileMode</c>, which Windows skips: there the
/// file inherited whatever <c>%TEMP%</c> allowed, and on every platform the narrowing came after
/// a window in which the content was already on disk.
/// </summary>
public static class OwnerOnlyFile
{
    /// <param name="flushToDisk">Return only once the disk has it: for a file that replaces another by rename.</param>
    public static void WriteAllText(string path, string contents, bool flushToDisk = false)
    {
        using var stream = OperatingSystem.IsWindows() ? CreateWindows(path) : CreateUnix(path);
        var bytes = new UTF8Encoding(false).GetBytes(contents);
        stream.Write(bytes, 0, bytes.Length);
        if (flushToDisk) stream.Flush(flushToDisk: true);
    }

    private static FileStream CreateUnix(string path)
    {
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        // UnixCreateMode applies only when the file is created; an existing file keeps its mode.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return stream;
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindows(string path)
    {
        var user = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The current Windows user has no SID.");

        var security = new FileSecurity();
        // Break inheritance without copying the parent's entries, then allow only this user.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));

        // An existing file keeps its old ACL under FileMode.Create, so replace it explicitly.
        if (File.Exists(path))
            File.Delete(path);

        return FileSystemAclExtensions.Create(new FileInfo(path), FileMode.CreateNew, FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.None, security);
    }
}
