using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer.Kdl;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>A problem with a config file, named by file and line where it has them (<c>kw.kdl:7: …</c>).</summary>
internal sealed record ProjectConfigError(string? File, int? Line, string Message)
{
    public override string ToString() =>
        File is null ? Message : Line is { } l ? $"{File}:{l}: {Message}" : $"{File}: {Message}";
}

/// <summary>How a recognised command's output becomes a check record (docs/features/project-config.md).</summary>
/// <param name="Type"><c>builtin</c>, <c>json-lines</c> or <c>exec</c>.</param>
/// <param name="Families">For <c>builtin</c>: the built-in output families, by name (<c>dotnet</c>, <c>go</c> …).</param>
/// <param name="Fields">For <c>json-lines</c>: record field → the JSON field (dotted path) it is read from.</param>
/// <param name="Argv">For <c>exec</c>: the adapter's program and arguments. Never a shell line.</param>
internal sealed record RecognizerParser(string Type, IReadOnlyList<string> Families, IReadOnlyDictionary<string, string> Fields, IReadOnlyList<string> Argv)
{
    public const string Builtin = "builtin";
    public const string JsonLines = "json-lines";
    public const string Exec = "exec";

    /// <summary>The adapter as one line to read, each word quoted where it has to be.</summary>
    public string CommandLine => string.Join(' ', Argv.Select(Capabilities.Http.ShellWords.Quote));

    public object Wire() => Type switch
    {
        Builtin => new { type = Type, families = Families },
        JsonLines => new { type = Type, fields = Fields },
        _ => (object)new { type = Type, argv = Argv },
    };
}

/// <summary>
/// One <c>match</c> line: the program's bare name followed by the non-flag words it needs, every word a set of
/// alternatives (<c>"check|build"</c>) or <c>*</c>; and the kind a run that fits it is. <see cref="Kind"/> is the
/// line's own <c>kind=</c> when it gives one, else the recognizer's — resolved once, at parse time.
/// </summary>
internal sealed record RecognizerMatch(IReadOnlyList<string> Words, string Kind)
{
    public string Pattern => TextOf(Words);

    /// <summary>An argv pattern as one line to read; a word is quoted where it would read as two, or as quoted itself.</summary>
    internal static string TextOf(IEnumerable<string> words) =>
        string.Join(' ', words.Select(w => w.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"') ? Capabilities.Http.ShellWords.Quote(w) : w));
}

/// <summary>
/// One <c>recognizer</c> entry: argv patterns mapped to <c>{kind, tool, parser}</c>. <see cref="Kind"/> is the
/// recognizer-level kind, null when every <c>match</c> line names its own; the kind a run gets is its matching
/// line's (<see cref="RecognizerMatch.Kind"/>).
/// </summary>
internal sealed record RecognizerSpec(
    string Name,
    IReadOnlyList<RecognizerMatch> Matches,
    string? Kind,
    string Tool,
    RecognizerParser Parser,
    string File,
    int Line)
{
    public object Wire(string source) => new
    {
        name = Name,
        source,
        file = File,
        line = Line,
        matches = Matches.Select(m => m.Pattern).ToArray(),
        // Parallel to matches: the kind a run matching that line is filed under.
        matchKinds = Matches.Select(m => m.Kind).ToArray(),
        kind = Kind,
        tool = Tool,
        parser = Parser.Wire(),
    };
}

/// <summary>
/// A section the schema reserves for a later feature — <c>panel</c> (process-fed tool panels) and
/// <c>notify</c> (notification rules) — parsed, checked for well-formed KDL, and kept as JSON so a later
/// build can act on what a repository already ships. Nothing reads them yet.
/// </summary>
internal sealed record ReservedSection(string Section, string? Name, string File, int Line, JsonElement Body)
{
    public object Wire() => new { section = Section, name = Name, file = File, line = Line, body = Body };
}

/// <summary>
/// One <c>dock</c> line: what the dock shows a command as. <see cref="Words"/> is an argv pattern, matched as a
/// recognizer's <c>match</c> is; <see cref="Kind"/> picks its icon and <see cref="View"/> whether it starts as a mini
/// or an icon, each null when the line leaves it to the daemon's own rule (<see cref="Work.WorkKindRule"/>).
/// </summary>
internal sealed record DockLine(IReadOnlyList<string> Words, string? Kind, string? View, string File, int Line)
{
    public string Pattern => RecognizerMatch.TextOf(Words);

    public object Wire(string source) => new { match = Pattern, kind = Kind, view = View, source, file = File, line = Line };
}

/// <summary>What one directory of config says: every recognizer, dock line and reserved section, and every error.</summary>
internal sealed record ParsedConfig(
    IReadOnlyList<RecognizerSpec> Recognizers,
    IReadOnlyList<ReservedSection> Reserved,
    IReadOnlyList<ProjectConfigError> Errors)
{
    public IReadOnlyList<DockLine> Dock { get; init; } = [];
    public IReadOnlyList<DesktopLayoutFile> Layouts { get; init; } = [];

    public static ParsedConfig Empty { get; } = new([], [], []);
}

/// <summary>
/// Parses BeagleTerm tool config (<c>&lt;repo&gt;/.beagleterm/*.kdl</c> and the user's own): the schema is
/// in docs/features/project-config.md. Strict on purpose — a misspelt section in a file a repository ships
/// must say so, not be skipped — so anything the schema does not name is an error with its file and line,
/// and a file with any error contributes nothing (a config is never half-applied).
/// </summary>
internal static class ProjectConfigParser
{
    internal const int SchemaVersion = 1;
    internal const int MaxRecognizers = 64;
    internal const int MaxMatches = 16;
    internal const int MaxPatternWords = 8;
    internal const int MaxArgv = 32;
    internal const int MaxWordChars = 256;
    internal const int MaxNameChars = 64;
    internal const int MaxDockLines = 128;

    /// <summary>The top-level sections. <see cref="ReservedSections"/> are stored and not acted on yet.</summary>
    internal static readonly string[] Sections = ["version", "recognizer", "dock", "layout", "panel", "notify"];
    internal static readonly string[] ReservedSections = ["panel", "notify"];

    internal static readonly IReadOnlyDictionary<string, Checks.CheckParserFamilies> FamilyNames =
        new Dictionary<string, Checks.CheckParserFamilies>(StringComparer.Ordinal)
        {
            ["dotnet"] = Checks.CheckParserFamilies.Dotnet,
            ["js"] = Checks.CheckParserFamilies.Js,
            ["cargo"] = Checks.CheckParserFamilies.Cargo,
            ["go"] = Checks.CheckParserFamilies.Go,
            ["python"] = Checks.CheckParserFamilies.Python,
            ["generic"] = Checks.CheckParserFamilies.Generic,
            ["all"] = Checks.CheckParserFamilies.All,
        };

    /// <summary>The json-lines field map's keys: the record fields a line can fill.</summary>
    internal static readonly string[] JsonLineFields = ["file", "line", "col", "severity", "code", "message", "test", "outcome"];

    /// <summary>Parses every file; a file with errors contributes its errors and nothing else.</summary>
    public static ParsedConfig Parse(IEnumerable<ProjectConfigFile> files)
    {
        var recognizers = new List<RecognizerSpec>();
        var reserved = new List<ReservedSection>();
        var dock = new List<DockLine>();
        var layouts = new List<DesktopLayoutFile>();
        var errors = new List<ProjectConfigError>();
        foreach (var f in files)
        {
            var one = ParseFile(f.Name, f.Text);
            if (one.Errors.Count > 0) { errors.AddRange(one.Errors); continue; }
            recognizers.AddRange(one.Recognizers);
            reserved.AddRange(one.Reserved);
            dock.AddRange(one.Dock);
            layouts.AddRange(one.Layouts);
        }
        if (dock.Count > MaxDockLines)
        {
            errors.Add(new(null, null, $"{dock.Count} dock lines; the limit is {MaxDockLines}, the first {MaxDockLines} apply"));
            dock.RemoveRange(MaxDockLines, dock.Count - MaxDockLines);
        }
        if (recognizers.Count > MaxRecognizers)
        {
            errors.Add(new(null, null, $"{recognizers.Count} recognizers; the limit is {MaxRecognizers}, the first {MaxRecognizers} apply"));
            recognizers.RemoveRange(MaxRecognizers, recognizers.Count - MaxRecognizers);
        }
        foreach (var twice in layouts.GroupBy(l => l.Name).Where(g => g.Count() > 1))
            foreach (var l in twice.Skip(1))
                errors.Add(new(l.File, l.Line, $"layout \"{l.Name}\" is also defined at {twice.First().File}:{twice.First().Line}; the first one applies"));
        layouts = layouts.DistinctBy(l => l.Name).ToList();
        // None of them then: the trust question lists every command, and one it left out would be trusted unseen.
        if (layouts.Sum(l => l.Tiles.Count) is var tiles && tiles > DesktopLayoutParser.MaxTilesInAll)
        {
            errors.Add(new(null, null, $"the layouts have {tiles} entries in all; the limit is {DesktopLayoutParser.MaxTilesInAll}, and no layout applies"));
            layouts.Clear();
        }
        var seen = new Dictionary<string, RecognizerSpec>(StringComparer.Ordinal);
        foreach (var r in recognizers)
            if (!seen.TryAdd(r.Name, r))
                errors.Add(new(r.File, r.Line, $"recognizer \"{r.Name}\" is also defined at {seen[r.Name].File}:{seen[r.Name].Line}; the first one applies"));
        return new(recognizers.DistinctBy(r => r.Name).ToList(), reserved, errors) { Dock = dock, Layouts = layouts };
    }

    public static ParsedConfig ParseFile(string file, string text)
    {
        List<KdlNode> nodes;
        try { nodes = new KdlTreeReader(text).ReadDocument(); }
        catch (FormatException ex)
        {
            var (line, what) = SplitLine(ex.Message);
            return new([], [], [new(file, line, "not valid KDL: " + what)]);
        }

        var recognizers = new List<RecognizerSpec>();
        var reserved = new List<ReservedSection>();
        var dock = new List<DockLine>();
        var layouts = new List<DesktopLayoutFile>();
        var errors = new List<ProjectConfigError>();
        void Err(KdlNode n, string message) => errors.Add(new(file, n.Line, message));

        var versionSeen = false;
        foreach (var n in nodes)
        {
            switch (n.Name)
            {
                case "version":
                    if (versionSeen) { Err(n, "version is given twice"); break; }
                    versionSeen = true;
                    if (n.Args is not [double v] || n.Props.Count > 0 || n.Children.Count > 0 || v != Math.Floor(v))
                        Err(n, "version takes one whole number: version 1");
                    else if (v > SchemaVersion)
                        Err(n, $"version {v} is newer than this BeagleTerm reads ({SchemaVersion}); update BeagleTerm");
                    else if (v < 1)
                        Err(n, "version must be 1 or more");
                    break;
                case "recognizer":
                    if (ParseRecognizer(file, n, errors) is { } r) recognizers.Add(r);
                    break;
                case "dock":
                    if (ParseDockLine(file, n, errors) is { } d) dock.Add(d);
                    break;
                case "layout":
                    if (DesktopLayoutParser.Parse(file, n, errors) is { } l) layouts.Add(l);
                    break;
                case "panel" or "notify":
                    if (ParseReserved(file, n, errors) is { } s) reserved.Add(s);
                    break;
                default:
                    Err(n, $"unknown section \"{Clip(n.Name)}\" (expected {string.Join(", ", Sections)})");
                    break;
            }
        }
        return new(recognizers, reserved, errors) { Dock = dock, Layouts = layouts };
    }

    /// <summary><c>dock "k9s" kind="monitor" view="mini"</c>: a command's icon, its first view, or both.</summary>
    private static DockLine? ParseDockLine(string file, KdlNode n, List<ProjectConfigError> errors)
    {
        DockLine? Err(string message) { errors.Add(new(file, n.Line, message)); return null; }
        if (n.Children.Count > 0) return Err("dock takes words and kind= / view=, not a block: dock \"k9s\" kind=\"monitor\" view=\"mini\"");
        if (Words(n.Args) is not { Count: > 0 and <= MaxPatternWords } words)
            return Err($"dock takes 1 to {MaxPatternWords} words, each a quoted string: dock \"k9s\" view=\"mini\"");
        if (words[0].Split('|').Contains("*")) return Err("dock: the first word names the program and cannot be *");
        if (words.Any(w => w.Split('|').Any(a => a.Length == 0))) return Err("dock: an empty alternative (\"a||b\" or a trailing |)");
        if (n.Props.Keys.FirstOrDefault(k => k is not ("kind" or "view")) is { } prop)
            return Err($"dock: unknown property \"{Clip(prop)}\" (only kind= and view= are allowed)");
        string? kind = null, view = null;
        if (n.Props.TryGetValue("kind", out var kv))
        {
            if (kv is not string k || !Work.WorkKinds.All.Contains(k)) return Err($"dock: kind= takes one of {string.Join(", ", Work.WorkKinds.All)}");
            kind = k;
        }
        if (n.Props.TryGetValue("view", out var vv))
        {
            if (vv is not string v || !Work.WorkViews.All.Contains(v)) return Err($"dock: view= takes {string.Join(" or ", Work.WorkViews.All)}");
            view = v;
        }
        return kind is null && view is null ? Err("dock needs kind=, view= or both") : new DockLine(words, kind, view, file, n.Line);
    }

    private static RecognizerSpec? ParseRecognizer(string file, KdlNode n, List<ProjectConfigError> errors)
    {
        var before = errors.Count;
        void Err(KdlNode at, string message) => errors.Add(new(file, at.Line, message));

        if (n.Args is not [string name] || !IsName(name))
        {
            Err(n, "recognizer takes one name: recognizer \"kw\" { … } (letters, digits, - _ . ; at most 64)");
            return null;
        }
        if (n.Props.Count > 0) Err(n, $"recognizer \"{name}\": properties are not used here ({string.Join(", ", n.Props.Keys.Select(Clip))})");

        var matches = new List<(List<string> Words, string? Kind, int Line)>();
        string? kind = null, tool = null;
        RecognizerParser? parser = null;
        var sawMatch = false;
        foreach (var c in n.Children)
        {
            switch (c.Name)
            {
                case "match":
                    sawMatch = true;
                    if (c.Children.Count > 0) { Err(c, "match takes words and an optional kind=: match \"kw\" \"check|build\" kind=\"test\""); break; }
                    if (c.Props.Keys.FirstOrDefault(k => k != "kind") is { } prop)
                    {
                        Err(c, $"match: unknown property \"{Clip(prop)}\" (only kind= is allowed)");
                        break;
                    }
                    string? matchKind = null;
                    if (c.Props.TryGetValue("kind", out var kv))
                    {
                        if (kv is not string mk) { Err(c, "match: kind= takes build, test or lint"); break; }
                        if (!Checks.CheckKinds.IsValid(mk)) { Err(c, $"match: kind=\"{Clip(mk)}\" is not a kind (build, test or lint)"); break; }
                        matchKind = mk;
                    }
                    if (Words(c.Args) is not { Count: > 0 and <= MaxPatternWords } words)
                    {
                        Err(c, $"match takes 1 to {MaxPatternWords} words, each a quoted string");
                        break;
                    }
                    if (words[0].Split('|').Contains("*"))
                    {
                        Err(c, "match: the first word names the program and cannot be *");
                        break;
                    }
                    if (words.Any(w => w.Split('|').Any(a => a.Length == 0)))
                    {
                        Err(c, "match: an empty alternative (\"a||b\" or a trailing |)");
                        break;
                    }
                    if (matches.Count >= MaxMatches) { Err(c, $"at most {MaxMatches} match lines"); break; }
                    matches.Add((words, matchKind, c.Line));
                    break;
                case "kind":
                    if (kind is not null) { Err(c, "kind is given twice"); break; }
                    if (One(c) is not { } k || !Checks.CheckKinds.IsValid(k)) { Err(c, "kind is build, test or lint"); break; }
                    kind = k;
                    break;
                case "tool":
                    if (tool is not null) { Err(c, "tool is given twice"); break; }
                    if (One(c) is not { } t || !IsName(t)) { Err(c, "tool takes one name (letters, digits, - _ . ; at most 64)"); break; }
                    tool = t;
                    break;
                case "parser":
                    if (parser is not null) { Err(c, "parser is given twice"); break; }
                    parser = ParseParser(file, c, errors);
                    break;
                default:
                    Err(c, $"unknown entry \"{Clip(c.Name)}\" in recognizer \"{name}\" (expected match, kind, tool, parser)");
                    break;
            }
        }
        // A match line that was refused has its own error; "no match line" is only for a recognizer with none.
        if (!sawMatch) Err(n, $"recognizer \"{name}\" has no match line");
        // The recognizer's kind is required unless every match line names its own; the error says which is missing.
        if (kind is null && matches.Count > 0 && matches.Any(m => m.Kind is null))
        {
            var bare = matches.Where(m => m.Kind is null).Select(m => m.Line).ToList();
            Err(n, bare.Count == matches.Count
                ? $"recognizer \"{name}\" has no kind (build, test or lint); it is required unless every match line gives kind="
                : $"recognizer \"{name}\" has no kind, and the match {(bare.Count == 1 ? "line" : "lines")} at {file}:{string.Join(", ", bare)} {(bare.Count == 1 ? "gives" : "give")} no kind=; add kind \"build|test|lint\" to the recognizer, or kind= to each match line");
        }
        if (parser is null && errors.Count == before) Err(n, $"recognizer \"{name}\" has no parser");
        if (errors.Count > before) return null;
        var resolved = matches.Select(m => new RecognizerMatch(m.Words, m.Kind ?? kind!)).ToList();
        return new RecognizerSpec(name, resolved, kind, tool ?? name, parser!, file, n.Line);
    }

    private static RecognizerParser? ParseParser(string file, KdlNode c, List<ProjectConfigError> errors)
    {
        void Err(KdlNode at, string message) => errors.Add(new(file, at.Line, message));
        if (c.Props.Count > 0) { Err(c, "parser takes no properties"); return null; }
        if (Words(c.Args) is not { Count: > 0 } words)
        {
            Err(c, "parser is a built-in family (parser \"go\"), parser \"json-lines\" { … } or parser \"exec\" \"<program>\" \"<arg>\"…");
            return null;
        }
        switch (words[0])
        {
            case RecognizerParser.Exec:
                if (c.Children.Count > 0) { Err(c, "parser \"exec\" takes its argv as words, not a block"); return null; }
                var argv = words.Skip(1).ToList();
                if (argv.Count is 0 or > MaxArgv) { Err(c, $"parser \"exec\" needs the adapter's program and up to {MaxArgv - 1} arguments"); return null; }
                if (argv[0].Trim().Length == 0 || argv.Any(a => a.Contains('\0') || a.Contains('\n'))) { Err(c, "parser \"exec\": an empty program or a word with a newline"); return null; }
                return new RecognizerParser(RecognizerParser.Exec, [], Empty, argv);
            case RecognizerParser.JsonLines:
                if (words.Count > 1) { Err(c, "parser \"json-lines\" takes its field map as a block: parser \"json-lines\" { message \"msg\" }"); return null; }
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var f in c.Children)
                {
                    if (!JsonLineFields.Contains(f.Name)) { Err(f, $"unknown json-lines field \"{Clip(f.Name)}\" (expected {string.Join(", ", JsonLineFields)})"); continue; }
                    if (fields.ContainsKey(f.Name)) { Err(f, $"{f.Name} is given twice"); continue; }
                    if (One(f) is not { } path || !IsJsonPath(path)) { Err(f, $"{f.Name} takes one JSON field name or dotted path (\"loc.file\")"); continue; }
                    fields[f.Name] = path;
                }
                if (!fields.ContainsKey("message") && !fields.ContainsKey("test"))
                    Err(c, "parser \"json-lines\" needs a message field (diagnostics), a test field (tests), or both");
                return new RecognizerParser(RecognizerParser.JsonLines, [], fields, []);
            default:
                if (c.Children.Count > 0) { Err(c, "a built-in parser takes no block"); return null; }
                var names = new List<string>();
                foreach (var w in words)
                {
                    if (!FamilyNames.ContainsKey(w))
                    {
                        Err(c, $"unknown parser \"{Clip(w)}\" (expected exec, json-lines, or a built-in family: {string.Join(", ", FamilyNames.Keys)})");
                        return null;
                    }
                    if (!names.Contains(w)) names.Add(w);
                }
                return new RecognizerParser(RecognizerParser.Builtin, names, Empty, []);
        }
    }

    private static ReservedSection? ParseReserved(string file, KdlNode n, List<ProjectConfigError> errors)
    {
        if (n.Args.Count > 1 || n.Args is [not string])
        {
            errors.Add(new(file, n.Line, $"{n.Name} takes at most one name: {n.Name} \"kw-model\" {{ … }}"));
            return null;
        }
        var name = n.Args is [string s] ? s : null;
        if (name is not null && !IsName(name))
        {
            errors.Add(new(file, n.Line, $"{n.Name} name \"{Clip(name)}\": letters, digits, - _ . ; at most 64"));
            return null;
        }
        return new ReservedSection(n.Name, name, file, n.Line, JsonSerializer.SerializeToElement(ToJson(n)));
    }

    /// <summary>A node as JSON: <c>{args?, props?, children?}</c> — enough for a later build to re-read it.</summary>
    private static Dictionary<string, object?> ToJson(KdlNode n)
    {
        var o = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (n.Args.Count > 0) o["args"] = n.Args.ToList();
        if (n.Props.Count > 0) o["props"] = new Dictionary<string, object?>(n.Props, StringComparer.Ordinal);
        if (n.Children.Count > 0) o["children"] = n.Children.Select(c => new Dictionary<string, object?> { ["name"] = c.Name, ["line"] = c.Line, ["node"] = ToJson(c) }).ToList();
        return o;
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private static List<string>? Words(List<object?> args)
    {
        var list = new List<string>(args.Count);
        foreach (var a in args)
        {
            if (a is not string s || s.Length is 0 or > MaxWordChars) return null;
            list.Add(s);
        }
        return list;
    }

    private static string? One(KdlNode c) =>
        c is { Args: [string s], Props.Count: 0, Children.Count: 0 } && s.Length is > 0 and <= MaxWordChars ? s : null;

    internal static bool IsName(string s) =>
        s.Length is > 0 and <= MaxNameChars && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    private static bool IsJsonPath(string s) =>
        s.Length <= MaxWordChars && s.Split('.').All(p => p.Length > 0 && !p.Any(char.IsControl));

    internal static string Clip(string s) => s.Length <= 40 ? s : s[..39] + "…";

    /// <summary>A <see cref="KdlTreeReader"/> error (<c>unclosed '{' on line 7</c>) as its line and its words.</summary>
    private static (int? Line, string What) SplitLine(string message)
    {
        var at = message.LastIndexOf(" on line ", StringComparison.Ordinal);
        return at >= 0 && int.TryParse(message.AsSpan(at + 9), NumberStyles.None, CultureInfo.InvariantCulture, out var l)
            ? (l, message[..at]) : (null, message);
    }
}
