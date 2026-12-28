using System.Globalization;
using System.Text;
using BeagleTerm.SessionServer.Kdl;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>A user reserve: cores and memory no queue may book, absolute or a percentage of the host.</summary>
internal sealed record FleetReserve(double? Cores, long? MemMb, double? CoresPercent = null, double? MemPercent = null);

/// <summary>
/// One machine of the allocation inventory (<c>~/.config/fleet/machines.kdl</c>, owned by dev-setup;
/// docs/features/fleet-allocation.md). A machine is a tman SURFACE; <see cref="Host"/> names the
/// physical hardware it shares with its siblings (a WSL distro and the Windows install beside it).
/// </summary>
/// <param name="Reach"><c>local</c> (this daemon's own host), <c>ssh</c>, or <c>wsl</c> (a distro of this Windows host).</param>
internal sealed record FleetMachineSpec(
    string Name,
    string Reach,
    string? Ssh,
    string? Wsl,
    string Role,
    string? Fit,
    string? Kind,
    string Host,
    string Os,
    string Surface,
    FleetReserve? UserReserve,
    int? AgentSlots = null)
{
    /// <summary>The physical machine's logical cores (<c>host-cores</c>), on a surface of a WSL+Windows host.</summary>
    public double? HostCores { get; init; }

    /// <summary>The physical machine's memory (<c>host-mem</c>), in MB.</summary>
    public long? HostMemMb { get; init; }

    /// <summary>The one mode of its host this surface runs in (<c>wakes-in "linux"</c>); null for one that is always there.</summary>
    public string? WakesIn { get; init; }

    /// <summary>This surface's part of the machine (<c>share "50%"</c>), 0..1; null when the file sets none.</summary>
    public double? Share { get; init; }

    /// <summary>The self-hosted CI runners on this surface and what one job of each books (<c>ci-runner {…}</c>).</summary>
    public IReadOnlyList<FleetCiRunner> CiRunners { get; init; } = [];

    /// <summary>When the machine is taken for maintenance (<c>window at="02:30" minutes=20 day="sunday" what="updates" zone="America/Chicago"</c>).</summary>
    public IReadOnlyList<FleetWindow> Maintenance { get; init; } = [];

    /// <summary>Said of the file's windows that are not in <see cref="Maintenance"/>, or null when all are.</summary>
    public string? MaintenanceProblem { get; init; }

    /// <summary>
    /// The file says that no other machine reads its disk: <c>disk-read "off"</c>, or <c>inventory-copy "off"</c> on a Windows surface
    /// (a side that is to get nothing of ours gets no PowerShell started on it either).
    /// </summary>
    public bool DiskReadOff { get; init; }

    /// <summary>Whether this daemon reads its free disk. Its own machine's always: that is a look at its own drive, on Windows without a process.</summary>
    public bool ReadsDisk => !DiskReadOff || Reach == "local";

    /// <summary>
    /// Why this daemon cannot poll the surface (<see cref="Reach"/> is <c>none</c>): the entry is still
    /// shown, marked unreachable with this reason, never dropped.
    /// </summary>
    public string? Unreachable { get; init; }
}

/// <summary>A <c>ci-runner { dir; cores; mem }</c> booking: what one job of that runner books in tman.</summary>
internal sealed record FleetCiRunner(string? Dir, double? Cores, long? MemMb);

/// <summary>
/// Reads the inventory. The file is a small KDL subset: one <c>machine "name" { key value; … }</c>
/// node per machine, values strings, numbers or <c>#true</c>/<c>#false</c>, a nested
/// <c>user-reserve { cores 2; mem "6g" }</c>. Unknown keys are kept out, never fatal: dev-setup owns
/// the file and may add to it before this reader learns a key. A malformed file reads as no
/// inventory (with the problem named), never as a partial one.
/// </summary>
internal static class FleetInventory
{
    internal const int MaxMachines = 64;
    internal const int MaxFileBytes = 256 * 1024;
    internal const int MaxWindows = 16;

    internal static readonly IReadOnlySet<string> Roles =
        new HashSet<string>(StringComparer.Ordinal) { "hub", "runner", "e2e", "dev", "wsl", "ssh", "local" };

    /// <summary>A maintenance window, or null when it lacks a time or a length, or names a day or zone nobody knows. No zone: this host's.</summary>
    private static FleetWindow? WindowOf(KdlNode node)
    {
        if (node.Value("at") is not string at || !TimeOnly.TryParseExact(at, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time)
            || node.Value("minutes") is not double minutes || minutes is < 1 or > 1440) return null;
        DayOfWeek? day = null;
        if (node.Value("day") is { } named)
        {
            if (Enum.GetValues<DayOfWeek>().Where(d => string.Equals(d.ToString(), named as string, StringComparison.OrdinalIgnoreCase)).ToList() is not [var known]) return null;
            day = known;
        }
        var zone = TimeZoneInfo.Local;
        if (node.Value("zone") is { } id && !(id is string s && TimeZoneInfo.TryFindSystemTimeZoneById(s, out zone!))) return null;
        return new FleetWindow(day, time, (int)minutes, node.Value("what") as string is { Length: > 0 and <= 80 } what ? what : null, zone);
    }

    /// <summary>
    /// The inventory for this daemon: the file's machines, with the one that is THIS host marked
    /// <c>local</c> (and one synthesized when the file names none), and a missing file read as the
    /// local machine alone.
    /// </summary>
    /// <param name="isMe">
    /// Whether an ssh destination is THIS machine — decided by address (<see cref="FleetLocality"/>), as
    /// dev-setup's <c>resolve_target</c> does: the file is the same on every box, the hub included, so an
    /// entry's name or a hostname alone cannot say "this is me".
    /// </param>
    public static (IReadOnlyList<FleetMachineSpec> Machines, string? Problem) Load(string path, string localName, string localOs,
        Func<string, bool>? isMe = null)
    {
        string? text = null;
        string? problem = null;
        try
        {
            // An empty path is "no inventory": this host alone.
            var info = string.IsNullOrEmpty(path) ? null : new FileInfo(path);
            if (info is { Exists: true })
            {
                if (info.Length > MaxFileBytes) problem = "the machine inventory is too large";
                else text = File.ReadAllText(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = "the machine inventory could not be read";
        }
        var (machines, parseProblem) = text is null ? ([], null) : Parse(text, localName, localOs, isMe);
        return (WithLocal(machines, localName, localOs), problem ?? parseProblem);
    }

    /// <summary>Parses the file's text. A syntax error yields no machines and the problem.</summary>
    public static (IReadOnlyList<FleetMachineSpec> Machines, string? Problem) Parse(string text, string localName, string localOs,
        Func<string, bool>? isMe = null)
    {
        List<KdlNode> nodes;
        try { nodes = new KdlTreeReader(text).ReadDocument(); }
        catch (FormatException ex) { return ([], "the machine inventory is not valid: " + ex.Message); }

        var raw = new List<(KdlNode Node, string Name)>();
        foreach (var n in nodes)
        {
            if (n.Name != "machine") continue;
            if (n.Args.FirstOrDefault() is not string name || !IsName(name)) continue;
            if (raw.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            raw.Add((n, name));
            if (raw.Count >= MaxMachines) break;
        }
        var names = new HashSet<string>(raw.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        var localHost = HostOfName(localName);
        var list = new List<FleetMachineSpec>();
        foreach (var (node, name) in raw)
        {
            string? Str(string key) => node.Value(key) as string;
            bool Flag(string key) => node.Value(key) is true;
            bool IsOff(string key) => node.Value(key) is false || Lower(Str(key)) == "off";
            var ssh = Str("ssh");
            var wsl = Str("wsl");
            if (ssh is not null && !IsSshTarget(ssh)) ssh = null;
            if (wsl is not null && !IsName(wsl)) wsl = null;
            var forced = Environment.GetEnvironmentVariable("FLEET_LOCAL_MACHINE");
            var local = Flag("local")
                || (!string.IsNullOrEmpty(forced) ? string.Equals(name, forced, StringComparison.OrdinalIgnoreCase)
                    // By address when we can ask; a name alone decides only for a caller with no way to
                    // (a Windows box's name is its WSL surface's label too).
                    : isMe is null ? string.Equals(name, localName, StringComparison.OrdinalIgnoreCase)
                      : ssh is not null && wsl is null && isMe(ssh));
            var reach = wsl is not null ? "wsl" : local ? "local" : ssh is not null ? "ssh" : "none";
            var kind = Str("kind");
            var os = Lower(Str("os")) switch
            {
                { } o when o is "linux" or "windows" or "macos" => o,
                _ => wsl is not null ? "linux"
                    : local && Flag("local") ? localOs
                    : name.EndsWith("-win", StringComparison.OrdinalIgnoreCase) || (kind?.Contains("win", StringComparison.OrdinalIgnoreCase) ?? false) ? "windows"
                    : "linux",
            };
            var surface = Lower(Str("surface")) switch
            {
                { } s when s is "native" or "wsl" => s,
                _ => wsl is not null || (os == "linux" && names.Contains(name + "-win")) ? "wsl" : "native",
            };
            var host = Str("host") is { } h && IsName(h) ? h
                : wsl is not null ? localHost
                : name.EndsWith("-win", StringComparison.OrdinalIgnoreCase) && names.Contains(name[..^4]) ? name[..^4]
                : name;
            var role = Str("role") is { } r && Roles.Contains(r) ? r : reach == "local" ? "local" : reach == "wsl" ? "wsl" : "ssh";
            var windowNodes = node.Children.Where(c => c.Name == "window").ToList();
            var windows = windowNodes.Take(MaxWindows).Select(WindowOf).OfType<FleetWindow>().ToList();
            list.Add(new FleetMachineSpec(name, reach, ssh, wsl, role, Str("fit"), kind, host, os, surface,
                ReserveOf(node.Child("user-reserve")),
                node.Value("agent-slots") is double slots and >= 1 and <= 256 && slots == Math.Floor(slots) ? (int)slots : null)
            {
                HostCores = node.Value("host-cores") is double hc and > 0 and <= 4096 ? hc : null,
                HostMemMb = MemOf(node.Value("host-mem")),
                DiskReadOff = IsOff("disk-read") || (os == "windows" && IsOff("inventory-copy")),
                WakesIn = node.Value("wakes-in") is string wakes && IsName(wakes) ? wakes : null,
                Share = node.Value("share") switch
                {
                    string sh when TryPercent(sh, out var pct) => pct / 100,
                    double d when d is > 0 and <= 1 => d,
                    _ => null,
                },
                CiRunners = node.Children.Where(c => c.Name == "ci-runner").Take(16)
                    .Select(c => new FleetCiRunner(c.Value("dir") as string,
                        c.Value("cores") is double cc and >= 0 ? cc : null, MemOf(c.Value("mem"))))
                    .ToList(),
                Maintenance = windows,
                MaintenanceProblem = (windowNodes.Count - windows.Count) switch
                {
                    0 => null,
                    1 => "1 maintenance window in the machine inventory could not be used",
                    var n => $"{n} maintenance windows in the machine inventory could not be used",
                },
                Unreachable = reach == "none" ? "the inventory gives no ssh or wsl target for it" : null,
            });
        }
        // Two entries claiming to be this host: the one named for it wins, else the first.
        var locals = list.Where(m => m.Reach == "local").ToList();
        if (locals.Count > 1)
        {
            // A WSL distro and its Windows host can share an address (mirrored networking): the surface
            // whose os is this one's is the one this daemon runs on.
            // The os first: a Windows box's own name is usually its WSL surface's label.
            var sameOs = locals.Where(m => m.Os == localOs).ToList();
            var pool = sameOs.Count > 0 ? sameOs : locals;
            var keep = pool.FirstOrDefault(m => string.Equals(m.Name, localName, StringComparison.OrdinalIgnoreCase)) ?? pool[0];
            list = list.Select(m => m.Reach == "local" && !ReferenceEquals(m, keep)
                ? m.Ssh is not null ? m with { Reach = "ssh" }
                    : m with { Reach = "none", Unreachable = $"it is marked local, as {keep.Name} is, and has no ssh target" }
                : m).ToList();
        }
        return (list, null);
    }

    private static IReadOnlyList<FleetMachineSpec> WithLocal(IReadOnlyList<FleetMachineSpec> machines, string localName, string localOs)
    {
        if (machines.Any(m => m.Reach == "local")) return machines;
        var self = new FleetMachineSpec(HostOfName(localName), "local", null, null, "local", null, null,
            HostOfName(localName), localOs, "native", null);
        return [self, .. machines];
    }

    /// <summary>The short, lower-case host name a machine name stands for.</summary>
    internal static string HostOfName(string machineName)
    {
        var dot = machineName.IndexOf('.');
        return (dot > 0 ? machineName[..dot] : machineName).ToLowerInvariant();
    }

    private static string? Lower(string? s) => s?.Trim().ToLowerInvariant();

    internal static bool IsName(string? s) =>
        !string.IsNullOrEmpty(s) && s.Length <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>An ssh destination: an alias or <c>user@host</c>; never something ssh would read as an option.</summary>
    internal static bool IsSshTarget(string? s) =>
        !string.IsNullOrEmpty(s) && s.Length <= 255 && s[0] != '-'
        && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '@' or ':');

    private static FleetReserve? ReserveOf(KdlNode? node)
    {
        if (node is null) return null;
        double? cores = null, coresPct = null, memPct = null;
        long? memMb = null;
        switch (node.Value("cores"))
        {
            case double d when d >= 0: cores = d; break;
            case string s when TryPercent(s, out var p): coresPct = p; break;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d2) && d2 >= 0: cores = d2; break;
        }
        switch (node.Value("mem"))
        {
            case double d when d >= 0: memMb = (long)d; break;
            case string s when TryPercent(s, out var p): memPct = p; break;
            case string s when ParseMemMb(s) is { } mb: memMb = mb; break;
        }
        return cores is null && memMb is null && coresPct is null && memPct is null ? null : new FleetReserve(cores, memMb, coresPct, memPct);
    }

    private static long? MemOf(object? v) => v switch
    {
        double d when d >= 0 => (long)d,
        string s => ParseMemMb(s),
        _ => null,
    };

    private static bool TryPercent(string s, out double pct)
    {
        pct = 0;
        s = s.Trim();
        return s.EndsWith('%') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out pct) && pct is >= 0 and <= 100;
    }

    /// <summary><c>512m</c>, <c>6g</c>, <c>6G</c>, <c>1t</c> or a bare number of megabytes.</summary>
    internal static long? ParseMemMb(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s.EndsWith('b')) s = s[..^1];
        double mult = 1;
        if (s.EndsWith('k')) { mult = 1.0 / 1024; s = s[..^1]; }
        else if (s.EndsWith('m')) { s = s[..^1]; }
        else if (s.EndsWith('g')) { mult = 1024; s = s[..^1]; }
        else if (s.EndsWith('t')) { mult = 1024 * 1024; s = s[..^1]; }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 ? (long)Math.Round(v * mult) : null;
    }
}

/// <summary>
/// "Is this ssh destination me?" by address, as dev-setup's <c>resolve_target</c>: the hostname
/// <c>ssh -G &lt;alias&gt;</c> resolves the alias to is one of this machine's addresses
/// (loopback included). Bounded: <c>ssh -G</c> reads config only, and a name lookup gets a second.
/// </summary>
internal static class FleetLocality
{
    public static Func<string, bool> ForThisMachine(string localName)
    {
        var addresses = LocalAddresses();
        return alias => IsThisMachine(alias, localName, addresses);
    }

    internal static bool IsThisMachine(string alias, string localName, IReadOnlySet<System.Net.IPAddress> addresses)
    {
        if (!FleetInventory.IsSshTarget(alias)) return false;
        string? hostname;
        try
        {
            var r = TmanExec.RunProcessAsync(TmanExec.SshClient, ["-G", "--", alias], TimeSpan.FromSeconds(3), CancellationToken.None)
                .GetAwaiter().GetResult();
            hostname = r.ExitCode == 0 ? HostnameOf(r.Stdout) : null;
        }
        catch (Exception) { hostname = null; }
        hostname ??= alias.Contains('@') ? alias[(alias.IndexOf('@') + 1)..] : alias;
        return Matches(hostname, addresses, name =>
        {
            try
            {
                var t = System.Net.Dns.GetHostAddressesAsync(name);
                return t.Wait(TimeSpan.FromSeconds(1)) ? t.Result : [];
            }
            catch (Exception) { return []; }
        });
    }

    /// <summary>The <c>hostname</c> line of <c>ssh -G</c>'s output.</summary>
    internal static string? HostnameOf(string sshG)
    {
        foreach (var line in sshG.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("hostname ", StringComparison.OrdinalIgnoreCase)) return t[9..].Trim();
        }
        return null;
    }

    /// <summary>By address only: a hostname equal to ours proves nothing (the hub's is not its label).</summary>
    internal static bool Matches(string hostname, IReadOnlySet<System.Net.IPAddress> addresses,
        Func<string, System.Net.IPAddress[]> resolve)
    {
        var ips = System.Net.IPAddress.TryParse(hostname, out var ip) ? [ip] : resolve(hostname);
        return ips.Any(a => System.Net.IPAddress.IsLoopback(a) || addresses.Contains(a));
    }

    internal static IReadOnlySet<System.Net.IPAddress> LocalAddresses()
    {
        var set = new HashSet<System.Net.IPAddress>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    set.Add(u.Address);
        }
        catch (Exception) { /* no interfaces readable: only names and loopback match */ }
        return set;
    }
}
