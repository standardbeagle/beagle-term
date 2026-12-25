using System.Globalization;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The filesystem holding a fleet machine's home (where builds and worktrees live), as last read: its mount, size and free space, and how
/// many files it can hold and how many of those can still be made (null where it has no such limit, or that is not known).
/// <see cref="Temp"/> is the one of the temporary folder, where that is another; <see cref="InMemory"/> says it is kept in memory.
/// <see cref="TempRead"/>: the temporary folder was read too, so no <see cref="Temp"/> means it is on the home's; without it, nothing is known of it.
/// </summary>
internal sealed record FleetDiskReading(string Mount, long TotalMb, long FreeMb, long? Files = null, long? FilesFree = null,
    bool InMemory = false, FleetDiskReading? Temp = null, bool TempRead = false);

/// <summary>What a machine is about to run out of: room or files, on which filesystem, and whether that is the temporary folder's.</summary>
internal sealed record DiskShortage(string Mount, bool Files, bool Temp, bool InMemory, long Free, long Total)
{
    public bool SameAs(DiskShortage? other) => other is not null && (Mount, Files, Temp) == (other.Mount, other.Files, other.Temp);
}

/// <summary>
/// Free disk per fleet machine. tman's queue report carries cores, memory and pressure but no disk figure, so the
/// poller reads it itself on a slow cadence (<see cref="FleetMachinePoller.DiskEvery"/>): a POSIX machine (this host, ssh, a WSL
/// distro) with one bounded script of <c>df</c> over its own tman transport's shell (<see cref="Script"/>), a Windows host this daemon
/// runs on through <see cref="DriveInfo"/>, a Windows machine over ssh with one PowerShell line (<see cref="WindowsLine"/>). A read that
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

    /// <summary>
    /// <c>sh -s</c>: the home filesystem in POSIX units (1K blocks, one line per filesystem), its files, then the same two of the
    /// temporary folder, one part each, and the kind of the temporary folder's filesystem, whose name need not say it. Exits 0 whatever happens.
    /// </summary>
    internal const string Script = """
        t=${TMPDIR:-/tmp}
        LC_ALL=C df -Pk "$HOME" 2>/dev/null
        echo ==
        LC_ALL=C df -Pi "$HOME" 2>/dev/null
        echo ==
        LC_ALL=C df -Pk "$t" 2>/dev/null
        echo ==
        LC_ALL=C df -Pi "$t" 2>/dev/null
        echo ==
        LC_ALL=C stat -f -c %T "$t" 2>/dev/null
        exit 0
        """;

    /// <summary>What <see cref="Script"/> printed; null when the home filesystem is not in it.</summary>
    internal static FleetDiskReading? ParseAll(string? output)
    {
        if (output is null) return null;
        // By line: a part that printed nothing leaves two marks with no line between them.
        var parts = new List<string> { "" };
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n'))
            if (line == "==") parts.Add("");
            else parts[^1] += line + "\n";
        FleetDiskReading? Part(int i)
        {
            if (parts.Count <= i || Parse(parts[i]) is not { } d) return null;
            // The same columns, counting files. A system that prints others (macOS) puts something else where the mount is.
            return parts.Count > i + 1 && Row(parts[i + 1]) is { } f && f.Mount == d.Mount
                ? d with { Files = f.Total, FilesFree = Math.Min(f.Free, f.Total) } : d;
        }
        if (Part(0) is not { } home) return null;
        if (Part(2) is not { } temp) return home;
        if (parts.Count > 4 && parts[4].Trim() is "tmpfs" or "ramfs") temp = temp with { InMemory = true };
        return home with { Temp = temp.Mount != home.Mount ? temp : null, TempRead = true };
    }

    /// <summary>
    /// <c>sh -s -- home|temp space|files</c>: the home or the temporary folder on the first line, then what is directly in it, files as
    /// well as folders, largest first, with the folder itself among them. Reads only, at the lowest priority; a read that is not done
    /// within a minute says so in place of the largest, since what it had counted by then may leave the largest out.
    /// </summary>
    internal const string LargestScript = """
        LC_ALL=C; export LC_ALL
        d=$HOME
        [ "$1" = temp ] && d=${TMPDIR:-/tmp}
        command -v timeout >/dev/null 2>&1 || exit 0
        unit=-k
        [ "$2" = files ] && unit=--inodes
        printf '%s\n' "$d"
        { timeout 60 nice -n 19 du -xa "$unit" -d 1 "$d" 2>/dev/null
          [ $? = 124 ] && printf '999999999999999999\t\n'; } | sort -rn | head -n 5
        exit 0
        """;

    internal static readonly TimeSpan LargestTimeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 65);

    /// <summary>What <see cref="LargestScript"/> found and its size (1K blocks, or files), without the folder all of it is in.</summary>
    internal static IReadOnlyList<(string Path, long Size)> ParseLargest(string? output)
    {
        var lines = (output ?? "").ReplaceLineEndings("\n").Split('\n');
        var found = new List<(string, long)>();
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split('\t', 2);
            if (f.Length != 2 || !long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size)) continue;
            if (f[1].Length == 0) return [];   // not done in time
            if (size > 0 && f[1] != lines[0]) found.Add((f[1], size));
        }
        return found.Take(3).ToList();
    }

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
    internal static FleetDiskReading? Parse(string? output) => Row(output) is { } r
        ? new FleetDiskReading(r.Mount, r.Total / 1024, Math.Min(r.Free, r.Total) / 1024, InMemory: r.Name is "tmpfs" or "ramfs") : null;

    private static (string Name, string Mount, long Total, long Free)? Row(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        (string, string, long, long)? found = null;
        foreach (var raw in output.Split('\n'))
        {
            var f = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 4; i < f.Length - 1; i++)
            {
                var cap = f[i];
                if (cap.Length < 2 || cap[^1] != '%' || !cap[..^1].All(char.IsAsciiDigit)) continue;
                if (!long.TryParse(f[i - 3], NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                    || !long.TryParse(f[i - 2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    || !long.TryParse(f[i - 1], NumberStyles.None, CultureInfo.InvariantCulture, out var avail)
                    || total <= 0) continue;
                var mount = string.Join(' ', f[(i + 1)..]);
                if (mount.Length > 256) mount = mount[..256];
                found = (string.Join(' ', f[..(i - 3)]), mount, total, avail);
                break;
            }
        }
        return found;
    }

    /// <summary>The volume and its level under <paramref name="t"/>, in the vocabulary of a host BeagleTerm measures (<see cref="HostVolume"/>).</summary>
    internal static HostVolume Volume(FleetDiskReading d, HostHealthThresholds t) =>
        new(d.Mount, d.TotalMb, d.FreeMb, HostHealth.VolumeLevel(d.TotalMb, d.FreeMb, d.InMemory ? t with { DiskLowGb = 0, DiskCriticalGb = 0 } : t));

    /// <summary>The disk alert of a machine: its home's and its temporary folder's volumes, and files that are almost used up; else none.</summary>
    internal static List<HostAlert> Alerts(FleetDiskReading d, HostHealthThresholds t)
    {
        List<FleetDiskReading> all = d.Temp is { } temp ? [d, temp] : [d];
        var alerts = HostHealth.Evaluate(0, null, null, null, null, null, all.Select(v => Volume(v, t)).ToList(), t);
        var files = all.Where(v => FilesShort(v, t, 1)).Select(v => $"{v.Mount} almost no room for new files").ToList();
        // One alert of a kind: the panel lists them by it.
        return files.Count == 0 ? alerts : [new HostAlert("disk", HostHealth.Error, string.Join(" / ", alerts.Select(a => a.Reason).Concat(files)))];
    }

    // A share only: how many files a filesystem can hold says nothing about how many are many.
    private static bool FilesShort(FleetDiskReading d, HostHealthThresholds t, double left) =>
        d is { Files: > 0 and var files, FilesFree: { } free } && 100.0 * free * left / files < t.DiskCriticalPercent;

    private static bool SpaceShort(FleetDiskReading d, HostHealthThresholds t, double left) =>
        Volume(d with { FreeMb = (long)(d.FreeMb * left) }, t).Level == HostHealth.Error;

    /// <summary>
    /// What the machine is about to run out of, the home first; null when nothing. <paramref name="left"/> is the part of the free room
    /// that counts: below 1 it asks whether there is room to spare, not only just enough.
    /// </summary>
    internal static IEnumerable<DiskShortage> Shortages(FleetDiskReading d, HostHealthThresholds t, double left = 1)
    {
        foreach (var (v, temp) in new[] { (d, false), (d.Temp, true) })
        {
            if (v is null) continue;
            if (SpaceShort(v, t, left)) yield return new(v.Mount, false, temp, v.InMemory, v.FreeMb, v.TotalMb);
            if (FilesShort(v, t, left)) yield return new(v.Mount, true, temp, v.InMemory, v.FilesFree!.Value, v.Files!.Value);
        }
    }

    /// <summary>
    /// Whether a reading says anything about <paramref name="s"/>: not when the temporary folder, or the number of files, was not read. Then
    /// it is no word of there being room again.
    /// </summary>
    internal static bool Tells(FleetDiskReading d, DiskShortage s)
    {
        if (s.Temp && d.Temp is null) return d.TempRead;
        var v = s.Temp ? d.Temp! : d;
        return v.Mount != s.Mount || !s.Files || v.Files is not null;
    }

    /// <summary>
    /// The machine's own daemon's answer (<paramref name="held"/>), when it has the temporary folder too, or on Windows, where nobody reads
    /// that. An older daemon's has not: then the machine is read directly, and its answer is used only when that fails.
    /// </summary>
    internal static async Task<FleetDiskReading?> HeldOrDirectAsync(Func<CancellationToken, Task<FleetDiskReading?>> held,
        Func<CancellationToken, Task<FleetDiskReading?>> direct, bool windows, CancellationToken ct)
    {
        var answer = await held(ct).ConfigureAwait(false);
        return answer is not null && (windows || answer.TempRead) ? answer : await direct(ct).ConfigureAwait(false) ?? answer;
    }

    /// <summary>The disk alert for a volume under the floor (<c>kind: disk</c>, warning or error), else none.</summary>
    internal static List<HostAlert> Alerts(HostVolume v, HostHealthThresholds t) =>
        HostHealth.Evaluate(0, null, null, null, null, null, [v], t);

    /// <summary>
    /// How a machine's disk is read, or null where it cannot be (a transport with no shell): the poller then reports no figure.
    /// </summary>
    internal static Func<CancellationToken, Task<FleetDiskReading?>>? ReaderFor(ITmanTransport transport, FleetMachineSpec spec)
    {
        if (transport is LocalTmanTransport) return HereAsync;
        if (IsWindows(spec))
            return transport is SshTmanTransport ssh ? async ct => Parse(await ssh.RunLineAsync(WindowsLine, Timeout, ct).ConfigureAwait(false)) : null;
        if (transport.ShellFor(["-s"]) is null) return null;
        return async ct => ParseAll(await TmanExec.RunScriptAsync(transport, ["-s"], Script, Timeout, ct).ConfigureAwait(false));
    }

    internal static bool IsWindows(FleetMachineSpec spec) => string.Equals(spec.Os, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>This host's disk: with the same script as any other machine's, else (Windows, no df) its home's drive alone.</summary>
    internal static async Task<FleetDiskReading?> HereAsync(CancellationToken ct) =>
        (OperatingSystem.IsWindows() ? null : ParseAll(await ProcChain.RunShAsync("sh", ["-s"], Script, Timeout, ct).ConfigureAwait(false)))
        ?? Local(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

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
