using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BeagleTerm.App;

namespace BeagleTerm.Motion;

/// <summary>
/// Reads the machine facts the motion tier is decided from (<see cref="MotionTierDecider"/>). One per process: the
/// facts are the machine's, whichever window asks. <see cref="Sample"/> is called every few seconds and is cheap on
/// every platform — a handful of system calls on Windows, a few small files on Linux; the readings that start a
/// process (macOS <c>pmset</c>, GNOME's <c>gsettings</c>) are taken at most once a minute.
///
/// <para>
/// Never throws: a reading that fails is unknown (null), and unknown is never the bad case.
/// </para>
/// </summary>
internal sealed class MotionFactSource
{
    public static readonly MotionFactSource Shared = new();

    internal static readonly TimeSpan SlowReadEvery = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private (ulong Idle, ulong Total)? _lastCpu;
    private DateTime _slowAt = DateTime.MinValue;
    private (bool? OnBattery, int? Percent, bool? AnimationsOff) _slow;

    public MotionFacts Sample(DateTime now)
    {
        lock (_lock)
        {
            try
            {
                if (OperatingSystem.IsWindows()) return SampleWindows();
                if (OperatingSystem.IsLinux()) return SampleLinux(now);
                if (OperatingSystem.IsMacOS()) return SampleMac(now);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[motion] reading the machine's state failed: {ex.GetType().Name}");
            }
            return MotionFacts.None;
        }
    }

    /// <summary>Busy share of all CPUs since the last sample, from cumulative idle and total times.</summary>
    internal double? CpuPercentFrom(ulong idle, ulong total)
    {
        var last = _lastCpu;
        _lastCpu = (idle, total);
        if (last is not { } l || total <= l.Total || idle < l.Idle) return null;
        var dt = total - l.Total;
        var di = idle - l.Idle;
        return Math.Clamp(100.0 * (dt - Math.Min(di, dt)) / dt, 0, 100);
    }

    // ── Windows ──────────────────────────────────────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private MotionFacts SampleWindows()
    {
        bool? onBattery = null, saver = null;
        int? percent = null;
        if (GetSystemPowerStatus(out var ps))
        {
            // ACLineStatus 0 = battery, 1 = AC, 255 = unknown; BatteryFlag 128 = no system battery.
            var hasBattery = ps.BatteryFlag != 128 && ps.BatteryFlag != 255;
            onBattery = ps.ACLineStatus switch { 0 => hasBattery, 1 => false, _ => null };
            percent = hasBattery && ps.BatteryLifePercent <= 100 ? ps.BatteryLifePercent : null;
            // SystemStatusFlag 1: Battery Saver (Energy Saver on 24H2) is on.
            saver = ps.SystemStatusFlag == 1;
        }
        // The effective power mode says Energy Saver on a desktop too, where there is no battery to report it.
        if (WindowsPowerMode.IsBatterySaver is { } modeSaver) saver = (saver ?? false) || modeSaver;

        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
            cpu = CpuPercentFrom(idle.Value, kernel.Value + user.Value); // kernel time includes idle time

        bool? remote = GetSystemMetrics(SM_REMOTESESSION) != 0;
        bool? animationsOff = null;
        if (SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out var animate, 0)) animationsOff = animate == 0;

        return new MotionFacts(onBattery, percent, saver, cpu, null, null, remote, animationsOff);
    }

    private const int SM_REMOTESESSION = 0x1000;
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);

    // ── Linux ────────────────────────────────────────────────────────────────────────────────────

    private MotionFacts SampleLinux(DateTime now)
    {
        var (onBattery, percent) = LinuxBattery("/sys/class/power_supply");
        var saver = LinuxPowerSaver();
        double? cpu = null;
        if (ReadLine("/proc/stat") is { } stat && ParseProcStat(stat) is { } t) cpu = CpuPercentFrom(t.Idle, t.Total);
        var pressure = ReadLine("/proc/pressure/cpu") is { } psi ? ParsePressureSome(psi) : null;
        if (now - _slowAt >= SlowReadEvery)
        {
            _slowAt = now;
            _slow = (null, null, GnomeAnimationsOff());
        }
        return new MotionFacts(onBattery, percent, saver, cpu, pressure, null, null, _slow.AnimationsOff);
    }

    /// <summary>On battery when a battery discharges, or every mains supply is offline beside a battery.</summary>
    internal static (bool? OnBattery, int? Percent) LinuxBattery(string root)
    {
        if (!Directory.Exists(root)) return (null, null);
        bool anyBattery = false, discharging = false, anyMains = false, mainsOnline = false;
        int? percent = null;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var type = ReadLine(Path.Combine(dir, "type"));
            if (type == "Battery")
            {
                // A peripheral's battery (a mouse) says scope=Device; only the system's own counts.
                if (ReadLine(Path.Combine(dir, "scope")) == "Device") continue;
                anyBattery = true;
                if (ReadLine(Path.Combine(dir, "status")) == "Discharging") discharging = true;
                if (int.TryParse(ReadLine(Path.Combine(dir, "capacity")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c))
                    percent = percent is { } p ? Math.Min(p, c) : c;
            }
            else if (type == "Mains")
            {
                anyMains = true;
                if (ReadLine(Path.Combine(dir, "online")) == "1") mainsOnline = true;
            }
        }
        if (!anyBattery) return (anyMains ? false : null, null);
        return (discharging || (anyMains && !mainsOnline), percent);
    }

    /// <summary>
    /// power-profiles-daemon (or tuned-ppd) on <c>power-saver</c>: the kernel's ACPI platform profile it sets, else the
    /// daemon's own state file. Null when neither says.
    /// </summary>
    private static bool? LinuxPowerSaver()
    {
        var platform = ReadLine("/sys/firmware/acpi/platform_profile");
        if (platform is not null) return platform is "low-power" or "quiet" or "cool";
        try
        {
            const string state = "/var/lib/power-profiles-daemon/state.ini";
            if (!File.Exists(state)) return null;
            foreach (var line in File.ReadLines(state))
                if (line.StartsWith("Profile=", StringComparison.Ordinal))
                    return line["Profile=".Length..].Trim() == "power-saver";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary><c>cpu  user nice system idle iowait irq softirq steal …</c> → (idle + iowait, total).</summary>
    internal static (ulong Idle, ulong Total)? ParseProcStat(string firstLine)
    {
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu") return null;
        ulong total = 0, idle = 0;
        for (var i = 1; i < parts.Length && i <= 8; i++)
        {
            if (!ulong.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return null;
            total += v;
            if (i is 4 or 5) idle += v;
        }
        return (idle, total);
    }

    /// <summary><c>some avg10=12.34 avg60=… total=…</c> → 12.34.</summary>
    internal static double? ParsePressureSome(string line)
    {
        if (!line.StartsWith("some ", StringComparison.Ordinal)) return null;
        foreach (var part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("avg10=", StringComparison.Ordinal)
                && double.TryParse(part["avg10=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                return v;
        return null;
    }

    private static bool? GnomeAnimationsOff()
    {
        var output = RunQuiet("gsettings", "get org.gnome.desktop.interface enable-animations");
        return output?.Trim() switch { "false" => true, "true" => false, _ => null };
    }

    // ── macOS ────────────────────────────────────────────────────────────────────────────────────

    private MotionFacts SampleMac(DateTime now)
    {
        if (now - _slowAt >= SlowReadEvery)
        {
            _slowAt = now;
            var (onBattery, percent) = ParsePmset(RunQuiet("pmset", "-g batt"));
            _slow = (onBattery, percent, null);
        }
        var (lowPower, thermal) = MacProcessInfo.Read();
        return new MotionFacts(_slow.OnBattery, _slow.Percent, lowPower, null, null, thermal, null, null);
    }

    /// <summary><c>Now drawing from 'Battery Power'</c> … <c>87%;</c> → (true, 87).</summary>
    internal static (bool? OnBattery, int? Percent) ParsePmset(string? output)
    {
        if (string.IsNullOrEmpty(output)) return (null, null);
        bool? onBattery = output.Contains("'Battery Power'", StringComparison.Ordinal) ? true
            : output.Contains("'AC Power'", StringComparison.Ordinal) ? false : null;
        int? percent = null;
        var m = System.Text.RegularExpressions.Regex.Match(output, @"(\d{1,3})%");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p <= 100)
            percent = p;
        return (onBattery, percent);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────

    private static string? ReadLine(string path)
    {
        try { return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A short command's stdout, or null: missing, failed or slower than a second.</summary>
    private static string? RunQuiet(string file, string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(1000)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
            return p.ExitCode == 0 && output.Wait(500) ? output.Result : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
