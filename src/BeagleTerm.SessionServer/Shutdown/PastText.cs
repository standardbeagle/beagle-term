using System.Text;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Lines a terminal showed once, made safe to show again: printable text, line ends and colours, and nothing else a terminal
/// could act on (no query it would answer into the new shell, no title, clipboard, link, cursor move or mode). Applied when the
/// lines are saved and again when they are shown, since what is on disk is not trusted either.
/// </summary>
internal static class PastText
{
    /// <summary>As many as the server's own screen keeps.</summary>
    internal const int MaxLines = 500;
    /// <summary>In UTF-8. Half of a terminal's output buffer, which the lines go through on their way to the window.</summary>
    internal const int MaxBytes = 128 * 1024;
    private const int MaxColourChars = 64;

    /// <summary>The last <see cref="MaxLines"/> lines within <see cref="MaxBytes"/>: whole lines, unless the last one alone is longer.</summary>
    /// <param name="redact">What must not be kept, taken out before anything is cut: half a value would not be recognised.</param>
    internal static string Clean(string text, Func<string, string>? redact = null)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n') { sb.Append("\r\n"); continue; }
            if (c != '\u001b')
            {
                // C0, DEL and C1: a C1 character alone can start a sequence.
                if (!char.IsControl(c)) sb.Append(c);
                continue;
            }
            var start = i;
            i = EndOfSequence(text, i);
            if (i < text.Length && text[start + 1] == '[' && text[i] == 'm' && i - start <= MaxColourChars
                && text.AsSpan(start + 2, i - start - 2).IndexOfAnyExcept("0123456789;:") < 0)
                sb.Append(text, start, i - start + 1);
        }
        return Last(redact is null ? sb.ToString() : redact(sb.ToString()));
    }

    /// <summary>The index of the last character of the escape sequence at <paramref name="at"/>; past the end when it is cut off.</summary>
    private static int EndOfSequence(string text, int at)
    {
        var i = at + 1;
        if (i >= text.Length) return i;
        switch (text[i])
        {
            case '[':
                for (i++; i < text.Length; i++)
                {
                    if (text[i] is >= '@' and <= '~') return i;
                    // Not part of a sequence: what follows is text again.
                    if (text[i] is < ' ' or > '~') return i - 1;
                }
                return i;
            case ']' or 'P' or 'X' or '^' or '_':
                for (i++; i < text.Length; i++)
                {
                    if (text[i] is '\a' or '\u009c') return i;
                    if (text[i] == '\u001b') return i + 1 < text.Length && text[i + 1] == '\\' ? i + 1 : i - 1;
                }
                return i;
            default:
                while (i < text.Length && text[i] is >= ' ' and <= '/') i++;
                return i;
        }
    }

    private static string Last(string text)
    {
        var from = text.Length;
        for (int lines = 0, bytes = 0; from > 0 && lines < MaxLines; lines++)
        {
            var end = text.LastIndexOf('\n', Math.Max(0, from - 2)) + 1;
            if (from == 1) end = 0;
            bytes += Encoding.UTF8.GetByteCount(text.AsSpan(end, from - end));
            if (bytes > MaxBytes)
            {
                // Nothing below it but blank lines: its end, rather than nothing at all.
                if (!HasText(text.AsSpan(from))) from = EndOfLine(text, end);
                break;
            }
            from = end;
        }
        return text[from..];
    }

    /// <summary>As much as is kept: lines above it were probably left out.</summary>
    internal static bool IsFull(string cleaned) => cleaned.AsSpan().Count('\n') >= MaxLines - 2 || Encoding.UTF8.GetByteCount(cleaned) >= MaxBytes - 4096;

    private static bool HasText(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\u001b') { while (i < text.Length && text[i] != 'm') i++; }
            else if (!char.IsWhiteSpace(text[i])) return true;
        }
        return false;
    }

    /// <summary>Where the last <see cref="MaxBytes"/> begin, in the line at <paramref name="line"/>: never inside a character or a colour.</summary>
    private static int EndOfLine(string text, int line)
    {
        var from = text.Length;
        for (var bytes = 0; from > line; from--)
        {
            // Half of a pair counts for 3, so a little less is kept than could be.
            bytes += text[from - 1] switch { < '\u0080' => 1, < '\u0800' => 2, _ => 3 };
            if (bytes > MaxBytes) break;
        }
        if (from < text.Length && char.IsLowSurrogate(text[from])) from++;
        var colour = text.LastIndexOf('\u001b', from - 1, Math.Min(from - line, MaxColourChars));
        return colour >= 0 && text.IndexOf('m', colour) is var end && end >= from ? end + 1 : from;
    }

    /// <summary>
    /// The lines as the new terminal is given them: <paramref name="said"/> below them, then all of it moved up into the
    /// scrollback, so the shell starts on an empty screen and clearing that (ConPTY's first paint does) takes nothing away.
    /// </summary>
    /// <param name="intoScrollback">False where nothing clears the screen first: the prompt then comes right below them.</param>
    internal static byte[] AsSeed(string past, string said, int rows, bool intoScrollback = true)
    {
        var lines = Clean(past);
        if (!intoScrollback) return Encoding.UTF8.GetBytes($"{lines}\u001b[0m{(lines.EndsWith('\n') ? "" : "\r\n")}\u001b[2m{Clean(said)}\u001b[0m\r\n");
        // As many line ends as the screen is high scroll out exactly the lines above the cursor, wherever it is.
        return Encoding.UTF8.GetBytes($"{lines}\u001b[0m{(lines.EndsWith('\n') ? "" : "\r\n")}\u001b[2m{Clean(said)}\u001b[0m"
            + new StringBuilder().Insert(0, "\r\n", Math.Max(1, rows)) + "\u001b[H");
    }
}
