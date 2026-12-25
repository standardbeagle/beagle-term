using System.Globalization;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>The filesystem holding a fleet machine's home (where builds and worktrees live), as last read: its mount, size and free space.</summary>
internal sealed record FleetDiskReading(string Mount, long TotalMb, long FreeMb);

/// <summary>
/// Free disk per fleet machine. tman's queue report carries cores, memory and pressure but no disk figure, so the
/// poller reads it itself on a slow cadence (<see cref="FleetMachinePoller.DiskEvery"/>): this host through
/// <see cref="DriveInfo"/>, a POSIX machine (ssh, a WSL distro) with one bounded <c>df -Pk "$HOME"</c> over its own
/// tman transport's shell, a Windows machine over ssh with one PowerShell line (<see cref="WindowsLine"/>). A read that
/// fails leaves the disk unknown, and unknown is drawn as unknown, never as an alarm or an all-clear.
/// <para>
/// The verdict is <see cref="HostHealth"/>'s, with the same thresholds as a host BeagleTerm measures itself
/// (<see cref="HostHealthThresholds"/>, <c>BEAGLE_DISK_*</c>): one vocabulary for "low drive space".
/// </para>
/// </summary>
internal static class FleetDisk
{
    /// <summary>How long the read may take: one ssh hop plus <c>df</c> (bounded: a hung network mount must not hold the poll).</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 10);

    /// <summary><c>sh -s</c>: the home filesystem in POSIX units (1K blocks, one line per filesystem). Exits 0 whatever happens.</summary>
    internal const string Script = """
        LC_ALL=C df -Pk "$HOME" 2>/dev/null
        exit 0
        """;

    /// <summary>
    /// The same for a Windows machine, in the same form: the drive that holds the user's profile. Encoded, since what a remote cmd or
    /// PowerShell would make of its quotes differs; <see cref="DriveInfo"/> says the same in every display language.
    /// </summary>
    internal const string WindowsScript =
        "$d=[IO.DriveInfo]::new([IO.Path]::GetPathRoot([Environment]::GetFolderPath('UserProfile')));"
        + "'home {0} {1} {2} 0% {3}' -f [long]($d.TotalSize/1KB),[long](($d.TotalSize-$d.AvailableFreeSpace)/1KB),[long]($d.AvailableFreeSpace/1KB),$d.Name";

    /// <summary>The one line that runs <see cref="WindowsScript"/> from either Windows shell.</summary>
    internal static readonly string WindowsLine = "powershell -NoProfile -NonInteractive -EncodedCommand "
        + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(WindowsScript));

    /// <summary>
    /// The filesystem in <c>df -Pk</c> output: the last line whose fields read <c>&lt;fs&gt; &lt;total&gt; &lt;used&gt;
    /// &lt;avail&gt; &lt;n%&gt; &lt;mount&gt;</c>. Located by the capacity column, so a filesystem or mount name with
    /// spaces still parses. Null when there is no such line (no df, a shell that is not POSIX, nothing read).
    /// </summary>
    internal static FleetDiskReading? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        FleetDiskReading? found = null;
        foreach (var raw in output.Split('\n'))
        {
            var f = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 4; i < f.Length - 1; i++)
            {
                var cap = f[i];
                if (cap.Length < 2 || cap[^1] != '%' || !cap[..^1].All(char.IsAsciiDigit)) continue;
                if (!long.TryParse(f[i - 3], NumberStyles.None, CultureInfo.InvariantCulture, out var totalKb)
                    || !long.TryParse(f[i - 2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    || !long.TryParse(f[i - 1], NumberStyles.None, CultureInfo.InvariantCulture, out var availKb)
                    || totalKb <= 0) continue;
                var mount = string.Join(' ', f[(i + 1)..]);
                if (mount.Length > 256) mount = mount[..256];
                found = new FleetDiskReading(mount, totalKb / 1024, Math.Min(availKb, totalKb) / 1024);
                break;
            }
        }
        return found;
    }

    /// <summary>The volume and its level under <paramref name="t"/>, in the vocabulary of a host BeagleTerm measures (<see cref="HostVolume"/>).</summary>
    internal static HostVolume Volume(FleetDiskReading d, HostHealthThresholds t) =>
        new(d.Mount, d.TotalMb, d.FreeMb, HostHealth.VolumeLevel(d.TotalMb, d.FreeMb, t));

    /// <summary>The disk alert for a volume under the floor (<c>kind: disk</c>, warning or error), else none.</summary>
    internal static List<HostAlert> Alerts(HostVolume v, HostHealthThresholds t) =>
        HostHealth.Evaluate(0, null, null, null, null, null, [v], t);

    /// <summary>
    /// How a machine's disk is read, or null where it cannot be (a transport with no shell): the poller then reports no figure.
    /// </summary>
    internal static Func<CancellationToken, Task<FleetDiskReading?>>? ReaderFor(ITmanTransport transport, FleetMachineSpec spec)
    {
        if (transport is LocalTmanTransport) return _ => Task.FromResult(Local(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        if (IsWindows(spec))
            return transport is SshTmanTransport ssh ? async ct => Parse(await ssh.RunLineAsync(WindowsLine, Timeout, ct).ConfigureAwait(false)) : null;
        if (transport.ShellFor(["-s"]) is null) return null;
        return async ct => Parse(await TmanExec.RunScriptAsync(transport, ["-s"], Script, Timeout, ct).ConfigureAwait(false));
    }

    internal static bool IsWindows(FleetMachineSpec spec) => string.Equals(spec.Os, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>This host's filesystem holding <paramref name="path"/>: the drive whose root is the longest prefix of it.</summary>
    internal static FleetDiskReading? Local(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            DriveInfo? best = null;
            foreach (var d in DriveInfo.GetDrives())
            {
                string root;
                try
                {
                    if (!d.IsReady || d.DriveType is DriveType.Ram or DriveType.CDRom) continue;
                    root = d.RootDirectory.FullName;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!Under(path, root, cmp)) continue;
                if (best is null || root.Length > best.RootDirectory.FullName.Length) best = d;
            }
            if (best is null) return null;
            var total = best.TotalSize / (1024 * 1024);
            return total <= 0 ? null : new FleetDiskReading(best.RootDirectory.FullName, total, best.AvailableFreeSpace / (1024 * 1024));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Under(string path, string root, StringComparison cmp)
    {
        if (root == "/") return path.StartsWith('/');
        var r = root.TrimEnd('/', '\\');
        return path.Equals(r, cmp) || path.StartsWith(r + "/", cmp) || path.StartsWith(r + "\\", cmp);
    }
}
