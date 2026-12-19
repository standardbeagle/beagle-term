using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.StatusItems;

/// <summary>
/// The text rules of a status-bar item (docs/features/status-items.md), in one place: what a key may be, how a pushed
/// text or a command's output becomes one short line, and the bounds on everything a client sends.
/// </summary>
internal static partial class StatusItemText
{
    /// <summary>The longest text an item shows; longer is cut with an ellipsis. The bar truncates further to fit.</summary>
    public const int MaxTextChars = 80;
    public const int MaxTitleChars = 500;
    public const int MaxKeyChars = 64;
    public const int MaxClickChars = 1000;
    public const int MaxLabelChars = 40;
    public const int MaxCommandChars = 1000;

    /// <summary>The tones an item may take: how the bar colours it.</summary>
    public static readonly IReadOnlySet<string> Tones = new HashSet<string>(StringComparer.Ordinal) { "ok", "warn", "bad", "info" };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$")]
    private static partial Regex KeyPattern();

    /// <summary>Whether <paramref name="key"/> names an item: letters, digits and <c>. _ : -</c>, at most 64, not starting with punctuation.</summary>
    public static bool IsValidKey(string? key) => key is { Length: > 0 and <= MaxKeyChars } && KeyPattern().IsMatch(key);

    // CSI (ESC [ … final), OSC (ESC ] … BEL|ST), other two-byte escapes, and 8-bit CSI.
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)?|\x1b[P^_X][^\x1b]*(?:\x1b\\)?|\x1b[@-Z\\-_]|\x9b[0-?]*[ -/]*[@-~]")]
    private static partial Regex Escapes();

    /// <summary>Removes terminal escape sequences (colours, cursor moves, titles) from <paramref name="text"/>.</summary>
    public static string StripAnsi(string text) => text.IndexOf('\x1b') < 0 && text.IndexOf('\x9b') < 0 ? text : Escapes().Replace(text, "");

    /// <summary>
    /// One short line from what a client sent: escapes stripped, the first non-empty line only, control characters
    /// dropped, whitespace collapsed, cut to <see cref="MaxTextChars"/> with an ellipsis. Empty when nothing is left.
    /// </summary>
    public static string OneLine(string? text, int max = MaxTextChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        foreach (var line in StripAnsi(text).Split('\n'))
        {
            var clean = Clean(line);
            if (clean.Length > 0) return Cut(clean, max);
        }
        return "";
    }

    /// <summary>The last non-empty line of a command's output, as an item's text (<see cref="OneLine"/>'s rules).</summary>
    public static string LastLine(string? output, int max = MaxTextChars)
    {
        if (string.IsNullOrEmpty(output)) return "";
        var lines = StripAnsi(output).Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            // A progress bar redraws with \r: what is left on the line is what was drawn last.
            var line = lines[i];
            var cr = line.TrimEnd('\r').LastIndexOf('\r');
            if (cr >= 0) line = line[(cr + 1)..];
            var clean = Clean(line);
            if (clean.Length > 0) return Cut(clean, max);
        }
        return "";
    }

    /// <summary>The last <paramref name="lines"/> non-empty lines of <paramref name="output"/>, for a tooltip; bounded.</summary>
    public static string Tail(string? output, int lines = 5, int max = MaxTitleChars)
    {
        if (string.IsNullOrEmpty(output)) return "";
        var kept = StripAnsi(output).Split('\n').Select(Clean).Where(l => l.Length > 0).TakeLast(lines);
        return Cut(string.Join("\n", kept), max);
    }

    /// <summary>A tooltip: escapes and control characters dropped (newlines kept), bounded.</summary>
    public static string Title(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var lines = StripAnsi(text).Replace("\r\n", "\n").Split('\n').Select(Clean);
        return Cut(string.Join("\n", lines).Trim('\n'), MaxTitleChars);
    }

    private static string Clean(string line)
    {
        var sb = new StringBuilder(line.Length);
        var space = false;
        foreach (var ch in line)
        {
            if (char.IsControl(ch) || ch is '\u2028' or '\u2029' or '\uFEFF')
            {
                if (ch == '\t') { space = sb.Length > 0; }
                continue;
            }
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var end = max - 1;
        // Never split a surrogate pair.
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }
}
