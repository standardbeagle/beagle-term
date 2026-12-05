using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One status badge a terminal's program put in BeagleTerm's chrome (<c>process.reportActivity {badges}</c>):
/// a short <c>key=value</c> such as <c>proxy=:3000</c> or <c>errors=2</c>, shown on the process's dock card
/// and its desktop's rail row. With an <see cref="Action"/> it is clickable, and a click from the user's
/// window comes back to the program as a <c>process.badgeClicked</c> event (<c>process.pressBadge</c>).
///
/// <para>
/// A badge is display text, never an attention state: nothing raises a ring, a tab or a toast because of
/// one. A program that needs the user says <c>needs-input</c>.
/// </para>
/// </summary>
internal sealed record ProcessBadge(string Key, string Value, string? Action);

/// <summary>
/// The rules for a process's badges: who may set them is the handler's (<see cref="ProcessRpcHandler"/>,
/// the reporting terminal's own token); what one may hold is here. Everything is bounded because the
/// text is the program's: at most <see cref="MaxBadges"/> per process, a key and an action id that look
/// like identifiers, and a value stripped of control and bidi characters and of markup characters, then cut.
/// </summary>
internal static class ProcessBadges
{
    internal const int MaxBadges = 4;
    internal const int MaxKeyChars = 24;
    internal const int MaxValueChars = 48;
    internal const int MaxActionChars = 32;
    /// <summary>Most entries one request may name (sets plus clears); more is a malformed request.</summary>
    internal const int MaxEntriesPerRequest = 16;

    /// <summary>A key or action id: a letter, then letters, digits, <c>_ . -</c>.</summary>
    internal static bool IsName(string? s, int max)
    {
        if (s is null || s.Length == 0 || s.Length > max || !char.IsAsciiLetter(s[0])) return false;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')) return false;
        return true;
    }

    /// <summary>
    /// The value as it may be shown: <see cref="OscSignals.Clean"/> (no control or bidi characters, one
    /// line), then without <c>&lt; &gt; `</c> so no renderer can read it as markup, then cut.
    /// </summary>
    internal static string CleanValue(string? value)
    {
        var clean = OscSignals.Clean(value, MaxValueChars * 4);
        var sb = new StringBuilder(Math.Min(clean.Length, MaxValueChars));
        foreach (var ch in clean)
        {
            if (sb.Length >= MaxValueChars) break;
            if (ch is '<' or '>' or '`') continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>What a request asks: badges to set (in order) and keys to clear, or why it is malformed.</summary>
    internal sealed record Change(IReadOnlyList<ProcessBadge> Set, IReadOnlyList<string> Clear, bool ClearAll);

    /// <summary>
    /// Reads <c>badges</c> (<c>[{key, value, action?}]</c>) and <c>clearBadges</c> (<c>[key…]</c> or
    /// <c>true</c> for all) from a request. Null change and null error when the request names neither.
    /// </summary>
    internal static (Change? Change, string? Error) Read(JsonElement? badges, JsonElement? clearBadges)
    {
        if (badges is null && clearBadges is null) return (null, null);
        var set = new List<ProcessBadge>();
        var clear = new List<string>();
        var clearAll = false;
        if (badges is { } b)
        {
            if (b.ValueKind != JsonValueKind.Array) return (null, "'badges' must be an array of {key, value, action?}");
            foreach (var e in b.EnumerateArray())
            {
                if (set.Count >= MaxEntriesPerRequest) return (null, $"At most {MaxEntriesPerRequest} badges in one request");
                if (e.ValueKind != JsonValueKind.Object) return (null, "Each badge must be an object {key, value, action?}");
                var key = Str(e, "key");
                if (!IsName(key, MaxKeyChars))
                    return (null, $"A badge key must be a letter followed by letters, digits, '_', '.' or '-', at most {MaxKeyChars} characters");
                var value = CleanValue(Str(e, "value"));
                if (value.Length == 0) return (null, $"Badge '{key}' has no value to show (use clearBadges to remove it)");
                var action = Str(e, "action");
                if (action is { Length: 0 }) action = null;
                if (action is not null && !IsName(action, MaxActionChars))
                    return (null, $"A badge action must be a letter followed by letters, digits, '_', '.' or '-', at most {MaxActionChars} characters");
                set.RemoveAll(x => x.Key == key);
                set.Add(new ProcessBadge(key!, value, action));
            }
        }
        if (clearBadges is { } c)
        {
            if (c.ValueKind == JsonValueKind.True) clearAll = true;
            else if (c.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in c.EnumerateArray())
                {
                    if (clear.Count >= MaxEntriesPerRequest) return (null, $"At most {MaxEntriesPerRequest} keys to clear in one request");
                    var key = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (!IsName(key, MaxKeyChars)) return (null, "'clearBadges' names a key that is not a badge key");
                    clear.Add(key!);
                }
            }
            else if (c.ValueKind != JsonValueKind.False && c.ValueKind != JsonValueKind.Null)
                return (null, "'clearBadges' must be an array of keys, or true for all");
        }
        return (new Change(set, clear, clearAll), null);
    }

    /// <summary>
    /// <paramref name="current"/> with <paramref name="change"/> applied: clears first, then each set
    /// replaces its key in place or is appended. Null result and an error when it would hold more than
    /// <see cref="MaxBadges"/> (nothing is applied). Returns <paramref name="current"/> itself when nothing
    /// changed, so an unchanged surface still compares equal by reference.
    /// </summary>
    internal static (ImmutableList<ProcessBadge> Next, string? Error) Apply(ImmutableList<ProcessBadge> current, Change change)
    {
        var next = change.ClearAll ? ImmutableList<ProcessBadge>.Empty : current.RemoveAll(x => change.Clear.Contains(x.Key));
        foreach (var badge in change.Set)
        {
            var at = next.FindIndex(x => x.Key == badge.Key);
            next = at >= 0 ? next.SetItem(at, badge) : next.Add(badge);
        }
        if (next.Count > MaxBadges)
            return (current, $"A terminal shows at most {MaxBadges} badges: clear one first (clearBadges)");
        return (next.SequenceEqual(current) ? current : next, null);
    }

    /// <summary>The badges on the wire (<c>process.activity</c>, <c>process.listActivity</c>); null when none.</summary>
    internal static object[]? Wire(IReadOnlyList<ProcessBadge>? badges) =>
        badges is { Count: > 0 } list ? list.Select(b => (object)new { key = b.Key, value = b.Value, action = b.Action }).ToArray() : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
