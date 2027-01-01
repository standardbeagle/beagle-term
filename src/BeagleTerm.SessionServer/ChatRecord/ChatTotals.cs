using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a chat had done up to a place in its record: what its header counts, for the part a window has not read. Read from the
/// newest page to the oldest, so of a running total (the cost) the first one seen stands.
/// </summary>
internal sealed class ChatTotals
{
    public int Turns { get; private set; }
    public int ToolCalls => _tools.Count;
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public long CacheReadTokens { get; private set; }
    public long CacheWriteTokens { get; private set; }
    public double WorkingMs { get; private set; }
    /// <summary>The time turns waited for the user. Only <c>/acp</c>'s record tells it.</summary>
    public double BlockedMs { get; private set; }
    public double? CostUsd { get; private set; }

    private readonly HashSet<string> _tools = new(StringComparer.Ordinal);

    /// <summary>When the turn ended that the page read before this one (the newer one) saw only the end of.</summary>
    private DateTimeOffset? _laterEnd;

    internal void AddPage(bool claude, IReadOnlyList<string> lines)
    {
        if (claude) AddStream(lines);
        else AddNotifications(lines);
    }

    /// <summary>A page begins and ends at a line of the stream; the chunks between end anywhere.</summary>
    private void AddStream(IReadOnlyList<string> chunks)
    {
        using var stream = new MemoryStream();
        foreach (var chunk in chunks)
        {
            try { stream.Write(Convert.FromBase64String(chunk)); }
            catch (FormatException) { stream.WriteByte((byte)'\n'); /* one bad chunk does not cost the page */ }
        }
        var rest = stream.GetBuffer().AsMemory(0, (int)stream.Length);
        double? cost = null;
        while (!rest.IsEmpty)
        {
            var end = rest.Span.IndexOf((byte)'\n');
            var line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (ChatPage.StartsTurn(line.Span)) Turns++;
            else if (line.Span.IndexOf("\"tool_use\""u8) >= 0 || line.Span.IndexOf("\"type\":\"result\""u8) >= 0)
                Read(line, root => cost = AddClaude(root) ?? cost);
        }
        CostUsd ??= cost;
    }

    /// <summary>One line of the CLI's. Answers the running cost it says.</summary>
    private double? AddClaude(JsonElement line)
    {
        switch (Text(line, "type"))
        {
            case "assistant" when Child(line, "message") is { } message && Child(message, "content") is { ValueKind: JsonValueKind.Array } content:
                foreach (var part in content.EnumerateArray())
                    if (Text(part, "type") == "tool_use" && Text(part, "id") is { } id) _tools.Add(id);
                return null;
            case "result":
                WorkingMs += Math.Max(0, Number(line, "duration_ms") ?? 0);
                if (Child(line, "usage") is { } usage)
                    AddTokens(usage, "input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens");
                return Number(line, "total_cost_usd");
            default:
                return null;
        }
    }

    private void AddNotifications(IReadOnlyList<string> lines)
    {
        double? cost = null;
        var inPrompt = false;
        DateTimeOffset? began = null, end = null, waits = null;
        var turns = false;
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            // An agent that tells its conversation again says a prompt in pieces.
            var prompt = ChatPage.StartsTurn(line);
            if (prompt && !inPrompt) Turns++;
            inPrompt = prompt;
            if (line.Contains("\"acp.turnBegan\"", StringComparison.Ordinal) || line.Contains("\"acp.idle\"", StringComparison.Ordinal))
                Read(Encoding.UTF8.GetBytes(line), root =>
                {
                    if (TimeOf(root) is not { } at) return;
                    if (Text(root, "method") is not ("acp.turnBegan" or "acp.idle")) return;
                    Waited(at);
                    asked.Clear();
                    if (Text(root, "method") == "acp.turnBegan") began = at;
                    else if (began is { } since) { AddWork(since, at); began = null; }
                    else if (!turns) end = at;
                    turns = true;
                });
            if (line.Contains("\"acp.permission", StringComparison.Ordinal))
                Read(Encoding.UTF8.GetBytes(line), root =>
                {
                    if (TimeOf(root) is not { } at || Asked(root) is not { } ask) return;
                    if (Text(root, "method") == "acp.permissionRequest")
                    {
                        if (asked.Add(ask)) waits ??= at;
                    }
                    else if (asked.Remove(ask) && asked.Count == 0) Waited(at);
                });
            if (line.Contains("\"acp.toolStart\"", StringComparison.Ordinal) || line.Contains("usage", StringComparison.Ordinal))
                Read(Encoding.UTF8.GetBytes(line), root => cost = AddAcp(root) ?? cost);
        }
        CostUsd ??= cost;
        if (began is { } open && _laterEnd is { } later) AddWork(open, later);
        if (turns) _laterEnd = end;

        void Waited(DateTimeOffset until)
        {
            if (waits is not { } since) return;
            waits = null;
            var ms = Math.Max(0, (until - since).TotalMilliseconds);
            BlockedMs += ms;
            WorkingMs -= ms;
        }
    }

    /// <summary>The id of the request that a line of <c>acp.permission…</c> is about.</summary>
    private static string? Asked(JsonElement line)
    {
        if (Child(line, "params") is not { } told) return null;
        if (Text(told, "requestId") is { } answered) return answered;
        if (Text(told, "request") is not { } request) return null;
        try
        {
            using var asked = JsonDocument.Parse(request);
            return Text(asked.RootElement, "requestId");
        }
        catch (JsonException) { return null; }
    }

    private void AddWork(DateTimeOffset from, DateTimeOffset to) => WorkingMs += Math.Max(0, (to - from).TotalMilliseconds);

    /// <summary>When the host recorded the notification.</summary>
    private static DateTimeOffset? TimeOf(JsonElement line)
        => Child(line, "params") is { } told && Child(told, "entry") is { } entry
            && DateTimeOffset.TryParse(Text(entry, "at"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private double? AddAcp(JsonElement line)
    {
        if (Child(line, "params") is not { } told) return null;
        if (Text(line, "method") == "acp.toolStart")
        {
            if (Text(told, "toolCallId") is { } id) _tools.Add(id);
            return null;
        }
        if (Text(line, "method") != "acp.update" || Child(told, "update") is not { } update) return null;
        var kind = Text(told, "kind");
        if (kind is not ("usage_update" or BeagleTerm.Acp.AcpService.TurnUsageKind)) return null;
        AddTokens(update, "inputTokens", "outputTokens", "cachedReadTokens", "cachedWriteTokens");
        return Child(update, "cost") is { } cost && (Text(cost, "currency") ?? "USD").Equals("USD", StringComparison.OrdinalIgnoreCase)
            ? Number(cost, "amount") : null;
    }

    private void AddTokens(JsonElement usage, string input, string output, string cacheRead, string cacheWrite)
    {
        InputTokens += Whole(usage, input);
        OutputTokens += Whole(usage, output);
        CacheReadTokens += Whole(usage, cacheRead);
        CacheWriteTokens += Whole(usage, cacheWrite);
    }

    private static void Read(ReadOnlyMemory<byte> line, Action<JsonElement> take)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            take(document.RootElement);
        }
        catch (JsonException) { /* one bad line does not cost the count */ }
    }

    private static JsonElement? Child(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var child) ? child : null;

    private static string? Text(JsonElement of, string name) => Child(of, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static double? Number(JsonElement of, string name) =>
        Child(of, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static long Whole(JsonElement of, string name) => Number(of, name) is >= 0 and < 1e15 and var n ? (long)n : 0;
}
