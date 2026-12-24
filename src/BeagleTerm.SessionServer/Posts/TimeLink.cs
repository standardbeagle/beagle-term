using System.Globalization;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// An instant inside a notice or a surface: <c>[2026-12-23 19:55 UTC](time:2026-12-23T19:55:00Z)</c>. The window writes it in its own
/// zone and clock (<c>momentLink</c> in <c>markdown.ts</c>), so two windows each read their own time; one from before that shows the words.
/// </summary>
internal static class TimeLink
{
    public static string To(DateTime at)
    {
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;
        return string.Create(CultureInfo.InvariantCulture, $"[{utc:yyyy-MM-dd HH:mm} UTC](time:{utc:yyyy-MM-dd'T'HH:mm:ss'Z'})");
    }
}
