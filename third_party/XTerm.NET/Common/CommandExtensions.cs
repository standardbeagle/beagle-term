namespace XTerm.Common;

/// <summary>
/// Extension methods for parsing CSI command identifiers.
/// </summary>
public static class CsiCommandExtensions
{
    /// <summary>
    /// Every CSI sequence this emulator acts on, keyed by its EXACT identifier: private marker
    /// (<c>? &gt; &lt; =</c>), intermediates and final character, as the parser builds it.
    /// </summary>
    /// <remarks>
    /// The prefix used to be stripped before the lookup, so a marker that changes a sequence's
    /// meaning was thrown away with it: <c>CSI &gt; 4;2 m</c> (xterm modifyOtherKeys) was applied
    /// as SGR underline + dim, the kitty keyboard sequences <c>CSI &gt; 1 u</c>, <c>CSI &lt; u</c>,
    /// <c>CSI = 1;1 u</c> and <c>CSI ? u</c> all ran as restore-cursor, <c>CSI &gt; q</c>
    /// (XTVERSION) as a cursor-style change, and <c>CSI ? r</c> / <c>CSI ? s</c> (restore / save DEC
    /// private modes) as a scroll-region reset and a cursor save. A sequence not listed here
    /// exactly, prefix included, is ignored.
    /// </remarks>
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
        { "?J", CsiCommand.EraseInDisplay }, // DECSED: no protected cells here, so a plain erase
        { "K", CsiCommand.EraseInLine },
        { "?K", CsiCommand.EraseInLine },    // DECSEL
        { "L", CsiCommand.InsertLines },
        { "M", CsiCommand.DeleteLines },
        { "P", CsiCommand.DeleteChars },
        { "S", CsiCommand.ScrollUp },
        { "T", CsiCommand.ScrollDown },
        { "X", CsiCommand.EraseChars },
        { "Z", CsiCommand.CursorBackwardTab },
        { "c", CsiCommand.DeviceAttributes },
        { ">c", CsiCommand.DeviceAttributes }, // DA2
        { "d", CsiCommand.LinePositionAbsolute },
        { "f", CsiCommand.CursorPosition }, // HVP - same as CUP
        { "g", CsiCommand.TabClear },
        { "h", CsiCommand.SetMode },
        { "?h", CsiCommand.SetMode },   // DECSET
        { "l", CsiCommand.ResetMode },
        { "?l", CsiCommand.ResetMode }, // DECRST
        { "m", CsiCommand.SelectGraphicRendition },
        { "n", CsiCommand.DeviceStatusReport },
        { "?n", CsiCommand.DeviceStatusReport }, // DEC-specific DSR
        { "r", CsiCommand.SetScrollRegion },
        { "s", CsiCommand.SaveCursorAnsi },
        { "t", CsiCommand.WindowManipulation },
        { "u", CsiCommand.RestoreCursorAnsi },
        { " q", CsiCommand.SelectCursorStyle }, // DECSCUSR. A bare "q" is DECLL (keyboard LEDs), not this.
        { "$p", CsiCommand.RequestMode },
        { "?$p", CsiCommand.RequestMode },
        { "?u", CsiCommand.KittyKeyboardQuery },
        { ">u", CsiCommand.KittyKeyboardPush },
        { "<u", CsiCommand.KittyKeyboardPop },
        { "=u", CsiCommand.KittyKeyboardSet },
    };

    /// <summary>
    /// Converts a CSI identifier string to a CsiCommand enum value.
    /// </summary>
    /// <param name="identifier">The exact CSI identifier: private marker, intermediates, final character.</param>
    /// <returns>The corresponding CsiCommand enum value, or Unknown if not recognized</returns>
    public static CsiCommand ToCsiCommand(this string identifier)
    {
        // Nearly every identifier is a single final character (SGR, cursor movement, erase): an
        // array lookup, no hashing.
        if (identifier.Length == 1)
        {
            var c = identifier[0];
            return c < _singleCharMap.Length ? _singleCharMap[c] : CsiCommand.Unknown;
        }

        return _commandMap.GetValueOrDefault(identifier, CsiCommand.Unknown);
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
