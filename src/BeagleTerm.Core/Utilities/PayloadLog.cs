using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.Utilities;

/// <summary>
/// A message payload as a log shows it: its shape, never its text. Ids, kinds, states, numbers and flags are written
/// out, because they are what a trace is read for (which tool call finished, how, for whom); any other string is only its
/// length and a list only its size. A payload holds what the user typed, an agent's words, command lines and environment values.
/// </summary>
public static partial class PayloadLog
{
    private const int MaxDepth = 3;
    private const int MaxLength = 400;

    /// <summary>Fields whose value is an identifier or one word of a fixed vocabulary. A value that isn't one word is not shown either.</summary>
    private static readonly HashSet<string> Shown = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "sessionId", "sessionManagerId", "processId", "executionId", "correlationId", "requestId", "desktopId", "tabId",
        "toolCallId", "toolId", "terminalId", "agentSessionId", "daemonInstanceId", "connectionKey",
        "type", "kind", "status", "state", "phase", "stopReason", "reason", "method", "level", "mode", "role",
    };

    /// <summary>
    /// Fields whose object is part of the message itself. Any other object can be a map of the user's own (an environment
    /// with a variable called ID): of its values not even a number is shown.
    /// </summary>
    private static readonly HashSet<string> Parts = new(StringComparer.OrdinalIgnoreCase) { "update", "toolCall" };

    public static string Shape(JsonElement payload)
    {
        var line = new StringBuilder();
        Append(line, null, payload, 0, known: true);
        return line.Length <= MaxLength ? line.ToString() : line.ToString(0, MaxLength) + "…";
    }

    /// <summary>For a payload still an object: shaped as it would go over the wire.</summary>
    public static string Shape(object? payload) =>
        payload is JsonElement json ? Shape(json) : Shape(JsonSerializer.SerializeToElement(payload));

    private static void Append(StringBuilder line, string? field, JsonElement value, int depth, bool known)
    {
        if (line.Length > MaxLength) return;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object when depth < MaxDepth:
                line.Append('{');
                var first = true;
                foreach (var property in value.EnumerateObject())
                {
                    if (!first) line.Append(' ');
                    first = false;
                    // A map's keys can be the user's own (an environment's names): only a plain name is shown.
                    line.Append(OneWord().IsMatch(property.Name) ? property.Name : "?").Append('=');
                    Append(line, property.Name, property.Value, depth + 1,
                        known && (property.Value.ValueKind != JsonValueKind.Object || Parts.Contains(property.Name)));
                }
                line.Append('}');
                break;
            case JsonValueKind.Object:
                line.Append("{…}");
                break;
            case JsonValueKind.Array:
                line.Append('[').Append(value.GetArrayLength()).Append(']');
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (known && field is not null && Shown.Contains(field) && OneWord().IsMatch(text)) line.Append(text);
                else line.Append('(').Append(text.Length).Append(" chars)");
                break;
            case JsonValueKind.Undefined:
                line.Append("(none)");
                break;
            case JsonValueKind.Number when !known:
                line.Append("(number)");
                break;
            default:
                line.Append(value.GetRawText());
                break;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.:@/+-]{1,80}$")]
    private static partial Regex OneWord();
}
