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
///     secrets "OPENAI_API_KEY"     // BeagleTerm secrets it is given as variables, by name
///     about "What is left on each account"
///     added-by "you, in Settings"
/// }
/// // In services.kdl (docs/features/services.md) the node is `service`, its booking is `booking`, and it may also say:
/// //  cwd "~/work/agent"   restart "on-failure"   supervised-by "outside"   recycle after="24h" mem="1g"
/// off "agent:claude" "status:cmd-1"   // the other things hooked up on this host that are switched off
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
    int MemoryMb = AddonEntry.DefaultMemoryMb,
    IReadOnlyList<string>? Secrets = null,
    string? About = null,
    string? AddedBy = null,
    string? Cwd = null,
    string Restart = RestartRules.Always,
    bool Outside = false,
    RecycleRules? Recycle = null)
{
    public const string LocalHost = "local";
    public const double DefaultCores = 0.05;
    public const int DefaultMemoryMb = 128;
    public const int MaxArgs = 64;
    public const int MaxAddons = 32;
    public const int MaxSecrets = 16;
    public const int MaxAboutChars = 200;
    public const int MaxAddedByChars = 100;

    /// <summary>Text the page shows about an add-on: one line, bounded; null for nothing usable.</summary>
    public static string? ShownText(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Bounded before it is taken apart: whoever sent it chose its length.
        if (text.Length > max * 8) text = text[..(max * 8)];
        var line = string.Join(' ', new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    /// <summary>1-48 letters, digits, '.', '_' or '-', starting with a letter or digit: it becomes a process tag and a tman run name.</summary>
    private static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,47}\z", RegexOptions.CultureInvariant);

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
                Cores.ToString("R", CultureInfo.InvariantCulture), MemoryMb.ToString(CultureInfo.InvariantCulture) }.Concat(Args)
                .Concat((Secrets ?? []).Select(s => "\u001esecret:" + s))
                // Only what a service sets: an add-on's configuration keeps the fingerprint its records were written with.
                .Concat(Cwd is null ? [] : ["\u001ecwd:" + Cwd])
                .Concat(Restart == RestartRules.Always ? [] : ["\u001erestart:" + Restart])
                .Concat(Outside ? ["\u001eoutside"] : [])
                .Concat(Recycle is null ? [] : ["\u001erecycle:" + Recycle.Stamp]));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        }
    }

    /// <summary>
    /// Everything about the entry that decides what runs and whether it does: what the user approved is this, and an entry
    /// whose stamp differs is another one (<see cref="Fingerprint"/> leaves out on and off, which is its own act).
    /// </summary>
    public string Stamp => Fingerprint + (Enabled ? "+on" : "+off");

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
    IReadOnlySet<string>? Held = null, IReadOnlyList<string>? Off = null)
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
    /// <summary>Other hooked-up things that can be switched off on one host.</summary>
    internal const int MaxOff = 128;
    /// <summary>What a service's <c>supervised-by</c> says when something other than this server starts it again.</summary>
    internal const string OutsideWord = "outside";

    public static AddonConfig Parse(string text, SupervisedKind? kind = null)
    {
        kind ??= SupervisedKind.Addon;
        List<KdlNode> nodes;
        try { nodes = new KdlTreeReader(text).ReadDocument(); }
        catch (FormatException ex) { return AddonConfig.Unusable($"{kind.FileName}: {ex.Message}"); }

        var entries = new List<AddonEntry>();
        var problems = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var off = new List<string>();
        foreach (var node in nodes)
        {
            if (node.Name == "off" && !kind.HasRules)
            {
                off.AddRange(node.Args.OfType<string>().Where(HookedItems.IsSwitchId).Take(MaxOff - off.Count));
                continue;
            }
            if (node.Name != kind.Node) { problems.Add($"line {node.Line}: unknown node '{node.Name}' (expected {kind.Node} \"<name>\" {{ … }})"); continue; }
            var name = node.Args.FirstOrDefault() as string;
            if (!kind.IsValidName(name)) { problems.Add($"line {node.Line}: {kind.One}'s name is {kind.NameRule}"); continue; }
            if (!names.Add(name!)) { problems.Add($"line {node.Line}: {kind.Name} '{name}' is declared twice; the first one is used"); continue; }
            if (entries.Count >= kind.Max) { held.Add(name!); problems.Add($"line {node.Line}: at most {kind.Max} {kind.Name}s; '{name}' is ignored"); continue; }
            if (node.Value("command") is not string command || string.IsNullOrWhiteSpace(command)) { held.Add(name!); problems.Add($"line {node.Line}: {kind.Name} '{name}' has no command"); continue; }

            var args = node.Child("args")?.Args.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture) ?? "").ToList() ?? [];
            if (args.Count > AddonEntry.MaxArgs) { held.Add(name!); problems.Add($"line {node.Line}: {kind.Name} '{name}' has more than {AddonEntry.MaxArgs} args"); continue; }
            if (command.Any(char.IsControl) || args.Any(a => a.Any(char.IsControl))) { held.Add(name!); problems.Add($"line {node.Line}: {kind.Name} '{name}' has a control character in its command or args"); continue; }
            var host = node.Value("host") as string is { Length: > 0 } h ? h : AddonEntry.LocalHost;
            var enabled = node.Value("enabled") is not false;

            var secrets = node.Child("secrets")?.Args.OfType<string>().Distinct(StringComparer.Ordinal).ToList() ?? [];
            if (secrets.Count > AddonEntry.MaxSecrets || secrets.Any(x => !Secrets.SecretRules.IsValidName(x)))
            { held.Add(name!); problems.Add($"line {node.Line}: {kind.Name} '{name}': secrets are names of BeagleTerm secrets, at most {AddonEntry.MaxSecrets}"); continue; }

            string? cwd = null;
            var restart = RestartRules.Always;
            var outside = false;
            RecycleRules? recycle = null;
            if (kind.HasRules)
            {
                cwd = node.Value("cwd") as string is { Length: > 0 } dir ? dir : null;
                restart = node.Value("restart") as string ?? RestartRules.Always;
                var by = node.Value("supervised-by") as string;
                outside = by == OutsideWord;
                var wrong = cwd is not null && !AddonRules.IsCwd(cwd) ? "its cwd is a full path, or one under ~"
                    : !RestartRules.IsValid(restart) ? "restart is always, on-failure or never"
                    : by is not null && !outside ? $"supervised-by is \"{OutsideWord}\", or left out" : null;
                // Said twice, or in another way, part of it would be dropped unseen.
                if (node.Props.ContainsKey("recycle") || node.Children.Count(c => c.Name == "recycle") > 1) wrong ??= "recycle is one line in its block: recycle after=\"24h\" mem=\"1g\"";
                if (wrong is null && node.Child("recycle") is { } r)
                {
                    (recycle, wrong) = RecycleRules.Read(r.Props.ToDictionary(p => p.Key,
                        p => p.Value is string or double ? Convert.ToString(p.Value, CultureInfo.InvariantCulture) : null, StringComparer.Ordinal), wire: false);
                    // Said as an argument or a child node it would be dropped unseen.
                    if (wrong is null && (recycle is null || r.Args.Count > 0 || r.Children.Count > 0)) wrong = "recycle is said as recycle after=\"24h\" mem=\"1g\"";
                    wrong ??= RecycleProblem(outside, node.Child(kind.BookingNode)?.Args.FirstOrDefault() is not false);
                }
                // Held, never guessed: a rule read wrong could start again what must not run twice.
                if (wrong is not null) { held.Add(name!); problems.Add($"line {node.Line}: {kind.Name} '{name}': {wrong}"); continue; }
            }

            var service = true;
            var cores = AddonEntry.DefaultCores;
            var mem = AddonEntry.DefaultMemoryMb;
            if (node.Child(kind.BookingNode) is { } svc)
            {
                if (svc.Args.FirstOrDefault() is false) service = false;
                // The bounds the booking itself checks (LaunchBooking.Service): a value outside them is said, never dropped unseen.
                if (svc.Props.TryGetValue("cores", out var c))
                {
                    if (c is double cd && AddonEntry.CoresInBounds(cd)) cores = cd;
                    else problems.Add($"line {svc.Line}: {kind.Name} '{name}': cores is {AddonEntry.CoresBounds}; booked at the default {AddonEntry.DefaultCores}");
                }
                if (svc.Props.TryGetValue("mem", out var m))
                {
                    if (m is double md && md == Math.Floor(md) && md <= int.MaxValue && AddonEntry.MemoryInBounds((int)md)) mem = (int)md;
                    else problems.Add($"line {svc.Line}: {kind.Name} '{name}': mem is {AddonEntry.MemoryBounds}; booked at the default {AddonEntry.DefaultMemoryMb}");
                }
            }
            entries.Add(new AddonEntry(name!, command, args, host, enabled, service, cores, mem,
                secrets.Count > 0 ? secrets : null, AddonEntry.ShownText(node.Value("about") as string, AddonEntry.MaxAboutChars),
                AddonEntry.ShownText(node.Value("added-by") as string, AddonEntry.MaxAddedByChars), cwd, restart, outside, recycle));
        }
        return new AddonConfig(entries, problems, Held: held, Off: off.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>Why this service cannot be recycled at all; null when it can, where tman does that.</summary>
    internal static string? RecycleProblem(bool outside, bool booking) =>
        outside ? "recycle is not for a service that something else restarts"
        : booking ? null : "recycle needs its booking: tman recycles only what it runs";

    /// <summary>The file's text for <paramref name="entries"/>: every value quoted, so it reads back exactly.</summary>
    public static string Format(IReadOnlyList<AddonEntry> entries, IReadOnlyList<string>? off = null, SupervisedKind? kind = null)
    {
        kind ??= SupervisedKind.Addon;
        var sb = new StringBuilder();
        if (kind.HasRules) sb.Append("// Services: long-running programs BeagleTerm's session server keeps running by their restart rule (docs/features/services.md).\n");
        else
        {
            sb.Append("// Add-ons: programs BeagleTerm's session server starts with it and keeps running (docs/features/addons.md).\n");
            sb.Append("// Edit here, in Settings > Add-ons, or with bctl addon add|enable|disable|remove.\n");
        }
        foreach (var e in entries)
        {
            sb.Append('\n').Append(kind.Node).Append(' ').Append(Str(e.Name)).Append(" {\n");
            sb.Append("    command ").Append(Str(e.Command)).Append('\n');
            if (e.Args.Count > 0) sb.Append("    args ").Append(string.Join(' ', e.Args.Select(Str))).Append('\n');
            if (!string.Equals(e.Host, AddonEntry.LocalHost, StringComparison.OrdinalIgnoreCase)) sb.Append("    host ").Append(Str(e.Host)).Append('\n');
            sb.Append("    enabled ").Append(e.Enabled ? "#true" : "#false").Append('\n');
            if (kind.HasRules)
            {
                if (e.Cwd is { } cwd) sb.Append("    cwd ").Append(Str(cwd)).Append('\n');
                sb.Append("    restart ").Append(Str(e.Restart)).Append('\n');
                if (e.Outside) sb.Append("    supervised-by ").Append(Str(OutsideWord)).Append('\n');
                if (e.Recycle is { } recycle)
                    sb.Append("    recycle ").Append(string.Join(' ', recycle.Said().Select(w => w.Word + "=" + Str(w.Value)))).Append('\n');
            }
            if (!e.Service) sb.Append("    ").Append(kind.BookingNode).Append(" #false\n");
            else if (e.Cores != AddonEntry.DefaultCores || e.MemoryMb != AddonEntry.DefaultMemoryMb)
                sb.Append("    ").Append(kind.BookingNode).Append(" cores=").Append(e.Cores.ToString("R", CultureInfo.InvariantCulture))
                  .Append(" mem=").Append(e.MemoryMb.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (e.Secrets is { Count: > 0 } secrets) sb.Append("    secrets ").Append(string.Join(' ', secrets.Select(Str))).Append('\n');
            if (e.About is { } about) sb.Append("    about ").Append(Str(about)).Append('\n');
            if (e.AddedBy is { } by) sb.Append("    added-by ").Append(Str(by)).Append('\n');
            sb.Append("}\n");
        }
        if (off is { Count: > 0 }) sb.Append("\n// Switched off in Settings > Add-ons.\noff ").Append(string.Join(' ', off.Select(Str))).Append('\n');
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
    public static AddonConfig Read(string path, SupervisedKind? kind = null)
    {
        kind ??= SupervisedKind.Addon;
        try
        {
            // Only a file that is certainly not there is "no add-ons": File.Exists is also false for a directory this account
            // cannot read just now, and reading that as an empty list would end every add-on that runs.
            try { File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return AddonConfig.Empty; }
            return ReadBounded(path, MaxBytes) is { } text ? Parse(text, kind) : AddonConfig.Unusable($"{kind.FileName} is larger than {MaxBytes / 1024} KB");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AddonConfig.Unusable($"{kind.FileName} could not be read: {ex.GetType().Name}");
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
    public static async Task WriteAsync(string path, IReadOnlyList<AddonEntry> entries, CancellationToken ct, IReadOnlyList<string>? off = null,
        SupervisedKind? kind = null)
    {
        var text = Format(entries, off, kind);
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
            throw new AddonRefusal("too-large", $"The {(kind ?? SupervisedKind.Addon).Name}s' list would be larger than {MaxBytes / 1024} KB; use shorter arguments");
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        await BeagleTerm.Utilities.AtomicFile.WriteAllTextAsync(path, text, ct).ConfigureAwait(false);
    }
}
