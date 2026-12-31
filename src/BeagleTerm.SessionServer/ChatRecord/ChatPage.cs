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

    /// <summary>Names a line of the record, so that what is in front of it can be asked for: by its place when that is known, else by what it says.</summary>
    internal static string CursorOf(string stored) => ChatStamp.PlaceOf(stored) is { } place ? CursorOf(place) : "h" + Digest(stored);

    internal static string CursorOf(long place) => "p" + place.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a cursor back: a place, or the test for the line it names. False for anything else. A window that lets go of the
    /// older part of a chat names the entry it kept (<c>e</c> and the entry's id).
    /// </summary>
    internal static bool TryRead(string cursor, out long? place, out Func<string, bool>? isIt)
    {
        place = null;
        isIt = null;
        if (cursor.StartsWith('e'))
        {
            var id = cursor[1..];
            if (id.StartsWith('p')) return TryRead(id, out place, out isIt);
            if (id.Length is 0 or > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
            isIt = line => ChatStamp.Names(line, id);
            return true;
        }
        if (cursor.Length > 1 && cursor[0] == 'p'
            && long.TryParse(cursor.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var at))
        {
            place = at;
            return true;
        }
        if (cursor.Length != 33 || cursor[0] != 'h') return false;
        isIt = line => string.Equals(Digest(line), cursor[1..], StringComparison.Ordinal);
        return true;
    }

    private static string Digest(string line) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line)).AsSpan(0, 16));
}
