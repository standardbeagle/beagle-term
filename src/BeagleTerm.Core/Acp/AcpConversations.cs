using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>An earlier conversation the agent keeps, as its <c>session/list</c> tells it.</summary>
/// <param name="Id">The agent's own id: what <c>session/load</c> takes.</param>
/// <param name="Title">One line, bounded; the agent may give none.</param>
public sealed record AcpConversation(string Id, string Title, DateTimeOffset? LastActivity, string? Cwd);

/// <param name="Supported">False when the agent cannot list its conversations or cannot open one again.</param>
/// <param name="NextCursor">Null: there are no more. A search's page can be empty and still have one.</param>
public sealed record AcpConversationPage(bool Supported, IReadOnlyList<AcpConversation> Items, string? NextCursor)
{
    public static readonly AcpConversationPage Unsupported = new(false, [], null);
}

/// <summary>Reads an agent's <c>session/list</c>: whether it has one, its pages, and a search over them, which ACP does not know.</summary>
internal static class AcpConversations
{
    public const int MaxCursorChars = 4096;
    private const int MaxTitleChars = 200, MaxIdChars = 256, MaxPagesSearched = 20, MaxItems = 500;

    /// <summary>The agent announced <c>sessionCapabilities.list</c>.</summary>
    public static bool CanList(JsonElement initialized)
        => initialized.ValueKind == JsonValueKind.Object
            && initialized.TryGetProperty("agentCapabilities", out var agent) && agent.ValueKind == JsonValueKind.Object
            && agent.TryGetProperty("sessionCapabilities", out var sessions) && sessions.ValueKind == JsonValueKind.Object
            && sessions.TryGetProperty("list", out var list) && list.ValueKind is JsonValueKind.Object or JsonValueKind.True;

    /// <summary>
    /// The conversations in <paramref name="cwd"/> from <paramref name="cursor"/> on, without <paramref name="current"/>. With a
    /// <paramref name="query"/> it reads on until something matches, within a bound; the cursor then says where it stopped.
    /// </summary>
    public static async Task<AcpConversationPage> ReadAsync(
        Func<object, Task<JsonElement>> list, string cwd, string? current, string? query, string? cursor)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var found = new List<AcpConversation>();
        for (var page = 0; page < MaxPagesSearched; page++)
        {
            // An agent without pages refuses the field (Cursor: -32602), so it is sent only with a cursor of the agent's own.
            var answer = await list(cursor is null ? new { cwd } : new { cwd, cursor }).ConfigureAwait(false);
            found.AddRange(Items(answer).Where(c => c.Id != current && Matches(c, words)));
            var next = Text(answer, "nextCursor");
            // An agent that answers with the cursor it was asked with would be asked forever.
            cursor = next is { Length: > 0 and <= MaxCursorChars } && next != cursor ? next : null;
            if (cursor is null || found.Count > 0) break;
        }
        return new AcpConversationPage(true, found.Count > MaxItems ? found.GetRange(0, MaxItems) : found, cursor);
    }

    private static bool Matches(AcpConversation c, string[] words)
        => words.All(w => c.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
            || c.Cwd?.Contains(w, StringComparison.OrdinalIgnoreCase) == true);

    private static IEnumerable<AcpConversation> Items(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("sessions", out var sessions)
            || sessions.ValueKind != JsonValueKind.Array) yield break;
        foreach (var s in sessions.EnumerateArray())
        {
            if (Text(s, "sessionId") is not { Length: > 0 and <= MaxIdChars } id) continue;
            yield return new AcpConversation(id, Title(Text(s, "title")),
                DateTimeOffset.TryParse(Text(s, "updatedAt"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : null,
                Text(s, "cwd"));
        }
    }

    private static string Title(string? given)
    {
        var line = string.Join(' ', (given ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return "Untitled conversation";
        if (line.Length <= MaxTitleChars) return line;
        // Never half of a character that takes two.
        var end = char.IsHighSurrogate(line[MaxTitleChars - 1]) ? MaxTitleChars - 1 : MaxTitleChars;
        return line[..end] + "…";
    }

    private static string? Text(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
