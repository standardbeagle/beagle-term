using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A stretch of a chat's record, oldest line first. <paramref name="Before"/>: where the page in front of it ends, for
/// <see cref="ChatRecord.ReadPageAsync"/>; null when this one begins with the chat.
/// </summary>
internal sealed record ChatPage(IReadOnlyList<string> Lines, string? Before)
{
    /// <summary>How much a window is given at once. A page begins with what the user said, so it is this much or a little more.</summary>
    internal const int Chars = 256 * 1024;

    /// <summary>
    /// What is in front of a page goes with it when it is no more than this: what the CLI says before the first prompt would be a page
    /// with nothing to show.
    /// </summary>
    internal const int Rest = 16 * 1024;

    /// <summary>A turn longer than this is cut, at a line.</summary>
    internal const int MaxChars = 4 * 1024 * 1024;

    private static ReadOnlySpan<byte> PromptStart => "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\""u8;

    /// <summary><see cref="PromptStart"/> as a stored chunk has it: whole groups of three bytes only.</summary>
    private static readonly string StoredPromptStart = Convert.ToBase64String(PromptStart[..(PromptStart.Length / 3 * 3)]);

    /// <summary>Whether a chunk of <c>/claude</c>'s stream begins with what the user said (<see cref="ClaudeTerminalToChat.PromptLine"/>).</summary>
    internal static bool StartsTurn(ReadOnlySpan<byte> chunk) => chunk.StartsWith(PromptStart);

    /// <summary>The same of a stored line, in either chat's record.</summary>
    internal static bool StartsTurn(string stored) =>
        stored.StartsWith(StoredPromptStart, StringComparison.Ordinal)
        || stored.StartsWith('{') && stored.AsSpan(0, Math.Min(stored.Length, 400)).IndexOf("\"kind\":\"user_message_chunk\"", StringComparison.Ordinal) >= 0;

    /// <summary>How many lines a cursor names (<see cref="CursorOf(IEnumerable{string})"/>).</summary>
    private const int NamedLines = 8;

    /// <summary>
    /// Names where <paramref name="lines"/> begin in the record, so that what is in front can be asked for: by the place when that is
    /// known, else by what the first few of them say. One could be a line the disk refused, which the record does not have.
    /// </summary>
    internal static string CursorOf(IEnumerable<string> lines)
    {
        var first = lines.Take(NamedLines).ToList();
        return ChatStamp.PlaceOf(first[0]) is { } place ? CursorOf(place) : "h" + string.Concat(first.Select(Digest));
    }

    internal static string CursorOf(long place) => "p" + place.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a cursor back: a place, or what ranks a line by which of the named ones it is (0 the first, -1 none). False for anything
    /// else. A window that lets go of the older part of a chat names the entries it kept, the first few: <c>e</c> and their ids.
    /// </summary>
    internal static bool TryRead(string cursor, out long? place, out Func<string, int>? rankOf)
    {
        place = null;
        rankOf = null;
        if (cursor.Length is 0 or > MaxCursorChars) return false;
        if (cursor[0] == 'e')
        {
            var ids = cursor[1..].Split(',');
            if (ids[0].StartsWith('p')) return TryRead(ids[0], out place, out rankOf);
            if (!ids.All(id => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) return false;
            rankOf = line => Array.FindIndex(ids, id => ChatStamp.Names(line, id));
            return true;
        }
        if (cursor.Length > 1 && cursor[0] == 'p'
            && long.TryParse(cursor.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var at))
        {
            place = at;
            return true;
        }
        if (cursor[0] != 'h' || cursor.Length == 1 || (cursor.Length - 1) % DigestChars != 0) return false;
        var named = cursor[1..].Chunk(DigestChars).Select(c => new string(c)).ToArray();
        rankOf = line => Array.IndexOf(named, Digest(line));
        return true;
    }

    private const int DigestChars = 16;

    /// <summary>No cursor is longer.</summary>
    internal const int MaxCursorChars = 160;

    private static string Digest(string line) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line)).AsSpan(0, DigestChars / 2));
}
