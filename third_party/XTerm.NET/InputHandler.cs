using NeoSmart.Unicode;
using System.Globalization;
using System.Text;
using Wcwidth;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Input;
using XTerm.Parser;

namespace XTerm;

/// <summary>
/// Handles input escape sequences and updates the terminal buffer.
/// Implements VT100/xterm escape sequence handlers.
/// </summary>
public class InputHandler
{
    private readonly Terminal _terminal;
    private Buffer.TerminalBuffer _buffer;
    private AttributeData _curAttr;

    /// <summary>
    /// What an erase, insert, delete or scroll fills with: background colour only (BCE). The rest of the
    /// current rendition (underline, bold, inverse...) must not leak into blank cells, or a snapshot of
    /// the screen shows underlined or reversed blanks the live terminal never drew.
    /// </summary>
    private AttributeData EraseAttr
    {
        get
        {
            var a = AttributeData.Default;
            // Through the accessor: the raw int also carries bits of the underline colour, which
            // a blank cell must not inherit.
            a.SetBgColor(_curAttr.GetBgColor(), _curAttr.GetBgColorMode());
            return a;
        }
    }
    private readonly Dictionary<CharsetMode, Dictionary<char, string>?> _charsets;
    private CharsetMode _currentCharset;

    // Variation selector and combining character constants
    private const int VariationSelectorEmojiSymbol = 0xFE0F;  // Emoji presentation selector
    private const int VariationSelectorTextSymbol = 0xFE0E;   // Text presentation selector
    private const int ZeroWidthJoiner = 0x200D;               // ZWJ for emoji sequences

    /// <summary>
    /// Most UTF-16 chars one cell holds: a base character plus its combining marks. The longest
    /// real graphemes (ZWJ family emoji, a base with stacked diacritics) are well under it.
    /// </summary>
    public const int MaxCellContentChars = 32;

    /// <summary>Longest OSC 8 URI kept (VTE's limit). A longer one does not start a link.</summary>
    public const int MaxHyperlinkUriChars = 2083;

    /// <summary>Longest OSC 8 <c>id=</c> kept (VTE's limit).</summary>
    public const int MaxHyperlinkIdChars = 250;

    public InputHandler(Terminal terminal)
    {
        _terminal = terminal;
        _buffer = terminal.Buffer;
        _curAttr = AttributeData.Default;

        // Initialize charset tables - all start as ASCII
        _charsets = new Dictionary<CharsetMode, Dictionary<char, string>?>
        {
            { CharsetMode.G0, Charsets.ASCII },
            { CharsetMode.G1, Charsets.ASCII },
            { CharsetMode.G2, Charsets.ASCII },
            { CharsetMode.G3, Charsets.ASCII }
        };

        _currentCharset = CharsetMode.G0; // G0 is active by default
    }

    /// <summary>
    /// Checks if a code point is a combining character that should be merged with the previous cell.
    /// </summary>
    private static bool IsCombiningCharacter(int codePoint)
    {
        // Variation Selectors (U+FE00�U+FE0F)
        if (codePoint >= 0xFE00 && codePoint <= 0xFE0F)
            return true;

        // Variation Selectors Supplement (U+E0100�U+E01EF)
        if (codePoint >= 0xE0100 && codePoint <= 0xE01EF)
            return true;

        // Zero Width Joiner (U+200D)
        if (codePoint == ZeroWidthJoiner)
            return true;

        // Combining Diacritical Marks (U+0300�U+036F)
        if (codePoint >= 0x0300 && codePoint <= 0x036F)
            return true;

        // Combining Diacritical Marks Extended (U+1AB0�U+1AFF)
        if (codePoint >= 0x1AB0 && codePoint <= 0x1AFF)
            return true;

        // Combining Diacritical Marks Supplement (U+1DC0�U+1DFF)
        if (codePoint >= 0x1DC0 && codePoint <= 0x1DFF)
            return true;

        // Combining Diacritical Marks for Symbols (U+20D0�U+20FF)
        if (codePoint >= 0x20D0 && codePoint <= 0x20FF)
            return true;

        // Combining Half Marks (U+FE20�U+FE2F)
        if (codePoint >= 0xFE20 && codePoint <= 0xFE2F)
            return true;

        // Emoji Modifiers / Skin Tones (U+1F3FB�U+1F3FF)
        if (codePoint >= 0x1F3FB && codePoint <= 0x1F3FF)
            return true;

        // Keycap combining sequence (U+20E3)
        if (codePoint == 0x20E3)
            return true;

        return false;
    }

    /// <summary>
    /// Prints a character to the buffer.
    /// </summary>
    public void Print(string data)
    {
        // Check if this is a combining character that should be merged with the previous cell
        if (!string.IsNullOrEmpty(data))
        {
            var codePoint = char.ConvertToUtf32(data, 0);

            if (IsCombiningCharacter(codePoint))
            {
                // Find the previous cell to combine with
                if (TryAppendToPreviousCell(data.AsSpan(), codePoint))
                {
                    return; // Successfully combined, don't create new cell
                }
                // If we can't combine (e.g., at start of line), fall through to normal handling
            }
        }

        // Translate character through active charset
        var translatedData = data;
        if (data.Length == 1)
        {
            var charset = _charsets.GetValueOrDefault(_currentCharset);
            if (charset is not null)
                translatedData = Charsets.TranslateChar(data[0], charset);
        }

        WriteCell(translatedData, translatedData.Length > 0 ? char.ConvertToUtf32(translatedData, 0) : 0);
    }

    /// <summary>
    /// Prints one code point — what the parser hands over for everything outside a printable
    /// ASCII run. Cell-for-cell what <see cref="Print"/> does with the code point's string, without
    /// allocating that string: the cell's content comes from <see cref="CellStrings"/> (shared for
    /// the ranges terminals print most), a charset translation is looked up only when a
    /// translating charset is active, and a combining mark is appended from the stack.
    /// </summary>
    /// <param name="codePoint">A Unicode scalar value, as the parser decodes it.</param>
    public void PrintCodePoint(int codePoint)
    {
        if (IsCombiningCharacter(codePoint))
        {
            Span<char> mark = stackalloc char[2];
            var length = new Rune(codePoint).EncodeToUtf16(mark);
            if (TryAppendToPreviousCell(mark[..length], codePoint))
                return;
        }

        var charset = _charsets.GetValueOrDefault(_currentCharset);
        if (charset is not null && codePoint <= 0xFFFF && charset.TryGetValue((char)codePoint, out var translated))
        {
            WriteCell(translated, translated.Length > 0 ? char.ConvertToUtf32(translated, 0) : 0);
            return;
        }

        WriteCell(CellStrings.Get(codePoint), codePoint);
    }

    /// <summary>
    /// Writes one printed (already translated) character at the cursor: autowrap, insert mode,
    /// the wide-character spacer, and the cursor advance.
    /// </summary>
    private void WriteCell(string content, int codePoint)
    {
        if (!WrapIfPending())
            return; // Don't print beyond line edge

        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null)
            return;

        // Get character width
        var width = GetStringCellWidth(content);

        // Create cell
        var cell = new BufferCell
        {
            Content = content,
            Width = width,
            Attributes = _curAttr,
            CodePoint = codePoint,
        };

        // Insert mode handling
        if (_terminal.InsertMode)
        {
            // Shift cells right. Back to front: the ranges overlap, and a forward copy smears the
            // cell under the cursor across the rest of the line.
            line.CopyCellsFrom(line, _buffer.X, _buffer.X + width, _terminal.Cols - _buffer.X - width, applyInReverse: true);
        }

        // Set the cell. The link is null outside a link run, which is the common case.
        line.SetCell(_buffer.X, ref cell, _terminal.CurrentHyperlink);

        // Handle wide characters
        if (width == 2)
        {
            // Set following cell as a spacer
            if (_buffer.X + 1 < _terminal.Cols)
            {
                var spacer = BufferCell.Empty;
                spacer.Attributes = _curAttr;
                line.SetCell(_buffer.X + 1, ref spacer);
            }
        }

        // Use MoveCursor to allow X to be one past the last column (pending wrap)
        _buffer.SetCursorRaw(_buffer.X + width, _buffer.Y);
    }

    /// <summary>
    /// One cached string per ASCII code, so a printed ASCII cell shares its content string
    /// instead of allocating one. Only 0x20-0x7E are populated; a run never holds anything else.
    /// The same instances <see cref="CellStrings"/> hands out, so an ASCII cell's content is one
    /// string whichever print path wrote it.
    /// </summary>
    private static readonly string[] AsciiStrings = CreateAsciiStrings();

    private static string[] CreateAsciiStrings()
    {
        var strings = new string[0x7F];
        for (var c = 0x20; c < 0x7F; c++)
            strings[c] = CellStrings.Get(c);
        return strings;
    }

    /// <summary>
    /// Prints a run of printable ASCII (0x20-0x7E) — the result is cell-for-cell what
    /// <see cref="Print"/> produces for each character in turn, without its per-character
    /// string, translation lookup and width calculation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every character of such a run is width 1 and never combining, so the only per-character
    /// decisions <see cref="Print"/> makes that still apply are autowrap (handled per row here)
    /// and the cell contents (current attributes and hyperlink, which cannot change inside a run
    /// — changing them takes an escape sequence, and that ends the run).
    /// </para>
    /// <para>
    /// Two cases go to <see cref="Print"/> one character at a time instead, because the bulk
    /// write would have to reproduce their per-character behaviour: an active charset that
    /// translates (DEC line drawing, UK — any non-ASCII G-set), and insert mode, which shifts
    /// the line once per character.
    /// </para>
    /// </remarks>
    public void PrintAsciiRun(ReadOnlySpan<char> run)
    {
        if (_terminal.InsertMode || _charsets.GetValueOrDefault(_currentCharset) is not null)
        {
            foreach (var c in run)
                PrintCodePoint(c);
            return;
        }

        var attr = _curAttr;
        var hyperlink = _terminal.CurrentHyperlink;
        while (!run.IsEmpty)
        {
            // With wraparound off, every remaining character would hit the edge and be dropped.
            if (!WrapIfPending())
                return;

            var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
            if (line == null)
                return; // as Print: the cursor does not move, so neither does any later char

            var x = _buffer.X;
            var count = Math.Min(run.Length, _terminal.Cols - x);
            for (var i = 0; i < count; i++)
            {
                var c = run[i];
                var cell = new BufferCell
                {
                    Content = AsciiStrings[c],
                    Width = 1,
                    Attributes = attr,
                    CodePoint = c,
                };
                line.SetCell(x + i, ref cell, hyperlink);
            }

            // As Print: X may land one past the last column (pending wrap).
            _buffer.SetCursorRaw(x + count, _buffer.Y);
            run = run[count..];
        }
    }

    /// <summary>
    /// Autowrap: when the cursor sits past the last column, moves it to the start of the next
    /// row (scrolling at the bottom margin) and marks that row wrapped. False when wraparound is
    /// off and the cursor is at the edge, i.e. the character must not be printed.
    /// </summary>
    private bool WrapIfPending()
    {
        if (_buffer.X < _terminal.Cols)
            return true;

        if (!_terminal.Options.Wraparound)
            return false;

        if (_buffer.Y == _buffer.ScrollBottom)
        {
            _buffer.SetCursor(0, _buffer.Y);
            _buffer.ScrollUp(1, true);
        }
        else
        {
            _buffer.SetCursor(0, _buffer.Y + 1);
        }
        _buffer.Lines[_buffer.Y + _buffer.YBase]!.IsWrapped = true;
        return true;
    }

    /// <summary>
    /// Attempts to append a combining character to the previous cell.
    /// </summary>
    /// <param name="data">The combining character, as UTF-16.</param>
    /// <param name="codePoint">The code point of the combining character.</param>
    /// <returns>True if successfully combined, false otherwise.</returns>
    private bool TryAppendToPreviousCell(ReadOnlySpan<char> data, int codePoint)
    {
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null)
            return false;

        // Find the previous cell position
        int prevX = _buffer.X - 1;

        // If we're at the start of a line, we might need to look at the previous line
        if (prevX < 0)
        {
            // Check if the previous line exists and is wrapped
            if (_buffer.Y > 0 || _buffer.YBase > 0)
            {
                var prevLineIndex = _buffer.Y + _buffer.YBase - 1;
                if (prevLineIndex >= 0)
                {
                    var prevLine = _buffer.Lines[prevLineIndex];
                    if (prevLine != null && prevLine.IsWrapped)
                    {
                        line = prevLine;
                        prevX = _terminal.Cols - 1;
                    }
                    else
                    {
                        return false; // Can't combine at start of unwrapped line
                    }
                }
                else
                {
                    return false; // No previous line
                }
            }
            else
            {
                return false; // At the very beginning of the buffer
            }
        }

        // Get the previous cell
        if (prevX < 0 || prevX >= line.Length)
            return false;

        var prevCell = line[prevX];

        // Skip placeholder cells (width 0) for wide characters - find the actual character cell
        while (prevX > 0 && prevCell.Width == 0)
        {
            prevX--;
            prevCell = line[prevX];
        }

        // Can't combine with empty cells
        if (prevCell.IsEmpty())
        {
            // Only allow combining with actual content, not empty/space cells
            // unless the space is the only content (which shouldn't happen for valid sequences)
            return false;
        }

        // A cell holds one grapheme. Past the cap the mark is absorbed (it combines with nothing
        // and is not printed as a cell of its own): a stream of combining marks otherwise grows
        // one cell's string without bound and copies it once per mark, O(n^2).
        if (prevCell.Content is { } existing && existing.Length + data.Length > MaxCellContentChars)
            return true;

        // Append the combining character to the previous cell's content
        var newContent = string.Concat(prevCell.Content.AsSpan(), data);

        // Determine if we need to adjust the width
        int newWidth = prevCell.Width;

        // Handle variation selectors that change presentation
        if (codePoint == VariationSelectorEmojiSymbol && prevCell.Width == 1)
        {
            // Emoji presentation selector: character becomes width 2
            newWidth = 2;
        }
        else if (codePoint == VariationSelectorTextSymbol && prevCell.Width == 2)
        {
            // Text presentation selector: character becomes width 1
            newWidth = 1;
        }

        // Create the updated cell
        var updatedCell = new BufferCell
        {
            Content = newContent,
            Width = newWidth,
            Attributes = prevCell.Attributes,
            CodePoint = prevCell.CodePoint,  // Keep the original base code point
        };

        // The mark belongs to the cell's grapheme, so it keeps the cell's link (and any inline-image
        // tile: xterm.js adds a combining mark without touching the cell's extended attributes).
        var keptTile = line.GetImageTile(prevX);
        line.SetCell(prevX, ref updatedCell, line.GetHyperlink(prevX));
        if (keptTile != 0) line.SetImageTile(prevX, keptTile);

        // Handle width changes
        if (newWidth != prevCell.Width)
        {
            if (newWidth == 2 && prevCell.Width == 1)
            {
                // Need to add a spacer cell after the character
                // Check if cursor position needs adjustment
                if (prevX + 1 < _terminal.Cols)
                {
                    // Use BufferCell.Spacer with the previous cell's attributes
                    var spacer = BufferCell.Empty;
                    spacer.Attributes = prevCell.Attributes;
                    line.SetCell(prevX + 1, ref spacer);

                    // Adjust cursor if we're after this cell
                    if (_buffer.X > prevX)
                    {
                        _buffer.SetCursorRaw(Math.Min(_buffer.X + 1, _terminal.Cols), _buffer.Y);
                    }
                }
            }
            else if (newWidth == 1 && prevCell.Width == 2)
            {
                // Remove the spacer cell by replacing with whitespace
                if (prevX + 1 < _terminal.Cols)
                {
                    // Use BufferCell.Whitespace with the previous cell's attributes
                    var emptyCell = BufferCell.Space;
                    emptyCell.Attributes = prevCell.Attributes;
                    line.SetCell(prevX + 1, ref emptyCell);

                    // Adjust cursor if we're after this cell
                    if (_buffer.X > prevX + 1)
                    {
                        _buffer.SetCursorRaw(Math.Max(_buffer.X - 1, 0), _buffer.Y);
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Handles CSI sequences (Control Sequence Introducer).
    /// </summary>
    public void HandleCsi(string identifier, Params parameters)
    {
        // DECSTR (soft reset) is not implemented by this emulator; the image addon resets its own
        // state on it (sixel scrolling back on, every image dropped), so the image state does.
        if (identifier == "!p")
        {
            _terminal.Images.Reset();
            return;
        }

        bool isPrivate = identifier.IsPrivateMode();
        var command = identifier.ToCsiCommand();

        switch (command)
        {
            case CsiCommand.InsertChars:
                InsertChars(parameters);
                break;

            case CsiCommand.CursorUp:
                CursorUp(parameters);
                break;

            case CsiCommand.CursorDown:
                CursorDown(parameters);
                break;

            case CsiCommand.CursorForward:
                CursorForward(parameters);
                break;

            case CsiCommand.CursorBackward:
                CursorBackward(parameters);
                break;

            case CsiCommand.CursorNextLine:
                CursorNextLine(parameters);
                break;

            case CsiCommand.CursorPreviousLine:
                CursorPrecedingLine(parameters);
                break;

            case CsiCommand.CursorCharAbsolute:
                CursorCharAbsolute(parameters);
                break;

            case CsiCommand.CursorPosition:
                CursorPosition(parameters);
                break;

            case CsiCommand.CursorForwardTab:
                CursorForwardTab(parameters);
                break;

            case CsiCommand.EraseInDisplay:
                EraseInDisplay(parameters);
                break;

            case CsiCommand.EraseInLine:
                EraseInLine(parameters);
                break;

            case CsiCommand.InsertLines:
                InsertLines(parameters);
                break;

            case CsiCommand.DeleteLines:
                DeleteLines(parameters);
                break;

            case CsiCommand.DeleteChars:
                DeleteChars(parameters);
                break;

            case CsiCommand.ScrollUp:
                ScrollUp(parameters);
                break;

            case CsiCommand.ScrollDown:
                ScrollDown(parameters);
                break;

            case CsiCommand.EraseChars:
                EraseChars(parameters);
                break;

            case CsiCommand.CursorBackwardTab:
                CursorBackwardTab(parameters);
                break;

            case CsiCommand.TabClear:
                TabClear(parameters);
                break;

            case CsiCommand.DeviceAttributes:
                DeviceAttributes(parameters, isPrivate);
                break;

            case CsiCommand.LinePositionAbsolute:
                LinePositionAbsolute(parameters);
                break;

            case CsiCommand.SelectGraphicRendition:
                CharAttributes(parameters);
                break;

            case CsiCommand.DeviceStatusReport:
                DeviceStatusReport(parameters, isPrivate);
                break;

            case CsiCommand.SetScrollRegion:
                SetScrollRegion(parameters);
                break;

            case CsiCommand.SaveCursorAnsi:
                SaveCursorAnsi();
                break;

            case CsiCommand.RestoreCursorAnsi:
                RestoreCursorAnsi();
                break;

            case CsiCommand.WindowManipulation:
                WindowManipulation(parameters);
                break;

            case CsiCommand.SelectCursorStyle:
                SelectCursorStyle(parameters);
                break;

            case CsiCommand.SetMode:
                SetCSIModeParameters(parameters, isPrivate: isPrivate);
                break;

            case CsiCommand.RequestMode:
                RequestMode(parameters, isPrivate);
                break;

            case CsiCommand.KittyKeyboardQuery:
                _terminal.RaiseDataReceived($"\u001b[?{_terminal.KittyKeyboard.Flags}u");
                break;

            case CsiCommand.KittyKeyboardPush:
                _terminal.KittyKeyboard.Push(parameters.GetParam(0, 0));
                break;

            case CsiCommand.KittyKeyboardPop:
                _terminal.KittyKeyboard.Pop(parameters.GetParam(0, 1));
                break;

            case CsiCommand.KittyKeyboardSet:
                _terminal.KittyKeyboard.Set(parameters.GetParam(0, 0), parameters.Length > 1 ? parameters.GetParam(1, 1) : 1);
                break;

            case CsiCommand.ResetMode:
                // DEC Private Mode Reset (CSI ? Pm l)
                ResetCSIModeParameters(parameters, isPrivate: isPrivate);
                break;

            case CsiCommand.Unknown:
                // Log unknown sequence for debugging
                XTermTrace.Sink?.Invoke($"Unknown CSI sequence: {identifier}");
                break;
        }
    }

    /// <summary>
    /// Handles ESC sequences.
    /// </summary>
    public void HandleEsc(string finalChar, string collected)
    {
        // Only a sequence with no intermediate is one of these: ESC # 8 (DECALN) used to run
        // DECRC as well as its own handler, and ESC ( = would have set the keypad mode.
        if (collected.Length == 0)
        {
            HandlePlainEsc(finalChar);
        }

        // Charset designation sequences
        if (collected.Length > 0)
        {
            var intermediateChar = collected[0];
            switch (intermediateChar)
            {
                case '(': // Designate G0 character set
                    SetCharset(CharsetMode.G0, finalChar);
                    break;
                case ')': // Designate G1 character set
                    SetCharset(CharsetMode.G1, finalChar);
                    break;
                case '*': // Designate G2 character set
                    SetCharset(CharsetMode.G2, finalChar);
                    break;
                case '+': // Designate G3 character set
                    SetCharset(CharsetMode.G3, finalChar);
                    break;
                case '#': // DEC line attribute sequences
                    HandleDecLineAttribute(finalChar);
                    break;
            }
        }
    }

    private void HandlePlainEsc(string finalChar)
    {
        switch (finalChar)
        {
            case "=": // DECKPAM - application keypad
                _terminal.ApplicationKeypad = true;
                break;
            case ">": // DECKPNM - normal keypad
                _terminal.ApplicationKeypad = false;
                break;
            case "D": // IND - Index
                IndexDown();
                break;
            case "E": // NEL - Next Line
                NextLine();
                break;
            case "M": // RI - Reverse Index
                ReverseIndex();
                break;
            case "c": // RIS - Reset to Initial State
                ResetTerminal();
                break;
            case "7": // DECSC - Save Cursor
                SaveCursor();
                break;
            case "8": // DECRC - Restore Cursor
                RestoreCursor();
                break;
        }
    }

    private void HandleDecLineAttribute(string finalChar)
    {
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null) return;
        switch (finalChar)
        {
            case "3": line.LineAttribute = LineAttribute.DoubleHeightTop; break;
            case "4": line.LineAttribute = LineAttribute.DoubleHeightBottom; break;
            case "5": line.LineAttribute = LineAttribute.Normal; break;
            case "6": line.LineAttribute = LineAttribute.DoubleWidth; break;
            case "8": FillScreenWithE(); break;
        }
    }

    private void FillScreenWithE()
    {
        var cell = new BufferCell('E', 1, AttributeData.Default);
        for (int row = 0; row < _terminal.Rows; row++)
        {
            var line = _buffer.Lines[_buffer.YBase + row];
            if (line != null)
            {
                line.LineAttribute = LineAttribute.Normal;
                line.Fill(cell);
            }
        }
        _buffer.SetCursor(0, 0);
    }

    private void SetCharset(CharsetMode mode, string charsetId)
    {
        var charset = Charsets.GetCharset(charsetId);
        _charsets[mode] = charset;
    }

    /// <summary>
    /// Shift Out - Select G1 character set (SO, 0x0E).
    /// </summary>
    public void ShiftOut()
    {
        _currentCharset = CharsetMode.G1;
    }

    /// <summary>
    /// Shift In - Select G0 character set (SI, 0x0F).
    /// </summary>
    public void ShiftIn()
    {
        _currentCharset = CharsetMode.G0;
    }

    /// <summary>
    /// Resets charset state to defaults.
    /// </summary>
    public void ResetCharsets()
    {
        _charsets[CharsetMode.G0] = Charsets.ASCII;
        _charsets[CharsetMode.G1] = Charsets.ASCII;
        _charsets[CharsetMode.G2] = Charsets.ASCII;
        _charsets[CharsetMode.G3] = Charsets.ASCII;
        _currentCharset = CharsetMode.G0;
    }

    /// <summary>
    /// Handles OSC sequences (Operating System Command).
    /// </summary>
    public void HandleOsc(string data)
    {
        var parts = data.Split(new[] { ';' }, 2);
        if (parts.Length == 0)
            return;

        var arg = parts.Length > 1 ? parts[1] : string.Empty;

        // Try to parse as OscCommand enum
        if (parts[0].TryParseOscCommand(out OscCommand command))
        {
            switch (command)
            {
                case OscCommand.SetIconAndTitle:
                case OscCommand.SetWindowTitle:
                    _terminal.Title = arg;
                    _terminal.RaiseTitleChanged(arg);
                    break;

                case OscCommand.SetIconName:
                    // Icon name - not typically supported in modern terminals
                    break;

                case OscCommand.ChangeColor:
                    HandleColorPaletteChange(arg);
                    break;

                case OscCommand.CurrentDirectory:
                    HandleCurrentDirectory(arg);
                    break;

                case OscCommand.Hyperlink:
                    HandleHyperlink(arg);
                    break;

                case OscCommand.ForegroundColor:
                    HandleColorQuery(((int)command).ToString(), arg);
                    break;

                case OscCommand.BackgroundColor:
                    HandleColorQuery(((int)command).ToString(), arg);
                    break;

                case OscCommand.CursorColor:
                    HandleColorQuery(((int)command).ToString(), arg);
                    break;

                case OscCommand.ShellIntegration:
                    if (arg.Length > 0 && arg[0] == 'A')
                    {
                        var buf = _terminal.Buffer;
                        var row = buf.YBase + buf.Y;
                        if (row >= 0 && row < buf.Lines.Length && buf.Lines[row] is { } promptLine)
                        {
                            promptLine.IsPromptStart = true;
                            promptLine.ExitStatus = null;
                            promptLine.AwaitingStatus = true;
                        }
                    }
                    else if (arg.Length > 0 && arg[0] == 'D')
                    {
                        // D;<code>: the command that began at the newest awaiting prompt finished.
                        // The prompt is found by the mark on the line, not by a held reference, so a
                        // resize reflow (which builds new lines) cannot orphan it; a prompt that
                        // scrolled out of the buffer simply has no line left to receive the status.
                        var statusParts = arg.Split(';');
                        int? code = null;
                        if (statusParts.Length > 1
                            && !statusParts[1].StartsWith('+') // the frontend takes digits with an optional '-', no '+'
                            && long.TryParse(statusParts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                            && parsed >= int.MinValue && parsed <= uint.MaxValue)
                            code = unchecked((int)parsed); // Windows NTSTATUS-style codes (0xC000013A) wrap negative; non-zero is all that matters
                        var lines = _terminal.Buffer.Lines;
                        var found = false;
                        for (var i = lines.Length - 1; i >= 0; i--)
                        {
                            if (lines[i] is not { AwaitingStatus: true } l)
                                continue;
                            l.AwaitingStatus = false;
                            if (!found)
                            {
                                found = true;
                                l.ExitStatus = code;
                            }
                        }
                    }
                    break;

                case OscCommand.Clipboard:
                    HandleClipboard(arg);
                    break;

                case OscCommand.ResetColor:
                case OscCommand.ResetForeground:
                case OscCommand.ResetBackground:
                case OscCommand.ResetCursor:
                    HandleColorReset(command, arg);
                    break;

                default:
                    // Known but unhandled command
                    XTermTrace.Sink?.Invoke($"Unhandled OSC command: {command}");
                    break;
            }
        }
        else
        {
            // Unknown or unsupported OSC sequence
            XTermTrace.Sink?.Invoke($"Unknown OSC sequence: {parts[0]}");
        }
    }

    private void HandleColorPaletteChange(string data)
    {
        // OSC 4 ; index ; colorspec [; index ; colorspec ...] ST
        // Example: OSC 4;1;rgb:ff/00/00 ST (set color 1 to red)
        // A spec of "?" asks for the current value; we answer only for an entry the program itself
        // changed, because the theme's own palette is the renderer's, not ours.
        var parts = data.Split(';');
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (!int.TryParse(parts[i], out var index) || index < 0 || index > 255)
                continue;

            if (parts[i + 1] == "?")
            {
                if (_terminal.PaletteOverrides.TryGetValue(index, out var current))
                    _terminal.RaiseDataReceived($"\u001b]4;{index};{FormatColorSpec(current)}\u0007");
            }
            else if (TryParseColorSpec(parts[i + 1], out var rgb))
            {
                _terminal.SetPaletteOverride(index, rgb);
            }
        }
    }

    /// <summary>
    /// Parses an X11 colour spec: <c>rgb:R/G/B</c> with 1-4 hex digits per channel (scaled to 8
    /// bits), or <c>#RRGGBB</c>. Anything else is rejected, never guessed at.
    /// </summary>
    internal static bool TryParseColorSpec(string spec, out int rgb)
    {
        rgb = 0;
        if (spec.StartsWith("#", StringComparison.Ordinal))
        {
            return spec.Length == 7
                && int.TryParse(spec.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out rgb);
        }

        if (!spec.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
            return false;

        var channels = spec.Substring(4).Split('/');
        if (channels.Length != 3)
            return false;

        var value = 0;
        foreach (var channel in channels)
        {
            if (channel.Length is < 1 or > 4
                || !int.TryParse(channel, System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out var raw))
                return false;

            // Scale n hex digits to 0-255: f -> ff, ff -> ff, fff -> ff, ffff -> ff.
            var max = (1 << (4 * channel.Length)) - 1;
            value = (value << 8) | (raw * 255 + max / 2) / max;
        }

        rgb = value;
        return true;
    }

    private static string FormatColorSpec(int rgb) =>
        $"rgb:{(rgb >> 16) & 0xFF:x2}/{(rgb >> 8) & 0xFF:x2}/{rgb & 0xFF:x2}";

    private void HandleCurrentDirectory(string data)
    {
        // OSC 7 ; file://hostname/path ST
        // Example: OSC 7;file://localhost/home/user ST
        if (data.StartsWith("file://"))
        {
            // Extract path from file:// URL
            var uri = data.Substring(7); // Remove "file://"
            var slashIndex = uri.IndexOf('/');
            if (slashIndex >= 0)
            {
                var path = uri.Substring(slashIndex);
                _terminal.CurrentDirectory = Uri.UnescapeDataString(path);
                _terminal.RaiseDirectoryChanged(_terminal.CurrentDirectory);
            }
        }
    }

    private void HandleHyperlink(string data)
    {
        // OSC 8 ; params ; URI ST
        // Example: OSC 8;;http://example.com ST (start link)
        //          OSC 8;; ST (end link)
        var parts = data.Split(new[] { ';' }, 2);

        if (parts.Length >= 2)
        {
            var params_ = parts[0];
            var uri = parts[1];

            // Every cell printed under a link keeps a reference to its URI, and each OSC 8 makes
            // a new string, so a program that links every cell to a distinct long URI multiplies
            // it by the screen plus scrollback. An over-long URI ends the current link instead.
            if (string.IsNullOrEmpty(uri) || uri.Length > MaxHyperlinkUriChars)
            {
                // End hyperlink
                _terminal.CurrentHyperlink = null;
                _terminal.HyperlinkId = null;
                _terminal.RaiseHyperlinkChanged(null);
            }
            else
            {
                // Start hyperlink
                _terminal.CurrentHyperlink = uri;

                // Parse params for id= parameter
                if (!string.IsNullOrEmpty(params_))
                {
                    var paramParts = params_.Split(':');
                    foreach (var p in paramParts)
                    {
                        if (p.StartsWith("id=") && p.Length - 3 <= MaxHyperlinkIdChars)
                        {
                            _terminal.HyperlinkId = p.Substring(3);
                        }
                    }
                }

                _terminal.RaiseHyperlinkChanged(uri);
            }
        }
    }

    private void HandleColorQuery(string colorType, string data)
    {
        // OSC 10/11/12 with ? queries the color
        // OSC 10/11/12 with color spec sets the color
        if (data == "?")
        {
            // Query color - respond with what the program set, else the historical default.
            // Format: OSC colorType ; rgb:rr/gg/bb ST
            string response = colorType switch
            {
                "10" => $"\u001b]{colorType};{FormatColorSpec(_terminal.ForegroundOverride ?? 0xFFFFFF)}\u0007",
                "11" => $"\u001b]{colorType};{FormatColorSpec(_terminal.BackgroundOverride ?? 0x000000)}\u0007",
                "12" => $"\u001b]{colorType};{FormatColorSpec(_terminal.CursorColorOverride ?? 0xFFFFFF)}\u0007",
                _ => string.Empty
            };

            if (!string.IsNullOrEmpty(response))
            {
                _terminal.RaiseDataReceived(response);
            }
        }
        else if (!string.IsNullOrEmpty(data))
        {
            // Set color. Stored for snapshots and later queries; an unparseable spec is ignored.
            if (TryParseColorSpec(data, out var rgb))
            {
                switch (colorType)
                {
                    case "10": _terminal.ForegroundOverride = rgb; break;
                    case "11": _terminal.BackgroundOverride = rgb; break;
                    case "12": _terminal.CursorColorOverride = rgb; break;
                }
            }
        }
    }

    private void HandleClipboard(string data)
    {
        // OSC 52 ; c ; data ST
        // Example: OSC 52;c;base64data ST
        var parts = data.Split(new[] { ';' }, 2);

        if (parts.Length >= 2)
        {
            var target = parts[0]; // Usually 'c' for clipboard, 'p' for primary
            var clipdata = parts[1];

            if (clipdata == "?")
            {
                // Query clipboard - respond with clipboard content
                // Format: OSC 52 ; c ; base64data ST
                // For security, many terminals don't support this
                // We'll send an empty response
                _terminal.RaiseDataReceived($"\u001b]52;{target};\u0007");
            }
            else
            {
                // Set clipboard
                try
                {
                    var decoded = Convert.FromBase64String(clipdata);
                    var text = System.Text.Encoding.UTF8.GetString(decoded);
                    // TODO: Integrate with system clipboard
                    // For now, we just acknowledge receipt
                }
                catch
                {
                    // Invalid base64 or encoding
                }
            }
        }
    }

    private void HandleColorReset(OscCommand command, string data)
    {
        switch (command)
        {
            case OscCommand.ResetForeground: _terminal.ForegroundOverride = null; break;
            case OscCommand.ResetBackground: _terminal.BackgroundOverride = null; break;
            case OscCommand.ResetCursor: _terminal.CursorColorOverride = null; break;
            case OscCommand.ResetColor:
                // OSC 104 ST resets every entry; OSC 104 ; i ; j ST resets those.
                if (string.IsNullOrEmpty(data))
                {
                    _terminal.ResetPaletteOverride(null);
                    break;
                }
                foreach (var part in data.Split(';'))
                {
                    if (int.TryParse(part, out var index))
                        _terminal.ResetPaletteOverride(index);
                }
                break;
        }
    }

    // CSI Handler Implementations

    private void CursorUp(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(_buffer.X, Math.Max(_buffer.Y - count, 0));
    }

    private void CursorDown(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(_buffer.X, Math.Min(_buffer.Y + count, _terminal.Rows - 1));
    }

    private void CursorForward(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(Math.Min(_buffer.X + count, _terminal.Cols - 1), _buffer.Y);
    }

    private void CursorBackward(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(Math.Max(_buffer.X - count, 0), _buffer.Y);
    }

    private void CursorNextLine(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(0, Math.Min(_buffer.Y + count, _terminal.Rows - 1));
    }

    private void CursorPrecedingLine(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        _buffer.SetCursor(0, Math.Max(_buffer.Y - count, 0));
    }

    private void CursorCharAbsolute(Params parameters)
    {
        var col = Math.Max(parameters.GetParam(0, 1), 1) - 1;
        _buffer.SetCursor(col, _buffer.Y);
    }

    private void CursorPosition(Params parameters)
    {
        var row = Math.Max(parameters.GetParam(0, 1), 1) - 1;
        var col = Math.Max(parameters.GetParam(1, 1), 1) - 1;
        row = GetAbsoluteCursorRow(row);
        _buffer.SetCursor(col, row);
    }

    private void EraseInDisplay(Params parameters)
    {
        var mode = parameters.GetParam(0, 0);
        var emptyCell = BufferCell.Space;
        emptyCell.Attributes = EraseAttr;

        switch (mode)
        {
            case 0: // Erase below
                EraseInLine(parameters); // Current line from cursor
                for (int i = _buffer.Y + 1; i < _terminal.Rows; i++)
                {
                    EraseWholeLine(_buffer.Lines[_buffer.YBase + i], emptyCell);
                }
                break;
            case 1: // Erase above
                for (int i = 0; i < _buffer.Y; i++)
                {
                    EraseWholeLine(_buffer.Lines[_buffer.YBase + i], emptyCell);
                }
                EraseInLine(parameters); // Current line to cursor
                // The front of this line is gone, and with it what it continued (xterm.js, eraseInDisplay).
                if (_buffer.Lines[_buffer.YBase + _buffer.Y] is { } current) current.IsWrapped = false;
                // Erased to its last column, it has nothing left that the next line could continue (the same place).
                if (_buffer.X + 1 >= _terminal.Cols && _buffer.Y + 1 < _terminal.Rows
                    && _buffer.Lines[_buffer.YBase + _buffer.Y + 1] is { } next) next.IsWrapped = false;
                break;
            case 3: // Erase scrollback (extension): the screen stays, as in xterm
                _buffer.ClearScrollback();
                break;
            case 2: // Erase all
                for (int i = 0; i < _terminal.Rows; i++)
                {
                    EraseWholeLine(_buffer.Lines[_buffer.YBase + i], emptyCell);
                }
                break;
        }
    }

    /// <summary>Blanks a whole line and forgets its OSC 133 prompt marks and that it continued the line above.</summary>
    private static void EraseWholeLine(BufferLine? line, BufferCell emptyCell)
    {
        if (line is null)
            return;
        line.Fill(emptyCell);
        line.ClearPromptMarks();
        line.IsWrapped = false;
    }

    private void EraseInLine(Params parameters)
    {
        var mode = parameters.GetParam(0, 0);
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null)
            return;

        var emptyCell = BufferCell.Space;
        emptyCell.Attributes = EraseAttr;

        switch (mode)
        {
            case 0: // Erase to right
                line.Fill(emptyCell, _buffer.X, _terminal.Cols);
                if (_buffer.X == 0) line.IsWrapped = false; // nothing of it is left to continue the line above
                break;
            case 1: // Erase to left
                line.Fill(emptyCell, 0, _buffer.X + 1);
                break;
            case 2: // Erase entire line
                line.Fill(emptyCell);
                line.IsWrapped = false;
                break;
        }
    }

    /// <summary>
    /// Clamps a line-count parameter to the scroll region.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A terminal cannot insert, delete or scroll more lines than the region holds — every line
    /// beyond that is a no-op on an already-blank region. Without the clamp the loop runs once per
    /// requested line, so <c>CSI 999999999 L</c> is an effectively infinite loop that also splices
    /// the line list a billion times.
    /// </para>
    /// <para>
    /// That is not a theoretical input. These are ordinary VT sequences with a large parameter,
    /// reachable by <c>cat</c>-ing a file that happens to contain the bytes, and a host embedding
    /// this parser in a read loop would hang that loop with no way back. xterm and every other
    /// implementation clamp here for the same reason.
    /// </para>
    /// </remarks>
    private int ClampToScrollRegion(int count)
    {
        var region = _buffer.ScrollBottom - _buffer.ScrollTop + 1;
        if (region < 1) region = 1;
        return Math.Min(count, region);
    }

    private void InsertLines(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        // Only works in scroll region
        if (_buffer.Y < _buffer.ScrollTop || _buffer.Y > _buffer.ScrollBottom)
            return;

        count = ClampToScrollRegion(count);

        for (int i = 0; i < count; i++)
        {
            _buffer.Lines.Splice(_buffer.YBase + _buffer.ScrollBottom, 1);
            _buffer.Lines.Splice(_buffer.Y + _buffer.YBase, 0,
                _buffer.GetBlankLine(EraseAttr));
        }
    }

    private void DeleteLines(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        // Only works in scroll region
        if (_buffer.Y < _buffer.ScrollTop || _buffer.Y > _buffer.ScrollBottom)
            return;

        count = ClampToScrollRegion(count);

        for (int i = 0; i < count; i++)
        {
            _buffer.Lines.Splice(_buffer.Y + _buffer.YBase, 1);
            _buffer.Lines.Splice(_buffer.YBase + _buffer.ScrollBottom, 0,
                _buffer.GetBlankLine(EraseAttr));
        }
    }

    private void InsertChars(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null)
            return;

        // Inserting more than the rest of the line blanks the rest of the line; clamping also
        // keeps the copy length non-negative for a huge parameter (CSI 999999999 @).
        count = Math.Min(count, Math.Max(_terminal.Cols - _buffer.X, 0));

        // Shift cells right from cursor position — back to front, as the ranges overlap.
        line.CopyCellsFrom(line, _buffer.X, _buffer.X + count,
            _terminal.Cols - _buffer.X - count, applyInReverse: true);

        // Blank the inserted cells at cursor position
        var emptyCell = BufferCell.Space;
        emptyCell.Attributes = EraseAttr;
        line.Fill(emptyCell, _buffer.X, Math.Min(_buffer.X + count, _terminal.Cols));
    }

    private void DeleteChars(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        if (line == null)
            return;

        // Limit count to remaining characters on line
        var remaining = _terminal.Cols - _buffer.X;
        count = Math.Min(count, remaining);

        line.CopyCellsFrom(line, _buffer.X + count, _buffer.X,
            _terminal.Cols - _buffer.X - count, false);

        // Fill vacated cells at right edge with current attributes (BCE)
        var emptyCell = BufferCell.Space;
        emptyCell.Attributes = EraseAttr;
        line.Fill(emptyCell, _terminal.Cols - count, _terminal.Cols);
    }

    private void EraseChars(Params parameters)
    {
        var count = Math.Max(parameters.GetParam(0, 1), 1);
        var line = _buffer.Lines[_buffer.Y + _buffer.YBase];
        count = Math.Min(count, Math.Max(_terminal.Cols - _buffer.X, 0));

        var emptyCell = BufferCell.Space;
        emptyCell.Attributes = EraseAttr;

        line?.Fill(emptyCell, _buffer.X, Math.Min(_buffer.X + count, _terminal.Cols));
    }

    private void ScrollUp(Params parameters)
    {
        // Scrolling the region more than its own height leaves it blank; the extra iterations
        // only cost time. See ClampToScrollRegion.
        var count = ClampToScrollRegion(Math.Max(parameters.GetParam(0, 1), 1));
        _buffer.ScrollUp(count);
    }

    private void ScrollDown(Params parameters)
    {
        var count = ClampToScrollRegion(Math.Max(parameters.GetParam(0, 1), 1));
        _buffer.ScrollDown(count);
    }

    private void SaveCursorAnsi()
    {
        // ANSI save cursor (CSI s) - same as DEC DECSC but simpler
        SaveCursor();
    }

    private void RestoreCursorAnsi()
    {
        // ANSI restore cursor (CSI u) - same as DEC DECRC but simpler
        RestoreCursor();
    }

    private void LinePositionAbsolute(Params parameters)
    {
        // VPA - Line Position Absolute (CSI d)
        var row = Math.Max(parameters.GetParam(0, 1), 1) - 1;
        row = GetAbsoluteCursorRow(row);
        _buffer.SetCursor(_buffer.X, row);
    }

    /// <summary>
    /// Clamps a tab-count parameter. A cursor cannot move past more tab stops than the line has
    /// columns, so anything beyond that is a no-op that still costs an iteration — the same
    /// unbounded-loop hazard as <see cref="ClampToScrollRegion"/>, reached via CSI 999999999 I.
    /// </summary>
    private int ClampToColumns(int count) => Math.Min(count, Math.Max(_terminal.Cols, 1));

    private void CursorForwardTab(Params parameters)
    {
        // CHT - Cursor Forward Tabulation (CSI I)
        var count = ClampToColumns(Math.Max(parameters.GetParam(0, 1), 1));
        var tabWidth = _terminal.Options.TabStopWidth;

        for (int i = 0; i < count; i++)
        {
            var nextTabStop = ((_buffer.X / tabWidth) + 1) * tabWidth;
            _buffer.SetCursor(Math.Min(nextTabStop, _terminal.Cols - 1), _buffer.Y);
        }
    }

    private void CursorBackwardTab(Params parameters)
    {
        // CBT - Cursor Backward Tabulation (CSI Z)
        var count = ClampToColumns(Math.Max(parameters.GetParam(0, 1), 1));
        var tabWidth = _terminal.Options.TabStopWidth;

        for (int i = 0; i < count; i++)
        {
            if (_buffer.X == 0)
                break;

            var prevTabStop = ((_buffer.X - 1) / tabWidth) * tabWidth;
            _buffer.SetCursor(Math.Max(prevTabStop, 0), _buffer.Y);
        }
    }

    private void TabClear(Params parameters)
    {
        // TBC - Tab Clear (CSI g)
        // Ps = 0: Clear tab stop at current column (default)
        // Ps = 3: Clear all tab stops
        // Note: We use fixed tab stops, so this is acknowledged but has no effect
        // A full implementation would maintain a list of custom tab stops
        var mode = parameters.GetParam(0, 0);
        switch (mode)
        {
            case 0:
                // Clear current column tab stop - acknowledged but no action
                break;
            case 3:
                // Clear all tab stops - acknowledged but no action
                break;
        }
    }

    private void DeviceAttributes(Params parameters, bool isPrivate)
    {
        // DA - Device Attributes (CSI c or CSI > c)
        if (isPrivate)
        {
            // Secondary DA (CSI > c) - Report terminal ID and version
            // Response: CSI > 0 ; version ; 0 c
            // We report as VT100-compatible
            _terminal.RaiseDataReceived("\u001b[>0;10;0c");
        }
        else
        {
            // Primary DA (CSI c) - Report device attributes
            // Response: CSI ? 1 ; 2 c (VT100 with AVO)
            // More complete: CSI ? 1 ; 2 ; 6 ; 9 c
            // 1 = 132 columns, 2 = Printer, 6 = Selective erase, 9 = National replacement character sets
            _terminal.RaiseDataReceived("\u001b[?1;2c");
        }
    }

    private void DeviceStatusReport(Params parameters, bool isPrivate)
    {
        // DSR - Device Status Report (CSI n or CSI ? n)
        var report = parameters.GetParam(0, 0);

        if (isPrivate)
        {
            // DEC-specific DSR
            switch (report)
            {
                case 6: // DECXCPR - Extended Cursor Position Report
                    // Report cursor position: CSI ? row ; col R
                    var row = _buffer.Y + 1; // 1-based
                    var col = _buffer.X + 1; // 1-based
                    _terminal.RaiseDataReceived($"\u001b[?{row};{col}R");
                    break;

                case 15: // Printer status
                    // Report no printer: CSI ? 1 3 n
                    _terminal.RaiseDataReceived("\u001b[?13n");
                    break;

                case 25: // UDK status
                    // Report UDK locked: CSI ? 2 1 n
                    _terminal.RaiseDataReceived("\u001b[?21n");
                    break;

                case 26: // Keyboard status
                    // Report keyboard ready: CSI ? 2 7 ; 1 ; 0 ; 0 n
                    _terminal.RaiseDataReceived("\u001b[?27;1;0;0n");
                    break;
            }
        }
        else
        {
            // Standard ANSI DSR
            switch (report)
            {
                case 5: // Operating status
                    // Report OK: CSI 0 n
                    _terminal.RaiseDataReceived("\u001b[0n");
                    break;

                case 6: // CPR - Cursor Position Report
                    // Report cursor position: CSI row ; col R
                    var row = _buffer.Y + 1; // 1-based
                    var col = _buffer.X + 1; // 1-based

                    // Adjust for origin mode
                    if (_terminal.OriginMode)
                    {
                        row = row - _buffer.ScrollTop;
                    }

                    _terminal.RaiseDataReceived($"\u001b[{row};{col}R");
                    break;
            }
        }
    }

    private void CharAttributes(Params parameters)
    {
        if (parameters.Length == 0)
        {
            _curAttr = AttributeData.Default;
            return;
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            var param = parameters.GetParam(i, 0);

            switch (param)
            {
                case 0: // Reset
                    _curAttr = AttributeData.Default;
                    break;
                case 1: // Bold
                    _curAttr.SetBold(true);
                    break;
                case 2: // Dim
                    _curAttr.SetDim(true);
                    break;
                case 3: // Italic
                    _curAttr.SetItalic(true);
                    break;
                case 4: // Underline; 4:n selects a style (0 none, 1 single, 2 double, 3 curly, 4 dotted, 5 dashed)
                    _curAttr.SetUnderlineStyle(parameters.HasSubParams(i)
                        ? parameters.GetSubParam(i, 0, AttributeData.UnderlineSingle)
                        : AttributeData.UnderlineSingle);
                    break;
                case 5: // Blink
                    _curAttr.SetBlink(true);
                    break;
                case 7: // Inverse
                    _curAttr.SetInverse(true);
                    break;
                case 8: // Invisible
                    _curAttr.SetInvisible(true);
                    break;
                case 9: // Strikethrough
                    _curAttr.SetStrikethrough(true);
                    break;
                case 21: // Double underline (xterm, xterm.js; ECMA-48's "doubly underlined")
                    _curAttr.SetUnderlineStyle(AttributeData.UnderlineDouble);
                    break;
                case 22: // Not bold/dim
                    _curAttr.SetBold(false);
                    _curAttr.SetDim(false);
                    break;
                case 23: // Not italic
                    _curAttr.SetItalic(false);
                    break;
                case 24: // Not underline (any style)
                    _curAttr.SetUnderline(false);
                    break;
                case 25: // Not blink
                    _curAttr.SetBlink(false);
                    break;
                case 27: // Not inverse
                    _curAttr.SetInverse(false);
                    break;
                case 28: // Not invisible
                    _curAttr.SetInvisible(false);
                    break;
                case 29: // Not strikethrough
                    _curAttr.SetStrikethrough(false);
                    break;
                case >= 30 and <= 37: // Foreground color
                    _curAttr.SetFgColor(param - 30);
                    break;
                case 38: // Extended foreground color
                    i = HandleExtendedColor(parameters, i, ColorTarget.Foreground);
                    break;
                case 39: // Default foreground
                    _curAttr.SetFgColor(256);
                    break;
                case >= 40 and <= 47: // Background color
                    _curAttr.SetBgColor(param - 40);
                    break;
                case 48: // Extended background color
                    i = HandleExtendedColor(parameters, i, ColorTarget.Background);
                    break;
                case 49: // Default background
                    _curAttr.SetBgColor(257);
                    break;
                case 53: // Overline
                    _curAttr.SetOverline(true);
                    break;
                case 55: // Not overline
                    _curAttr.SetOverline(false);
                    break;
                case 58: // Underline colour
                    i = HandleExtendedColor(parameters, i, ColorTarget.Underline);
                    break;
                case 59: // Default underline colour
                    _curAttr.SetUnderlineColor(0, AttributeData.UnderlineColorDefault);
                    break;
                case >= 90 and <= 97: // Bright foreground color
                    _curAttr.SetFgColor(param - 90 + 8);
                    break;
                case >= 100 and <= 107: // Bright background color
                    _curAttr.SetBgColor(param - 100 + 8);
                    break;
            }
        }
    }

    private enum ColorTarget { Foreground, Background, Underline }

    /// <summary>
    /// SGR 38 / 48 / 58 in either form, returning the index of the last parameter consumed.
    /// </summary>
    /// <remarks>
    /// The colon form (ITU T.416) carries the colour in sub-parameters of the one parameter:
    /// <c>38:5:n</c>, <c>38:2::r:g:b</c> (empty colour-space id) and the common mis-spelling
    /// <c>38:2:r:g:b</c>. The semicolon form spends the following parameters:
    /// <c>38;5;n</c>, <c>38;2;r;g;b</c>. A component out of range (a palette index over 255, a
    /// channel over 255) leaves the colour unchanged rather than storing a wrapped value.
    /// </remarks>
    private int HandleExtendedColor(Params parameters, int index, ColorTarget target)
    {
        if (parameters.HasSubParams(index))
        {
            var count = parameters.SubParamCount(index);
            var kind = parameters.GetSubParam(index, 0, -1);
            if (kind == 5 && count >= 2)
            {
                ApplyPaletteColor(target, parameters.GetSubParam(index, 1, -1));
            }
            else if (kind == 2 && count >= 4)
            {
                // Five or more: 2, colour-space id, r, g, b. Exactly four: 2, r, g, b.
                var first = count >= 5 ? 2 : 1;
                ApplyRgbColor(target,
                    parameters.GetSubParam(index, first, 0),
                    parameters.GetSubParam(index, first + 1, 0),
                    parameters.GetSubParam(index, first + 2, 0));
            }
            return index;
        }

        if (index + 1 >= parameters.Length)
            return index;

        var colorType = parameters.GetParam(index + 1, 0);

        if (colorType == 2 && index + 4 < parameters.Length) // RGB
        {
            ApplyRgbColor(target,
                parameters.GetParam(index + 2, 0),
                parameters.GetParam(index + 3, 0),
                parameters.GetParam(index + 4, 0));
            return index + 4;
        }
        else if (colorType == 5 && index + 2 < parameters.Length) // 256 color
        {
            ApplyPaletteColor(target, parameters.GetParam(index + 2, 0));
            return index + 2;
        }

        return index;
    }

    private void ApplyPaletteColor(ColorTarget target, int color)
    {
        if (color < 0 || color > 255)
            return;
        switch (target)
        {
            case ColorTarget.Foreground: _curAttr.SetFgColor(color); break;
            case ColorTarget.Background: _curAttr.SetBgColor(color); break;
            default: _curAttr.SetUnderlineColor(color, AttributeData.UnderlineColorPalette); break;
        }
    }

    private void ApplyRgbColor(ColorTarget target, int r, int g, int b)
    {
        if ((uint)r > 255 || (uint)g > 255 || (uint)b > 255)
            return;
        var rgb = (r << 16) | (g << 8) | b;
        switch (target)
        {
            case ColorTarget.Foreground: _curAttr.SetFgColor(rgb, 1); break;
            case ColorTarget.Background: _curAttr.SetBgColor(rgb, 1); break;
            default: _curAttr.SetUnderlineColor(rgb, AttributeData.UnderlineColorRgb); break;
        }
    }

    private void SetScrollRegion(Params parameters)
    {
        // DECSTBM, as xterm.js: a missing or zero parameter is its default, a bottom past the
        // screen is the last row, and a region of fewer than two rows (top >= bottom) is ignored
        // outright — cursor included. It used to be clamped and applied, leaving a one-row region
        // the receiving terminal of a snapshot would refuse.
        var top = Math.Max(parameters.GetParam(0, 1), 1);
        var bottom = parameters.GetParam(1, 0);
        if (bottom == 0 || bottom > _terminal.Rows)
            bottom = _terminal.Rows;
        if (top >= bottom)
            return;
        _buffer.SetScrollRegion(top - 1, bottom - 1);
        MoveCursorToHome();
    }

    private int GetAbsoluteCursorRow(int row)
    {
        if (_terminal.OriginMode)
        {
            long absoluteRow = (long)_buffer.ScrollTop + row;
            return (int)Math.Clamp(absoluteRow, _buffer.ScrollTop, _buffer.ScrollBottom);
        }

        return Math.Clamp(row, 0, _terminal.Rows - 1);
    }

    private void MoveCursorToHome()
    {
        var row = _terminal.OriginMode ? _buffer.ScrollTop : 0;
        _buffer.SetCursor(0, row);
    }

    private void WindowManipulation(Params parameters)
    {
        // CSI Ps ; Ps ; Ps t - Window manipulation (XTWINOPS)
        // Check WindowOptions permissions before firing events
        var operation = parameters.GetParam(0, 0);

        switch (operation)
        {
            case 1: // De-iconify window (restore from minimized)
                if (_terminal.Options.WindowOptions.RestoreWin)
                {
                    _terminal.RaiseWindowRestored();
                }
                break;

            case 2: // Iconify window (minimize)
                if (_terminal.Options.WindowOptions.MinimizeWin)
                {
                    _terminal.RaiseWindowMinimized();
                }
                break;

            case 3: // Move window to x, y
                if (_terminal.Options.WindowOptions.SetWinPosition)
                {
                    var x = parameters.GetParam(1, 0);
                    var y = parameters.GetParam(2, 0);
                    _terminal.RaiseWindowMoved(x, y);
                }
                break;

            case 4: // Resize window to height, width pixels
                if (_terminal.Options.WindowOptions.SetWinSizePixels)
                {
                    var height = parameters.GetParam(1, 0);
                    var width = parameters.GetParam(2, 0);
                    _terminal.RaiseWindowResized(width, height);
                }
                break;

            case 5: // Raise window to front
                if (_terminal.Options.WindowOptions.RaiseWin)
                {
                    _terminal.RaiseWindowRaised();
                }
                break;

            case 6: // Lower window to back
                if (_terminal.Options.WindowOptions.LowerWin)
                {
                    _terminal.RaiseWindowLowered();
                }
                break;

            case 7: // Refresh window
                if (_terminal.Options.WindowOptions.RefreshWin)
                {
                    _terminal.RaiseWindowRefreshed();
                }
                break;

            case 8: // Resize text area to height, width characters
                if (_terminal.Options.WindowOptions.SetWinSizeChars)
                {
                    var rows = parameters.GetParam(1, 0);
                    var cols = parameters.GetParam(2, 0);
                    if (rows > 0 && cols > 0)
                    {
                        _terminal.Resize(cols, rows);
                    }
                }
                break;

            case 9: // Maximize/restore operations
                var subOp = parameters.GetParam(1, 0);
                if (subOp == 0 && _terminal.Options.WindowOptions.RestoreWin)
                {
                    // Restore maximized window
                    _terminal.RaiseWindowRestored();
                }
                else if (subOp == 1 && _terminal.Options.WindowOptions.MaximizeWin)
                {
                    // Maximize window
                    _terminal.RaiseWindowMaximized();
                }
                break;

            case 10: // Full-screen operations
                subOp = parameters.GetParam(1, 0);
                if (subOp == 0 && _terminal.Options.WindowOptions.FullscreenWin)
                {
                    // Exit full-screen
                    _terminal.RaiseWindowFullscreened();
                }
                else if (subOp == 1 && _terminal.Options.WindowOptions.FullscreenWin)
                {
                    // Enter full-screen
                    _terminal.RaiseWindowFullscreened();
                }
                else if (subOp == 2 && _terminal.Options.WindowOptions.FullscreenWin)
                {
                    // Toggle full-screen
                    _terminal.RaiseWindowFullscreened();
                }
                break;

            case 11: // Report window state (iconified or not)
                if (_terminal.Options.WindowOptions.GetWinState)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.State);
                    if (args.Handled)
                    {
                        // Response: CSI 1 t (not iconified) or CSI 2 t (iconified)
                        var stateCode = args.IsIconified ? 2 : 1;
                        _terminal.RaiseDataReceived($"\u001b[{stateCode}t");
                    }
                }
                break;

            case 13: // Report window position
                if (_terminal.Options.WindowOptions.GetWinPosition)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.Position);
                    if (args.Handled)
                    {
                        // Response: CSI 3 ; x ; y t
                        _terminal.RaiseDataReceived($"\u001b[3;{args.X};{args.Y}t");
                    }
                }
                break;

            case 14: // Report window size in pixels
                if (_terminal.Options.WindowOptions.GetWinSizePixels)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.SizePixels);
                    if (args.Handled)
                    {
                        // Response: CSI 4 ; height ; width t
                        _terminal.RaiseDataReceived($"\u001b[4;{args.HeightPixels};{args.WidthPixels}t");
                    }
                }
                break;

            case 15: // Report screen size in pixels
                if (_terminal.Options.WindowOptions.GetScreenSizePixels)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.ScreenSizePixels);
                    if (args.Handled)
                    {
                        // Response: CSI 5 ; height ; width t
                        _terminal.RaiseDataReceived($"\u001b[5;{args.HeightPixels};{args.WidthPixels}t");
                    }
                }
                break;

            case 16: // Report character cell size in pixels
                if (_terminal.Options.WindowOptions.GetCellSizePixels)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.CellSizePixels);
                    if (args.Handled)
                    {
                        // Response: CSI 6 ; height ; width t
                        _terminal.RaiseDataReceived($"\u001b[6;{args.CellHeight};{args.CellWidth}t");
                    }
                }
                break;

            case 18: // Report text area size in characters
                if (_terminal.Options.WindowOptions.GetWinSizeChars)
                {
                    // Response: CSI 8 ; rows ; cols t
                    _terminal.RaiseDataReceived($"\u001b[8;{_terminal.Rows};{_terminal.Cols}t");
                }
                break;

            case 19: // Report screen size in characters
                if (_terminal.Options.WindowOptions.GetScreenSizePixels)
                {
                    // This is typically the same as window size for terminal apps
                    _terminal.RaiseDataReceived($"\u001b[9;{_terminal.Rows};{_terminal.Cols}t");
                }
                break;

            case 20: // Report icon label
                if (_terminal.Options.WindowOptions.GetIconTitle)
                {
                    var args = _terminal.RaiseWindowInfoRequested(WindowInfoRequest.IconTitle);
                    if (args.Handled && args.Title != null)
                    {
                        // Response: OSC L label ST
                        _terminal.RaiseDataReceived($"\u001b]L{args.Title}\u0007");
                    }
                }
                break;

            case 21: // Report window title
                if (_terminal.Options.WindowOptions.GetWinTitle)
                {
                    // Response: OSC l title ST - use the terminal's current title
                    var title = _terminal.Title ?? string.Empty;
                    _terminal.RaiseDataReceived($"\u001b]l{title}\u0007");
                }
                break;

            case 22: // Save window title
                // Push title onto stack (not typically implemented)
                break;

            case 23: // Restore window title
                // Pop title from stack (not typically implemented)
                break;
        }
    }

    /// <summary>
    /// DECRQM: answers <c>CSI [?] Ps ; Pm $ y</c> with Pm 1 (set), 2 (reset) or 0 (not
    /// recognised), for the modes this emulator tracks.
    /// </summary>
    private void RequestMode(Params parameters, bool isPrivate)
    {
        var mode = parameters.GetParam(0, 0);
        bool? state = isPrivate ? PrivateModeState(mode) : mode switch
        {
            4 => _terminal.InsertMode,
            20 => false, // LNM: never set here
            _ => null,
        };
        var pm = state is null ? 0 : state.Value ? 1 : 2;
        _terminal.RaiseDataReceived($"\u001b[{(isPrivate ? "?" : "")}{mode};{pm}$y");
    }

    private bool? PrivateModeState(int mode)
    {
        var mouse = _terminal.GetMouseTracker();
        return mode switch
        {
            1 => _terminal.ApplicationCursorKeys,
            5 => _terminal.ReverseVideo,
            6 => _terminal.OriginMode,
            7 => _terminal.Options.Wraparound,
            9 => mouse.TrackingMode == MouseTrackingMode.X10,
            25 => _terminal.CursorVisible,
            45 => _terminal.ReverseWraparound,
            66 => _terminal.ApplicationKeypad,
            1000 => mouse.TrackingMode == MouseTrackingMode.VT200,
            1002 => mouse.TrackingMode == MouseTrackingMode.ButtonEvent,
            1003 => mouse.TrackingMode == MouseTrackingMode.AnyEvent,
            1004 => _terminal.SendFocusEvents,
            1005 => mouse.Encoding == MouseEncoding.Utf8,
            1006 => mouse.Encoding == MouseEncoding.SGR,
            1015 => mouse.Encoding == MouseEncoding.URXVT,
            1016 => mouse.Encoding == MouseEncoding.SGRPixels,
            47 or 1047 or 1049 => _terminal.IsAlternateBufferActive,
            2004 => _terminal.BracketedPasteMode,
            _ => null,
        };
    }

    private void SetCSIModeParameters(Params parameters, bool isPrivate)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            var mode = parameters.GetParam(i, 0);
            SetCSIMode(mode, isPrivate: isPrivate);
        }
    }

    private void SetCSIMode(int mode, bool isPrivate)
    {
        if (isPrivate)
        {
            // DEC Private Modes (DECSET)
            // 80: @xterm/addon-image's sixel scrolling switch (local, not in the fork). Set turns
            // scrolling OFF: images go to the top-left and the cursor stays put.
            if (mode == Images.TerminalImages.SixelScrollingMode)
            {
                _terminal.Images.SixelScrolling = false;
                return;
            }
            // Convert int to TerminalMode enum
            if (!Enum.IsDefined((TerminalMode)mode) /* generic: no boxing per mode */)
            {
                XTermTrace.Sink?.Invoke($"Unknown CSI private terminal mode: {mode}");
                return;
            }

            var terminalMode = (TerminalMode)mode;

            switch (terminalMode)
            {
                case TerminalMode.AppCursorKeys:
                    _terminal.ApplicationCursorKeys = true;
                    break;

                case TerminalMode.InsertMode:
                    // Mode 4: In DEC private mode context, this is SmoothScroll (DECSCLM)
                    // InsertMode and SmoothScroll share value 4 in the enum
                    // Smooth scroll is acknowledged but has no effect in modern terminals
                    break;

                case TerminalMode.ReverseVideo:
                    _terminal.ReverseVideo = true;
                    break;

                case TerminalMode.Origin:
                    _terminal.OriginMode = true;
                    MoveCursorToHome();
                    break;

                case TerminalMode.Wraparound:
                    // Mode 7: Wraparound mode
                    // Wraparound and AutoWrapMode share value 7 in the enum
                    _terminal.Options.Wraparound = true;
                    break;

                case TerminalMode.AutoRepeat:
                    // Auto repeat is typically always enabled in modern terminals
                    // This mode is acknowledged but has no effect
                    break;

                case TerminalMode.ShowCursor:
                    _terminal.CursorVisible = true;
                    break;

                case TerminalMode.NationalCharset:
                    // National replacement character set mode
                    // Acknowledged but typically no specific action needed for modern use
                    break;

                case TerminalMode.ReverseWraparound:
                    _terminal.ReverseWraparound = true;
                    break;

                case TerminalMode.AppKeypad:
                    _terminal.ApplicationKeypad = true;
                    break;

                case TerminalMode.BracketedPasteMode:
                    _terminal.BracketedPasteMode = true;
                    break;

                // Entering while already in the alternate screen saves it and starts a fresh one
                // (Terminal.AltScreenStack.cs). No cursor is saved for a nested entry: the saved
                // layer keeps its own buffer, cursor and DECSC, and writing DECSC here would
                // overwrite the outer program's.
                case TerminalMode.AltBuffer:
                    if (!_terminal.TryPushAltScreenLayer(_curAttr))
                        _terminal.SwitchToAltBuffer();
                    break;

                case TerminalMode.AltBufferCursor:
                    if (!_terminal.TryPushAltScreenLayer(_curAttr))
                    {
                        SaveCursor();
                        _terminal.SwitchToAltBuffer();
                    }
                    break;

                case TerminalMode.AltBufferFull:
                    if (!_terminal.TryPushAltScreenLayer(_curAttr))
                    {
                        SaveCursor();
                        _terminal.SwitchToAltBuffer();
                    }
                    _buffer.SetCursor(0, 0);
                    EraseInDisplay(new Params()); // Clear screen
                    break;

                case TerminalMode.SendFocusEvents:
                    _terminal.SendFocusEvents = true;
                    _terminal.GetMouseTracker().FocusEvents = true;
                    break;

                case TerminalMode.MouseReportClick:
                    _terminal.GetMouseTracker().TrackingMode = MouseTrackingMode.X10;
                    break;

                case TerminalMode.MouseReportNormal:
                    _terminal.GetMouseTracker().TrackingMode = MouseTrackingMode.VT200;
                    break;

                case TerminalMode.MouseReportButtonEvent:
                    _terminal.GetMouseTracker().TrackingMode = MouseTrackingMode.ButtonEvent;
                    break;

                case TerminalMode.MouseReportAnyEvent:
                    _terminal.GetMouseTracker().TrackingMode = MouseTrackingMode.AnyEvent;
                    break;

                case TerminalMode.MouseReportUtf8:
                    _terminal.GetMouseTracker().Encoding = MouseEncoding.Utf8;
                    break;

                case TerminalMode.MouseReportSgr:
                    _terminal.GetMouseTracker().Encoding = MouseEncoding.SGR;
                    break;

                case TerminalMode.MouseReportUrxvt:
                    _terminal.GetMouseTracker().Encoding = MouseEncoding.URXVT;
                    break;

                case TerminalMode.MouseReportPixel:
                    _terminal.GetMouseTracker().Encoding = MouseEncoding.SGRPixels;
                    break;

                case TerminalMode.EightBitInput:
                    _terminal.EightBitInput = true;
                    break;

                case TerminalMode.NumLock:
                    // NumLock modifier handling - acknowledge but no specific action needed
                    break;

                case TerminalMode.MetaSendsEscape:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} MetaSendsEscape ENABLED (disabling Win32InputMode)");
                    _terminal.MetaSendsEscape = true;
                    // MetaSendsEscape is incompatible with Win32InputMode for Alt key handling
                    // When explicitly requesting ESC+char for meta keys, disable Win32 input
                    _terminal.Win32InputMode = false;
                    break;

                case TerminalMode.AltSendsEscape:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} AltSendsEscape ENABLED (disabling Win32InputMode)");
                    _terminal.AltSendsEscape = true;
                    // AltSendsEscape is incompatible with Win32InputMode for Alt key handling
                    // When explicitly requesting ESC+char for Alt keys, disable Win32 input
                    _terminal.Win32InputMode = false;
                    break;

                case TerminalMode.Win32InputMode:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} Win32InputMode ENABLED (disabling MetaSendsEscape and AltSendsEscape)");
                    _terminal.Win32InputMode = true;
                    // Win32InputMode is incompatible with MetaSendsEscape/AltSendsEscape
                    // When enabling Win32 input mode, disable ESC+char modes
                    _terminal.MetaSendsEscape = false;
                    _terminal.AltSendsEscape = false;
                    break;

                default:
                    XTermTrace.Sink?.Invoke($"Unhandled CSI private terminal mode: {terminalMode}");
                    break;
            }
        }
        else
        {
            // ANSI Modes (SM)
            if (!Enum.IsDefined((TerminalMode)mode) /* generic: no boxing per mode */)
            {
                XTermTrace.Sink?.Invoke($"Unknown CSI terminal mode: {mode}");
                return;
            }

            var terminalMode = (TerminalMode)mode;

            switch (terminalMode)
            {
                case TerminalMode.InsertMode:
                    _terminal.InsertMode = true;
                    break;

                case TerminalMode.AutoWrapMode:
                    _terminal.Options.Wraparound = true;
                    break;

                default:
                    XTermTrace.Sink?.Invoke($"Unhandled CSI terminal mode: {terminalMode}");
                    break;
            }
        }
    }

    private void ResetCSIModeParameters(Params parameters, bool isPrivate)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            var mode = parameters.GetParam(i, 0);
            ResetCSIMode(mode, isPrivate: isPrivate);
        }
    }

    private void ResetCSIMode(int mode, bool isPrivate)
    {
        if (isPrivate)
        {
            // DEC Private Modes (DECRST)
            if (mode == Images.TerminalImages.SixelScrollingMode)
            {
                _terminal.Images.SixelScrolling = true;
                return;
            }
            if (!Enum.IsDefined((TerminalMode)mode) /* generic: no boxing per mode */)
            {
                XTermTrace.Sink?.Invoke($"Unknown private reset terminal mode: {mode}");
                return;
            }

            var terminalMode = (TerminalMode)mode;

            switch (terminalMode)
            {
                case TerminalMode.AppCursorKeys:
                    _terminal.ApplicationCursorKeys = false;
                    break;

                case TerminalMode.InsertMode:
                    // Mode 4: In DEC private mode context, this is SmoothScroll (DECSCLM)
                    // Smooth scroll is acknowledged but has no effect in modern terminals
                    break;

                case TerminalMode.ReverseVideo:
                    _terminal.ReverseVideo = false;
                    break;

                case TerminalMode.Origin:
                    _terminal.OriginMode = false;
                    MoveCursorToHome();
                    break;

                case TerminalMode.Wraparound:
                    // Mode 7: Wraparound mode
                    _terminal.Options.Wraparound = false;
                    break;

                case TerminalMode.AutoRepeat:
                    // Auto repeat is typically always enabled in modern terminals
                    // This mode is acknowledged but has no effect
                    break;

                case TerminalMode.ShowCursor:
                    _terminal.CursorVisible = false;
                    break;

                case TerminalMode.NationalCharset:
                    // National replacement character set mode
                    // Acknowledged but typically no specific action needed for modern use
                    break;

                case TerminalMode.ReverseWraparound:
                    _terminal.ReverseWraparound = false;
                    break;

                case TerminalMode.AppKeypad:
                    _terminal.ApplicationKeypad = false;
                    break;

                case TerminalMode.BracketedPasteMode:
                    _terminal.BracketedPasteMode = false;
                    break;

                // Leaving a nested alternate screen brings the saved one back, with the cursor and
                // attribute it had; only the last one returns to the main screen.
                case TerminalMode.AltBuffer:
                    if (_terminal.TryPopAltScreenLayer() is { } attr47)
                        _curAttr = attr47;
                    else
                        _terminal.SwitchToNormalBuffer();
                    break;

                case TerminalMode.AltBufferCursor:
                    if (_terminal.TryPopAltScreenLayer() is { } attr1047)
                    {
                        _curAttr = attr1047;
                        break;
                    }
                    _terminal.SwitchToNormalBuffer();
                    RestoreCursor();
                    break;

                case TerminalMode.AltBufferFull:
                    if (_terminal.TryPopAltScreenLayer() is { } attr1049)
                    {
                        _curAttr = attr1049;
                        break;
                    }
                    _terminal.SwitchToNormalBuffer();
                    RestoreCursor();
                    // 1049 clears the alternate screen on entry, so nothing in it is owed to the
                    // next program: drop it rather than keep a screen of cells per idle terminal.
                    _terminal.ReleaseAltBuffer();
                    break;

                case TerminalMode.SendFocusEvents:
                    _terminal.SendFocusEvents = false;
                    _terminal.GetMouseTracker().FocusEvents = false;
                    break;

                case TerminalMode.MouseReportClick:
                case TerminalMode.MouseReportNormal:
                case TerminalMode.MouseReportButtonEvent:
                case TerminalMode.MouseReportAnyEvent:
                    _terminal.GetMouseTracker().TrackingMode = MouseTrackingMode.None;
                    break;

                case TerminalMode.MouseReportUtf8:
                case TerminalMode.MouseReportSgr:
                case TerminalMode.MouseReportUrxvt:
                case TerminalMode.MouseReportPixel:
                    _terminal.GetMouseTracker().Encoding = MouseEncoding.Default;
                    break;

                case TerminalMode.EightBitInput:
                    _terminal.EightBitInput = false;
                    break;

                case TerminalMode.NumLock:
                    // NumLock modifier handling - acknowledge but no specific action needed
                    break;

                case TerminalMode.MetaSendsEscape:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} MetaSendsEscape DISABLED");
                    _terminal.MetaSendsEscape = false;
                    break;

                case TerminalMode.AltSendsEscape:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} AltSendsEscape DISABLED");
                    _terminal.AltSendsEscape = false;
                    break;

                case TerminalMode.Win32InputMode:
                    XTermTrace.Sink?.Invoke($">>> Mode {mode} Win32InputMode DISABLED");
                    _terminal.Win32InputMode = false;
                    break;

                default:
                    XTermTrace.Sink?.Invoke($"Unhandled terminal mode: {terminalMode}");
                    break;
            }
        }
        else
        {
            // ANSI Modes (RM)
            if (!Enum.IsDefined((TerminalMode)mode) /* generic: no boxing per mode */)
            {
                XTermTrace.Sink?.Invoke($"Unknown CSI reset terminal mode: {mode}");
                return;
            }

            var terminalMode = (TerminalMode)mode;

            switch (terminalMode)
            {
                case TerminalMode.InsertMode:
                    _terminal.InsertMode = false;
                    break;

                case TerminalMode.AutoWrapMode:
                    _terminal.Options.Wraparound = false;
                    break;

                default:
                    XTermTrace.Sink?.Invoke($"Unhandled CSI reset terminal mode: {terminalMode}");
                    break;
            }
        }
    }

    // ESC Handler Implementations

    private void IndexDown()
    {
        if (_buffer.Y == _buffer.ScrollBottom)
        {
            _buffer.ScrollUp(1);
        }
        else
        {
            _buffer.SetCursor(_buffer.X, _buffer.Y + 1);
        }
    }

    private void NextLine()
    {
        IndexDown();
        _buffer.SetCursor(0, _buffer.Y);
    }

    private void ReverseIndex()
    {
        if (_buffer.Y == _buffer.ScrollTop)
        {
            _buffer.ScrollDown(1);
        }
        else
        {
            _buffer.SetCursor(_buffer.X, _buffer.Y - 1);
        }
    }

    private void ResetTerminal()
    {
        _terminal.Reset();
        _terminal.RaiseFullReset();
    }

    private void SelectCursorStyle(Params parameters)
    {
        // DECSCUSR - Select Cursor Style (CSI Ps SP q)
        var ps = parameters.GetParam(0, 1);

        CursorStyle style;
        bool blink;

        switch (ps)
        {
            case 0:
            case 1:
                style = CursorStyle.Block;
                blink = true;
                break;
            case 2:
                style = CursorStyle.Block;
                blink = false;
                break;
            case 3:
                style = CursorStyle.Underline;
                blink = true;
                break;
            case 4:
                style = CursorStyle.Underline;
                blink = false;
                break;
            case 5:
                style = CursorStyle.Bar;
                blink = true;
                break;
            case 6:
                style = CursorStyle.Bar;
                blink = false;
                break;
            default:
                // Unsupported value - ignore
                return;
        }

        _terminal.CursorShape = ps;
        _terminal.SetCursorStyle(style, blink);
    }

    private void SaveCursor()
    {
        _buffer.SavedCursorState.X = _buffer.X;
        _buffer.SavedCursorState.Y = _buffer.Y;
        _buffer.SavedCursorState.Attr = _curAttr;
        _buffer.SavedCursorState.IsSet = true;
    }

    private void RestoreCursor()
    {
        _buffer.SetCursor(_buffer.SavedCursorState.X, _buffer.SavedCursorState.Y);
        _curAttr = _buffer.SavedCursorState.Attr;
    }

    // Utility Methods

    private int GetStringCellWidth(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        bool supportsComplexEmoji = true;
        ushort width = 0;
        ushort lastWidth = 0;
        int regionalRuneCount = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int runeWidth = UnicodeCalculator.GetWidth(rune);
            if (runeWidth >= 0)
            {
                if (rune.Value == Emoji.ZeroWidthJoiner || rune.Value == Emoji.ObjectReplacementCharacter)
                {
                    if (supportsComplexEmoji)
                        width -= lastWidth;
                    else
                        // we return the first emoji as the result because terminal doesn't support chaining them
                        break;
                }
                else if (rune.Value == Codepoints.VariationSelectors.EmojiSymbol &&
                         lastWidth == 1)
                {
                    // adjust for the emoji presentation, which is width 2
                    width++;
                    lastWidth = 2;
                }
                else if (rune.Value == Codepoints.VariationSelectors.TextSymbol &&
                         lastWidth == 2)
                {
                    // adjust for the text presentation, which is width 1
                    width--;
                    lastWidth = 1;
                }
                else if (lastWidth > 0 &&
                         (rune.Value >= Emoji.SkinTones.Light && rune.Value <= Emoji.SkinTones.Dark ||
                          rune.Value == Codepoints.Keycap))
                {
                    // Emoji modifier (skin tone) or keycap extender should continue current glyph

                    // else: combining � ignore
                }
                // regional indicator symbols
                else if (rune.Value >= 0x1F1E6 && rune.Value <= 0x1F1FF)
                {
                    regionalRuneCount++;
                    if (regionalRuneCount % 2 == 0)
                        // every pair of regional indicator symbols form a single glyph
                        width += (ushort)runeWidth;
                    // If the last rune is a regional indicator symbol, continue the current glyph
                }
                else
                {
                    width += (ushort)runeWidth;
                }


                if (runeWidth > 0) lastWidth = (ushort)runeWidth;
            }
            // Control chars return as width < 0
            else
            {
                if (rune.Value == 0x9 /* tab */)
                {
                    // Avalonia uses hard coded 4 spaces for tabs (NOT column based tabstops), this may change in the future
                    width += 4;
                    lastWidth = 4;
                }
                else if (rune.Value == '\n')
                {
                    width += 1;
                    lastWidth = 1;
                }
            }
        }

        return width;
    }

    public void SetBuffer(Buffer.TerminalBuffer buffer)
    {
        _buffer = buffer;
    }
}
