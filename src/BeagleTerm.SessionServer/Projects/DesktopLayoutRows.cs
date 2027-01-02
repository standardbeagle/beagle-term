using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>What a save did not write, or wrote differently, and why: the save says so.</summary>
internal sealed record LayoutNote(string Name, string Note);

/// <summary>Turns a desktop's rows (what a restart restores from) into a layout a repository can keep.</summary>
/// <param name="root">The repository's root on this host.</param>
/// <param name="hostOf">Which host a row is on: this one (<c>true, null</c>), another by its address, or one nobody can name (<c>false, null</c>).</param>
internal sealed partial class DesktopLayoutSaver(string root, Func<ProcessSnapshot, (bool Here, string? Uri)> hostOf)
{
    private readonly List<LayoutNote> _notes = [];
    private readonly Dictionary<string, string> _nameOfRow = new(StringComparer.Ordinal);

    public IReadOnlyList<LayoutNote> Notes => _notes;

    /// <summary>The layout, or null when nothing on the desktop can be kept in one.</summary>
    public DesktopLayoutFile? Save(DesktopSnapshot desktop, string name)
    {
        var tiles = new List<LayoutTile>();
        var columns = DockColumns.Resolve(desktop.DockColumns);
        foreach (var p in desktop.Processes.OrderBy(p => p.SortOrder))
        {
            var label = NameFor(p);
            if (TileOf(p, label) is not { } tile) continue;
            if (tiles.Count == DesktopLayoutParser.MaxTiles) { Leave(label, $"left out: a layout holds {DesktopLayoutParser.MaxTiles}"); continue; }
            _nameOfRow[p.Id] = label;
            tiles.Add(tile with
            {
                Front = p.Id == desktop.ForegroundProcessId,
                Place = p.Placement is not { } at || at == new ProcessPlacement(ProcessPlacement.Pane) ? null
                    : at with
                    {
                        Size = at.Size is >= 1 and <= 100 ? at.Size : null,
                        Column = at.Kind == ProcessPlacement.Drawer && columns.Any(c => c.Id == at.Column) ? at.Column : null,
                    },
            });
        }
        if (tiles.Count == 0) return null;

        var panes = desktop.Attachments?.FirstOrDefault(a => a.Kind == DesktopAttachmentKinds.Panes)?.Payload is { } payload
            ? PanesOf(payload, tiles) : null;
        var title = LooksSecret([desktop.Name]) || Shown(desktop.Name, DesktopLayoutParser.MaxTileNameChars) is not { Length: > 0 } shown ? null : shown;
        // The default column is what a desktop without any has: written out it would only be noise.
        return new(name, title, tiles, columns.SequenceEqual(DockColumns.Default) ? [] : columns, panes, name + DesktopLayoutFile.Extension, 0);
    }

    private LayoutTile? TileOf(ProcessSnapshot p, string label)
    {
        LayoutTile? Out(string why) { Leave(label, "left out: " + why); return null; }

        LayoutTile Made(string kind, string? folder = null, string? host = null, IReadOnlyList<string>? argv = null, string? shows = null) =>
            new(kind, label, folder, host, argv ?? [], true, shows, null, false, 0);

        if (p.Type == "agent") return Out("a chat is not part of a layout");
        if (p.Type == "panel") return Out("a panel its program posted comes back with the program");
        if (p.Role == CliRoles.MachineShell || (p.Type == CliRoles.ConsoleType && p.Role != CliRoles.Cli))
            return Out("the console's shell on another machine");
        if (p.Type == "browser")
            return p.Command is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") ? Out("it shows no web address")
                : BrowserTelemetry.RedactUrl(url) != url || LooksSecret([url]) ? Out("its address looks like it holds a password or token")
                : DesktopLayoutParser.IsShown(url, DesktopLayoutParser.MaxPathChars) ? Made(LayoutTile.Browser, shows: url) : Out("its address is too long");

        var (here, uri) = hostOf(p);
        var host = here ? null : uri is not null && WithoutPassword(uri) is { } plain && DesktopLayoutParser.IsHost(plain) ? plain : null;
        if (!here && host is null) return Out("it runs on a host this file cannot name for somebody else");

        if (p.Type == "viewer")
            return !here ? Out("its file is on another host")
                : p.Command is { } path && Relative(path) is { } file && file != "." ? Made(LayoutTile.File, shows: file) : Out("its file is outside the repository");

        string? folder = null;
        var cwd = FolderOf(p);
        if (cwd is { Length: > 0 })
        {
            if (!here) Leave(label, "its folder is on another host and is not saved; it starts in that host's own start folder");
            else if (Relative(cwd) is not { } inside) Leave(label, "its folder is outside the repository; it opens at the repository's root");
            else if (inside != ".") folder = inside;
        }
        if (p.Type == CliRoles.ConsoleType) return Made(LayoutTile.Console, folder, host);
        if (p.Type != "pty") return Out("this kind is not part of a layout");

        if (p.Tags?.Contains(ProcessRpcHandler.ReadonlyTag) == true) return Out("it only shows what a program feeds it");
        IReadOnlyList<string>? argv = p.Waiting ?? (p.Args is { } args && p.Command is { Length: > 0 } program ? [program, .. args] : null);
        if (argv is null) return Out("it has no recorded command");
        if (LooksSecret(argv)) return Out("its command looks like it holds a password or token");
        if (here) argv = [.. argv.Select(a => RelativeWord(a, folder))];
        var tile = Made(LayoutTile.Terminal, folder, host, argv);
        if (argv.Count > ProjectConfigParser.MaxArgv || tile.CommandLine.Length > DesktopLayoutParser.MaxCommandChars
            || argv.Any(a => a.Length > 0 && !DesktopLayoutParser.IsShown(a, DesktopLayoutParser.MaxCommandChars)))
            return Out($"its command is longer than {DesktopLayoutParser.MaxCommandChars} characters, has more than one line, or has a character that cannot be shown; put it in a script");
        if (here && argv.Any(a => a.Contains(root, PathComparison) || (Home is { Length: > 1 } home && a.Contains(home, PathComparison))))
            Leave(label, "its command names a folder of this computer, which another computer does not have");
        return tile;
    }

    private void Leave(string name, string note) => _notes.Add(new(name, note));

    // ---- names -----------------------------------------------------------------------------------------

    /// <summary>What of a name a file takes: no character that is not seen, and no half of one where it is cut.</summary>
    private static string Shown(string name, int max)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var r in name.EnumerateRunes())
        {
            if (!DesktopLayoutParser.IsShown(r.ToString(), 2)) continue;
            if (sb.Length + r.Utf16SequenceLength > max) break;
            sb.Append(r);
        }
        return sb.ToString().Trim();
    }

    /// <summary>A name to read and to refer to: the row's own, once each, and never one that carries a secret of its command line.</summary>
    private string NameFor(ProcessSnapshot p)
    {
        // Judged whole and cut after: a part of a secret no longer looks like one.
        var name = Shown(p.Name, int.MaxValue);
        if (name.Length == 0 || LooksSecret(name.Split(' ')))
            name = p.Type == "pty" && p.Command is { Length: > 0 } c && !LooksSecret([c]) ? c.Split('/', '\\')[^1] : p.Type == "pty" ? LayoutTile.Terminal : p.Type;
        name = Shown(name, DesktopLayoutParser.MaxTileNameChars - 8); // room for the number that tells two apart
        var taken = _nameOfRow.Values;
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++)
            if ($"{name} {i}" is var next && !taken.Contains(next)) return next;
    }

    // ---- paths -----------------------------------------------------------------------------------------

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>An absolute path of this host as one from the repository's root; null when it is outside it.</summary>
    private string? Relative(string path)
    {
        try { return !Path.IsPathRooted(path) ? null : DesktopLayoutParser.Inside(Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', OperatingSystem.IsWindows() ? '/' : '\\')); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>A word of a command that is a path in the repository (or <c>--option=</c> one), written from the folder the command starts in.</summary>
    private string RelativeWord(string word, string? folder)
    {
        var eq = word.StartsWith('-') ? word.IndexOf('=') : -1;
        var (option, path) = eq > 0 ? (word[..(eq + 1)], word[(eq + 1)..]) : ("", word);
        if (Relative(path) is not { } inside) return word;
        var from = Path.GetRelativePath(Path.Combine(root, folder ?? "."), Path.Combine(root, inside));
        if (OperatingSystem.IsWindows()) from = from.Replace('\\', '/');
        // With a ./ so that a program of the repository is not looked up by its name.
        return option + (from.StartsWith('.') ? from : "./" + from);
    }

    /// <summary>The folder a row is reopened in: a terminal's is where it started, a console's where it was last seen.</summary>
    internal static string? FolderOf(ProcessSnapshot p)
    {
        if (p.Type != CliRoles.ConsoleType || p.Place is null) return p.Cwd;
        try { return JsonNode.Parse(p.Place)?["cwd"]?.GetValue<string>() ?? p.Cwd; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return p.Cwd; }
    }

    // ---- secrets ---------------------------------------------------------------------------------------

    [GeneratedRegex(@"(?<name>[A-Za-z0-9_.\-]+)\s*[=:]\s*(?<value>[^\s$""']\S*|[""'][^""'$])")]
    private static partial Regex NamedValue();
    [GeneratedRegex(@"(?:^|\s)--?(?<name>[A-Za-z][A-Za-z0-9_\-]*)\s+(?<value>[^\s$\-]\S*)")]
    private static partial Regex OptionValue();
    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.\-]*://[^/\s:@]*:[^/\s@$]+@")]
    private static partial Regex AddressWithPassword();
    /// <summary>What a credential of a well-known service starts with, or a long run nobody types: 40 hexadecimal digits are a commit.</summary>
    [GeneratedRegex(@"\b(gh[pousr]_|github_pat_|glpat-|sk-|xox[abprs]-|AKIA|ASIA|AIza|npm_|pypi-|hf_|-----BEGIN )|(?<![A-Za-z0-9+/=_\-.])(?=[A-Za-z0-9+_\-]*[0-9])(?=[A-Za-z0-9+_\-]*[a-z])(?=[A-Za-z0-9+_\-]*[A-Z])[A-Za-z0-9+_\-]{32,}={0,2}")]
    private static partial Regex Credential();

    /// <summary>
    /// Whether a command looks like it carries a password, token or key: a value BeagleTerm holds or has issued, a value given
    /// under a name that says so, or one shaped like a credential. Wrong on the safe side: what it leaves out, the save names.
    /// </summary>
    internal static bool LooksSecret(IReadOnlyList<string> words)
    {
        var line = string.Join(' ', words);
        return Secrets.SecretText.ContainsHeldValue(line)
            || BrowserTelemetry.RedactText(line) != line
            || AddressWithPassword().IsMatch(line)
            || Credential().IsMatch(line)
            || NamedValue().Matches(line).Any(m => Names(m.Groups["name"].Value))
            || OptionValue().Matches(line).Any(m => Names(m.Groups["name"].Value));

        static bool Names(string name) => BrowserTelemetry.IsSecretHeader(name.TrimStart('-'));
    }

    [GeneratedRegex(@"^([A-Za-z]+://[^/@:]*):[^/@]*@")]
    private static partial Regex PasswordInHost();

    private static string WithoutPassword(string uri) => PasswordInHost().Replace(uri, "$1@").TrimEnd('/') is var u && u.EndsWith(':') ? u + "//" : u;

    // ---- panes -----------------------------------------------------------------------------------------

    /// <summary>The pane tree, without the panes whose content is left out: their neighbours take the room, as when one is closed.</summary>
    private LayoutPane? PanesOf(string payload, IReadOnlyList<LayoutTile> tiles)
    {
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(payload)?["layout"]?["root"]; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { rootNode = null; }
        if (rootNode is null) return null;
        try
        {
            var tree = Node(rootNode, null, 0);
            return tree is null || tree.Tile is not null ? null : tree;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            Leave("panes", "the split could not be saved");
            return null;
        }

        LayoutPane? Node(JsonNode n, double? size, int depth)
        {
            // panes { and layout { are two of the eight blocks a config file may nest.
            if (depth > 6) throw new InvalidOperationException();
            if (n["kind"]?.GetValue<string>() == "leaf")
                return _nameOfRow.TryGetValue(n["id"]!.GetValue<string>(), out var name) && tiles.Any(t => t.Name == name && t.Place?.Kind != ProcessPlacement.Drawer)
                    ? new(name, null, false, [], size) : null;
            var sizes = n["sizes"]?.AsArray();
            var kept = new List<LayoutPane>();
            var at = 0;
            foreach (var c in n["children"]!.AsArray())
            {
                var share = sizes is not null && at < sizes.Count ? sizes[at]!.GetValue<double>() : 0;
                at++;
                if (Node(c!, share, depth + 1) is { } child) kept.Add(child);
            }
            if (kept.Count == 0) return null;
            if (kept.Count == 1) return kept[0] with { Size = size };
            var total = kept.Sum(k => k.Size ?? 0);
            var usable = total > 0 && kept.All(k => k.Size / total is >= DesktopLayoutParser.MinShare);
            return new(null, n["dir"]!.GetValue<string>() is "h" ? "h" : "v", n["pinned"]?.GetValue<bool>() == true,
                [.. kept.Select(k => k with { Size = usable ? Math.Round(k.Size!.Value / total, 3) : null })], size);
        }
    }
}

/// <summary>Turns a layout into the rows of a new desktop, as a window's own edits would have made them.</summary>
internal static class DesktopLayoutRows
{
    /// <summary>
    /// What is wrong with the layout on THIS checkout (a folder or file that is not there, or a link that leads out of it), as
    /// one line for each; empty when it can be opened. Asked before anything is made.
    /// </summary>
    public static IReadOnlyList<string> Missing(DesktopLayoutFile layout, string root)
    {
        var wrong = new List<string>();
        foreach (var t in layout.Tiles)
        {
            if (t.Folder is { } folder && folder != "." && !(Find(root, folder) is { } d && Directory.Exists(d)))
                wrong.Add($"{layout.File}:{t.Line}: {t.Kind} \"{t.Name}\": there is no folder \"{folder}\" in this checkout");
            if (t.Kind == LayoutTile.File && !(Find(root, t.Shows!) is { } f && File.Exists(f)))
                wrong.Add($"{layout.File}:{t.Line}: file \"{t.Name}\": there is no file \"{t.Shows}\" in this checkout");
        }
        return wrong;
    }

    private static string? Find(string root, string relative)
    {
        try { return Capabilities.GitRpcHandler.ResolveContainedChild(root, relative); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    /// <param name="hereUri">How a row names this host; null on the window's own computer.</param>
    public static (Desktop Desktop, IReadOnlyList<DesktopProcess> Processes, IReadOnlyList<DesktopAttachment> Attachments) Of(
        DesktopLayoutFile layout, string root, string? hereUri, DateTime now)
    {
        var desktop = new Desktop
        {
            Id = Guid.NewGuid().ToString(), Name = layout.Title ?? layout.Name, CreatedAt = now, OpenedLayout = new(root, layout.Name),
        };
        // A desktop always has its console; a file that names none gets one at the repository's root.
        IEnumerable<LayoutTile> tiles = layout.Tiles.Any(t => t.Kind == LayoutTile.Console) ? layout.Tiles
            : [.. layout.Tiles, new(LayoutTile.Console, "PowerShell", null, null, [], false, null, null, false, 0)];
        var ids = tiles.ToDictionary(t => t.Name + "\0" + t.Kind, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
        string IdOf(LayoutTile t) => ids[t.Name + "\0" + t.Kind];

        // The split shows only with one of its panes in front.
        var shown = layout.Panes?.Tiles.ToList();
        var front = layout.Tiles.FirstOrDefault(t => t.Front && shown?.Contains(t.Name) != false)
            ?? layout.Tiles.FirstOrDefault(t => shown?.Contains(t.Name) ?? t.Place?.Kind != ProcessPlacement.Drawer) ?? layout.Tiles[0];

        var order = 0;
        var processes = tiles.Select(t =>
        {
            var uri = t.Host ?? hereUri;
            var runs = t.Kind is LayoutTile.Console or LayoutTile.Terminal;
            var page = t.Kind == LayoutTile.Browser;
            return new DesktopProcess
            {
                Id = IdOf(t),
                DesktopId = desktop.Id,
                Name = t.Name,
                NameSource = ProcessNameSources.User,
                Type = t.Kind switch { LayoutTile.Console => CliRoles.ConsoleType, LayoutTile.Terminal => "pty", LayoutTile.Browser => "browser", _ => "viewer" },
                SourceKind = page ? null : uri is null ? "local" : uri[..uri.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant(),
                SourceUri = page ? null : uri,
                Cwd = runs && t.Host is null ? Path.GetFullPath(Path.Combine(root, t.Folder ?? ".")) : null,
                // A waiting terminal has its command in Waiting alone: see DesktopProcess.Waiting.
                Command = t.Kind switch
                {
                    LayoutTile.Terminal => t.Waits ? null : t.Argv[0],
                    LayoutTile.File => Path.GetFullPath(Path.Combine(root, t.Shows!)),
                    _ => t.Shows,
                },
                Args = t.Kind == LayoutTile.Terminal && !t.Waits ? [.. t.Argv.Skip(1)] : null,
                Waiting = t.Kind == LayoutTile.Terminal && t.Waits ? t.Argv : null,
                State = "running",
                IsForeground = t == front,
                SortOrder = order++,
                CreatedAt = now,
                Placement = t.Place,
            };
        }).ToList();

        IReadOnlyList<DesktopAttachment> attachments = layout.Panes is not { } panes ? [] :
        [
            new()
            {
                AttachmentId = "panes:" + desktop.Id, DesktopId = desktop.Id, Kind = DesktopAttachmentKinds.Panes, CreatedAt = now,
                PayloadJson = new JsonObject { ["layout"] = new JsonObject { ["root"] = Node(panes), ["zoomed"] = null } }.ToJsonString(),
            },
        ];
        return (desktop, processes, attachments);

        JsonObject Node(LayoutPane p) => p.Tile is { } name
            ? new() { ["kind"] = "leaf", ["id"] = IdOf(layout.Tiles.First(t => t.Name == name)) }
            : new()
            {
                ["kind"] = "split", ["dir"] = p.Dir, ["children"] = new JsonArray([.. p.Children.Select(Node)]),
                ["sizes"] = new JsonArray([.. p.Children.Select(c => JsonValue.Create((c.Size ?? 1) / p.Children.Sum(x => x.Size ?? 1)))]),
                ["pinned"] = p.Pinned,
            };
    }
}
