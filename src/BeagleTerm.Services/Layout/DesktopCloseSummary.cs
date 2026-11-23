using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.Layout;

/// <summary>
/// What was going on in a desktop at the moment it was closed (detached): how many of its children
/// were live, and how many were blocked on the user, each counted by kind. The Closed-here row
/// reads it as past tense — "closed 2h ago · 1 agent was working" — because it is not live: a
/// detached desktop's chats and tasks are not in the page's memory, and nothing re-derives this
/// while the desktop is away.
///
/// <para>
/// The kinds are the frontend's node vocabulary (<c>agent</c>, <c>terminal</c>, <c>process</c>,
/// <c>task</c>, ...). The layout does not interpret them: it checks their SHAPE, so a new kind
/// needs no backend change, and it bounds what it stores. The GUI computes the counts — it is the
/// only side that holds the activity state — and the layout keeps them on the desktop row.
/// </para>
/// </summary>
public sealed record DesktopCloseSummary(
    IReadOnlyDictionary<string, int> Live,
    IReadOnlyDictionary<string, int> Blocked)
{
    /// <summary>At most this many kinds per bucket; a frontend has five.</summary>
    public const int MaxKinds = 16;

    /// <summary>A count larger than any desktop can hold is a malformed request, not a busy desktop.</summary>
    public const int MaxCount = 100_000;

    private static readonly Regex KindPattern = new("^[a-z][a-zA-Z0-9-]{0,31}$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads a summary from a request. Returns null for an absent or JSON-null value, and for a
    /// malformed one sets <paramref name="error"/> (fixed text, safe to return to a client).
    /// Zero counts are dropped, so "0 agents" and "no agent key" are one stored form.
    /// </summary>
    public static DesktopCloseSummary? Parse(JsonElement? element, out string? error)
    {
        error = null;
        if (element is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (el.ValueKind != JsonValueKind.Object)
        {
            error = "'closeSummary' must be an object";
            return null;
        }

        var live = Bucket(el, "live", ref error);
        var blocked = Bucket(el, "blocked", ref error);
        return error is null ? new DesktopCloseSummary(live!, blocked!) : null;
    }

    private static Dictionary<string, int>? Bucket(JsonElement summary, string name, ref string? error)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (error is not null) return null;
        if (!summary.TryGetProperty(name, out var bucket) || bucket.ValueKind == JsonValueKind.Null) return result;
        if (bucket.ValueKind != JsonValueKind.Object)
        {
            error = $"'closeSummary.{name}' must be an object";
            return null;
        }

        var seen = 0;
        foreach (var entry in bucket.EnumerateObject())
        {
            if (++seen > MaxKinds)
            {
                error = $"'closeSummary.{name}' has too many kinds";
                return null;
            }
            if (!KindPattern.IsMatch(entry.Name))
            {
                error = $"'closeSummary.{name}' has an invalid kind";
                return null;
            }
            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out var n)
                || n < 0 || n > MaxCount)
            {
                error = $"'closeSummary.{name}' has an invalid count";
                return null;
            }
            if (n > 0) result[entry.Name] = n;
        }
        return result;
    }

    /// <summary>The stored form: the same JSON shape the wire carries.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// Reads the stored form back. A value that no longer parses (hand-edited, or written by
    /// something else) reads as "no summary": one bad row must not cost the user the layout.
    /// </summary>
    public static DesktopCloseSummary? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Parse(doc.RootElement.Clone(), out var error) is { } summary && error is null ? summary : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
