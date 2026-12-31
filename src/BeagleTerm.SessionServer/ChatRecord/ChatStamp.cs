using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the daemon puts on a chat's entries as it records them: an id that stays, and when it was. The same stamp goes to the
/// window and to the record, so a reload, a second window and a restart show the same entries with the same times.
/// An <c>/acp</c> notification carries it (<see cref="Into"/>); in <c>/claude</c>'s stream it is a line of its own in front of
/// what was read then (<see cref="Line"/>), because the CLI's lines are passed on as they are.
/// </summary>
/// <param name="At">Null for what was said at a time nobody kept.</param>
internal readonly record struct ChatStamp(string Id, DateTimeOffset? At)
{
    internal const string LineType = "beagleterm_stamp";
    private const string LineStart = "{\"type\":\"" + LineType + "\"";
    private const string Params = "\"params\":{";
    private const string Entry = "\"entry\":{\"id\":";

    /// <summary>The start of <see cref="LineStart"/> as a stored chunk has it: whole groups of three bytes only.</summary>
    private static readonly string StoredLineStart =
        Convert.ToBase64String(Encoding.ASCII.GetBytes(LineStart), 0, LineStart.Length / 3 * 3);

    internal static ChatStamp New(TimeProvider clock) => new(Guid.NewGuid().ToString("N"), clock.GetUtcNow());

    /// <summary>The stamp of a line from before there were stamps: its id is its place in the record, which never changes.</summary>
    internal static ChatStamp OfPlace(long place) => new(ChatPage.CursorOf(place), null);

    private string Fields => $"\"id\":{JsonSerializer.Serialize(Id)}" + (At is { } at ? $",\"at\":\"{at.UtcDateTime:O}\"" : "");

    /// <summary>The line in <c>/claude</c>'s stream, with its newline.</summary>
    internal byte[] Line() => Encoding.UTF8.GetBytes($"{LineStart},{Fields}}}\n");

    /// <summary>The notification with this stamp as <c>params.entry</c>. One without params is returned as it is.</summary>
    internal string Into(string notification)
    {
        var at = notification.IndexOf(Params, StringComparison.Ordinal);
        if (at < 0) return notification;
        at += Params.Length;
        var empty = notification.AsSpan(at).TrimStart() is ['}', ..];
        return string.Concat(notification.AsSpan(0, at), $"\"entry\":{{{Fields}}}{(empty ? "" : ",")}", notification.AsSpan(at));
    }

    /// <summary>The place an <see cref="OfPlace"/> stamp in a notification names, or null.</summary>
    internal static long? PlaceOf(string stored)
    {
        const string mark = Params + Entry + "\"p";
        if (!stored.StartsWith('{')) return null;
        var at = stored.AsSpan(0, Math.Min(stored.Length, 256)).IndexOf(mark, StringComparison.Ordinal);
        if (at < 0) return null;
        var digits = stored.AsSpan(at + mark.Length);
        var end = digits.IndexOf('"');
        return end > 0 && long.TryParse(digits[..end], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var place) ? place : null;
    }

    /// <summary>Whether a stored line begins the entry <paramref name="id"/>: by its stamp, or, for what the user said to Claude, by the line's own id.</summary>
    internal static bool Names(string stored, string id)
    {
        if (stored.StartsWith('{')) return stored.AsSpan(0, Math.Min(stored.Length, 256)).IndexOf($"{Params}{Entry}\"{id}\"", StringComparison.Ordinal) >= 0;
        var prompt = ChatPage.StartsTurn(stored);
        if (!prompt && !stored.StartsWith(StoredLineStart, StringComparison.Ordinal)) return false;
        try
        {
            var text = Convert.FromBase64String(stored).AsSpan();
            if (text.IndexOf((byte)'\n') is >= 0 and var end) text = text[..end];
            return text.IndexOf(Encoding.ASCII.GetBytes($"\"{(prompt ? "uuid" : "id")}\":\"{id}\"")) >= 0;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Whether a chunk of <c>/claude</c>'s stream is a stamp (<see cref="Line"/>).</summary>
    internal static bool IsStamp(ReadOnlySpan<byte> chunk) => chunk.StartsWith("{\"type\":\"beagleterm_stamp\""u8);

    /// <summary>Whether a stored line begins an entry the daemon stamped, in either chat's record.</summary>
    internal static bool BeginsEntry(string stored) =>
        stored.StartsWith(StoredLineStart, StringComparison.Ordinal)
        || stored.StartsWith('{') && stored.AsSpan(0, Math.Min(stored.Length, 256)).IndexOf(Params + Entry, StringComparison.Ordinal) >= 0;
}
