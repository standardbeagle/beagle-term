using System.Collections.Concurrent;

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

    internal static readonly TimeSpan SearchEvery = TimeSpan.FromMinutes(1);
    private const int MaxFound = 256;
    private static readonly ConcurrentDictionary<string, (string Path, string File, long At)> Found = new(StringComparer.Ordinal);

    /// <summary>
    /// The file to start for a program named without a folder ("git"). On Unix .NET looks for it beside the running
    /// program, in this process's current folder, then on PATH, whatever folder the child is given: that fails when the
    /// current folder is gone, and otherwise can start a file of that name in the user's project. This is the same
    /// lookup without the current folder. A program found nowhere is named beside the running program, so that the start
    /// fails with "no such file" instead of searching again.
    /// <para>
    /// The place found is kept (a PATH can have a thousand entries, and git is started many times a minute) for as long as PATH is the same and
    /// the program is there, and no longer than <see cref="SearchEvery"/>: another copy may have come earlier on PATH.
    /// </para>
    /// </summary>
    public static string Program(string name)
    {
        if (OperatingSystem.IsWindows() || name.Length == 0 || name.Contains('/')) return name;
        const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (Found.TryGetValue(name, out var known) && known.Path == path && Environment.TickCount64 - known.At < SearchEvery.TotalMilliseconds && IsProgram(known.File)) return known.File;
        var beside = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "/", name);
        var onPath = path.Split(':')
            .Where(dir => dir.StartsWith('/')) // a relative or empty entry means the current folder again
            .Select(dir => Path.Combine(dir, name));
        if (onPath.Prepend(beside).FirstOrDefault(IsProgram) is not { } file) return beside;
        // Names can come from users; those in use are few.
        if (Found.Count >= MaxFound) Found.Clear();
        Found[name] = (path, file, Environment.TickCount64);
        return file;

        static bool IsProgram(string file)
        {
            try { return File.Exists(file) && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & execute) != 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>
    /// The working directory of the session server daemon and the helper processes it keeps beside it (runspace
    /// hosts, a live upgrade's successor): <c>/</c> on Unix, the system drive's root on Windows. Outside every user
    /// project, on purpose.
    /// <para>
    /// Developer tools find "their" processes by working directory. agnt's duplicate scanner, for one, groups
    /// same-named commands (<c>dotnet</c>, <c>node</c>, …) whose working directory is under the project it was
    /// started for and SIGTERMs all but the lowest pid, without checking it started them. Started from <c>~</c>, its
    /// project was <c>~</c>, and a daemon launched in <c>~</c> (as every remote one was) was killed with every
    /// terminal it held. A daemon in <c>/</c> is under no project. Not the install directory, which a working directory
    /// pins on Windows (see above), and not the data directory, which tests and instances create and delete.
    /// </para>
    /// <para>
    /// Nothing the daemon starts for the user runs here: a session starts at the user's home
    /// (<see cref="ForChildren"/>) or the folder it was asked for, and every fallback in the daemon names home, never
    /// the process's own working directory.
    /// </para>
    /// </summary>
    public static string ForDaemon()
    {
        if (!OperatingSystem.IsWindows()) return "/";
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        return !string.IsNullOrEmpty(root) && Directory.Exists(root) ? root : ForChildren();
    }

    /// <summary>
    /// Moves a daemon into <see cref="ForDaemon"/> when its launcher did not start it there (an older GUI, a live
    /// upgrade started by an older daemon, a hand-run <c>--daemon</c>). Every launcher in this repository names the
    /// directory at launch, so a scanner never sees the daemon anywhere else; this is the backstop. Best effort.
    /// </summary>
    public static void EnterDaemonDirectory()
    {
        try
        {
            Environment.CurrentDirectory = ForDaemon();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A daemon that cannot leave its directory still serves.
        }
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
