using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Kdl;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// One add-on: a program that starts with the session server and runs for as long as it does (docs/features/addons.md).
/// Declared in <c>addons.kdl</c> (<see cref="BeagleTerm.Utilities.BeagleTermPaths.AddonsConfigPathFor"/>):
/// <code>
/// addon "ai-usage" {
///     command "~/.local/bin/ai-usage"
///     args "--status"
///     host "local"          // or this machine's name; default local
///     enabled #true         // default #true
///     service cores=0.05 mem=128   // its booking where tman runs work; "service #false" starts it directly
/// }
/// </code>
/// </summary>
internal sealed record AddonEntry(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    string Host = AddonEntry.LocalHost,
    bool Enabled = true,
    bool Service = true,
    double Cores = AddonEntry.DefaultCores,
    int MemoryMb = AddonEntry.DefaultMemoryMb)
{
    public const string LocalHost = "local";
    public const double DefaultCores = 0.05;
    public const int DefaultMemoryMb = 128;
    public const int MaxArgs = 64;
    public const int MaxAddons = 32;

    /// <summary>1-48 letters, digits, '.', '_' or '-', starting with a letter or digit: it becomes a process tag and a tman run name.</summary>
    private static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,47}$", RegexOptions.CultureInvariant);

    public static bool IsValidName(string? name) => name is not null && NamePattern.IsMatch(name);

    /// <summary>
    /// A service booking's floor: the one bound addons.kdl, <c>addon.add</c>, <c>bctl addon add</c> and the spawn's
    /// <c>service</c> param (LaunchBooking.Service, which reads these) all check, so a value one accepts is never dropped
    /// unseen by another.
    /// </summary>
    public const double MinCores = 0.01, MaxCores = 4;
    public const int MinMemoryMb = 16, MaxMemoryMb = 4096;

    public static bool CoresInBounds(double cores) => cores is >= MinCores and <= MaxCores;

    public static bool MemoryInBounds(int mb) => mb is >= MinMemoryMb and <= MaxMemoryMb;

    public static string CoresBounds => FormattableString.Invariant($"{MinCores}-{MaxCores} cores");

    public static string MemoryBounds => FormattableString.Invariant($"{MinMemoryMb}-{MaxMemoryMb} MB");

    /// <summary>
    /// What the daemon would start, in one string: a change to any of it is a new configuration, which is what lets a
    /// stopped add-on (missing command, crash loop) try again. <see cref="Enabled"/> is not part of it: turning an add-on
    /// off and on is its own act.
    /// </summary>
    public string Fingerprint
    {
        get
        {
            var text = string.Join("\u001f", new[] { Name, Command, Host, Service ? "service" : "direct",
                Cores.ToString("R", CultureInfo.InvariantCulture), MemoryMb.ToString(CultureInfo.InvariantCulture) }.Concat(Args));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        }
    }

    /// <summary>
    /// The command line as it is shown everywhere (Settings, <c>addon list</c>, the log, a notice): anything in it that is, or
    /// looks like, a credential is replaced (<see cref="AddonRules.ShownArgs"/>). Only the program itself is given the rest.
    /// </summary>
    public string CommandLine => string.Join(' ', AddonRules.ShownArgs([Command, .. Args]).Select(Quote));

    private static string Quote(string s) => s.Length > 0 && s.All(c => !char.IsWhiteSpace(c) && c is not '"' and not '\'') ? s : "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Whether this daemon runs it: <c>local</c> means the host whose file it is; a machine name (any case) lets one file
    /// shared across machines say where each add-on runs.
    /// </summary>
    public bool RunsOn(string machineName) =>
        string.Equals(Host, LocalHost, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Host, machineName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What <see cref="AddonConfigFile.Parse"/> read: the entries, and a problem per entry (or for the file) it could not use.
/// <paramref name="Usable"/> is false when the file as a whole could not be used (a syntax error, too large, unreadable):
/// then its entries say nothing about which add-ons should run, and the supervisor keeps what it had. <paramref name="Held"/>
/// names the add-ons declared in it whose entry has a problem: a typo in one is not that add-on's removal.
/// </summary>
internal sealed record AddonConfig(IReadOnlyList<AddonEntry> Entries, IReadOnlyList<string> Problems, bool Usable = true,
    IReadOnlySet<string>? Held = null)
{
    public static readonly AddonConfig Empty = new([], []);

    public static AddonConfig Unusable(string problem) => new([], [problem], Usable: false);

    /// <summary>Whether the file names <paramref name="name"/> at all, usable or not.</summary>
    public bool Declares(string name) =>
        Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) || Held?.Contains(name) == true;
}

/// <summary>Reads and writes <c>addons.kdl</c>. The daemon is its only writer (<c>addon.add</c>, <c>addon.enable</c> …).</summary>
internal static class AddonConfigFile
{
    /// <summary>The file is the user's, read whole: a bound on its size, so a mistake cannot exhaust the daemon.</summary>
    internal const int MaxBytes = 256 * 1024;

    public static AddonConfig Parse(string text)
    {
        List<KdlNode> nodes;
        try { nodes = new KdlTreeReader(text).ReadDocument(); }
        catch (FormatException ex) { return AddonConfig.Unusable($"addons.kdl: {ex.Message}"); }

        var entries = new List<AddonEntry>();
        var problems = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            if (node.Name != "addon") { problems.Add($"line {node.Line}: unknown node '{node.Name}' (expected addon \"<name>\" {{ … }})"); continue; }
            var name = node.Args.FirstOrDefault() as string;
            if (!AddonEntry.IsValidName(name)) { problems.Add($"line {node.Line}: an add-on's name is 1-48 letters, digits, '.', '_' or '-'"); continue; }
            if (!names.Add(name!)) { problems.Add($"line {node.Line}: add-on '{name}' is declared twice; the first one is used"); continue; }
            if (entries.Count >= AddonEntry.MaxAddons) { held.Add(name!); problems.Add($"line {node.Line}: at most {AddonEntry.MaxAddons} add-ons; '{name}' is ignored"); continue; }
            if (node.Value("command") is not string command || string.IsNullOrWhiteSpace(command)) { held.Add(name!); problems.Add($"line {node.Line}: add-on '{name}' has no command"); continue; }

            var args = node.Child("args")?.Args.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture) ?? "").ToList() ?? [];
            if (args.Count > AddonEntry.MaxArgs) { held.Add(name!); problems.Add($"line {node.Line}: add-on '{name}' has more than {AddonEntry.MaxArgs} args"); continue; }
            if (command.Any(char.IsControl) || args.Any(a => a.Any(char.IsControl))) { held.Add(name!); problems.Add($"line {node.Line}: add-on '{name}' has a control character in its command or args"); continue; }
            var host = node.Value("host") as string is { Length: > 0 } h ? h : AddonEntry.LocalHost;
            var enabled = node.Value("enabled") is not false;

            var service = true;
            var cores = AddonEntry.DefaultCores;
            var mem = AddonEntry.DefaultMemoryMb;
            if (node.Child("service") is { } svc)
            {
                if (svc.Args.FirstOrDefault() is false) service = false;
                // The bounds the booking itself checks (LaunchBooking.Service): a value outside them is said, never dropped unseen.
                if (svc.Props.TryGetValue("cores", out var c))
                {
                    if (c is double cd && AddonEntry.CoresInBounds(cd)) cores = cd;
                    else problems.Add($"line {svc.Line}: add-on '{name}': cores is {AddonEntry.CoresBounds}; booked at the default {AddonEntry.DefaultCores}");
                }
                if (svc.Props.TryGetValue("mem", out var m))
                {
                    if (m is double md && md == Math.Floor(md) && md <= int.MaxValue && AddonEntry.MemoryInBounds((int)md)) mem = (int)md;
                    else problems.Add($"line {svc.Line}: add-on '{name}': mem is {AddonEntry.MemoryBounds}; booked at the default {AddonEntry.DefaultMemoryMb}");
                }
            }
            entries.Add(new AddonEntry(name!, command, args, host, enabled, service, cores, mem));
        }
        return new AddonConfig(entries, problems, Held: held);
    }

    /// <summary>The file's text for <paramref name="entries"/>: every value quoted, so it reads back exactly.</summary>
    public static string Format(IReadOnlyList<AddonEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append("// Add-ons: programs BeagleTerm's session server starts with it and keeps running (docs/features/addons.md).\n");
        sb.Append("// Edit here, in Settings > Add-ons, or with bctl addon add|enable|disable|remove.\n");
        foreach (var e in entries)
        {
            sb.Append('\n').Append("addon ").Append(Str(e.Name)).Append(" {\n");
            sb.Append("    command ").Append(Str(e.Command)).Append('\n');
            if (e.Args.Count > 0) sb.Append("    args ").Append(string.Join(' ', e.Args.Select(Str))).Append('\n');
            if (!string.Equals(e.Host, AddonEntry.LocalHost, StringComparison.OrdinalIgnoreCase)) sb.Append("    host ").Append(Str(e.Host)).Append('\n');
            sb.Append("    enabled ").Append(e.Enabled ? "#true" : "#false").Append('\n');
            if (!e.Service) sb.Append("    service #false\n");
            else if (e.Cores != AddonEntry.DefaultCores || e.MemoryMb != AddonEntry.DefaultMemoryMb)
                sb.Append("    service cores=").Append(e.Cores.ToString("R", CultureInfo.InvariantCulture))
                  .Append(" mem=").Append(e.MemoryMb.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("}\n");
        }
        return sb.ToString();
    }

    private static string Str(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", '\r' => "\\r", _ => c.ToString() });
        return sb.Append('"').ToString();
    }

    /// <summary>Reads the file; a missing file is no add-ons, never an error.</summary>
    public static AddonConfig Read(string path)
    {
        try
        {
            // Only a file that is certainly not there is "no add-ons": File.Exists is also false for a directory this account
            // cannot read just now, and reading that as an empty list would end every add-on that runs.
            try { File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return AddonConfig.Empty; }
            return ReadBounded(path, MaxBytes) is { } text ? Parse(text) : AddonConfig.Unusable($"addons.kdl is larger than {MaxBytes / 1024} KB");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AddonConfig.Unusable($"addons.kdl could not be read: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The file's text, or null when it is longer than <paramref name="maxBytes"/>. Opened once and never blocking on what
    /// it is (<see cref="RegularFileOpen"/>), and the bound is on what is read, so a file swapped or growing meanwhile
    /// cannot get past it.
    /// </summary>
    internal static string? ReadBounded(string path, int maxBytes)
    {
        using var handle = RegularFileOpen.Open(path, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
        var buffer = new byte[maxBytes + 1];
        var read = 0;
        while (read < buffer.Length && RandomAccess.Read(handle, buffer.AsSpan(read), read) is > 0 and var n) read += n;
        if (read > maxBytes) return null;
        var span = buffer.AsSpan(0, read);
        return Encoding.UTF8.GetString(span.StartsWith(Encoding.UTF8.Preamble) ? span[Encoding.UTF8.Preamble.Length..] : span);
    }

    /// <summary>What identifies the file's current contents, cheaply: a change means read it again.</summary>
    public static (long Length, DateTime WrittenUtc)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Replaces the file (temp file, flush, rename), creating its directory: never a half-written file, and never one this
    /// daemon would then refuse to read (<see cref="MaxBytes"/>) — that is refused with the file untouched.
    /// </summary>
    public static async Task WriteAsync(string path, IReadOnlyList<AddonEntry> entries, CancellationToken ct)
    {
        var text = Format(entries);
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
            throw new AddonRefusal("too-large", $"The add-ons' list would be larger than {MaxBytes / 1024} KB; use shorter arguments");
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        await BeagleTerm.Utilities.AtomicFile.WriteAllTextAsync(path, text, ct).ConfigureAwait(false);
    }
}
