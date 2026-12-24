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

    /// <summary>The last <see cref="MaxLines"/> lines within <see cref="MaxBytes"/>, whole lines only.</summary>
    internal static string Clean(string text)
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
        return Last(sb.ToString());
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
            if (bytes > MaxBytes) break;
            from = end;
        }
        return text[from..];
    }

    /// <summary>
    /// The lines as the new terminal is given them: <paramref name="said"/> below them, then all of it moved up into the
    /// scrollback, so the shell starts on an empty screen and clearing that (ConPTY's first paint does) takes nothing away.
    /// </summary>
    internal static byte[] AsSeed(string past, string said, int rows)
    {
        var lines = Clean(past);
        // As many line ends as the screen is high scroll out exactly the lines above the cursor, wherever it is.
        return Encoding.UTF8.GetBytes($"{lines}\u001b[0m{(lines.EndsWith('\n') ? "" : "\r\n")}\u001b[2m{Clean(said)}\u001b[0m"
            + new StringBuilder().Insert(0, "\r\n", Math.Max(1, rows)) + "\u001b[H");
    }
}
