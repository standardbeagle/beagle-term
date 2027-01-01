using System.Text.Json;
using BeagleTerm.Review;

namespace BeagleTerm.Acp;

/// <summary>
/// Turns a <c>session/request_permission</c> (or a file call BeagleTerm itself serves) into what the reviewer reads.
/// Only <c>rawInput</c> — what the agent will execute — and the paths it names count. Titles, descriptions, summaries
/// and an agent's own review marks (agy's <c>_meta.antigravity.autoReview</c>) are never passed on. A field this does
/// not know makes the request unreadable, so the user is asked: codex's "run outside the sandbox" flag is one.
/// </summary>
internal static class AcpReviewAdapter
{
    private static readonly HashSet<string> CommandKeys = new(StringComparer.OrdinalIgnoreCase) { "command", "commandline", "cmd", "argv" };
    private static readonly HashSet<string> CwdKeys = new(StringComparer.OrdinalIgnoreCase) { "cwd", "workdir", "working_directory", "workingdirectory", "directory" };
    private static readonly HashSet<string> PathKeys = new(StringComparer.OrdinalIgnoreCase)
        { "path", "file_path", "filepath", "abs_path", "absolutepath", "targetfile", "target_file", "searchpath", "directorypath", "uri", "file" };
    /// <summary>Text an agent adds for people, sizes and times, and the contents of an edit: nothing a verdict may rest on.</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "description", "toolsummary", "toolaction", "summary", "explanation", "reason", "justification", "title",
        "call_id", "turn_id", "id", "parsed_cmd", "timeout", "timeout_ms", "waitmsbeforeasync", "offset", "limit", "line", "startline", "endline", "start_line", "end_line", "max_output_tokens", "yield_time_ms",
        "content", "contents", "replacement", "target", "old_string", "new_string", "oldstring", "newstring", "oldtext", "newtext", "replace_all", "replaceall", "overwrite", "insert_text", "diff", "unified_diff", "patch", "edits",
        "pattern", "query", "glob", "include", "casesensitive", "isregex", "output_mode", "instruction", "complexity", "allowmultiple",
    };

    /// <summary>What may stand beside the path in <see cref="IsPlainRead"/>: where in the file, and words for people.</summary>
    private static readonly HashSet<string> BesideAPath = new(StringComparer.OrdinalIgnoreCase)
    {
        "offset", "limit", "line", "startline", "endline", "start_line", "end_line",
        "description", "toolsummary", "toolaction", "summary", "explanation", "reason", "title", "call_id", "turn_id", "id",
    };

    /// <summary>The input names a file to read and nothing else that could widen it, such as a pattern or a second target.</summary>
    public static bool IsPlainRead(JsonElement prm) =>
        prm.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object
        && call.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object
        && raw.EnumerateObject().Any(f => PathKeys.Contains(f.Name) && f.Value.ValueKind == JsonValueKind.String)
        && raw.EnumerateObject().All(f => f.Value.ValueKind == JsonValueKind.Null || PathKeys.Contains(f.Name) || BesideAPath.Contains(f.Name));

    public static ReviewRequest From(JsonElement? prm, string cwd)
    {
        static ReviewRequest Odd(string cwd, string why) => new() { Action = ReviewAction.Unknown, Cwd = cwd, Unreadable = why };
        if (prm is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("toolCall", out var call) || call.ValueKind != JsonValueKind.Object)
            return Odd(cwd, "it doesn't say what it would do");

        var kind = Str(call, "kind");
        var paths = new List<string>();
        string? line = null, dir = null, unknown = null;
        List<string>? argv = null, args = null;
        var commands = 0;

        if (call.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
            foreach (var f in raw.EnumerateObject())
            {
                if (f.Value.ValueKind is JsonValueKind.Null) continue;
                if (CommandKeys.Contains(f.Name))
                {
                    commands++;
                    if (f.Value.ValueKind == JsonValueKind.String) line = f.Value.GetString();
                    else if (f.Value.ValueKind == JsonValueKind.Array && f.Value.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String))
                        argv = f.Value.EnumerateArray().Select(a => a.GetString()!).ToList();
                    else unknown ??= f.Name;
                }
                // A client terminal's shape (terminal/create): the program, its arguments, and its environment.
                else if (f.Name == "args" && f.Value.ValueKind == JsonValueKind.Array && f.Value.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String))
                    args = f.Value.EnumerateArray().Select(a => a.GetString()!).ToList();
                else if (f.Name == "env" && f.Value.ValueKind == JsonValueKind.Object && !f.Value.EnumerateObject().Any()) { }
                else if (CwdKeys.Contains(f.Name)) { if (f.Value.ValueKind == JsonValueKind.String && dir is null) dir = f.Value.GetString(); else unknown ??= f.Name; }
                else if (PathKeys.Contains(f.Name)) { if (f.Value.ValueKind == JsonValueKind.String) paths.Add(f.Value.GetString()!); else unknown ??= f.Name; }
                else if (!Ignored.Contains(f.Name)) unknown ??= f.Name;
            }
        if (call.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
            foreach (var l in locations.EnumerateArray())
                if (l.ValueKind == JsonValueKind.Object && Str(l, "path") is { } at) paths.Add(at);
        if (call.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var c in content.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object && Str(c, "type") == "diff" && Str(c, "path") is { } edited) paths.Add(edited);
        paths = paths.Distinct(StringComparer.Ordinal).ToList();

        // A command is a command whatever kind the agent files it under.
        if (commands > 0 || kind == "execute")
        {
            if (unknown is not null) return Odd(cwd, $"it has a setting BeagleTerm doesn't know ({Clean(unknown)})");
            if (commands != 1) return Odd(cwd, "it doesn't say what it would run");
            if (args is { Count: > 0 })
            {
                // With arguments, the command is the program alone: "git status" is then one odd file name, not a command line.
                if (line is null) return Odd(cwd, "it doesn't say what it would run");
                (argv, line) = ([line, .. args], null);
            }
            return new ReviewRequest { Action = ReviewAction.Execute, CommandLine = line, Argv = argv, Cwd = At(cwd, dir) };
        }
        if (args is not null) unknown ??= "args";
        var action = kind switch
        {
            "read" => ReviewAction.Read, "search" => ReviewAction.Search, "edit" => ReviewAction.Edit, "delete" => ReviewAction.Delete,
            "move" => ReviewAction.Move, "fetch" => ReviewAction.Fetch, _ => ReviewAction.Tool,
        };
        if (action == ReviewAction.Tool)
            return new ReviewRequest
            {
                Action = action, Cwd = cwd, ToolName = Str(call, "name") is { Length: > 0 } n ? Clean(n) : null,
                ToolInput = call.TryGetProperty("rawInput", out var input) && input.ValueKind == JsonValueKind.Object ? input.GetRawText() : null,
            };
        if (action == ReviewAction.Search && paths.Count == 0 && dir is null) paths.Add(".");
        if (action == ReviewAction.Search && dir is not null) paths.Add(dir);
        if (unknown is not null && action is not ReviewAction.Fetch) return Odd(cwd, $"it has a setting BeagleTerm doesn't know ({Clean(unknown)})");
        return new ReviewRequest { Action = action, Cwd = cwd, Paths = paths };
    }

    private static string At(string cwd, string? dir) => string.IsNullOrEmpty(dir) ? cwd : Path.IsPathRooted(dir) ? dir : Path.Combine(cwd, dir);

    /// <summary>The files a tool call says it wrote, for <see cref="ReviewFacts.EditedByAgent"/>.</summary>
    public static IEnumerable<string> Edited(JsonElement update) =>
        Str(update, "kind") is "edit" or "delete" or "move"
            ? From(JsonSerializer.SerializeToElement(new { toolCall = update }), "/").Paths.Concat(Locations(update)).Distinct(StringComparer.Ordinal)
            : [];

    private static IEnumerable<string> Locations(JsonElement update) =>
        update.TryGetProperty("locations", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => Str(x, "path")).OfType<string>() : [];

    private static string Clean(string s)
    {
        var t = new string(s.Where(c => c is > ' ' and <= '~').Take(60).ToArray());
        return t.Length > 0 ? t : "unnamed";
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
