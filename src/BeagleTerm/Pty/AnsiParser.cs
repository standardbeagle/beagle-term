using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Pty;

/// <summary>
/// Parses and strips ANSI escape sequences from terminal output.
/// Used to extract plain text for rich mode rendering.
/// </summary>
public static partial class AnsiParser
{
    // CSI (Control Sequence Introducer) sequences: ESC [ ... final_byte
    // Matches: ESC [ (parameters) (intermediate bytes) final_byte
    // Parameters are digits and semicolons, intermediate bytes are 0x20-0x2F, final byte is 0x40-0x7E
    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled)]
    private static partial Regex CsiPattern();

    // OSC (Operating System Command) sequences: ESC ] ... BEL or ESC \
    // Used for setting window titles, colors, etc.
    [GeneratedRegex(@"\x1b\].*?(?:\x07|\x1b\\)", RegexOptions.Compiled | RegexOptions.Singleline)]
    private static partial Regex OscPattern();

    // DCS (Device Control String) sequences: ESC P ... ST
    [GeneratedRegex(@"\x1bP.*?\x1b\\", RegexOptions.Compiled | RegexOptions.Singleline)]
    private static partial Regex DcsPattern();

    // Simple escape sequences: ESC followed by single character (not [ or ])
    [GeneratedRegex(@"\x1b[^\[\]P]", RegexOptions.Compiled)]
    private static partial Regex SimpleEscPattern();

    // C0 control characters (except common ones like \n, \r, \t)
    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1A\x1C-\x1F]", RegexOptions.Compiled)]
    private static partial Regex ControlCharsPattern();

    /// <summary>
    /// Strips all ANSI escape sequences from input, returning plain text
    /// </summary>
    public static string StripSequences(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = CsiPattern().Replace(input, "");
        result = OscPattern().Replace(result, "");
        result = DcsPattern().Replace(result, "");
        result = SimpleEscPattern().Replace(result, "");
        result = ControlCharsPattern().Replace(result, "");

        return result;
    }

    /// <summary>
    /// Tokenizes input into ANSI tokens for more sophisticated processing
    /// </summary>
    public static IEnumerable<AnsiToken> Tokenize(string input)
    {
        if (string.IsNullOrEmpty(input))
            yield break;

        var position = 0;
        var textStart = 0;

        while (position < input.Length)
        {
            if (input[position] == '\x1b' && position + 1 < input.Length)
            {
                // Emit any accumulated text
                if (position > textStart)
                {
                    yield return new AnsiToken(AnsiTokenType.Text, input[textStart..position]);
                }

                var nextChar = input[position + 1];

                if (nextChar == '[')
                {
                    // CSI sequence
                    var endPos = FindCsiEnd(input, position + 2);
                    if (endPos > position)
                    {
                        var sequence = input[position..endPos];
                        var tokenType = ClassifyCsiSequence(sequence);
                        yield return new AnsiToken(tokenType, sequence);
                        position = endPos;
                        textStart = position;
                        continue;
                    }
                }
                else if (nextChar == ']')
                {
                    // OSC sequence
                    var endPos = FindOscEnd(input, position + 2);
                    if (endPos > position)
                    {
                        yield return new AnsiToken(AnsiTokenType.Osc, input[position..endPos]);
                        position = endPos;
                        textStart = position;
                        continue;
                    }
                }
                else if (nextChar == 'P')
                {
                    // DCS sequence
                    var endPos = FindDcsEnd(input, position + 2);
                    if (endPos > position)
                    {
                        yield return new AnsiToken(AnsiTokenType.Dcs, input[position..endPos]);
                        position = endPos;
                        textStart = position;
                        continue;
                    }
                }
                else
                {
                    // Simple escape sequence
                    yield return new AnsiToken(AnsiTokenType.SimpleEscape, input.Substring(position, 2));
                    position += 2;
                    textStart = position;
                    continue;
                }
            }

            position++;
        }

        // Emit any remaining text
        if (position > textStart)
        {
            yield return new AnsiToken(AnsiTokenType.Text, input[textStart..position]);
        }
    }

    private static int FindCsiEnd(string input, int start)
    {
        var pos = start;
        // Skip parameters (digits and semicolons)
        while (pos < input.Length && (char.IsDigit(input[pos]) || input[pos] == ';' || input[pos] == '?' || input[pos] == '>' || input[pos] == '!'))
        {
            pos++;
        }
        // Skip intermediate bytes (0x20-0x2F)
        while (pos < input.Length && input[pos] >= 0x20 && input[pos] <= 0x2F)
        {
            pos++;
        }
        // Final byte (0x40-0x7E)
        if (pos < input.Length && input[pos] >= 0x40 && input[pos] <= 0x7E)
        {
            return pos + 1;
        }
        return start - 2; // Not a valid CSI sequence
    }

    private static int FindOscEnd(string input, int start)
    {
        var pos = start;
        while (pos < input.Length)
        {
            if (input[pos] == '\x07') // BEL
            {
                return pos + 1;
            }
            if (input[pos] == '\x1b' && pos + 1 < input.Length && input[pos + 1] == '\\') // ST
            {
                return pos + 2;
            }
            pos++;
        }
        return start - 2; // Not a valid OSC sequence
    }

    private static int FindDcsEnd(string input, int start)
    {
        var pos = start;
        while (pos < input.Length)
        {
            if (input[pos] == '\x1b' && pos + 1 < input.Length && input[pos + 1] == '\\') // ST
            {
                return pos + 2;
            }
            pos++;
        }
        return start - 2; // Not a valid DCS sequence
    }

    private static AnsiTokenType ClassifyCsiSequence(string sequence)
    {
        if (sequence.Length < 3) return AnsiTokenType.Csi;

        var finalChar = sequence[^1];
        var hasQuestionMark = sequence.Contains('?');

        return (finalChar, hasQuestionMark) switch
        {
            ('h', true) when sequence.Contains("1049") => AnsiTokenType.AlternateScreenOn,
            ('l', true) when sequence.Contains("1049") => AnsiTokenType.AlternateScreenOff,
            ('h', true) when sequence.Contains("1003") || sequence.Contains("1006") => AnsiTokenType.MouseTrackingOn,
            ('l', true) when sequence.Contains("1003") || sequence.Contains("1006") => AnsiTokenType.MouseTrackingOff,
            ('h', true) when sequence.Contains("2004") => AnsiTokenType.BracketedPasteOn,
            ('l', true) when sequence.Contains("2004") => AnsiTokenType.BracketedPasteOff,
            ('h', true) when sequence.Contains("1") => AnsiTokenType.ApplicationCursorKeys,
            ('n', _) when sequence.Contains("6") => AnsiTokenType.CursorPositionRequest,
            ('H', _) or ('f', _) => AnsiTokenType.CursorPosition,
            ('A', _) or ('B', _) or ('C', _) or ('D', _) => AnsiTokenType.CursorMove,
            ('J', _) or ('K', _) => AnsiTokenType.Erase,
            ('m', _) => AnsiTokenType.Sgr, // Select Graphic Rendition (colors, styles)
            _ => AnsiTokenType.Csi
        };
    }
}

/// <summary>
/// Types of ANSI tokens
/// </summary>
public enum AnsiTokenType
{
    Text,
    Csi,                    // Generic CSI sequence
    Sgr,                    // Select Graphic Rendition (colors/styles)
    CursorPosition,         // Move cursor to specific position
    CursorMove,             // Relative cursor movement
    CursorPositionRequest,  // Request cursor position (app probing)
    Erase,                  // Erase in display/line
    AlternateScreenOn,      // Switch to alternate screen buffer
    AlternateScreenOff,     // Switch back to main screen buffer
    MouseTrackingOn,        // Enable mouse tracking
    MouseTrackingOff,       // Disable mouse tracking
    BracketedPasteOn,       // Enable bracketed paste mode
    BracketedPasteOff,      // Disable bracketed paste mode
    ApplicationCursorKeys,  // Application cursor key mode
    Osc,                    // Operating System Command
    Dcs,                    // Device Control String
    SimpleEscape            // Simple two-byte escape sequence
}

/// <summary>
/// Represents a parsed ANSI token
/// </summary>
public readonly struct AnsiToken
{
    public AnsiTokenType Type { get; }
    public string Content { get; }

    public AnsiToken(AnsiTokenType type, string content)
    {
        Type = type;
        Content = content;
    }

    /// <summary>
    /// Returns true if this token indicates a TUI mode feature
    /// </summary>
    public bool IsTuiIndicator => Type is
        AnsiTokenType.AlternateScreenOn or
        AnsiTokenType.MouseTrackingOn or
        AnsiTokenType.CursorPositionRequest or
        AnsiTokenType.ApplicationCursorKeys;

    /// <summary>
    /// Returns true if this token indicates return to normal mode
    /// </summary>
    public bool IsNormalModeIndicator => Type is
        AnsiTokenType.AlternateScreenOff or
        AnsiTokenType.MouseTrackingOff;

    /// <summary>
    /// Extracts row and column from cursor position sequences
    /// </summary>
    public (int row, int col)? GetCursorPosition()
    {
        if (Type != AnsiTokenType.CursorPosition)
            return null;

        // Format: ESC [ row ; col H (or f)
        var match = Regex.Match(Content, @"\x1b\[(\d+);(\d+)[Hf]");
        if (match.Success &&
            int.TryParse(match.Groups[1].Value, out var row) &&
            int.TryParse(match.Groups[2].Value, out var col))
        {
            return (row, col);
        }

        return null;
    }
}
