using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>
/// What goes from a Claude transcript: long texts and pictures that a tool gave back, in the result, in the screen's copy of it and in
/// the copy of the request. A marker stands for each. The conversation stays: what the user and Claude wrote, every call, every error,
/// a helper's report and an answer of the user. One of these per transcript, given its lines in order.
/// </summary>
internal sealed partial class TranscriptTrim
{
    /// <summary>A text up to this many bytes stays.</summary>
    internal const int Limit = 4096;

    /// <summary>What these give back is somebody's words, not a log.</summary>
    private static readonly HashSet<string> KeptTools = ["Agent", "Task", "TaskOutput", "AgentOutputTool", "SendMessage", "AskUserQuestion", "ExitPlanMode", "Workflow", "Skill"];

    private const string RequestCopy = "api-request-blob";

    /// <summary>Each call so far, and whether its result is kept.</summary>
    private readonly Dictionary<string, bool> _calls = new(StringComparer.Ordinal);
    /// <summary>The results that were trimmed: only the same one goes from the copy of a request.</summary>
    private readonly HashSet<(string Call, string Hash)> _trimmed = [];

    /// <summary>The threads this one goes on from, as far as it says: after a clear, a fork, or a resume that got a new id.</summary>
    public HashSet<string> CameFrom { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal static string Marker(int bytes, string what) => $"[output removed by BeagleTerm: {bytes} bytes, {what}]";

    /// <summary>The line without what goes; the same array when nothing does.</summary>
    public byte[] Line(byte[] line)
    {
        NoteOrigin(line);
        var calls = line.AsSpan().IndexOf("\"tool_use\""u8) >= 0;
        var results = line.Length > Limit && line.AsSpan().IndexOf("\"tool_result\""u8) >= 0;
        if (!calls && !results || JsonSpan.Of(line) is not { } o) return line;
        var type = o["type"]?.Text(line);
        if (type == "assistant") NoteCalls(o, line);
        if (type is not ("user" or RequestCopy)) return line;

        var cuts = new List<(int Start, int End, string Instead)>();
        var found = ResultsOf(o, line).ToList();
        if (found.Count == 0) return line;
        foreach (var result in found.Where(r => !IsKept(r, type, line)))
        {
            if (result["content"] is not { } content) continue;
            if (type == "user") _trimmed.Add(Fingerprint(result, line));
            CutContent(content, line, cuts);
        }
        if (type == "user" && o["toolUseResult"] is { } shown && !found.Exists(r => IsKept(r, type, line)))
        {
            if (shown.Type == JsonTokenType.StartArray) CutContent(shown, line, cuts);
            else CutTexts(shown, cuts);
        }
        if (cuts.Count == 0) return line;
        cuts.Sort((a, b) => a.Start.CompareTo(b.Start));
        using var next = new MemoryStream(line.Length);
        var at = 0;
        foreach (var (start, end, instead) in cuts)
        {
            next.Write(line, at, start - at);
            next.Write(Encoding.UTF8.GetBytes(instead));
            at = end;
        }
        next.Write(line, at, line.Length - at);
        return next.Length < line.Length ? next.ToArray() : line;
    }

    private static void CutContent(JsonSpan content, byte[] line, List<(int, int, string)> cuts)
    {
        if (IsLong(content)) cuts.Add((content.Start, content.End, $"\"{Marker(content.Length - 2, "text")}\""));
        foreach (var block in content.Items)
        {
            var type = block["type"]?.Text(line);
            if (type == "text" && block["text"] is { } text && IsLong(text)) cuts.Add((text.Start, text.End, $"\"{Marker(text.Length - 2, "text")}\""));
            if (type is not ("image" or "document") || block["source"] is not { } source || source["data"] is not { } data || !IsLong(data)) continue;
            var media = source["media_type"]?.Text(line) is { } said && MediaType().IsMatch(said) ? said : type;
            var cache = block["cache_control"] is { } c ? ",\"cache_control\":" + Encoding.UTF8.GetString(line.AsSpan(c.Start, c.Length)) : "";
            cuts.Add((block.Start, block.End, $"{{\"type\":\"text\",\"text\":\"{Marker(data.Length - 2, media)}\"{cache}}}"));
        }
    }

    /// <summary>The screen goes by the shape of its copy (for an edit also the whole file as it was), so only long texts in it change.</summary>
    private static void CutTexts(JsonSpan value, List<(int, int, string)> cuts)
    {
        if (IsLong(value)) cuts.Add((value.Start, value.End, $"\"{Marker(value.Length - 2, "text")}\""));
        foreach (var (_, member) in value.Members) CutTexts(member, cuts);
        foreach (var item in value.Items) CutTexts(item, cuts);
    }

    private static bool IsLong(JsonSpan value) => value.Type == JsonTokenType.String && value.Length - 2 > Limit;

    private static IEnumerable<JsonSpan> ResultsOf(JsonSpan o, byte[] line) =>
        (o["message"]?["content"]?.Items ?? []).Where(b => b["type"]?.Text(line) == "tool_result");

    private bool IsKept(JsonSpan result, string type, byte[] line) =>
        result["is_error"]?.Type is not (null or JsonTokenType.False or JsonTokenType.Null)
        || _calls.GetValueOrDefault(result["tool_use_id"]?.Text(line) ?? "", true)
        || (type == RequestCopy && !_trimmed.Contains(Fingerprint(result, line)));

    private static (string, string) Fingerprint(JsonSpan result, byte[] line) => (result["tool_use_id"]?.Text(line) ?? "",
        result["content"] is { } c ? Convert.ToHexString(SHA256.HashData(line.AsSpan(c.Start, c.Length))) : "");

    private void NoteCalls(JsonSpan o, byte[] line)
    {
        foreach (var call in (o["message"]?["content"]?.Items ?? []).Where(b => b["type"]?.Text(line) == "tool_use"))
        {
            if (call["id"]?.Text(line) is not { } id) continue;
            var name = call["name"]?.Text(line) ?? "";
            // Called through another tool, its name is among what that one was given.
            var names = $"{name} {call["input"]?["tool_name"]?.Text(line)} {call["input"]?["tool"]?.Text(line)}";
            _calls[id] = KeptTools.Contains(name) || AsksSomebody().IsMatch(names);
        }
    }

    private void NoteOrigin(byte[] line)
    {
        if (line.AsSpan().IndexOf("\"forkedFrom\""u8) >= 0 && JsonSpan.Of(line) is { } fork && fork["forkedFrom"]?["sessionId"]?.Text(line) is { } from) CameFrom.Add(from);
        if (line.AsSpan(0, Math.Min(line.Length, 100)).IndexOf("\"derived-from\""u8) < 0) return;
        if (JsonSpan.Of(line)?["sessions"] is not { } sessions)
        {
            foreach (Match id in Uuid().Matches(Encoding.UTF8.GetString(line))) CameFrom.Add(id.Value);
            return;
        }
        // One that another thread only started as a program does not go on from it.
        foreach (var s in sessions.Items.Where(s => s["via"]?.Text(line) != "subprocess"))
            if (s["id"]?.Text(line) is { } id) CameFrom.Add(id);
    }

    /// <summary>
    /// Holds a new line against the old one by itself, from what both say: nothing may differ but a marker in the place of a long text or
    /// picture of a result that is not kept. Throws what is wrong.
    /// </summary>
    /// <exception cref="InvalidDataException"/>
    public void Check(byte[] before, byte[] after)
    {
        if (before.AsSpan().SequenceEqual(after)) return;
        if (before[^1] == '\n' != (after[^1] == '\n')) throw new InvalidDataException("a line ends otherwise");
        var options = new JsonDocumentOptions { MaxDepth = 256 };
        using var was = JsonDocument.Parse(before, options);
        using var now = JsonDocument.Parse(after, options);
        var type = was.RootElement.GetProperty("type").GetString();
        if (type is not ("user" or RequestCopy)) throw new InvalidDataException("a line of another kind was changed");
        var kept = new HashSet<int>();
        var (o, count) = (JsonSpan.Of(before)!, 0);
        foreach (var (block, i) in (o["message"]?["content"]?.Items ?? []).Select((b, i) => (b, i)))
        {
            if (block["type"]?.Text(before) != "tool_result") { kept.Add(i); continue; }
            count++;
            if (IsKept(block, type, before)) kept.Add(i);
        }
        var screenIsKept = count == 0 || ResultsOf(o, before).Any(r => IsKept(r, type, before));
        Compare(was.RootElement, now.RootElement, []);

        void Compare(JsonElement a, JsonElement b, IReadOnlyList<object> path)
        {
            if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object && IsPicture(a) && !IsPicture(b))
            {
                var allowed = b.EnumerateObject().All(m => m.Name is "type" or "text" || (m.Name == "cache_control" && a.TryGetProperty(m.Name, out var c) && c.GetRawText() == m.Value.GetRawText()));
                if (!allowed || b.GetProperty("type").GetString() != "text") throw new InvalidDataException("a picture became something else than a marker");
                Changed(a.GetProperty("source").GetProperty("data"), b.GetProperty("text"), path);
            }
            else if (a.ValueKind != b.ValueKind) throw new InvalidDataException("a value is of another kind");
            else if (a.ValueKind == JsonValueKind.Object)
            {
                var (x, y) = (a.EnumerateObject().ToList(), b.EnumerateObject().ToList());
                if (!x.Select(m => m.Name).SequenceEqual(y.Select(m => m.Name))) throw new InvalidDataException("an object has other members");
                for (var i = 0; i < x.Count; i++) Compare(x[i].Value, y[i].Value, [.. path, x[i].Name]);
            }
            else if (a.ValueKind == JsonValueKind.Array)
            {
                if (a.GetArrayLength() != b.GetArrayLength()) throw new InvalidDataException("a list is of another length");
                for (var i = 0; i < a.GetArrayLength(); i++) Compare(a[i], b[i], [.. path, i]);
            }
            else if (a.GetRawText() != b.GetRawText()) Changed(a, b, path);
        }

        void Changed(JsonElement a, JsonElement b, IReadOnlyList<object> path)
        {
            var mayGo = path is ["toolUseResult", ..] ? type == "user" && !screenIsKept
                : path is ["message", "content", int block, "content", ..] && !kept.Contains(block);
            if (!mayGo) throw new InvalidDataException("something else than the output of a tool was changed");
            var bytes = Encoding.UTF8.GetByteCount(a.GetRawText()) - 2;
            if (a.ValueKind != JsonValueKind.String || bytes <= Limit || MarkerText().Match(b.GetString() ?? "") is not { Success: true } m || m.Groups[1].Value != $"{bytes}")
                throw new InvalidDataException("something else than a marker stands for an output");
        }

        static bool IsPicture(JsonElement e) => e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is "image" or "document"
            && e.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("data", out _);
    }

    [GeneratedRegex("interview|notice|ask_|_ask|question", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksSomebody();
    [GeneratedRegex(@"\A[a-zA-Z0-9.+/-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MediaType();
    [GeneratedRegex(@"\A\[output removed by BeagleTerm: (\d+) bytes, [^\]]{1,80}\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex MarkerText();
    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex Uuid();
}
