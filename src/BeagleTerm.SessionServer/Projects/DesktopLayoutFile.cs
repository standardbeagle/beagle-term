using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer.Kdl;
using BeagleTerm.Store;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>One thing a layout puts on the desktop, by the name its panes call it.</summary>
/// <param name="Kind"><see cref="Console"/>, <see cref="Terminal"/>, <see cref="Browser"/> or <see cref="File"/>.</param>
/// <param name="Folder">Where it starts, relative to the repository's root; null is the root.</param>
/// <param name="Host">The other host it runs on; null is the host that has the repository.</param>
/// <param name="Argv">A terminal's command, program first. Never a shell line.</param>
/// <param name="Waits">Whether that command waits for the user's Start: everything does that does not say <c>wait=false</c>.</param>
/// <param name="Shows">A browser panel's address, or a file panel's path relative to the repository's root.</param>
/// <param name="Place">Its place beside the panes (the dock), when the layout gives one.</param>
internal sealed record LayoutTile(
    string Kind, string Name, string? Folder, string? Host, IReadOnlyList<string> Argv, bool Waits, string? Shows,
    ProcessPlacement? Place, bool Front, int Line)
{
    public const string Console = "console";
    public const string Terminal = "terminal";
    public const string Browser = "browser";
    public const string File = "file";

    /// <summary>The command as one line to read, each word quoted where it has to be.</summary>
    public string CommandLine => string.Join(' ', Argv.Select(Capabilities.Http.ShellWords.Quote));

    public object Wire() => new
    {
        kind = Kind, name = Name, folder = Folder, host = Host, argv = Argv.Count > 0 ? Argv : null,
        waits = Kind == Terminal ? Waits : (bool?)null, shows = Shows,
    };
}

/// <summary>A node of a layout's pane tree: one tile (<see cref="Tile"/>), or a split of several.</summary>
/// <param name="Dir"><c>h</c> side by side, <c>v</c> stacked.</param>
/// <param name="Size">Its share of the split it is in; null when that split gives none.</param>
internal sealed record LayoutPane(string? Tile, string? Dir, bool Pinned, IReadOnlyList<LayoutPane> Children, double? Size)
{
    public IEnumerable<string> Tiles => Tile is not null ? [Tile] : Children.SelectMany(c => c.Tiles);
}

/// <summary>
/// One <c>layout</c> section of a repository's config (docs/features/desktop-layouts.md): a desktop's arrangement as a
/// teammate can read, keep and open it.
/// </summary>
internal sealed record DesktopLayoutFile(
    string Name, string? Title, IReadOnlyList<LayoutTile> Tiles, IReadOnlyList<DockColumn> Columns, LayoutPane? Panes, string File, int Line)
{
    /// <summary>What a saved layout's file is called in <c>.beagleterm/</c>.</summary>
    public const string Extension = ".layout.kdl";

    public object Wire() => new { name = Name, desktop = Title, file = File, line = Line, tiles = Tiles.Select(t => t.Wire()).ToArray() };
}

/// <summary>Reads a <c>layout</c> section. As strict as the rest of the config: what it does not know is an error with its line.</summary>
internal static partial class DesktopLayoutParser
{
    internal const int MaxTiles = 32;
    /// <summary>The most tiles the layouts of one repository name in all: the trust question lists every command.</summary>
    internal const int MaxTilesInAll = 96;
    internal const int MaxCommandChars = 500;
    internal const int MaxPathChars = 1024;
    internal const int MaxTileNameChars = 128;
    /// <summary>What a window shows at once (<c>MAX_PANES</c>, pane-layout.ts).</summary>
    internal const int MaxPanes = 12;
    internal const double MinShare = 0.05;

    private const string Shape =
        "layout takes one name and a block: layout \"dev\" { terminal \"server\" { command \"npm\" \"run\" \"dev\" } } (letters, digits, - _ . ; at most 64)";

    /// <summary>
    /// A host's address as a file may give it: a scheme BeagleTerm connects with, a user, a name and a port. No password,
    /// no options, and nothing that starts with a dash, which a program given the name would read as an option.
    /// </summary>
    [GeneratedRegex(@"^(ssh|workspace|mosh|docker|psremote)://([A-Za-z0-9_][A-Za-z0-9_.\-]*@)?(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9_][A-Za-z0-9_.\-]*)(:[0-9]{1,5})?\z|^wsl://([A-Za-z0-9_][A-Za-z0-9_.\-]*)?\z")]
    private static partial Regex HostAddress();

    internal static bool IsHost(string uri) => uri.Length <= 256 && HostAddress().IsMatch(uri);

    public static DesktopLayoutFile? Parse(string file, KdlNode n, List<ProjectConfigError> errors)
    {
        var before = errors.Count;
        void Err(KdlNode at, string message) => errors.Add(new(file, at.Line, message));

        if (n.Args is not [string name] || !ProjectConfigParser.IsName(name) || n.Props.Count > 0) { Err(n, Shape); return null; }

        string? title = null;
        var tiles = new List<LayoutTile>();
        var columns = new List<DockColumn>();
        KdlNode? panesNode = null;
        foreach (var c in n.Children)
        {
            switch (c.Name)
            {
                case "desktop":
                    if (title is not null) { Err(c, "desktop is given twice"); break; }
                    if (c is not { Args: [string t], Props.Count: 0, Children.Count: 0 } || !IsShown(t, MaxTileNameChars))
                    { Err(c, "desktop takes the name the desktop is shown under: desktop \"Web shop\""); break; }
                    title = t;
                    break;
                case "column":
                    if (c is not { Args: [string id], Children.Count: 0 } || !DockColumns.IsValidId(id)
                        || c.Props.Keys.Any(k => k != "type") || (c.Props.GetValueOrDefault("type") ?? DockColumns.Preview) is not string type
                        || !DockColumns.IsKnownType(type))
                    { Err(c, "column takes an id and a type: column \"side\" type=\"preview\" (or \"compact\")"); break; }
                    columns.Add(new(id, type));
                    break;
                case LayoutTile.Console or LayoutTile.Terminal or LayoutTile.Browser or LayoutTile.File:
                    if (ParseTile(file, c, errors) is { } tile) tiles.Add(tile);
                    break;
                case "panes":
                    if (panesNode is not null) { Err(c, "panes is given twice"); break; }
                    panesNode = c;
                    break;
                default:
                    Err(c, $"unknown entry \"{ProjectConfigParser.Clip(c.Name)}\" in layout \"{name}\" (expected desktop, console, terminal, browser, file, column, panes)");
                    break;
            }
        }
        if (errors.Count > before) return null;

        if (tiles.Count is 0 or > MaxTiles) { Err(n, $"layout \"{name}\" has {tiles.Count} entries; it takes 1 to {MaxTiles}"); return null; }
        foreach (var twice in tiles.GroupBy(t => t.Name).Where(g => g.Count() > 1))
            errors.Add(new(file, twice.ElementAt(1).Line, $"layout \"{name}\": two entries are called \"{ProjectConfigParser.Clip(twice.Key)}\"; panes find an entry by its name"));
        if (tiles.Where(t => t.Kind == LayoutTile.Console).Skip(1).FirstOrDefault() is { } second)
            errors.Add(new(file, second.Line, $"layout \"{name}\": a desktop has one console"));
        if (tiles.Where(t => t.Front).Skip(1).FirstOrDefault() is { } front)
            errors.Add(new(file, front.Line, $"layout \"{name}\": only one entry can be front=true"));
        if (columns.Count > 0 && DockColumns.Validate(columns) is { } wrong) Err(n, $"layout \"{name}\": {wrong}");
        foreach (var t in tiles)
            if (t.Place?.Column is { } col && DockColumns.Resolve(columns).All(c => c.Id != col))
                errors.Add(new(file, t.Line, $"{t.Kind} \"{ProjectConfigParser.Clip(t.Name)}\": no column \"{ProjectConfigParser.Clip(col)}\" in layout \"{name}\""));

        LayoutPane? panes = null;
        if (panesNode is not null)
        {
            if (panesNode is not { Args.Count: 0, Props.Count: 0, Children.Count: 1 })
                Err(panesNode, "panes takes a block with one split or one pane: panes { split \"h\" { pane \"server\"; pane \"shell\" } }");
            else if ((panes = ParsePane(file, panesNode.Children[0], tiles, errors)) is not null)
            {
                var shown = panes.Tiles.ToList();
                if (shown.Count > MaxPanes) Err(panesNode, $"{shown.Count} panes; a desktop shows at most {MaxPanes}");
                if (shown.GroupBy(s => s).FirstOrDefault(g => g.Count() > 1) is { } dup)
                    Err(panesNode, $"\"{ProjectConfigParser.Clip(dup.Key)}\" is in two panes");
            }
        }
        return errors.Count > before ? null : new(name, title, tiles, columns, panes, file, n.Line);
    }

    private static LayoutTile? ParseTile(string file, KdlNode c, List<ProjectConfigError> errors)
    {
        LayoutTile? Err(string message, KdlNode? at = null) { errors.Add(new(file, (at ?? c).Line, message)); return null; }

        if (c.Args is not [string name] || !IsShown(name, MaxTileNameChars)) return Err($"{c.Name} takes one name, at most {MaxTileNameChars} characters: {c.Name} \"server\"");
        var what = $"{c.Name} \"{ProjectConfigParser.Clip(name)}\"";
        string[] known = c.Name switch
        {
            LayoutTile.Console or LayoutTile.Terminal => ["folder", "host", "front"],
            LayoutTile.Browser => ["url", "front"],
            _ => ["path", "front"],
        };
        if (c.Props.Keys.FirstOrDefault(k => !known.Contains(k)) is { } prop)
            return Err($"{what}: unknown property \"{ProjectConfigParser.Clip(prop)}\" (expected {string.Join(", ", known.Select(k => k + "="))})");
        foreach (var k in known)
            if (c.Props.TryGetValue(k, out var v) && (k == "front" ? v is not bool : v is not string { Length: > 0 }))
                return Err(k == "front" ? $"{what}: front= takes true or false" : $"{what}: {k}= takes a quoted text");
        string? Prop(string k) => c.Props.GetValueOrDefault(k) as string;

        var folder = Prop("folder");
        if (folder is not null && Inside(folder) is null) return Err($"{what}: folder=\"{ProjectConfigParser.Clip(folder)}\" must be a folder inside the repository, written from its root (\"web/app\")");
        var host = Prop("host");
        if (host is not null && !IsHost(host))
            return Err($"{what}: host= takes an address without a password or options: workspace://dev@buildbox, wsl://Ubuntu, docker://db");
        if (host is not null && folder is not null)
            return Err($"{what}: a folder is one of this repository's, and host= puts it on another host; give one of them");

        var shows = Prop("url") ?? Prop("path");
        if (c.Name == LayoutTile.Browser && (shows is null || shows.Length > MaxPathChars || !IsShown(shows, MaxPathChars)
            || !Uri.TryCreate(shows, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0))
            return Err($"{what} needs url= with an http or https address, without a user or password");
        if (c.Name == LayoutTile.File && (shows is null || Inside(shows) is null))
            return Err($"{what} needs path= with a file inside the repository, written from its root (\"docs/plan.md\")");

        IReadOnlyList<string> argv = [];
        var waits = true;
        ProcessPlacement? place = null;
        foreach (var x in c.Children)
        {
            switch (x.Name)
            {
                case "command" when c.Name == LayoutTile.Terminal:
                    if (argv.Count > 0) return Err($"{what}: command is given twice", x);
                    if (x.Children.Count > 0 || x.Props.Keys.Any(k => k != "wait") || (x.Props.GetValueOrDefault("wait") ?? true) is not bool w)
                        return Err($"{what}: command takes words and wait=: command \"npm\" \"run\" \"dev\" wait=false", x);
                    if (x.Args.Count is 0 or > ProjectConfigParser.MaxArgv || x.Args.Any(a => a is not string s || (s.Length > 0 && !IsShown(s, MaxCommandChars)))
                        || x.Args[0] is not string { Length: > 0 } program || program.Trim().Length == 0)
                        return Err($"{what}: command takes the program and its arguments, each a quoted text on one line, at most {ProjectConfigParser.MaxArgv}", x);
                    argv = [.. x.Args.Cast<string>()];
                    waits = w;
                    break;
                case "place":
                    if (place is not null) return Err($"{what}: place is given twice", x);
                    if (ParsePlace(x) is not { } p)
                        return Err($"{what}: place is place \"drawer\" or place \"pane\", with column=, size= (1 to 100) and pinned=", x);
                    place = p;
                    break;
                default:
                    return Err($"{what}: unknown entry \"{ProjectConfigParser.Clip(x.Name)}\" (expected {(c.Name == LayoutTile.Terminal ? "command, place" : "place")})", x);
            }
        }
        var tile = new LayoutTile(c.Name, name, folder is null ? null : Inside(folder), host, argv, waits,
            c.Name == LayoutTile.File ? Inside(shows!) : shows, place, c.Props.GetValueOrDefault("front") is true, c.Line);
        if (c.Name == LayoutTile.Terminal && argv.Count == 0) return Err($"{what} has no command: command \"npm\" \"run\" \"dev\"");
        // Shown whole in the trust question, so it has to be short enough to be read there.
        if (tile.CommandLine.Length > MaxCommandChars)
            return Err($"{what}: the command is {tile.CommandLine.Length} characters; at most {MaxCommandChars}, so that it can be read before it is trusted. Put it in a script");
        return tile;
    }

    private static ProcessPlacement? ParsePlace(KdlNode x)
    {
        if (x is not { Args: [string kind], Children.Count: 0 } || !ProcessPlacement.IsKnownKind(kind)
            || x.Props.Keys.Any(k => k is not ("column" or "size" or "pinned"))) return null;
        if ((x.Props.GetValueOrDefault("pinned") ?? false) is not bool pinned) return null;
        int? size = null;
        if (x.Props.TryGetValue("size", out var sv))
        {
            if (sv is not double s || s != Math.Floor(s) || s is < 1 or > 100) return null;
            size = (int)s;
        }
        string? column = null;
        if (x.Props.TryGetValue("column", out var cv))
        {
            if (cv is not string c || !DockColumns.IsValidId(c) || kind != ProcessPlacement.Drawer) return null;
            column = c;
        }
        return new(kind, size, pinned, column);
    }

    private static LayoutPane? ParsePane(string file, KdlNode n, IReadOnlyList<LayoutTile> tiles, List<ProjectConfigError> errors)
    {
        LayoutPane? Err(string message) { errors.Add(new(file, n.Line, message)); return null; }
        double? size = null;
        if (n.Props.TryGetValue("size", out var sv))
        {
            if (sv is not double s || s is < MinShare or > 1) return Err($"{n.Name}: size= is its share of the split, from {MinShare.ToString(CultureInfo.InvariantCulture)} to 1");
            size = s;
        }
        switch (n.Name)
        {
            case "pane":
                if (n is not { Args: [string tile], Children.Count: 0 } || n.Props.Keys.Any(k => k != "size")) return Err("pane takes an entry's name and size=: pane \"server\" size=0.6");
                if (tiles.FirstOrDefault(t => t.Name == tile) is not { } named) return Err($"pane \"{ProjectConfigParser.Clip(tile)}\": this layout has no entry of that name");
                if (named.Place?.Kind == ProcessPlacement.Drawer) return Err($"pane \"{ProjectConfigParser.Clip(tile)}\": it is placed in the drawer, so it is in no pane");
                return new(tile, null, false, [], size);
            case "split":
                if (n.Args is not ["h" or "v"] || n.Children.Count < 2 || n.Props.Keys.Any(k => k is not ("size" or "pinned"))
                    || (n.Props.GetValueOrDefault("pinned") ?? false) is not bool pinned)
                    return Err("split takes \"h\" (side by side) or \"v\" (stacked), size= and pinned=, and a block with at least two panes");
                var children = new List<LayoutPane>();
                foreach (var c in n.Children)
                    if (ParsePane(file, c, tiles, errors) is { } child) children.Add(child);
                if (children.Count < n.Children.Count) return null;
                if (children.Any(c => c.Size is null) && children.Any(c => c.Size is not null)) return Err("split: give size= to every pane in it, or to none");
                return new(null, (string)n.Args[0]!, pinned, children, size);
            default:
                return Err($"unknown entry \"{ProjectConfigParser.Clip(n.Name)}\" in panes (expected pane, split)");
        }
    }

    /// <summary>
    /// Whether the user sees the text as it is: no control character, and none that is invisible, unknown or turns the text around,
    /// which would show a command in the trust question as another than it is.
    /// </summary>
    internal static bool IsShown(string s, int max) =>
        s.Length > 0 && s.Length <= max && s.EnumerateRunes().All(IsShown);

    private static bool IsShown(Rune r) => r != Rune.ReplacementChar && !DrawsNothing(r.Value) && Rune.GetUnicodeCategory(r)
        is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);

    /// <summary>
    /// The text with every character the user would not see as it is (<see cref="IsShown(string, int)"/>), and every space that is not
    /// the plain one, written as its code: <c>⟨U+202E⟩</c>. A word written from right to left ends with a left-to-right mark, so that it
    /// reads as it should and what follows still stands after it. <c>bctl</c> writes them the same way (<c>visible</c>, project_cli.go).
    /// </summary>
    internal static string Visible(string s)
    {
        const char LeftToRight = '\u200E';
        var sb = new StringBuilder(s.Length);
        var turned = false;
        foreach (var r in s.EnumerateRunes())
        {
            var turns = IsRightToLeft(r.Value) || (turned && Rune.GetUnicodeCategory(r) == UnicodeCategory.NonSpacingMark);
            if (turned && !turns) sb.Append(LeftToRight);
            turned = turns;
            if (r.Value == ' ' || (IsShown(r) && !Rune.IsWhiteSpace(r))) sb.Append(r);
            else sb.Append(CultureInfo.InvariantCulture, $"⟨U+{r.Value:X4}⟩");
        }
        if (turned) sb.Append(LeftToRight);
        return sb.ToString();
    }

    /// <summary>The blocks of the scripts written from right to left (Hebrew, Arabic and their like), digits included.</summary>
    private static bool IsRightToLeft(int rune) => rune is (>= 0x0590 and <= 0x08FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFE)
        or (>= 0x10800 and <= 0x10FFF) or (>= 0x1E800 and <= 0x1EFFF);

    /// <summary>Letters, marks and signs by their category that draw nothing: joiners, fillers, blanks and variation selectors.</summary>
    private static bool DrawsNothing(int rune) => rune is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0 or 0x13441 or 0x13442 or 0x16FE4 or 0x1D159
        or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>
    /// A path written from the repository's root, tidied; null when it is absolute or leads out. What is on the disk is
    /// checked when the layout is opened (<see cref="Capabilities.GitRpcHandler.ResolveContainedChild"/>).
    /// </summary>
    internal static string? Inside(string path)
    {
        if (!IsShown(path, MaxPathChars) || path.Contains('\\') || path.Contains(':') || path.StartsWith('/') || path.StartsWith('~')) return null;
        var parts = path.Split('/').Where(p => p is not ("" or ".")).ToList();
        return parts.Contains("..") ? null : parts.Count == 0 ? "." : string.Join('/', parts);
    }
}

/// <summary>Writes a layout as the file a teammate reads. What it writes, <see cref="ProjectConfigParser"/> reads back the same.</summary>
internal static class DesktopLayoutWriter
{
    public static string Write(DesktopLayoutFile layout)
    {
        var sb = new StringBuilder();
        sb.Append("// A desktop's layout, saved by BeagleTerm. Open it with: bctl desktop open ").Append(layout.Name).Append('\n')
          .Append("// Every command waits until you press Start, unless it says wait=false.\n")
          .Append("version 1\n\nlayout ").Append(Text(layout.Name)).Append(" {\n");
        if (layout.Title is { } title) Line(sb, 1, "desktop " + Text(title));
        foreach (var c in layout.Columns) Line(sb, 1, $"column {Text(c.Id)} type={Text(c.Type)}");
        foreach (var t in layout.Tiles) Tile(sb, t);
        if (layout.Panes is { } panes)
        {
            Line(sb, 1, "panes {");
            Pane(sb, 2, panes);
            Line(sb, 1, "}");
        }
        return sb.Append("}\n").ToString();
    }

    private static void Tile(StringBuilder sb, LayoutTile t)
    {
        var head = $"{t.Kind} {Text(t.Name)}";
        if (t.Folder is { } folder) head += " folder=" + Text(folder);
        if (t.Host is { } host) head += " host=" + Text(host);
        if (t.Shows is { } shows) head += (t.Kind == LayoutTile.Browser ? " url=" : " path=") + Text(shows);
        if (t.Front) head += " front=true";
        var inner = new List<string>();
        if (t.Argv.Count > 0) inner.Add("command " + string.Join(' ', t.Argv.Select(Text)) + (t.Waits ? "" : " wait=false"));
        if (t.Place is { } p)
            inner.Add("place " + Text(p.Kind) + (p.Column is { } col ? " column=" + Text(col) : "")
                + (p.Size is { } size ? " size=" + size.ToString(CultureInfo.InvariantCulture) : "") + (p.Pinned ? " pinned=true" : ""));
        if (inner.Count == 0) { Line(sb, 1, head); return; }
        Line(sb, 1, head + " {");
        foreach (var i in inner) Line(sb, 2, i);
        Line(sb, 1, "}");
    }

    private static void Pane(StringBuilder sb, int depth, LayoutPane p)
    {
        var size = p.Size is { } s ? " size=" + s.ToString("0.###", CultureInfo.InvariantCulture) : "";
        if (p.Tile is { } tile) { Line(sb, depth, "pane " + Text(tile) + size); return; }
        Line(sb, depth, "split " + Text(p.Dir!) + size + (p.Pinned ? " pinned=true" : "") + " {");
        foreach (var c in p.Children) Pane(sb, depth + 1, c);
        Line(sb, depth, "}");
    }

    private static void Line(StringBuilder sb, int depth, string text) => sb.Append(' ', depth * 4).Append(text).Append('\n');

    private static string Text(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
}
