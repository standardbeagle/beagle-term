using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The pressure, disk-load and drive-space readings behind <see cref="HostHealth"/>, read around the meter's own
/// sample window (<see cref="Begin"/> before it, <see cref="End"/> after) so they cost nothing extra in time.
/// Linux: <c>/proc/pressure/{cpu,memory,io}</c>, <c>/proc/diskstats</c> twice, and the volumes holding <c>/</c>, home,
/// the cache, temp and any <c>BEAGLE_DISK_WATCH</c> path. Windows: the processor queue and each physical disk's
/// <c>% Disk Time</c> / <c>Avg. Disk Queue Length</c> (PDH), and every fixed drive. Anything unreadable is null.
/// </summary>
internal sealed partial class HostLoadSignals : IDisposable
{
    /// <summary>Volumes reported at most.</summary>
    internal const int MaxVolumes = 12;

    private Dictionary<string, ulong>? _ticks0;
    private long _t0;
    private WindowsPerf? _perf;

    public static HostLoadSignals Begin()
    {
        var s = new HostLoadSignals { _t0 = Environment.TickCount64 };
        if (OperatingSystem.IsLinux()) s._ticks0 = ReadDiskTicks();
        else if (OperatingSystem.IsWindows()) s._perf = WindowsPerf.TryOpen();
        return s;
    }

    public (HostPressure? Pressure, List<HostDiskIo>? Disks, List<HostVolume> Volumes) End(HostHealthThresholds t)
    {
        var volumes = Volumes(t);
        if (OperatingSystem.IsLinux())
        {
            var (cpu, memory, io) = (Psi("cpu"), Psi("memory"), Psi("io"));
            var pressure = new HostPressure(CpuSome: cpu.Some, MemorySome: memory.Some, MemoryFull: memory.Full, IoSome: io.Some, IoFull: io.Full);
            var t1 = ReadDiskTicks();
            var disks = _ticks0 is { } a && t1 is { } b ? DiskBusy(a, b, Environment.TickCount64 - _t0) : null;
            return (pressure is { CpuSome: null, MemorySome: null, IoSome: null } ? null : pressure, disks, volumes);
        }
        if (_perf is { } perf)
        {
            var (queue, disks) = perf.Read();
            return (queue is null ? null : new HostPressure(ProcessorQueue: queue), disks, volumes);
        }
        return (null, null, volumes);
    }

    public void Dispose() => _perf?.Dispose();

    // ---- Linux ----------------------------------------------------------------------------------

    /// <summary>The share of the last five minutes, in per cent, in which something waited for a core; null where the host does not say.</summary>
    internal static double? CpuPressure() => OperatingSystem.IsLinux() ? Psi("cpu", "avg300").Some : null;

    private static (double? Some, double? Full) Psi(string resource, string average = "avg60")
    {
        try { return ParsePsi(File.ReadAllText($"/proc/pressure/{resource}"), average); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, null); }
    }

    /// <summary>One average of the <c>some</c> and <c>full</c> lines of a PSI file.</summary>
    internal static (double? Some, double? Full) ParsePsi(string text, string average = "avg60")
    {
        double? some = null, full = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var avg = parts.FirstOrDefault(x => x.StartsWith(average + "=", StringComparison.Ordinal));
            if (avg is null || !double.TryParse(avg.AsSpan(average.Length + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
            if (parts[0] == "some") some = v;
            else if (parts[0] == "full") full = v;
        }
        return (some, full);
    }

    private static Dictionary<string, ulong>? ReadDiskTicks()
    {
        try { return ParseDiskstats(File.ReadAllText("/proc/diskstats")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [GeneratedRegex(@"^(sd[a-z]+|vd[a-z]+|xvd[a-z]+|hd[a-z]+|nvme\d+n\d+|mmcblk\d+)$")]
    private static partial Regex WholeDisk();

    /// <summary>Each whole disk's <c>io_ticks</c> (ms spent doing IO): partitions, loop, ram and mapper devices left out.</summary>
    internal static Dictionary<string, ulong> ParseDiskstats(string text)
    {
        var map = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 13 || !WholeDisk().IsMatch(f[2])) continue;
            if (ulong.TryParse(f[12], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)) map[f[2]] = ticks;
            if (map.Count >= 64) break;
        }
        return map;
    }

    internal static List<HostDiskIo> DiskBusy(IReadOnlyDictionary<string, ulong> before, IReadOnlyDictionary<string, ulong> after, long elapsedMs)
    {
        if (elapsedMs <= 0) return [];
        return after.Where(kv => before.ContainsKey(kv.Key) && kv.Value >= before[kv.Key])
            .Select(kv => new HostDiskIo(kv.Key, Math.Round(Math.Min(100, 100.0 * (kv.Value - before[kv.Key]) / elapsedMs), 1)))
            .OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
    }

    // ---- volumes --------------------------------------------------------------------------------

    /// <summary>The paths whose volumes matter here: root/system, home, the cache, temp, and <c>BEAGLE_DISK_WATCH</c>.</summary>
    internal static List<string> WatchedPaths(Func<string, string?> env, bool windows)
    {
        var home = env(windows ? "USERPROFILE" : "HOME");
        var list = new List<string?>
        {
            windows ? Path.GetPathRoot(Environment.SystemDirectory) : "/",
            home,
            windows ? env("LOCALAPPDATA") : env("XDG_CACHE_HOME") ?? (home is null ? null : home.TrimEnd('/') + "/.cache"),
            windows ? env("TEMP") : env("TMPDIR") ?? "/tmp",
        };
        if (env("BEAGLE_DISK_WATCH") is { Length: > 0 } extra)
            // The separator is the target's, not this process's (`windows` is a parameter so tests can ask either).
            list.AddRange(extra.Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8));
        return list.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>For each path, the mount holding it: the longest mount root that prefixes it.</summary>
    internal static List<string> MountsFor(IEnumerable<string> paths, IReadOnlyList<string> mounts, bool windows)
    {
        var cmp = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var result = new List<string>();
        foreach (var path in paths)
        {
            var best = mounts.Where(m => Under(path, m, cmp)).OrderByDescending(m => m.Length).FirstOrDefault();
            if (best is not null && !result.Contains(best, windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) result.Add(best);
        }
        return result;
    }

    private static bool Under(string path, string mount, StringComparison cmp)
    {
        if (mount == "/") return path.StartsWith('/');
        var m = mount.TrimEnd('/', '\\');
        return path.Equals(m, cmp) || path.StartsWith(m + "/", cmp) || path.StartsWith(m + "\\", cmp)
            || (mount.EndsWith('\\') && path.StartsWith(mount, cmp));
    }

    private static List<HostVolume> Volumes(HostHealthThresholds t)
    {
        var windows = OperatingSystem.IsWindows();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        var usable = new Dictionary<string, DriveInfo>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var d in drives)
        {
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.Ram or DriveType.CDRom || d.TotalSize <= 0) continue;
                usable[d.RootDirectory.FullName] = d;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var chosen = MountsFor(WatchedPaths(Environment.GetEnvironmentVariable, windows), usable.Keys.ToList(), windows);
        // On Windows every fixed drive counts too: the runner's or the work drive is often not the system one.
        if (windows)
            foreach (var (root, d) in usable)
                if (d.DriveType == DriveType.Fixed && !chosen.Contains(root, StringComparer.OrdinalIgnoreCase)) chosen.Add(root);
        var list = new List<HostVolume>();
        foreach (var root in chosen.Take(MaxVolumes))
        {
            try
            {
                var d = usable[root];
                var total = d.TotalSize / (1024 * 1024);
                var free = d.AvailableFreeSpace / (1024 * 1024);
                list.Add(new HostVolume(root, total, free, HostHealth.VolumeLevel(total, free, t)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    // ---- Windows (PDH) --------------------------------------------------------------------------

    private sealed class WindowsPerf : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200;
        private const uint PdhFmtNoCap100 = 0x00008000;
        private const uint PdhMoreData = 0x800007D2;
        private const int MaxDisks = 32;

        private IntPtr _query;
        private IntPtr _queue;
        private IntPtr _diskTime;
        private IntPtr _diskQueue;

        public static WindowsPerf? TryOpen()
        {
            try
            {
                var p = new WindowsPerf();
                if (PdhOpenQueryW(null, IntPtr.Zero, out p._query) != 0) return null;
                _ = PdhAddEnglishCounterW(p._query, @"\System\Processor Queue Length", IntPtr.Zero, out p._queue);
                _ = PdhAddEnglishCounterW(p._query, @"\PhysicalDisk(*)\% Disk Time", IntPtr.Zero, out p._diskTime);
                _ = PdhAddEnglishCounterW(p._query, @"\PhysicalDisk(*)\Avg. Disk Queue Length", IntPtr.Zero, out p._diskQueue);
                _ = PdhCollectQueryData(p._query);
                return p;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        }

        public (double? Queue, List<HostDiskIo>? Disks) Read()
        {
            try
            {
                if (PdhCollectQueryData(_query) != 0) return (null, null);
                double? queue = _queue != IntPtr.Zero && PdhGetFormattedCounterValue(_queue, PdhFmtDouble, IntPtr.Zero, out var v) == 0 && v.CStatus == 0
                    ? Math.Round(v.DoubleValue, 1) : null;
                var time = Array(_diskTime, PdhFmtDouble | PdhFmtNoCap100);
                var depth = Array(_diskQueue, PdhFmtDouble | PdhFmtNoCap100);
                var names = time.Keys.Union(depth.Keys).Where(n => n != "_Total").Take(MaxDisks).OrderBy(n => n, StringComparer.Ordinal);
                var disks = names.Select(n => new HostDiskIo(n,
                    time.TryGetValue(n, out var dt) ? Math.Round(dt, 1) : null,
                    depth.TryGetValue(n, out var dq) ? Math.Round(dq, 2) : null)).ToList();
                return (queue, disks.Count > 0 ? disks : null);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return (null, null); }
        }

        private static Dictionary<string, double> Array(IntPtr counter, uint format)
        {
            var map = new Dictionary<string, double>(StringComparer.Ordinal);
            if (counter == IntPtr.Zero) return map;
            uint size = 0;
            if (PdhGetFormattedCounterArrayW(counter, format, ref size, out _, IntPtr.Zero) != PdhMoreData || size == 0 || size > 1 << 20) return map;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(counter, format, ref size, out var count, buffer) != 0) return map;
                var stride = IntPtr.Size + 16; // szName, then PDH_FMT_COUNTERVALUE (CStatus, pad, double)
                for (var i = 0; i < Math.Min(count, (uint)MaxDisks * 2); i++)
                {
                    var item = buffer + i * stride;
                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                    var status = (uint)Marshal.ReadInt32(item + IntPtr.Size);
                    var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8));
                    if (name is { Length: > 0 and <= 64 } && status == 0 && double.IsFinite(value)) map[name] = value;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return map;
        }

        public void Dispose()
        {
            if (_query == IntPtr.Zero) return;
            try { _ = PdhCloseQuery(_query); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            _query = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct FmtCounterValue
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double DoubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out FmtCounterValue value);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);
    }
}
