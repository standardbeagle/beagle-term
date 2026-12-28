using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.PromptCache;

/// <summary>
/// Reads what Claude Code recorded of its last model reply from the end of a conversation file: when it was, how much context it
/// had, and which cache lifetime was asked for. The file's text is never logged or sent on.
/// </summary>
internal static class ClaudeUsageTail
{
    /// <summary>Null when the file cannot be read, holds no such reply near its end, or was compacted since: what is sent then is not known.</summary>
    internal static PromptCacheFacts? Read(string path)
    {
        try { return Of(ClaudeTurnTail.ReadTail(path, out var fromStart), fromStart); }
        catch (Exception ex) when (ClaudeSessionDirectory.IsFilesystemError(ex)) { return null; }
    }

    internal static PromptCacheFacts? Of(ReadOnlySpan<byte> tail, bool fromStart)
    {
        if (!fromStart)
        {
            var first = tail.IndexOf((byte)'\n');
            tail = first < 0 ? [] : tail[(first + 1)..];
        }
        PromptCacheFacts? facts = null;
        while (tail.Length > 0)
        {
            var end = tail.Length;
            while (end > 0 && tail[end - 1] is (byte)'\n' or (byte)'\r') end--;
            if (end == 0) break;
            var start = tail[..end].LastIndexOf((byte)'\n') + 1;
            var line = tail[start..end];
            tail = tail[..start];
            if (facts is null && line.IndexOf("\"compact_boundary\""u8) >= 0 && IsCompaction(line)) return null;
            // Cheap first: most lines are tool results.
            if (line.IndexOf("\"usage\""u8) < 0 || ReplyOf(line) is not { } reply) continue;
            facts ??= reply;
            // A reply that wrote nothing to the cache does not say its lifetime; the last one that did does.
            if (reply.Lifetime is { } lifetime) return facts with { Lifetime = lifetime };
        }
        return facts;
    }

    private static bool IsCompaction(ReadOnlySpan<byte> line)
    {
        using var doc = Parse(line);
        return doc?.RootElement is { ValueKind: JsonValueKind.Object } e && Text(e, "type") == "system" && Text(e, "subtype") == "compact_boundary";
    }

    private static PromptCacheFacts? ReplyOf(ReadOnlySpan<byte> line)
    {
        using var doc = Parse(line);
        if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } e || Text(e, "type") != "assistant") return null;
        // A subagent has a context of its own; an API error is the CLI's line, not the model's.
        if (IsTrue(e, "isSidechain") || IsTrue(e, "isApiErrorMessage")) return null;
        if (!e.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object
            || !m.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
        if (!DateTime.TryParse(Text(e, "timestamp"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) return null;
        var context = Count(usage, "input_tokens") + Count(usage, "cache_read_input_tokens") + Count(usage, "cache_creation_input_tokens");
        if (context == 0) return null;
        TimeSpan? lifetime = null;
        if (usage.TryGetProperty("cache_creation", out var written) && written.ValueKind == JsonValueKind.Object)
            // With both, the conversation's end is the part with the shorter one, and what comes before it stays longer.
            lifetime = Count(written, "ephemeral_1h_input_tokens") > 0 ? TimeSpan.FromHours(1)
                : Count(written, "ephemeral_5m_input_tokens") > 0 ? TimeSpan.FromMinutes(5) : null;
        return new(at, context, lifetime, PromptCacheStatus.ClaudeLongest);
    }

    private static JsonDocument? Parse(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            return JsonDocument.ParseValue(ref reader);
        }
        catch (JsonException) { return null; }
    }

    private static long Count(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : 0;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsTrue(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
