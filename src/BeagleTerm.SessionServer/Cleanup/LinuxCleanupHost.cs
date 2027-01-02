using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>The real host on Linux (WSL and SSH hosts too), from <c>/proc</c>. What another user's processes have open can't be seen from here.</summary>
internal sealed partial class LinuxCleanupHost : ICleanupHost
{
    private const string Deleted = " (deleted)";
    private static readonly HashSet<string> Claude = ["claude", "claude.exe", "claude-code"];
    private readonly string _proc;

    private LinuxCleanupHost(string proc) => _proc = proc;

    /// <summary>Null where a process's open files can't be seen: nothing is cleaned up there.</summary>
    public static LinuxCleanupHost? Create(string proc = "/proc")
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(Path.Combine(proc, "self"))) return null;
        try { return FileFacts.Of("/") is null ? null : new(proc); }
        // A C library without statx (before glibc 2.28): whose a file is can't be told.
        catch (Exception ex) when (ex is EntryPointNotFoundException or IOException) { return null; }
    }

    public OpenFiles Open()
    {
        var paths = new List<string>();
        var opened = new HashSet<FileIdentity>();
        foreach (var pid in Pids())
        {
            var dir = Dir(pid);
            foreach (var link in (string[])["cwd", "root", "exe"]) AddOpened(Path.Combine(dir, link));
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd"))) AddOpened(fd);
                foreach (var line in File.ReadLines(Path.Combine(dir, "maps")))
                    if (line.IndexOf('/') is var at and >= 0) Add(line[at..]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // gone meanwhile, or another user's
        }
        var locked = new HashSet<ulong>();
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(_proc, "net", "unix")).Skip(1))
                if (line.IndexOf(" /", StringComparison.Ordinal) is var at and >= 0) Add(line[(at + 1)..]);
            // What is mounted in a folder is not the folder's to go with it.
            foreach (var line in File.ReadLines(Path.Combine(_proc, "self", "mountinfo")))
                if (line.Split(' ') is { Length: > 4 } f) Add(Octal().Replace(f[4], m => $"{(char)Convert.ToInt32(m.Groups[1].Value, 8)}"));
            foreach (var line in File.ReadLines(Path.Combine(_proc, "locks")))
                if (Lock().Match(line) is { Success: true } m && ulong.TryParse(m.Groups[1].Value, out var inode)) locked.Add(inode);
        }
        catch (UnauthorizedAccessException ex) { throw new IOException("the sockets and locks can't be read", ex); }
        return new OpenFiles(paths, locked, opened);

        // The link of /proc leads to the open file itself, also where its path means another one here.
        void AddOpened(string link)
        {
            if (Target(link) is not ['/', ..] target) return;
            Add(target);
            try { if (FileFacts.Of(link, follow: true) is { } facts) opened.Add(facts.Identity); }
            catch (IOException) { } // another user's
        }

        void Add(string? path)
        {
            if (path is ['/', ..]) paths.Add(path.EndsWith(Deleted, StringComparison.Ordinal) ? path[..^Deleted.Length] : path);
        }
    }

    public IReadOnlyList<ClaudeProcess> Claudes()
    {
        var found = new List<ClaudeProcess>();
        foreach (var pid in Pids())
        {
            var dir = Dir(pid);
            try
            {
                var args = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0');
                string[] words = [.. args.Take(4), File.ReadAllText(Path.Combine(dir, "comm")).Trim(), Plain(Target(Path.Combine(dir, "exe"))) ?? ""];
                if (!words.Any(w => w.Split('/').Any(Claude.Contains))) continue;
                found.Add(new ClaudeProcess(pid, StartedAt(pid), [.. TranscriptTrim.Uuid().Matches(string.Join(' ', args)).Select(m => m.Value)],
                    Plain(Target(Path.Combine(dir, "cwd"))), Named: false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // gone meanwhile, or another user's
        }
        return found;
    }

    public ProcessBirth? Process(int pid) => ProcStat.Of(pid, _proc) is { } stat ? new ProcessBirth(stat.Start, LocalServerDiscovery.ProcessStartTicks(pid)) : null;

    public int? FullPercent(string path)
    {
        // f_blocks, f_bfree, f_bavail, f_files and f_ffree are the 3rd to the 7th of the longs a statvfs begins with, on every 64-bit Linux.
        var buf = new ulong[32];
        if (statvfs(path, buf) != 0 || buf[2] == 0) return null;
        var size = 100 * (buf[2] - buf[3]) / Math.Max(1, buf[2] - buf[3] + buf[4]);
        var files = buf[5] == 0 ? 0 : 100 * (buf[5] - buf[6]) / buf[5];
        return (int)Math.Max(size, files);
    }

    private DateTimeOffset? StartedAt(int pid) => LocalServerDiscovery.ProcessStartTicks(pid) is { } ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    private IEnumerable<int> Pids()
    {
        try { return [.. ProcFile.Pids(_proc)]; }
        catch (UnauthorizedAccessException ex) { throw new IOException("the process table can't be read", ex); }
    }

    private string Dir(int pid) => Path.Combine(_proc, pid.ToString(CultureInfo.InvariantCulture));

    private static string? Plain(string? path) => path?.EndsWith(Deleted, StringComparison.Ordinal) == true ? path[..^Deleted.Length] : path;

    /// <summary>A link's own text: .NET would make a path of <c>pipe:[1]</c>.</summary>
    private static string? Target(string link)
    {
        var buf = new byte[4096];
        var n = readlink(link, buf, buf.Length);
        return n > 0 ? Encoding.UTF8.GetString(buf, 0, (int)n) : null;
    }

    [GeneratedRegex(@"\s[0-9a-f]+:[0-9a-f]+:(\d+)\s", RegexOptions.CultureInvariant)]
    private static partial Regex Lock();
    [GeneratedRegex(@"\\([0-7]{3})", RegexOptions.CultureInvariant)]
    private static partial Regex Octal();

    [DllImport("libc", SetLastError = true)]
    private static extern nint readlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buf, nint size);
    [DllImport("libc", SetLastError = true)]
    private static extern int statvfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] ulong[] buf);
}
