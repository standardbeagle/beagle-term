using System.Globalization;
using System.Text;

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
    int? AgentSlots = null);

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

    internal static readonly IReadOnlySet<string> Roles =
        new HashSet<string>(StringComparer.Ordinal) { "hub", "runner", "e2e", "dev", "wsl", "ssh", "local" };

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
        try { nodes = new KdlReader(text).ReadDocument(); }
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
            var reach = wsl is not null ? "wsl" : local ? "local" : ssh is not null ? "ssh" : null;
            if (reach is null) continue; // no way to reach it: nothing to poll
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
            list.Add(new FleetMachineSpec(name, reach, ssh, wsl, role, Str("fit"), kind, host, os, surface,
                ReserveOf(node.Child("user-reserve")),
                node.Value("agent-slots") is double slots and >= 1 and <= 256 && slots == Math.Floor(slots) ? (int)slots : null));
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
                ? m with { Reach = m.Ssh is not null ? "ssh" : "none" } : m).Where(m => m.Reach != "none").ToList();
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

    // ---- a KDL subset ------------------------------------------------------------------------------

    internal sealed class KdlNode(string name)
    {
        public string Name { get; } = name;
        public List<object?> Args { get; } = [];
        public Dictionary<string, object?> Props { get; } = new(StringComparer.Ordinal);
        public List<KdlNode> Children { get; } = [];

        /// <summary>A key's value: a property, else the first argument of a child node of that name.</summary>
        public object? Value(string key) =>
            Props.TryGetValue(key, out var v) ? v : Children.FirstOrDefault(c => c.Name == key) is { } c ? c.Args.FirstOrDefault() ?? (c.Children.Count > 0 ? null : true) : null;

        public KdlNode? Child(string key) => Children.FirstOrDefault(c => c.Name == key);
    }

    internal sealed class KdlReader(string text)
    {
        private int _pos;
        private int _depth;

        public List<KdlNode> ReadDocument()
        {
            var nodes = ReadNodes(topLevel: true);
            SkipSpaceAndNewlines();
            if (_pos < text.Length) throw Fail("unexpected '}'");
            return nodes;
        }

        private FormatException Fail(string what)
        {
            var line = 1 + text.AsSpan(0, Math.Min(_pos, text.Length)).Count('\n');
            return new FormatException($"{what} on line {line}");
        }

        private List<KdlNode> ReadNodes(bool topLevel)
        {
            var nodes = new List<KdlNode>();
            while (true)
            {
                SkipSpaceAndNewlines();
                if (_pos >= text.Length) { if (!topLevel) throw Fail("unclosed '{'"); return nodes; }
                if (text[_pos] == '}') return nodes;
                if (text[_pos] == ';') { _pos++; continue; }
                nodes.Add(ReadNode());
                if (nodes.Count > 4096) throw Fail("too many nodes");
            }
        }

        private KdlNode ReadNode()
        {
            var name = ReadValue() as string ?? throw Fail("a node name");
            var node = new KdlNode(name);
            while (true)
            {
                SkipSpace();
                if (_pos >= text.Length) return node;
                var c = text[_pos];
                if (c is '\n' or '\r' or ';') { _pos++; return node; }
                if (c == '}') return node;
                if (c == '{')
                {
                    _pos++;
                    if (++_depth > 8) throw Fail("nesting too deep");
                    node.Children.AddRange(ReadNodes(topLevel: false));
                    if (_pos >= text.Length || text[_pos] != '}') throw Fail("unclosed '{'");
                    _pos++;
                    _depth--;
                    return node;
                }
                var start = _pos;
                var value = ReadValue();
                if (_pos < text.Length && text[_pos] == '=' && value is string key && text[start] != '"')
                {
                    _pos++;
                    node.Props[key] = ReadValue();
                }
                else node.Args.Add(value);
            }
        }

        private object? ReadValue()
        {
            if (_pos >= text.Length) throw Fail("unexpected end");
            var c = text[_pos];
            if (c == '"') return ReadString();
            var start = _pos;
            while (_pos < text.Length && !char.IsWhiteSpace(text[_pos]) && text[_pos] is not ('{' or '}' or ';' or '=' or '"'))
                _pos++;
            var word = text[start.._pos];
            if (word.Length == 0) throw Fail($"unexpected '{c}'");
            return word switch
            {
                "#true" or "true" => true,
                "#false" or "false" => false,
                "#null" or "null" => null,
                _ when (char.IsAsciiDigit(word[0]) || word[0] is '-' or '+' or '.') && double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
                _ => word,
            };
        }

        private string ReadString()
        {
            _pos++; // opening quote
            var sb = new StringBuilder();
            while (_pos < text.Length)
            {
                var c = text[_pos++];
                if (c == '"') return sb.ToString();
                if (c == '\\' && _pos < text.Length)
                {
                    var e = text[_pos++];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                    continue;
                }
                if (c == '\n') throw Fail("unterminated string");
                sb.Append(c);
                if (sb.Length > 4096) throw Fail("string too long");
            }
            throw Fail("unterminated string");
        }

        private void SkipSpace()
        {
            while (_pos < text.Length)
            {
                var c = text[_pos];
                if (c is ' ' or '\t') { _pos++; continue; }
                if (c == '\\' && _pos + 1 < text.Length && text[_pos + 1] is '\n' or '\r')
                {
                    _pos++;
                    while (_pos < text.Length && text[_pos] is '\n' or '\r') _pos++;
                    continue;
                }
                if (c == '/' && _pos + 1 < text.Length && text[_pos + 1] == '/')
                {
                    while (_pos < text.Length && text[_pos] != '\n') _pos++;
                    continue;
                }
                if (c == '/' && _pos + 1 < text.Length && text[_pos + 1] == '*')
                {
                    var end = text.IndexOf("*/", _pos + 2, StringComparison.Ordinal);
                    _pos = end < 0 ? text.Length : end + 2;
                    continue;
                }
                return;
            }
        }

        private void SkipSpaceAndNewlines()
        {
            while (true)
            {
                SkipSpace();
                if (_pos < text.Length && text[_pos] is '\n' or '\r') { _pos++; continue; }
                return;
            }
        }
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
