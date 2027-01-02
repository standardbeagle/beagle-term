using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Reads what THIS host is using for <c>procinfo.host</c>: busy cores over a short window, memory in use,
/// the busiest processes over the same window, and the containers (<see cref="HostContainerReader"/>).
/// Linux reads <c>/proc/stat</c> and <c>/proc/meminfo</c> (in a WSL distro those are the VM's, which is what
/// the distro uses); Windows asks <c>GetSystemTimes</c> and <c>GlobalMemoryStatusEx</c> (the whole machine,
/// the WSL VM included). Pressure, disk load and drive space come from <see cref="HostLoadSignals"/> over the same
/// window, and <see cref="HostHealth"/> turns the lot into alerts. Anything it cannot read is null, never zero.
/// </summary>
internal sealed class HostResourceMeter
{
    /// <summary>How long the CPU window is: long enough to be a rate, short enough for a request.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    /// <summary>Busiest processes reported.</summary>
    internal const int TopProcesses = 8;

    /// <summary>Processes sampled at most (a host with more is read partially rather than slowly).</summary>
    internal const int MaxProcesses = 4000;

    private readonly HostContainerReader _containers;
    private readonly HostHealthThresholds? _given;

    public HostResourceMeter(HostContainerReader? containers = null, HostHealthThresholds? thresholds = null)
    {
        _containers = containers ?? new HostContainerReader();
        _given = thresholds;
    }

    public async Task<HostResourcesResponse> MeasureAsync(bool withContainers, CancellationToken ct)
    {
        var containers = withContainers ? _containers.ReadAsync(ct) : Task.FromResult<HostContainers?>(null);
        using var signals = HostLoadSignals.Begin();
        var cpu0 = CpuTimes();
        var procs0 = ProcessTimes();
        var sw = Stopwatch.StartNew();
        await Task.Delay(Window, ct).ConfigureAwait(false);
        var cpu1 = CpuTimes();
        var procs1 = ProcessTimes();
        var elapsed = sw.Elapsed;

        var cores = Environment.ProcessorCount;
        var busy = BusyCores(cpu0, cpu1, cores);
        var (total, used) = Memory();
        var top = TopOf(procs0, procs1, elapsed);
        var thresholds = _given ?? Settings.ServerSettings.Current.Health;
        var (pressure, disks, volumes) = signals.End(thresholds);
        var alerts = HostHealth.Evaluate(cores, busy, total, used, pressure, disks, volumes, thresholds);
        return new HostResourcesResponse(
            Environment.MachineName.ToLowerInvariant(),
            OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
            WslDistro(), cores, total, busy is { } x ? Math.Round(x, 2) : null, used,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), top, await containers.ConfigureAwait(false),
            pressure, disks, volumes, alerts.Count > 0 ? alerts : null);
    }

    /// <summary>The distro's name when this host is a WSL VM; null otherwise.</summary>
    internal static string? WslDistro()
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (Environment.GetEnvironmentVariable("WSL_DISTRO_NAME") is { Length: > 0 } name) return name;
        try
        {
            var release = File.ReadAllText("/proc/sys/kernel/osrelease");
            return release.Contains("microsoft", StringComparison.OrdinalIgnoreCase) ? "wsl" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- CPU ------------------------------------------------------------------------------------

    internal readonly record struct CpuSample(ulong Total, ulong Idle);

    /// <summary>How many of the cores were busy between two samples; null when that can't be told.</summary>
    internal static double? BusyCores(CpuSample? before, CpuSample? after, int cores) => before is { } a && after is { } b && b.Total > a.Total
        ? Math.Clamp(((double)(b.Total - a.Total) - ((double)b.Idle - a.Idle)) / (b.Total - a.Total), 0, 1) * cores
        : null;

    internal static CpuSample? CpuTimes()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return ParseProcStat(File.ReadAllText("/proc/stat"));
            if (OperatingSystem.IsWindows() && GetSystemTimes(out var idle, out var kernel, out var user))
                return new CpuSample(kernel + user, idle); // kernel time includes idle time
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException) { }
        return null;
    }

    /// <summary>The aggregate <c>cpu</c> line: idle is idle + iowait, total every field before guest (which user already counts).</summary>
    internal static CpuSample? ParseProcStat(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal)) continue;
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Select(v => ulong.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0UL).ToArray();
            if (f.Length < 4) return null;
            ulong total = 0;
            for (var i = 0; i < Math.Min(f.Length, 8); i++) total += f[i];
            var idle = f[3] + (f.Length > 4 ? f[4] : 0);
            return new CpuSample(total, idle);
        }
        return null;
    }

    // ---- memory ---------------------------------------------------------------------------------

    private static (long? Total, long? Used) Memory()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return ParseMeminfo(File.ReadAllText("/proc/meminfo"));
            if (OperatingSystem.IsWindows())
            {
                var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref m))
                    return ((long)(m.TotalPhys / (1024 * 1024)), (long)((m.TotalPhys - m.AvailPhys) / (1024 * 1024)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException) { }
        var gc = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return (gc > 0 ? gc / (1024 * 1024) : null, null);
    }

    /// <summary>MemTotal and MemTotal − MemAvailable, in MB; used is null on a kernel without MemAvailable.</summary>
    internal static (long? Total, long? Used) ParseMeminfo(string text)
    {
        long? total = null, available = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var kb)) continue;
            if (parts[0] == "MemTotal:") total = kb / 1024;
            else if (parts[0] == "MemAvailable:") available = kb / 1024;
        }
        return (total, total is { } t && available is { } a ? Math.Max(0, t - a) : null);
    }

    // ---- processes ------------------------------------------------------------------------------

    private static Dictionary<int, (string Name, TimeSpan Cpu, long Mem)> ProcessTimes()
    {
        var map = new Dictionary<int, (string, TimeSpan, long)>();
        Process[] all;
        try { all = Process.GetProcesses(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return map; }
        foreach (var p in all.Take(MaxProcesses))
        {
            using (p)
            {
                try { map[p.Id] = (p.ProcessName, p.TotalProcessorTime, p.WorkingSet64); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            }
        }
        return map;
    }

    internal static List<HostProcessUse> TopOf(IReadOnlyDictionary<int, (string Name, TimeSpan Cpu, long Mem)> before,
        IReadOnlyDictionary<int, (string Name, TimeSpan Cpu, long Mem)> after, TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return [];
        return after
            .Where(kv => before.TryGetValue(kv.Key, out var b) && b.Name == kv.Value.Name)
            .Select(kv => new HostProcessUse(kv.Key, Bound(kv.Value.Name),
                Math.Round(Math.Max(0, (kv.Value.Cpu - before[kv.Key].Cpu).TotalMilliseconds / elapsed.TotalMilliseconds), 2),
                kv.Value.Mem / (1024 * 1024)))
            .OrderByDescending(p => p.CpuCores).ThenByDescending(p => p.MemMb)
            .Take(TopProcesses)
            .ToList();
    }

    private static string Bound(string s) => s.Length <= 64 ? s : s[..64];

    // ---- Windows --------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
