using System.Globalization;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The bars a host's reading is held to. Defaults are below; each can be moved with an environment variable on
/// the daemon (the host it measures), so a box with a deliberately full scratch disk can say so.
/// <list type="bullet">
/// <item>PSI (Linux, <c>avg60</c>): busy at <see cref="PsiBusy"/> (40, as fleet-run's probe) for <c>some</c> on cpu,
/// memory and io; memory <c>full</c> at <see cref="MemoryFullBusy"/> (10); io <c>full</c> at <see cref="IoFullBusy"/> (20).
/// <c>BEAGLE_HOST_PSI_BUSY</c>.</item>
/// <item>CPU saturated at <see cref="CpuSaturated"/> of the cores busy (90%), or (Windows) a processor queue of
/// <see cref="QueuePerCore"/> per core (2).</item>
/// <item>Memory: in use at <see cref="MemoryUsed"/> (95%), or less than <see cref="MemoryAvailableMb"/> available (1 GB);
/// an error at <see cref="MemoryCritical"/> (98%).</item>
/// <item>A disk busy <see cref="DiskBusyPercent"/> of the window (90%), or (Windows) a queue of <see cref="DiskQueue"/> (2).</item>
/// <item>Drive space: low (warning) under <see cref="DiskLowPercent"/> free (10%) or under <see cref="DiskLowGb"/> (20 GB);
/// near full (error) under <see cref="DiskCriticalPercent"/> (3%) or <see cref="DiskCriticalGb"/> (5 GB). An absolute
/// bar never exceeds a quarter of the volume, so a small volume is not low merely for being small.
/// <c>BEAGLE_DISK_LOW_PERCENT</c>, <c>BEAGLE_DISK_LOW_GB</c>, <c>BEAGLE_DISK_CRITICAL_PERCENT</c>, <c>BEAGLE_DISK_CRITICAL_GB</c>.</item>
/// </list>
/// </summary>
internal sealed record HostHealthThresholds
{
    public double PsiBusy { get; init; } = 40;
    public double MemoryFullBusy { get; init; } = 10;
    public double IoFullBusy { get; init; } = 20;
    public double CpuSaturated { get; init; } = 0.9;
    public double QueuePerCore { get; init; } = 2;
    public double MemoryUsed { get; init; } = 0.95;
    public double MemoryCritical { get; init; } = 0.98;
    public long MemoryAvailableMb { get; init; } = 1024;
    public double DiskBusyPercent { get; init; } = 90;
    public double DiskQueue { get; init; } = 2;
    public double DiskLowPercent { get; init; } = 10;
    public double DiskLowGb { get; init; } = 20;
    public double DiskCriticalPercent { get; init; } = 3;
    public double DiskCriticalGb { get; init; } = 5;

    public static HostHealthThresholds Default { get; } = new();

    /// <summary>The defaults, moved by whichever variables are set to a usable number.</summary>
    public static HostHealthThresholds FromEnvironment(Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        double Or(string name, double fallback) =>
            double.TryParse(read(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 && double.IsFinite(v) ? v : fallback;
        var d = Default;
        return d with
        {
            PsiBusy = Or("BEAGLE_HOST_PSI_BUSY", d.PsiBusy),
            DiskLowPercent = Or("BEAGLE_DISK_LOW_PERCENT", d.DiskLowPercent),
            DiskLowGb = Or("BEAGLE_DISK_LOW_GB", d.DiskLowGb),
            DiskCriticalPercent = Or("BEAGLE_DISK_CRITICAL_PERCENT", d.DiskCriticalPercent),
            DiskCriticalGb = Or("BEAGLE_DISK_CRITICAL_GB", d.DiskCriticalGb),
        };
    }
}

/// <summary>
/// The one place a host reading becomes a verdict (<see cref="HostAlert"/>): overloaded CPU or memory, saturated IO,
/// low drive space. Pure: the meter reads, this decides, and the window only draws what it is told. Nothing is
/// reported for a figure that could not be read — an unreadable counter is not an alarm and not an all-clear.
/// </summary>
internal static class HostHealth
{
    public const string Warning = "warning";
    public const string Error = "error";
    public const string Ok = "ok";

    /// <summary>A volume's level under <paramref name="t"/>: <c>ok</c>, <c>warning</c> (low) or <c>error</c> (near full).</summary>
    public static string VolumeLevel(long totalMb, long freeMb, HostHealthThresholds t)
    {
        if (totalMb <= 0) return Ok;
        var pct = 100.0 * freeMb / totalMb;
        var quarter = totalMb / 4.0;
        if (pct < t.DiskCriticalPercent || freeMb < Math.Min(t.DiskCriticalGb * 1024, quarter)) return Error;
        if (pct < t.DiskLowPercent || freeMb < Math.Min(t.DiskLowGb * 1024, quarter)) return Warning;
        return Ok;
    }

    public static List<HostAlert> Evaluate(int cores, double? busyCores, long? memTotalMb, long? memUsedMb, HostPressure? p,
        IReadOnlyList<HostDiskIo>? disks, IReadOnlyList<HostVolume>? volumes, HostHealthThresholds t)
    {
        var alerts = new List<HostAlert>();

        var cpu = new List<string>();
        if (busyCores is { } b && cores > 0 && b / cores >= t.CpuSaturated) cpu.Add($"CPU {Pct(b / cores)}");
        if (p?.CpuSome is { } cs && cs >= t.PsiBusy) cpu.Add($"PSI {Num(cs)}");
        if (p?.ProcessorQueue is { } q && cores > 0 && q / cores >= t.QueuePerCore) cpu.Add($"run queue {Num(q)} for {cores} cores");
        if (cpu.Count > 0) alerts.Add(new HostAlert("cpu", Warning, string.Join(" / ", cpu)));

        var mem = new List<string>();
        var memLevel = Warning;
        if (memTotalMb is { } mt && mt > 0 && memUsedMb is { } mu)
        {
            var used = (double)mu / mt;
            if (used >= t.MemoryUsed || mt - mu < Math.Min(t.MemoryAvailableMb, mt / 4)) mem.Add($"memory {Pct(used)} used, {Mb(mt - mu)} available");
            if (used >= t.MemoryCritical) memLevel = Error;
        }
        if (p?.MemorySome is { } ms && ms >= t.PsiBusy || p?.MemoryFull is { } mf && mf >= t.MemoryFullBusy)
            mem.Add($"memory pressure (PSI some {Num(p!.MemorySome ?? 0)} / full {Num(p.MemoryFull ?? 0)})");
        if (mem.Count > 0) alerts.Add(new HostAlert("memory", memLevel, string.Join(" / ", mem)));

        var io = new List<string>();
        if (p?.IoSome is { } ios && ios >= t.PsiBusy || p?.IoFull is { } iof && iof >= t.IoFullBusy)
            io.Add($"IO pressure (PSI some {Num(p!.IoSome ?? 0)} / full {Num(p.IoFull ?? 0)})");
        foreach (var d in disks ?? [])
        {
            if (d.BusyPercent is { } busy && busy >= t.DiskBusyPercent) io.Add($"{d.Name} {Num(Math.Min(busy, 100))}% busy");
            else if (d.Queue is { } dq && dq >= t.DiskQueue) io.Add($"{d.Name} queue {Num(dq)}");
        }
        if (io.Count > 0) alerts.Add(new HostAlert("io", Warning, string.Join(" / ", io)));

        var low = (volumes ?? []).Where(v => v.Level != Ok).OrderBy(v => v.Level == Error ? 0 : 1).ThenBy(v => v.FreeMb).ToList();
        if (low.Count > 0)
            alerts.Add(new HostAlert("disk", low.Any(v => v.Level == Error) ? Error : Warning,
                string.Join(" / ", low.Select(v => $"{v.Mount} {Mb(v.FreeMb)} free ({Num(v.TotalMb > 0 ? 100.0 * v.FreeMb / v.TotalMb : 0)}%)"))));
        return alerts;
    }

    private static string Pct(double fraction) => $"{Math.Round(fraction * 100).ToString(CultureInfo.InvariantCulture)}%";
    private static string Num(double v) => Math.Round(v, v < 10 ? 1 : 0).ToString(CultureInfo.InvariantCulture);
    private static string Mb(long mb) => mb < 1024 ? $"{mb} MB" : $"{(mb / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} GB";
}
