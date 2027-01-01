using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>What kind of place a folder is, for <see cref="ProjectOffer"/>.</summary>
internal enum FolderPlace
{
    /// <summary>A folder that is there.</summary>
    Real,
    /// <summary>It can't be seen now, but that proves nothing: an unmounted or network drive, or no permission to look.</summary>
    Unknown,
    /// <summary>It is gone, from a disk that is here.</summary>
    Missing,
    /// <summary>It is there, in a folder agents and tools make for themselves.</summary>
    AgentWork,
    /// <summary>Under a system temp directory, there or not.</summary>
    Temporary,
}

/// <summary>
/// Where folders are on this host. <see cref="ByPath"/> goes by the path alone; <see cref="Of"/> also looks at the disk, so it
/// never runs on an RPC's thread or under a lock. A folder on a network mount is never touched: a dead server would hold the
/// caller for minutes, and its absence would say nothing.
/// </summary>
internal sealed class FolderPlaces
{
    /// <summary>
    /// Folders under the home directory that agents and tools fill with their own checkouts. One right under it also stands for its
    /// siblings named after it: Claude Code makes <c>~/.claude-empty-XXXXXX</c> where a session's folder has gone.
    /// </summary>
    private static readonly string[] AgentHomes =
    [
        ".cache", ".local/state", ".local/share", ".claude", ".codex", ".gemini", ".copilot", ".cursor", ".agents", ".opencode",
        ".antigravity", ".beagle-term",
    ];

    /// <summary>A folder of this name under the home directory holds throwaway copies.</summary>
    private const string Scratch = "scratch";

    /// <summary>tman's own folder, wherever it is: in a repository, or a Windows one seen from WSL.</summary>
    private const string TmanFolder = ".tman";

    /// <summary>Worktrack checks each task out in <c>&lt;repository&gt;.tasks/&lt;task id&gt;</c>, beside the repository.</summary>
    private const string TaskCopies = ".tasks";

    private static readonly string[] MountParents = ["/mnt", "/media", "/run/media", "/Volumes", "/net"];

    private static readonly HashSet<string> RemoteFileSystems = new(StringComparer.Ordinal)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "9p", "virtiofs", "afs", "ceph", "glusterfs", "autofs", "drvfs", "davfs",
    };

    private readonly IReadOnlyList<string> _tempRoots;
    /// <summary>The home directory: as it is named, and where it really is.</summary>
    private readonly IReadOnlyList<string> _homes;
    private readonly ConcurrentDictionary<string, string> _real = new(StringComparer.Ordinal);
    private readonly Func<string?> _mounts;
    private readonly Func<string?> _fstab;

    /// <param name="tempRoots">The temp directories. One that is a filesystem root, or holds the home directory, is left out.</param>
    /// <param name="home">The user's home directory.</param>
    /// <param name="mounts">What is mounted, as <c>/proc/mounts</c> says it; null for a host without it.</param>
    /// <param name="fstab">What should be mounted, as <c>/etc/fstab</c> says it.</param>
    public FolderPlaces(IEnumerable<string?> tempRoots, string? home, Func<string?>? mounts = null, Func<string?>? fstab = null)
    {
        _homes = BothNames(home).Distinct(StringComparer.Ordinal).ToList();
        _tempRoots = tempRoots.SelectMany(BothNames)
            .Where(t => !IsFileSystemRoot(t) && !_homes.Any(h => Within(h, t)))
            .Distinct(StringComparer.Ordinal).ToList();
        _mounts = mounts ?? (() => null);
        _fstab = fstab ?? (() => null);
    }

    private static IEnumerable<string> BothNames(string? folder) =>
        ProjectRegistry.NormalizeFolder(folder) is { } named ? [named, ProjectRegistry.NormalizeFolder(RepoPaths.RealPath(named))!] : [];

    /// <summary>
    /// Where a folder really is, as far as a look at the disk (<see cref="Look"/>) has found: a repository is known by that, and
    /// a project recorded before that was so may name its folder through a link. Reads no disk; an unknown folder is itself.
    /// </summary>
    public string RealOf(string folder) => _real.GetValueOrDefault(folder, folder);

    /// <summary>This computer's: its temp directories, the user's home, its mounts.</summary>
    public static FolderPlaces ForThisHost()
    {
        List<string?> temp = [Path.GetTempPath()];
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length > 0) temp.Add(Path.Combine(local, "Temp"));
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (windows.Length > 0) temp.Add(Path.Combine(windows, "Temp"));
        }
        else
        {
            temp.AddRange(["/tmp", "/var/tmp", "/private/tmp", "/private/var/tmp", "/private/var/folders", "/var/folders", "/dev/shm", "/run/user"]);
            temp.Add(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));
        }
        return new FolderPlaces(temp, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            () => ReadOrNull("/proc/mounts"), () => ReadOrNull("/etc/fstab"));

        static string? ReadOrNull(string file)
        {
            if (!OperatingSystem.IsLinux()) return null;
            try { return File.ReadAllText(file); }
            catch (Exception) { return null; }
        }
    }

    /// <summary>A temp directory itself, which is nobody's project.</summary>
    public bool IsTempRoot(string folder) => _tempRoots.Any(t => Same(t, folder));

    /// <summary>What the path alone says: <see cref="FolderPlace.Temporary"/>, <see cref="FolderPlace.AgentWork"/> or <see cref="FolderPlace.Real"/>.</summary>
    public FolderPlace ByPath(string folder)
    {
        if (_tempRoots.Any(t => Within(folder, t))) return FolderPlace.Temporary;
        if (IsToolsCopy(folder)) return FolderPlace.AgentWork;
        if (_homes.FirstOrDefault(h => Within(folder, h)) is not { } home) return FolderPlace.Real;
        var under = folder[home.Length..].Replace('\\', '/').Trim('/');
        return AgentHomes.Any(a => under == a || under.StartsWith(a + "/", StringComparison.Ordinal)
                || (!a.Contains('/') && under.StartsWith(a + "-", StringComparison.Ordinal))) || under.Split('/').Contains(Scratch)
            ? FolderPlace.AgentWork : FolderPlace.Real;
    }

    /// <summary>
    /// In a folder a tool makes for its copies wherever the work is. The task id is asked for too, so that a folder of the
    /// user's own that only ends in <c>.tasks</c> stays a project.
    /// </summary>
    private static bool IsToolsCopy(string folder)
    {
        var parts = folder.Split('/', '\\');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == TmanFolder) return true;
            if (i > 0 && IsTaskId(parts[i]) && parts[i - 1].Length > TaskCopies.Length
                && parts[i - 1].EndsWith(TaskCopies, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>A ULID, as Worktrack names a task's folder.</summary>
    private static bool IsTaskId(string name) => name.Length == 26 && name[0] is >= '0' and <= '7' && name.All(char.IsAsciiLetterOrDigit);

    /// <summary>What is mounted now, read once for a whole review.</summary>
    public Look Now() => new(this, MountsIn(_mounts()), MountsIn(_fstab()));

    internal sealed class Look(FolderPlaces places, IReadOnlyList<(string Point, string Type)> mounts, IReadOnlyList<(string Point, string Type)> fstab)
    {
        private readonly Dictionary<string, FolderPlace> _known = new(StringComparer.Ordinal);

        /// <summary>What the folder is now. Reads the disk at most once per folder.</summary>
        public FolderPlace Of(string folder)
        {
            if (_known.TryGetValue(folder, out var known)) return known;
            var place = places.ByPath(folder);
            if (place != FolderPlace.Temporary) place = IsElsewhere(folder) ? FolderPlace.Unknown : Exists(folder) switch
            {
                true => place,
                false => FolderPlace.Missing,
                null => FolderPlace.Unknown,
            };
            if (place is FolderPlace.Real or FolderPlace.AgentWork) RealOf(folder);
            return _known[folder] = place;
        }

        /// <summary>Where the folder really is; one on a drive that is elsewhere is not followed. Remembered for <see cref="FolderPlaces.RealOf"/>.</summary>
        public string RealOf(string folder)
        {
            if (IsElsewhere(folder)) return folder;
            var real = ProjectRegistry.NormalizeFolder(RepoPaths.RealPath(folder))!;
            if (Same(real, folder)) places._real.TryRemove(folder, out _);
            else places._real[folder] = real;
            return real;
        }

        /// <summary>On a drive that is not simply part of this computer: whether the folder is there can't be told from here.</summary>
        private bool IsElsewhere(string folder)
        {
            if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            if (RepoPaths.IsWindowsDrivePath(folder))
            {
                if (!OperatingSystem.IsWindows()) return true;
                try { return new DriveInfo(folder[..2]) is not { DriveType: DriveType.Fixed, IsReady: true }; }
                catch (Exception) { return true; }
            }
            if (MountParents.Any(p => Within(folder, p))) return true;
            var on = mounts.Where(m => Within(folder, m.Point)).OrderByDescending(m => m.Point.Length).FirstOrDefault();
            if (on.Point is not null && (RemoteFileSystems.Contains(on.Type) || on.Type.StartsWith("fuse.", StringComparison.Ordinal))) return true;
            return fstab.Any(f => f.Point.Length > 1 && Within(folder, f.Point) && mounts.All(m => m.Point != f.Point));
        }
    }

    /// <summary>Null when it can't be said: no permission, a disk error.</summary>
    private static bool? Exists(string folder)
    {
        try { return (File.GetAttributes(folder) & FileAttributes.Directory) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception) { return null; }
    }

    private static List<(string, string)> MountsIn(string? table)
    {
        List<(string, string)> found = [];
        foreach (var line in (table ?? "").Split('\n'))
        {
            if (line.StartsWith('#')) continue;
            var fields = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !fields[1].StartsWith('/')) continue;
            var point = WindowsShells.WindowsDrives.Unescape(fields[1]);
            found.Add((point.Length > 1 ? point.TrimEnd('/') : point, fields[2]));
        }
        return found;
    }

    private static bool IsFileSystemRoot(string folder) => folder.TrimEnd('/', '\\') is { Length: 0 } or [_, ':'];

    private static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Same(string a, string b) => string.Equals(a, b, PathCase);

    internal static bool Within(string path, string root)
    {
        if (Same(path, root)) return true;
        var sep = root.Contains('\\') && !root.Contains('/') ? '\\' : '/';
        return path.StartsWith(root.EndsWith(sep) ? root : root + sep, PathCase);
    }
}
