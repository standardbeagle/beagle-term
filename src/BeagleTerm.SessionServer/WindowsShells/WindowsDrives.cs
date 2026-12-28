using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.WindowsShells;

/// <summary>
/// The Windows drives mounted in this distro, read from <c>/proc/mounts</c> — never assumed to be
/// <c>/mnt/c</c> (<c>automount.root</c> moves them, a machine's system drive need not be C:, and a
/// distro can have none) — and the path mapping that follows from them.
/// </summary>
internal sealed partial class WindowsDrives
{
    /// <param name="Root">The drive as Windows names it: <c>C:</c>.</param>
    /// <param name="MountPoint">Where it is mounted: <c>/mnt/c</c>.</param>
    internal sealed record Drive(string Root, string MountPoint);

    public IReadOnlyList<Drive> All { get; }

    private WindowsDrives(IReadOnlyList<Drive> drives) => All = drives;

    /// <summary>The mounts whose source is a whole drive (<c>C:\</c>, WSL 2's 9p/virtiofs, or <c>C:</c>, WSL 1's drvfs).</summary>
    public static WindowsDrives Parse(string procMounts)
    {
        var drives = new List<Drive>();
        foreach (var line in procMounts.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !DriveSource().IsMatch(Unescape(fields[0]))) continue;
            var root = char.ToUpperInvariant(fields[0][0]) + ":";
            // The same drive mounted twice (a bind mount): the first is the distro's own.
            if (drives.All(d => d.Root != root)) drives.Add(new Drive(root, Unescape(fields[1]).TrimEnd('/')));
        }
        return new WindowsDrives(drives);
    }

    /// <summary>A path on a Windows drive as this distro reads it, or null when the drive is not mounted.</summary>
    public string? ToLinux(string? windowsPath)
    {
        if (windowsPath is not { Length: >= 2 } || windowsPath[1] != ':') return null;
        if (windowsPath.Length > 2 && windowsPath[2] is not ('\\' or '/')) return null; // drive-relative: C:foo
        var drive = All.FirstOrDefault(d => string.Equals(d.Root, windowsPath[..2], StringComparison.OrdinalIgnoreCase));
        if (drive is null) return null;
        var rest = windowsPath[2..].Replace('\\', '/').Trim('/');
        return rest.Length == 0 ? drive.MountPoint + "/" : $"{drive.MountPoint}/{rest}";
    }

    /// <summary>
    /// A Linux folder as Windows names it: <c>C:\…</c> on a mounted drive, else null — it is reachable only as
    /// <c>\\wsl.localhost\&lt;distro&gt;\…</c>, which interop itself gives a program started there.
    /// </summary>
    public string? ToDrivePath(string linuxPath)
    {
        // The longest mount point wins: a drive may be mounted inside another.
        var drive = All.Where(d => linuxPath == d.MountPoint || linuxPath.StartsWith(d.MountPoint + "/", StringComparison.Ordinal))
            .MaxBy(d => d.MountPoint.Length);
        return drive is null ? null : drive.Root + "\\" + linuxPath[drive.MountPoint.Length..].Trim('/').Replace('/', '\\');
    }

    /// <summary><c>/proc/mounts</c> writes space, tab, newline and backslash as <c>\ooo</c>.</summary>
    internal static string Unescape(string field)
    {
        if (!field.Contains('\\')) return field;
        var sb = new StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && field.AsSpan(i + 1, 3).IndexOfAnyExceptInRange('0', '7') < 0)
            {
                sb.Append((char)Convert.ToInt32(field.Substring(i + 1, 3), 8));
                i += 3;
            }
            else sb.Append(field[i]);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^[A-Za-z]:\\?$")]
    private static partial Regex DriveSource();
}
