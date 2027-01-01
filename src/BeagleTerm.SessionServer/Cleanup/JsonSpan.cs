using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>A JSON value and where it stands in its line, so that a part can be replaced and every other byte stays as it was.</summary>
internal sealed class JsonSpan
{
    private const int MaxDepth = 256;

    private JsonSpan(JsonTokenType type, int start) => (Type, Start) = (type, start);

    public JsonTokenType Type { get; }
    public int Start { get; }
    public int End { get; private set; }
    public IReadOnlyList<(string Name, JsonSpan Value)> Members { get; private set; } = [];
    public IReadOnlyList<JsonSpan> Items { get; private set; } = [];

    public int Length => End - Start;

    /// <summary>The member of that name; the last one, as JavaScript has it.</summary>
    public JsonSpan? this[string name]
    {
        get
        {
            for (var i = Members.Count - 1; i >= 0; i--)
                if (Members[i].Name == name) return Members[i].Value;
            return null;
        }
    }

    /// <summary>A string as it is written between its quotes; null for anything else.</summary>
    public string? Text(ReadOnlySpan<byte> line) => Type == JsonTokenType.String ? Encoding.UTF8.GetString(line[(Start + 1)..(End - 1)]) : null;

    /// <summary>Null when the line is not one JSON value.</summary>
    public static JsonSpan? Of(ReadOnlySpan<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line, new JsonReaderOptions { MaxDepth = MaxDepth });
            if (!reader.Read()) return null;
            var value = Read(ref reader);
            return reader.Read() ? null : value;
        }
        // The second: a name with half a character in it.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static JsonSpan Read(ref Utf8JsonReader reader)
    {
        var value = new JsonSpan(reader.TokenType, (int)reader.TokenStartIndex);
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var members = new List<(string, JsonSpan)>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString()!;
                reader.Read();
                members.Add((name, Read(ref reader)));
            }
            value.Members = members;
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            var items = new List<JsonSpan>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) items.Add(Read(ref reader));
            value.Items = items;
        }
        value.End = (int)reader.BytesConsumed;
        return value;
    }
}
