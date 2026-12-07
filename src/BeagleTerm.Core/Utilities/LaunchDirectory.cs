namespace BeagleTerm.Utilities;

/// <summary>
/// The working directory BeagleTerm's own processes run in: never the install directory.
///
/// <para>
/// Every child a process starts inherits its working directory — the daemon from the window, shells, tman, ssh and
/// the WebView from the daemon or the window — and on Windows a working directory is an open handle on that directory.
/// A window started with the install directory as its working directory (Explorer double-clicking the exe, a
/// shortcut naming it, a scheduled task told so) therefore pinned the install directory through its whole process
/// tree, and the next install could not move it aside. The launchers no longer name it (install-windows.ps1's
/// shortcut, push-windows-apply.ps1's tasks, the crash dialog's relaunch, the web host restart), and the processes
/// leave it themselves at start-up (<see cref="LeaveInstallDirectory"/>) for every launcher that still does.
/// </para>
/// <para>
/// Nothing in BeagleTerm reads a file relative to the working directory: packaged files are found through
/// <see cref="AppContext.BaseDirectory"/>, and a session's directory is the session's own, starting at home.
/// </para>
/// </summary>
public static class LaunchDirectory
{
    /// <summary>The working directory to give a process BeagleTerm starts: the user's home, else the temp directory.</summary>
    public static string ForChildren()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrEmpty(home) && Directory.Exists(home) ? home : Path.GetTempPath();
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or a directory below it.</summary>
    public static bool IsInside(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return p.Equals(r, comparison)
            || p.StartsWith(r + Path.DirectorySeparatorChar, comparison)
            || p.StartsWith(r + Path.AltDirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Moves this process out of its own install directory (<see cref="AppContext.BaseDirectory"/>) when it was started
    /// inside it, so nothing it starts inherits a hold on that directory. A working directory anywhere else is the
    /// caller's and is left alone. Best effort: a failure leaves the process where it was.
    /// </summary>
    public static void LeaveInstallDirectory()
    {
        try
        {
            if (!IsInside(Environment.CurrentDirectory, AppContext.BaseDirectory)) return;
            Environment.CurrentDirectory = ForChildren();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Staying in the install directory costs the next install its fast path, never this process anything.
        }
    }
}
