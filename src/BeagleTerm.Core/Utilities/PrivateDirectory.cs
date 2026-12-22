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
    /// <see cref="TryEnsure"/>, or an <see cref="UnauthorizedAccessException"/> that names the path
    /// and what is wrong with it. For a directory that holds a socket, a pid file or a key: an
    /// adopted directory another user owns lets that user swap the socket for their own and read
    /// whatever the next client sends, so refusing to start is the only safe answer.
    /// </summary>
    /// <remarks>
    /// On Windows a directory whose ACL cannot be set (a FAT volume, a redirected folder on a share that withholds the right)
    /// is used, with a warning: it holds this user's data, nothing connects to it, and refusing would take the vault or
    /// a paste away from someone who had it. A socket's directory is never let off (<see cref="EnsureSocketDirectory"/>).
    /// </remarks>
    public static void Ensure(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var (state, why) = WindowsOwnerOnly.Ensure(path);
            if (state == WindowsOwnerOnly.State.Private) return;
            if (state == WindowsOwnerOnly.State.Refused || !Directory.Exists(path)) throw NotPrivateOnWindows(path, why);
            WarnOnce(path, $"{path} could not be limited to this user ({why}); other accounts that can open it can read what is in it");
            return;
        }
        if (!TryEnsure(path))
            throw new UnauthorizedAccessException(
                $"{path} must be a directory only this user can enter (mode 0700, owned by this user, " +
                "not a symbolic link); it is not, and cannot be made one. Remove it, or set another runtime directory.");
    }

    /// <summary>
    /// The directory a socket binds in. Usually one BeagleTerm owns, and <see cref="Ensure"/> applies.
    /// But the default instance binds directly IN a configured runtime root (<c>runtime=</c>,
    /// <see cref="SocketPathBuilder"/>), and that directory is the user's, not ours: it may be a
    /// symbolic link they made (to <c>/dev/shm/me</c>, say) or a 0755 directory other tools use.
    /// Narrowing it to 0700 would break those tools and refusing the link would stop the daemon,
    /// so a user-chosen root is CHECKED, never changed: created 0700 if missing, its link followed,
    /// and refused only if this user does not own it or another user could write in it — the two
    /// things that would let someone else replace the socket.
    /// </summary>
    public static void EnsureSocketDirectory(string path)
    {
        if (IsConfiguredRuntimeRoot(path)) EnsureUserChosen(path);
        else if (OperatingSystem.IsWindows())
        {
            var (state, why) = WindowsOwnerOnly.Ensure(path);
            if (state != WindowsOwnerOnly.State.Private) throw NotPrivateOnWindows(path, why);
        }
        else Ensure(path);
    }

    /// <summary>
    /// Whether another account can reach a socket in <paramref name="path"/>: only ever in a runtime root the user chose, which
    /// is used as it is. Unix refuses such a root outright.
    /// </summary>
    public static bool IsOpenToOthers(string path) =>
        OperatingSystem.IsWindows() && IsConfiguredRuntimeRoot(path) && WindowsOwnerOnly.OthersReachASocketIn(path);

    private static UnauthorizedAccessException NotPrivateOnWindows(string path, string? why) =>
        new($"{path} must be a folder only this user can open, and it cannot be made one: {why}. Remove it, or set another runtime directory.");

    private static void WarnOnce(string path, string message)
    {
        if (WarnedPaths.TryAdd(path, 0)) (Warn ?? (m => Core.Utilities.CoreLog.Note("PrivateDirectory", m)))(message);
    }

    /// <summary>
    /// Where a warning about a user-chosen runtime root goes (the daemon points it at its log). Null: <see cref="Core.Utilities.CoreLog"/>.
    /// </summary>
    public static Action<string>? Warn { get; set; }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> WarnedPaths =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static bool IsConfiguredRuntimeRoot(string path) =>
        BeagleTermPaths.RuntimeRoot(PathSettings.Current) is { } root && SamePath(root, path);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// A directory the user chose: created owner-only when absent, otherwise left exactly as it is
    /// and refused (with the reason) only when it is not this user's or others may write in it. On Windows a grant to
    /// others is logged, not refused (<see cref="WindowsOwnerOnly.CheckUserChosen"/> says why).
    /// </summary>
    internal static void EnsureUserChosen(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var check = WindowsOwnerOnly.CheckUserChosen(path);
            if (check.Refusal is { } why)
                throw new UnauthorizedAccessException($"{why}; the daemon's socket would be open to others. Fix it, or set another runtime directory.");
            if (check.Warning is { } warning)
                WarnOnce(path, $"{warning}: another account could replace the socket there. Using it, as configured, and refusing " +
                    "clients whose user cannot be read (a window run as administrator is one). Remove that grant, or set a runtime " +
                    "directory in your profile, to keep them out.");
            return;
        }

        if (!Directory.Exists(path)) Directory.CreateDirectory(path, OwnerOnly);
        var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        if (!Directory.Exists(target))
            throw new UnauthorizedAccessException($"The runtime directory {path} points at {target}, which is not a directory.");

        var mode = File.GetUnixFileMode(target);
        try
        {
            // Setting the mode it already has changes nothing, and succeeds only for the owner.
            File.SetUnixFileMode(target, mode);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(
                $"The runtime directory {path} belongs to another user; a socket there could be replaced by them. Set a directory of your own.");
        }
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new UnauthorizedAccessException(
                $"Other users can write in the runtime directory {path} (mode {Convert.ToString((int)mode, 8)}), so they could replace " +
                "the socket. Remove group/other write from it (chmod go-w), or set another runtime directory.");
    }

    /// <summary>
    /// Creates <paramref name="path"/> or adopts the one there, leaving it a real directory with
    /// mode 0700 owned by this user. False — and nothing is changed — for a symbolic link, or for a
    /// directory this user cannot narrow (<c>chmod</c> succeeds only for the owner, so that is the
    /// ownership check). On Windows the same holds through the ACL (<see cref="WindowsOwnerOnly"/>): one grant, this
    /// user's, nothing inherited, and a link or junction refused.
    /// </summary>
    public static bool TryEnsure(string path)
    {
        if (OperatingSystem.IsWindows()) return WindowsOwnerOnly.TryEnsure(path);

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
