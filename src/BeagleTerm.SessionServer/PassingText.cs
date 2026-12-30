using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The redaction of <see cref="PassingLines"/>. The pump redacts the bytes, and a value that an answer spells over two pieces is
/// cut there by the JSON around each: so the text of the pieces is redacted here as the one text it is. Pieces that hold no text
/// of the conversation (a subagent's, a tool's input) go no further: the window has no use for them. Not thread-safe: the pump's
/// lock guards it.
/// </summary>
internal sealed class PassingText
{
    private SecretRedactor _text = new();

    /// <summary>
    /// What the window may see of <paramref name="lines"/>, which are whole. The end of a piece that may begin a value goes with the next
    /// one, or with the record that says the whole.
    /// </summary>
    public ReadOnlySpan<byte> Redact(RedactionSet set, ReadOnlySpan<byte> lines)
    {
        if (set.IsEmpty && !ProcessTokens.AnyLive && !_text.HasHeld) return lines;
        var shown = new List<byte>(lines.Length);
        while (!lines.IsEmpty)
        {
            var end = lines.IndexOf((byte)'\n') + 1;
            var line = end > 0 ? lines[..end] : lines;
            shown.AddRange(RedactLine(set, line));
            lines = lines[line.Length..];
        }
        return shown.ToArray();
    }

    private ReadOnlySpan<byte> RedactLine(RedactionSet set, ReadOnlySpan<byte> line)
    {
        try { return Redacted(set, line); }
        // Not a piece that can be read (half a surrogate pair is one): the record says it whole.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return []; }
    }

    private ReadOnlySpan<byte> Redacted(RedactionSet set, ReadOnlySpan<byte> line)
    {
        if (JsonNode.Parse(line) is not JsonObject record || record["parent_tool_use_id"] is not null || record["event"] is not JsonObject e) return [];
        if (Text(e["type"]) != "content_block_delta")
        {
            _text = new SecretRedactor(); // another text begins, or this one is over
            return line;
        }
        if (e["delta"] is not JsonObject delta) return [];
        var name = Text(delta["type"]) switch { "text_delta" => "text", "thinking_delta" => "thinking", _ => null };
        if (name is null || Text(delta[name]) is not { } said) return [];

        var redacted = Encoding.UTF8.GetString(_text.Process(set, Encoding.UTF8.GetBytes(said)));
        if (redacted == said) return line;
        if (redacted.Length == 0) return [];
        delta[name] = redacted;
        return Encoding.UTF8.GetBytes(record.ToJsonString() + "\n");
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
