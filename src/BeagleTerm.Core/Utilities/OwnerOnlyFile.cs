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

    /// <summary>Puts new content in the place of a file's, whole or not at all: who reads it meanwhile sees the old one.</summary>
    public static void ReplaceAllText(string path, string contents)
    {
        // Its own name: two servers can write one file at the same moment.
        var fresh = $"{path}.{Guid.NewGuid():N}.new";
        try
        {
            WriteAllText(fresh, contents, flushToDisk: true);
            WithReaders(() => File.Move(fresh, path, overwrite: true));
        }
        catch
        {
            try { File.Delete(fresh); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Windows neither replaces nor deletes a file somebody has open, and a reader has one open for a moment.</summary>
    public static void WithReaders(Action change)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && tries < 20 && (ex is UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070020) })) { Thread.Sleep(10); }
        }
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
