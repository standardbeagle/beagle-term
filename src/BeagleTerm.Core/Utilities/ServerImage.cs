using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// The local session daemon's own copy of its build, on Windows (docs/design/live-upgrade.md §10.5).
///
/// <para>
/// Windows refuses to rename a directory while a process has a file inside it mapped, and a running daemon maps
/// every assembly it has loaded. A daemon run from the install directory therefore pinned it: the installer's swap
/// was refused, it fell back to stopping the daemon, and a live upgrade could never happen on a real install (found
/// by the install test on a Windows box; every unit and CI test ran the daemon from a build output nobody renames).
/// So the installed daemon runs from <c>&lt;ServerImageDirectory&gt;/&lt;fingerprint&gt;/</c> instead — one copy per
/// build, like the PTY host's — and the install directory is free to be swapped while it runs.
/// </para>
///
/// <para>
/// What is copied is the daemon's part of the install: everything except the payloads the GUI pushes to WSL/SSH
/// hosts (<c>session-server/</c>) and the window's web assets (<c>wwwroot/</c>), about a fifth of the install.
/// The image names its install in <see cref="SourceMarker"/>, which is how an installer finds the daemons of its
/// own install, and how the daemon hands its terminals the install's tools (<see cref="ToolDirectory"/>) rather than
/// the image's, which a later sweep removes. An image is removed only when nothing runs from it: a rename of the
/// whole directory is refused while any process has a file in it mapped, so a sweep that cannot rename it leaves it
/// alone — never a partial delete under a running daemon.
/// </para>
/// </summary>
public static class ServerImage
{
    /// <summary>The file in an image that names the install it was copied from.</summary>
    public const string SourceMarker = ".image-source";

    /// <summary>The top-level directories of an install the daemon never uses.</summary>
    internal static readonly string[] Excluded = ["session-server", "wwwroot"];

    private const string DaemonDll = "BeagleTerm.SessionServer.dll";
    private const string DaemonExe = "BeagleTerm.SessionServer.exe";
    private const string StagingPrefix = ".staging-";
    private const string SweepPrefix = ".sweep-";

    /// <summary>
    /// Whether <paramref name="dir"/> is an installed app (the GUI beside the daemon), the only layout that runs from
    /// an image. A build output or a test directory has no <c>BeagleTerm.exe</c> beside the daemon and runs in place.
    /// </summary>
    public static bool IsInstall(string dir) =>
        File.Exists(Path.Combine(dir, DaemonDll)) && File.Exists(Path.Combine(dir, "BeagleTerm.exe"));

    /// <summary>
    /// The session server in <paramref name="dir"/> of a Windows build: its own program when the .NET runtime ships beside it
    /// (the machine may have no <c>dotnet</c>, and <c>dotnet exec</c> refuses such a build), else its dll, for <c>dotnet exec</c>.
    /// </summary>
    internal static string ProgramIn(string dir) =>
        Path.Combine(dir, File.Exists(Path.Combine(dir, "coreclr.dll")) && File.Exists(Path.Combine(dir, DaemonExe)) ? DaemonExe : DaemonDll);

    /// <summary>
    /// The daemon to start for the install at <paramref name="installDir"/> (<see cref="ProgramIn"/>): on Windows, its image's (made when
    /// missing); elsewhere, for an image itself, or when the image cannot be made, the daemon in <paramref name="installDir"/>. Never throws.
    /// </summary>
    public static string DaemonPathFor(string installDir, Action<string>? log = null)
    {
        var inPlace = ProgramIn(installDir);
        if (!OperatingSystem.IsWindows() || !IsInstall(installDir) || Disabled || SourceOf(installDir) is not null) return inPlace;
        try
        {
            var image = Prepare(installDir, BeagleTermPaths.ServerImageDirectory, log);
            SweepFormer(BeagleTermPaths.FormerServerImageDirectory, BeagleTermPaths.ServerImageDirectory, log);
            return ProgramIn(image);
        }
        catch (Exception ex)
        {
            log?.Invoke($"server image: could not prepare one for {installDir} ({ex.GetType().Name}: {ex.Message}); running the daemon from the install, which an install cannot swap while it runs");
            return inPlace;
        }
    }

    /// <summary><c>BEAGLE_SERVER_IMAGE=off</c> runs the daemon from the install, as before images.</summary>
    public static bool Disabled =>
        Environment.GetEnvironmentVariable("BEAGLE_SERVER_IMAGE")?.Trim().ToLowerInvariant() is "off" or "0" or "false";

    /// <summary>
    /// Makes (or finds) the image of <paramref name="installDir"/> under <paramref name="root"/> and returns its
    /// directory, then removes images nothing runs from. <see cref="ProgramCopy"/> makes it, so an image that is used is
    /// complete, also when Windows would not have the new folder renamed.
    /// </summary>
    public static string Prepare(string installDir, string root, Action<string>? log = null) => Prepare(installDir, root, log, steps: null);

    internal static string Prepare(string installDir, string root, Action<string>? log, ProgramCopy.Steps? steps)
    {
        installDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var files = FilesOf(installDir);
        var fingerprint = Fingerprint(installDir, files);
        var target = Path.Combine(root, fingerprint);
        var names = files.ConvertAll(f => f.Relative);
        if (IsComplete(target, installDir, names))
        {
            Sweep(root, keep: fingerprint, log);
            return target;
        }

        Directory.CreateDirectory(root);
        long bytes = files.Sum(f => f.Length);
        var free = FreeBytes(root);
        if (free is { } f0 && f0 < bytes + bytes / 10 + 64L * 1024 * 1024)
            throw new IOException($"not enough free space in {root} for the server image ({bytes / (1024 * 1024)} MB needed, {f0 / (1024 * 1024)} MB free)");

        var staging = Path.Combine(root, StagingPrefix + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8]);
        ProgramCopy.Make(installDir, names, DaemonDll, target, staging, log,
            notes: new Dictionary<string, string> { [SourceMarker] = installDir }, steps);
        if (!IsComplete(target, installDir, names))
            throw new IOException($"the server image {target} is incomplete after the copy");
        log?.Invoke($"server image: copied {files.Count} files ({bytes / (1024 * 1024)} MB) of {installDir} to {target}");
        Sweep(root, keep: fingerprint, log);
        return target;
    }

    /// <summary>The install an image was copied from, or null when <paramref name="dir"/> is not an image.</summary>
    public static string? SourceOf(string dir)
    {
        try
        {
            var marker = Path.Combine(dir, SourceMarker);
            return File.Exists(marker) ? File.ReadAllText(marker).Trim() : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Where this process's terminals find the install's tools (<c>bctl</c>, the tmux shim, the agent plugin):
    /// the install an image was copied from when this process runs from one and it is there — it outlives the image,
    /// which is swept once a newer build has taken over — else <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public static string ToolDirectory
    {
        get
        {
            var self = AppContext.BaseDirectory;
            return SourceOf(self) is { Length: > 0 } source && Directory.Exists(source) ? source : self;
        }
    }

    /// <summary>
    /// Removes the images (and leftover staging copies) under <paramref name="root"/> that nothing runs from, keeping
    /// <paramref name="keep"/>. An image is first renamed aside, which Windows refuses while any process has a file
    /// in it mapped; only a renamed one is deleted.
    /// </summary>
    public static void Sweep(string root, string keep, Action<string>? log = null) => Sweep(root, keep, _ => true, log);

    /// <summary>Removes the program copies under <paramref name="root"/> that nothing runs from, and nothing that is not a copy.</summary>
    internal static void SweepCopies(string root, Action<string>? log = null) => Sweep(root, keep: "", IsCopy, log);

    /// <summary>A folder with one of our programs in it, or one a copy or a sweep left half done.</summary>
    private static bool IsCopy(string dir) =>
        Path.GetFileName(dir) is var name && (name.StartsWith(StagingPrefix, StringComparison.Ordinal) || name.StartsWith(SweepPrefix, StringComparison.Ordinal))
        || Directory.EnumerateFiles(dir, "BeagleTerm.*.dll").Any();

    private static void Sweep(string root, string keep, Func<string, bool> removable, Action<string>? log)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try { if (!removable(dir)) continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; } // gone meanwhile, or not ours to read
            var name = Path.GetFileName(dir);
            if (string.Equals(name, keep, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith(StagingPrefix, StringComparison.Ordinal) && StagedByLiveProcess(dir, name)) continue;
            if (ProgramCopy.IsBeingFilled(dir)) continue;
            var aside = name.StartsWith(SweepPrefix, StringComparison.Ordinal)
                ? dir
                : Path.Combine(root, SweepPrefix + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                if (!ReferenceEquals(aside, dir)) Directory.Move(dir, aside);
            }
            catch (IOException) { continue; }                 // a daemon runs from it
            catch (UnauthorizedAccessException) { continue; }
            try
            {
                Directory.Delete(aside, recursive: true);
                log?.Invoke($"server image: removed {name}, which nothing runs from");
            }
            catch (Exception ex) { log?.Invoke($"server image: could not remove {aside}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// After copies moved to <paramref name="now"/>: removes those in <paramref name="former"/> that nothing runs from, and the
    /// folder once it is empty. One a daemon still runs from goes at a later start. Never throws.
    /// </summary>
    public static void SweepFormer(string former, string now, Action<string>? log = null)
    {
        static string Full(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        if (string.Equals(Full(former), Full(now), StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (!Directory.Exists(former)) return;
            SweepCopies(former, log);
            if (!Directory.EnumerateFileSystemEntries(former).Any()) Directory.Delete(former);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"program copies: could not clear {former} ({ex.GetType().Name}); trying again at the next start");
        }
    }

    internal readonly record struct ImageFile(string Relative, long Length, DateTime WrittenUtc);

    internal static List<ImageFile> FilesOf(string installDir)
    {
        var list = new List<ImageFile>();
        foreach (var path in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(installDir, path);
            var top = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (rel.Contains(Path.DirectorySeparatorChar) || rel.Contains(Path.AltDirectorySeparatorChar))
            {
                if (Excluded.Any(e => string.Equals(e, top, StringComparison.OrdinalIgnoreCase))) continue;
            }
            if (rel.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || ProgramCopy.IsOwnFile(rel) || rel == SourceMarker) continue;
            var info = new FileInfo(path);
            list.Add(new ImageFile(rel, info.Length, info.LastWriteTimeUtc));
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Relative.Replace('\\', '/'), b.Relative.Replace('\\', '/')));
        return list;
    }

    /// <summary>
    /// Names a build by its files' paths, sizes and write times (and the install it came from): reading ~100 MB at
    /// every start to hash contents would cost more than the copy it decides on, and an install writes new files.
    /// </summary>
    internal static string Fingerprint(string installDir, IReadOnlyList<ImageFile> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(installDir.ToLowerInvariant() + "\n"));
        foreach (var f in files)
            sha.AppendData(Encoding.UTF8.GetBytes($"{f.Relative.Replace('\\', '/')}\n{f.Length}\n{f.WrittenUtc.Ticks}\n"));
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    private static bool IsComplete(string target, string installDir, IReadOnlyList<string> files) =>
        ProgramCopy.IsWhole(target, installDir, files)
        && string.Equals(SourceOf(target), installDir, StringComparison.OrdinalIgnoreCase);

    private static bool StagedByLiveProcess(string dir, string name)
    {
        var rest = name[StagingPrefix.Length..];
        var dash = rest.IndexOf('-');
        // Builds before the name carried a process id: a new one may still be being filled.
        if (dash <= 0 || !int.TryParse(rest[..dash], out var pid))
            return DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) < TimeSpan.FromHours(1);
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static long? FreeBytes(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch (Exception) { return null; }
    }
}
