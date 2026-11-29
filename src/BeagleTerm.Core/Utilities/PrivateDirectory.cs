namespace BeagleTerm.Utilities;

/// <summary>
/// A directory only the current user can enter, made safe to use even when its path is in a
/// shared place such as <c>/tmp</c>. <c>Directory.CreateDirectory(path, mode)</c> applies the mode
/// only to a directory it CREATES: one that already exists — left by an earlier run, or planted by
/// another user — keeps its owner and its mode, and a symbolic link is followed to wherever it
/// points. Anything written beneath such a directory can be read or swapped by its real owner.
/// </summary>
public static class PrivateDirectory
{
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates <paramref name="path"/> or adopts the one there, leaving it a real directory with
    /// mode 0700 owned by this user. False — and nothing is changed — for a symbolic link, or for a
    /// directory this user cannot narrow (<c>chmod</c> succeeds only for the owner, so that is the
    /// ownership check). On Windows the directory is simply created: per-user temp is per user.
    /// </summary>
    public static bool TryEnsure(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return true;
        }

        try
        {
            var info = new DirectoryInfo(path);
            if (info.LinkTarget is not null) return false;
            if (!info.Exists) Directory.CreateDirectory(path, OwnerOnly);

            // Re-read after the create: a link raced into the path is refused, never followed.
            info = new DirectoryInfo(path);
            if (info.LinkTarget is not null || !info.Exists) return false;
            File.SetUnixFileMode(path, OwnerOnly); // throws for a directory another user owns
            return File.GetUnixFileMode(path) == OwnerOnly;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
