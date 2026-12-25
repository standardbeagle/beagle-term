using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.StateSummary;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// The command a shell was given last, read off the lines its terminal showed. It is a reading of the screen, so it is only ever
/// shown to the user: nothing types it, and nothing offers to run it. A prompt nobody can tell from other text gives none.
/// </summary>
internal static partial class LastCommand
{
    internal const int MaxChars = 400;

    /// <summary>
    /// Prompts nobody prints as other text, at the start of a line with whatever follows: <c>user@host:~/dir$</c>,
    /// <c>[user@host dir]$</c>, <c>bash-5.2$</c>, PowerShell's and cmd's. A line that only starts with a sign is not one: it may be a comment.
    /// </summary>
    [GeneratedRegex(@"^(?:\([^)]{1,80}\) )?(?:PS (?:[A-Za-z]:|[~/\\])[^>]{0,300}>|[A-Za-z]:\\[^>]{0,300}>|[\w.-]{1,64}@[\w.-]{1,255}:[~/][^$#>]{0,300}[$#]|" +
        @"\[[\w.-]{1,64}@[\w.-]{1,255} [^\]$#>]{1,300}\][$#]|(?:ba|z|k|da)?sh-\d[\d.]{0,10}[$#])(?<typed>.*)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Prompt();

    [GeneratedRegex("\u001b\\[[0-9;:]*m", RegexOptions.CultureInvariant)]
    private static partial Regex Colour();

    /// <param name="rows">What <see cref="PastText.Clean"/> kept.</param>
    /// <param name="running">A program runs in front of the shell. Otherwise text behind the last prompt was typed and never entered.</param>
    /// <returns>Whether a command was found, and that command; null when it is not to be repeated, since it holds a credential.</returns>
    internal static (bool Found, string? Command) In(string rows, bool running)
    {
        var lines = Colour().Replace(rows, "").Split('\n');
        var last = lines.Length - 1;
        while (last >= 0 && string.IsNullOrWhiteSpace(lines[last])) last--;
        if (last < 0) return (false, null);
        var own = running ? null : OwnPrompt(lines[last].Trim());
        for (var i = last; i >= 0; i--)
        {
            if (Typed(lines[i].Trim(), own) is not { Length: > 0 } typed || i == last && !running) continue;
            if (ScreenRedactor.HoldsCredential(typed)) return (true, null);
            return (true, typed.Length > MaxChars ? typed[..(char.IsHighSurrogate(typed[MaxChars - 1]) ? MaxChars - 1 : MaxChars)] + "…" : typed);
        }
        return (false, null);
    }

    private static string? Typed(string line, string? own)
    {
        if (own is not null && line.StartsWith(own, StringComparison.Ordinal)) return line[own.Length..].Trim();
        try { return Prompt().Match(line) is { Success: true } m ? m.Groups["typed"].Value.Trim() : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>The prompt the shell stands at now, when it is one of the user's own making: the same text further up was one too.</summary>
    private static string? OwnPrompt(string line) =>
        ShellPromptProbe.EndsLikeAPrompt(line) && (line.Length > 1 || line[0] > '\u007f') ? line : null;
}
