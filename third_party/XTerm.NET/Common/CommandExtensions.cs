namespace XTerm.Common;

/// <summary>
/// Extension methods for parsing CSI command identifiers.
/// </summary>
public static class CsiCommandExtensions
{
    private static readonly Dictionary<string, CsiCommand> _commandMap = new()
    {
        { "@", CsiCommand.InsertChars },
        { "A", CsiCommand.CursorUp },
        { "B", CsiCommand.CursorDown },
        { "C", CsiCommand.CursorForward },
        { "D", CsiCommand.CursorBackward },
        { "E", CsiCommand.CursorNextLine },
        { "F", CsiCommand.CursorPreviousLine },
        { "G", CsiCommand.CursorCharAbsolute },
        { "H", CsiCommand.CursorPosition },
        { "I", CsiCommand.CursorForwardTab },
        { "J", CsiCommand.EraseInDisplay },
        { "K", CsiCommand.EraseInLine },
        { "L", CsiCommand.InsertLines },
        { "M", CsiCommand.DeleteLines },
        { "P", CsiCommand.DeleteChars },
        { "S", CsiCommand.ScrollUp },
        { "T", CsiCommand.ScrollDown },
        { "X", CsiCommand.EraseChars },
        { "Z", CsiCommand.CursorBackwardTab },
        { "c", CsiCommand.DeviceAttributes },
        { "d", CsiCommand.LinePositionAbsolute },
        { "f", CsiCommand.CursorPosition }, // HVP - same as CUP
        { "g", CsiCommand.TabClear },
        { "h", CsiCommand.SetMode },
        { "l", CsiCommand.ResetMode },
        { "m", CsiCommand.SelectGraphicRendition },
        { "n", CsiCommand.DeviceStatusReport },
        { "r", CsiCommand.SetScrollRegion },
        { "s", CsiCommand.SaveCursorAnsi },
        { "t", CsiCommand.WindowManipulation },
        { "u", CsiCommand.RestoreCursorAnsi },
        { " q", CsiCommand.SelectCursorStyle },
        { "q", CsiCommand.SelectCursorStyle }
    };

    /// <summary>
    /// Converts a CSI identifier string to a CsiCommand enum value.
    /// </summary>
    /// <param name="identifier">The CSI identifier (final character, possibly with prefix)</param>
    /// <returns>The corresponding CsiCommand enum value, or Unknown if not recognized</returns>
    public static CsiCommand ToCsiCommand(this string identifier)
    {
        // Handle DEC private mode sequences (e.g., "?h", "?l", ">c"): skip the prefix characters.
        // Done by index rather than TrimStart('?', '>'), whose params array (and the trimmed
        // substring) was an allocation on every CSI sequence the terminal received.
        var start = 0;
        while (start < identifier.Length && identifier[start] is '?' or '>')
            start++;

        // Nearly every identifier is a single final character once the prefix is skipped.
        if (identifier.Length - start == 1)
        {
            var c = identifier[start];
            return c < _singleCharMap.Length ? _singleCharMap[c] : CsiCommand.Unknown;
        }

        var cleaned = start == 0 ? identifier : identifier.Substring(start);
        return _commandMap.GetValueOrDefault(cleaned, CsiCommand.Unknown);
    }

    /// <summary><see cref="_commandMap"/>'s one-character keys, indexed by the character.</summary>
    private static readonly CsiCommand[] _singleCharMap = CreateSingleCharMap();

    private static CsiCommand[] CreateSingleCharMap()
    {
        var map = new CsiCommand[0x80];
        Array.Fill(map, CsiCommand.Unknown);
        foreach (var (key, command) in _commandMap)
        {
            if (key.Length == 1 && key[0] < map.Length)
                map[key[0]] = command;
        }
        return map;
    }
    
    /// <summary>
    /// Checks if a CSI identifier represents a DEC private mode sequence.
    /// </summary>
    /// <param name="identifier">The CSI identifier</param>
    /// <returns>True if the identifier starts with '?' or '>', indicating a DEC private mode</returns>
    public static bool IsPrivateMode(this string identifier)
    {
        return identifier.StartsWith('?') || identifier.StartsWith('>');
    }
}

/// <summary>
/// Extension methods for working with OSC commands.
/// </summary>
public static class OscCommandExtensions
{
    /// <summary>
    /// Tries to parse an OSC command string to an OscCommand enum value.
    /// </summary>
    /// <param name="commandString">The command string (numeric identifier)</param>
    /// <param name="command">The parsed OscCommand enum value</param>
    /// <returns>True if parsing succeeded, false otherwise</returns>
    public static bool TryParseOscCommand(this string commandString, out OscCommand command)
    {
        if (int.TryParse(commandString, out int commandValue) && 
            Enum.IsDefined(typeof(OscCommand), commandValue))
        {
            command = (OscCommand)commandValue;
            return true;
        }
        
        command = default;
        return false;
    }
}
