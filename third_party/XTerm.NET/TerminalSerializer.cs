using System.Text;
using XTerm.Buffer;

namespace XTerm;

/// <summary>
/// Options for <see cref="TerminalSerializer"/>.
/// </summary>
public sealed class TerminalSerializeOptions
{
    /// <summary>
    /// How many scrollback lines to include above the visible screen. 0 serializes the screen
    /// only. Capped at the buffer's actual scrollback.
    /// </summary>
    public int ScrollbackLines { get; set; }

    /// <summary>
    /// Emit the modes that survive a repaint but are invisible in it — cursor visibility,
    /// application cursor keys, bracketed paste, origin mode, reverse video.
    ///
    /// <para>
    /// On by default, and it matters more than it looks: a screen restored without them renders
    /// correctly and then behaves wrongly. Bracketed paste missing means a paste is interpreted
    /// as keystrokes; application-cursor-keys missing means arrow keys stop working in the very
    /// full-screen programs this is for.
    /// </para>
    /// </summary>
    public bool IncludeModes { get; set; } = true;

    /// <summary>Emit an OSC 0 title sequence when the terminal has a title.</summary>
    public bool IncludeTitle { get; set; } = true;

    /// <summary>
    /// Emit palette and default-colour changes the program made (OSC 4, 10, 11, 12). Without them a
    /// reattach repaints the right cells in the wrong colours.
    /// </summary>
    public bool IncludeColors { get; set; } = true;

    /// <summary>
    /// Emit the mouse-reporting modes the program enabled (9, 1000, 1002, 1003 and the 1005 / 1006
    /// / 1015 / 1016 encodings). Off by default.
    ///
    /// <para>
    /// A receiver that does not handle mouse reports and is given these anyway turns every click
    /// and wheel into escape sequences typed into the program as text. So the caller opts in, and
    /// should only when the snapshot goes to the same kind of client the program's own output does —
    /// the terminal that would have received the program's DECSET live. Without them a full-screen
    /// program (lazygit, btop, yazi, neovim) loses its mouse on every reattach: it set the mode once
    /// at startup and has no reason to set it again.
    /// </para>
    /// </summary>
    public bool IncludeMouseModes { get; set; }

    /// <summary>
    /// While an alternate screen is up, paint the normal screen (with its scrollback) first, then
    /// enter the alternate screen and paint it. Off by default: only the alternate screen is sent.
    ///
    /// <para>
    /// A receiver given only the alternate screen has an empty normal screen behind it, so when the
    /// full-screen program exits the shell's prompt and history are gone from it. That is what a
    /// repaint after a nested alternate screen's exit would do to the window every time
    /// (Terminal.AltScreenStack.cs), and what a reattach in the middle of vim did already. The
    /// normal screen's cursor is placed before the switch, so the program's own <c>CSI ? 1049 l</c>
    /// returns the receiver's cursor to it.
    /// </para>
    /// </summary>
    public bool IncludeNormalUnderAlternate { get; set; }
}

/// <summary>
/// Renders a <see cref="Terminal"/>'s current state as a string of escape sequences that
/// reproduces it when written to another terminal.
/// </summary>
/// <remarks>
/// <para>
/// This is the counterpart to feeding a terminal: it answers "what does this look like now" in a
/// form any terminal can consume. It is what a detach/reattach model needs. Replaying the original
/// byte stream is not equivalent — it costs time proportional to history rather than to the
/// screen, it can begin mid-escape-sequence if the history was trimmed, and for a full-screen
/// program the history is not the state at all. tmux takes the same approach: it keeps a screen
/// and paints it on attach rather than replaying what the program once wrote.
/// </para>
/// <para>
/// The output is deliberately plain: SGR, cursor positioning, and the handful of DEC private modes
/// that outlive a repaint. No terminfo, no capability negotiation — every sequence used here is
/// understood by xterm, and by xterm.js.
/// </para>
/// <para>
/// Modelled on xterm.js's SerializeAddon, and the same caveats apply: this reproduces what the
/// terminal <em>shows</em>, not the program's own notion of state. A program that tracks its
/// cursor independently may still want a repaint trigger.
/// </para>
/// </remarks>
public static class TerminalSerializer
{
    private const string Esc = "";
    private const string Csi = Esc + "[";

    /// <summary>
    /// Serializes <paramref name="terminal"/> to a replayable escape-sequence string.
    /// </summary>
    public static string Serialize(Terminal terminal, TerminalSerializeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        options ??= new TerminalSerializeOptions();

        var sb = new StringBuilder(terminal.Cols * terminal.Rows * 2);

        // Start from a known state. Without the reset, leftover attributes on the receiving
        // terminal bleed into the first cells we write.
        sb.Append(Csi).Append("0m");

        // Colours first, so the cells below are painted against the palette they were drawn with.
        // Ahead of everything else (they are terminal-wide), so the normal screen below an
        // alternate one is painted with them too.
        var alternate = terminal.IsAlternateBufferActive;
        if (options.IncludeColors && alternate && options.IncludeNormalUnderAlternate)
            SerializeColors(terminal, sb);

        // The normal screen under the alternate one, cursor placed, before the switch saves it.
        if (alternate && options.IncludeNormalUnderAlternate && terminal.NormalBuffer is { } normal)
            SerializeBuffer(terminal, normal, sb, options);

        // The alternate buffer must be entered BEFORE its content is written, or the content
        // lands in the normal buffer and is then hidden by the switch. 1049 is the composite
        // (save cursor + switch + clear) that every modern full-screen program uses.
        if (alternate)
            sb.Append(Csi).Append("?1049h");
        // The switch keeps the cursor where the normal screen left it; the alternate screen's rows
        // are written from the top.
        if (alternate && options.IncludeNormalUnderAlternate && terminal.NormalBuffer is not null)
            sb.Append(Csi).Append('H');

        if (options.IncludeColors && !(alternate && options.IncludeNormalUnderAlternate))
            SerializeColors(terminal, sb);

        SerializeBuffer(terminal, terminal.Buffer, sb, options);

        if (options.IncludeModes)
            SerializeModes(terminal, sb, options);

        if (options.IncludeTitle && !string.IsNullOrEmpty(terminal.Title))
        {
            // OSC 0 sets both icon name and window title, terminated with BEL for the widest
            // acceptance (ST is correct but less universally handled).
            sb.Append(Esc).Append("]0;").Append(terminal.Title).Append('');
        }

        return sb.ToString();
    }

    /// <summary>
    /// The last <paramref name="maxRows"/> rows of the NORMAL screen and its scrollback as text and SGR alone, also while an
    /// alternate screen is up (local, not in the fork): what a person read, for a place that must not act on it. No cursor
    /// position, modes, title, colours of the palette, links, prompt marks or images. Every row starts from and ends in the
    /// default attributes, so rows can be dropped from the front. Blank rows at the end are left out; empty when all are.
    /// </summary>
    public static string SerializePastRows(Terminal terminal, int maxRows)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        var buffer = terminal.IsAlternateBufferActive ? terminal.NormalBuffer : terminal.Buffer;
        if (buffer is null || maxRows <= 0) return string.Empty;
        var lines = buffer.Lines;
        var last = Math.Min(buffer.YBase + terminal.Rows, lines.Length) - 1;
        while (last >= 0 && (lines[last] is not { } blank || blank.GetTrimmedLength() == 0)) last--;

        var sb = new StringBuilder();
        for (var row = Math.Max(0, last - maxRows + 1); row <= last; row++)
        {
            if (lines[row] is not { } line) continue;
            // A continuation follows its line without a break, as in SerializeBuffer, or another width would show two lines.
            if (sb.Length > 0 && !line.IsWrapped) sb.Append("\r\n");
            var continues = row < last && lines[row + 1]?.IsWrapped == true;
            var current = AttributeData.Default;
            string? noLink = null;
            WriteLineCells(line, sb, ref current, ref noLink, continues ? terminal.Cols : line.GetTrimmedLength(), links: false);
            if (!current.Equals(AttributeData.Default)) sb.Append(Csi).Append("0m");
        }
        return sb.ToString();
    }

    private static void SerializeColors(Terminal terminal, StringBuilder sb)
    {
        static string Spec(int rgb) =>
            $"rgb:{(rgb >> 16) & 0xFF:x2}/{(rgb >> 8) & 0xFF:x2}/{rgb & 0xFF:x2}";

        foreach (var (index, rgb) in terminal.PaletteOverrides)
            sb.Append(Esc).Append("]4;").Append(index).Append(';').Append(Spec(rgb)).Append('\a');
        if (terminal.ForegroundOverride is { } fg)
            sb.Append(Esc).Append("]10;").Append(Spec(fg)).Append('\a');
        if (terminal.BackgroundOverride is { } bg)
            sb.Append(Esc).Append("]11;").Append(Spec(bg)).Append('\a');
        if (terminal.CursorColorOverride is { } cur)
            sb.Append(Esc).Append("]12;").Append(Spec(cur)).Append('\a');
    }

    private static void SerializeBuffer(Terminal terminal, Buffer.TerminalBuffer buffer, StringBuilder sb,
        TerminalSerializeOptions options)
    {
        var lines = buffer.Lines;

        // YBase is the first visible row's index in the line list; everything above it is
        // scrollback. Clamp the request to what actually exists.
        var scrollback = Math.Clamp(options.ScrollbackLines, 0, buffer.YBase);
        var firstRow = buffer.YBase - scrollback;
        var lastRow = buffer.YBase + terminal.Rows - 1;

        // Never read past the end: a buffer that has not yet filled its rows has fewer lines
        // than YBase + Rows.
        if (lastRow >= lines.Length)
            lastRow = lines.Length - 1;

        var current = AttributeData.Default;
        string? openLink = null;
        var firstLine = true;

        for (var row = firstRow; row <= lastRow; row++)
        {
            var line = lines[row];
            if (line is null)
                continue;

            // A wrapped line is the continuation of the one above: the terminal produced it by
            // running past the right margin, and it must be reproduced the same way. Emitting a
            // newline here would turn one logical line into two, which is visible the moment the
            // receiving terminal is a different width.
            if (!firstLine && !line.IsWrapped)
            {
                // xterm.js fills a row that scrolls in with the active background, so none may be active here.
                if (HasBackground(current))
                {
                    sb.Append(Csi).Append("0m");
                    current = AttributeData.Default;
                }
                sb.Append("\r\n");
            }
            firstLine = false;

            // OSC 133;A: the shell's prompt starts on this line. Emitted ahead of the cells, so the
            // receiving terminal marks the same row.
            if (line.IsPromptStart)
            {
                sb.Append(Esc).Append("]133;A\a");
                // A finished command ends with D (with its code when the shell gave one); a bare D for
                // one that gave none keeps the receiver from stamping a later command's status on it.
                // A command still running is left open for the live D.
                if (line.ExitStatus is { } status)
                    sb.Append(Esc).Append("]133;D;").Append(status).Append('\a');
                else if (!line.AwaitingStatus)
                    sb.Append(Esc).Append("]133;D\a");
            }

            // A line whose SUCCESSOR is a continuation must be emitted at full width. Trimming
            // its trailing blanks would delete characters that are part of the logical line —
            // a space landing exactly on the right margin disappears, and the next row's text
            // butts straight up against the previous word.
            var continues = row + 1 <= lastRow
                            && row + 1 < lines.Length
                            && lines[row + 1]?.IsWrapped == true;

            if (continues)
            {
                WriteLineCells(line, sb, ref current, ref openLink, terminal.Cols);
                continue;
            }

            var written = WrittenLength(line);
            WriteLineCells(line, sb, ref current, ref openLink, written);
            EraseTrailingBlanks(line, sb, ref current, written);
        }

        // Close a link left open at the end of the region, or everything the program writes
        // afterwards silently becomes part of it.
        if (openLink is not null)
        {
            AppendHyperlink(sb, null);
            openLink = null;
        }

        // Reset attributes before positioning so the cursor does not inherit the last cell's
        // colours for whatever the program writes next.
        if (!current.Equals(AttributeData.Default))
        {
            sb.Append(Csi).Append("0m");
            current = AttributeData.Default;
        }

        // Inline images go on top of the text they sit over, so after it (local, not in the fork).
        SerializeImages(terminal, buffer, sb, ref current);

        // CUP is 1-based. Y is relative to the visible screen, which is what we just painted.
        sb.Append(Csi).Append(buffer.Y + 1).Append(';').Append(buffer.X + 1).Append('H');
    }

    /// <summary>
    /// Re-emits the inline images visible on the active screen, each at the cell its tiles say it
    /// is anchored to, then repaints the cells inside an image that no longer carry its tile (text
    /// written over part of a picture), because drawing the image again put the tile back there.
    /// </summary>
    /// <remarks>
    /// An image is re-emitted only when the receiver will place it exactly where it is: its
    /// sequence was kept (<see cref="Images.TerminalImages.MaxCaptureBytes"/>), the cell size is
    /// the one it was placed with, and its whole top-left is on screen with every row below
    /// fitting (a scrolling image), or it is still at the top-left (a non-scrolling one, sent
    /// inside <c>CSI ?80h</c> … <c>CSI ?80l</c>). An image whose top has scrolled off is not
    /// redrawn — see EMULATOR-GAPS.md.
    /// </remarks>
    private static void SerializeImages(Terminal terminal, Buffer.TerminalBuffer buffer, StringBuilder sb,
        ref AttributeData current)
    {
        var images = terminal.Images;
        if (images.All.Count == 0 || !images.HasCellSize)
            return;

        var lines = buffer.Lines;
        var top = buffer.YBase;
        var rows = terminal.Rows;
        var cols = terminal.Cols;
        var layer = terminal.ImageLayerOf(buffer);

        // Where each image's tiles are first seen on screen (scanned once for all of them).
        var first = new Dictionary<int, (int Row, int Col, int Tile)>();
        for (var r = 0; r < rows && top + r < lines.Length; r++)
        {
            var line = lines[top + r];
            if (line is null || !line.HasImageTiles) continue;
            for (var c = 0; c < cols && c < line.Length; c++)
            {
                var tile = line.GetImageTile(c);
                if (tile == 0) continue;
                var id = Images.ImageTile.ImageId(tile);
                if (!first.ContainsKey(id))
                    first[id] = (r, c, Images.ImageTile.TileIndex(tile));
            }
        }
        if (first.Count == 0)
            return;

        // Receiver-side tile per cell after the re-emission: the last emitted image wins.
        Dictionary<(int, int), long>? expected = null;
        foreach (var image in images.All)
        {
            if (image.Sequence is null || image.Layer != layer) continue;
            if (image.CellWidth != images.CellWidth || image.CellHeight != images.CellHeight) continue;
            if (!first.TryGetValue(image.Id, out var seen)) continue;

            var row0 = seen.Row - seen.Tile / image.Cols;
            var col0 = seen.Col - seen.Tile % image.Cols;
            if (image.Scrolling)
            {
                if (row0 < 0 || row0 + image.Rows - 1 > rows - 1 || col0 < 0 || col0 >= cols) continue;
            }
            else if (row0 != 0 || col0 != 0)
            {
                continue;
            }

            sb.Append(Csi).Append(row0 + 1).Append(';').Append(col0 + 1).Append('H');
            if (!image.Scrolling) sb.Append(Csi).Append("?80h");
            foreach (var b in image.Sequence) sb.Append((char)b);
            if (!image.Scrolling) sb.Append(Csi).Append("?80l");

            expected ??= new Dictionary<(int, int), long>();
            for (var i = 0; i < image.Rows && row0 + i < rows; i++)
                for (var j = 0; j < image.Cols && col0 + j < cols; j++)
                    expected[(row0 + i, col0 + j)] = Images.ImageTile.Pack(image.Id, i * image.Cols + j);
        }
        if (expected is null)
            return;

        foreach (var ((r, c), tile) in expected)
        {
            var line = top + r < lines.Length ? lines[top + r] : null;
            if (line is null || line.GetImageTile(c) == tile) continue;
            var col = c;
            if (line[col].Width == 0 && col > 0) col--; // a wide character's second half: repaint its head
            var cell = line[col];
            sb.Append(Csi).Append(r + 1).Append(';').Append(col + 1).Append('H');
            if (!cell.Attributes.Equals(current))
            {
                AppendSgr(sb, cell.Attributes);
                current = cell.Attributes;
            }
            var link = line.GetHyperlink(col);
            if (link is not null) AppendHyperlink(sb, link);
            sb.Append(cell.Content.Length > 0 ? cell.Content : " ");
            if (link is not null) AppendHyperlink(sb, null);
        }
        if (!current.Equals(AttributeData.Default))
        {
            sb.Append(Csi).Append("0m");
            current = AttributeData.Default;
        }
    }

    /// <summary>
    /// How many columns of a line that ends its logical line are sent as characters: up to the last cell with a glyph, or the
    /// last blank that shows an attribute only a printed cell has (an erase keeps the background and nothing else).
    /// </summary>
    private static int WrittenLength(BufferLine line)
    {
        var trimmed = line.GetTrimmedLength();
        for (var col = line.Length - 1; col >= trimmed; col--)
        {
            var attr = line[col].Attributes;
            if (attr.IsInverse() || attr.GetUnderlineStyle() != 0 || attr.IsStrikethrough() || attr.IsOverline())
                return col + 1;
        }
        // A continuation row without a character would not make the receiver wrap, and all below it would move up a row.
        return trimmed == 0 && line.IsWrapped ? 1 : trimmed;
    }

    /// <summary>
    /// Repaints the background of the blanks after column <paramref name="from"/> with ECH.
    /// </summary>
    /// <remarks>
    /// Not as spaces: xterm.js counts a space as content and an erased cell not, so after a narrower width a status bar of
    /// spaces would take two rows in the window and one here (<see cref="BufferLine.GetTrimmedLength"/>).
    /// </remarks>
    private static void EraseTrailingBlanks(BufferLine line, StringBuilder sb, ref AttributeData current, int from)
    {
        // The second half of a wide character counts as a blank, and the receiver's cursor is already past it.
        if (from > 0 && line[from - 1].Width == 2) from++;

        // A receiver that wrapped into this row may have filled it with its first cell's background (see the line break in
        // SerializeBuffer), so there the blanks without a colour are erased too.
        var end = line.Length;
        if (!(line.IsWrapped && HasBackground(line[0].Attributes)))
            while (end > from && !HasBackground(line[end - 1].Attributes)) end--;

        for (var col = from; col < end;)
        {
            var attr = line[col].Attributes;
            var next = col + 1;
            while (next < end && line[next].Attributes.Equals(attr)) next++;

            if (!attr.Equals(current))
            {
                AppendSgr(sb, attr);
                current = attr;
            }
            sb.Append(Csi).Append(next - col).Append('X');
            // ECH leaves the cursor where it is.
            if (next < end) sb.Append(Csi).Append(next - col).Append('C');
            col = next;
        }
    }

    private static bool HasBackground(AttributeData attr) =>
        attr.GetBgColorMode() != AttributeData.Default.GetBgColorMode() || attr.GetBgColor() != AttributeData.Default.GetBgColor();

    /// <summary>Writes the first <paramref name="length"/> columns of a line as characters, blanks as spaces.</summary>
    private static void WriteLineCells(
        BufferLine line, StringBuilder sb, ref AttributeData current, ref string? openLink,
        int length, bool links = true)
    {
        for (var col = 0; col < length; col++)
        {
            var cell = line[col];

            // The second half of a wide character occupies a cell but must not be written; the
            // terminal advances two columns when it renders the first half.
            if (cell.Width == 0)
                continue;

            if (!cell.Attributes.Equals(current))
            {
                AppendSgr(sb, cell.Attributes);
                current = cell.Attributes;
            }

            // OSC 8 runs are opened and closed around the cells that carry a target. Compared by
            // value, not reference: a run re-opened with the same URL should not be split, and
            // two adjacent runs to different URLs must not be merged.
            // The link is the line's, keyed by column (see BufferCell's remarks).
            var link = links ? line.GetHyperlink(col) : null;
            if (link != openLink)
            {
                AppendHyperlink(sb, link);
                openLink = link;
            }

            sb.Append(cell.Content.Length > 0 ? cell.Content : " ");
        }
    }

    /// <summary>
    /// Opens an OSC 8 hyperlink run, or closes the open one when <paramref name="url"/> is null.
    /// </summary>
    /// <remarks>
    /// The empty <c>params</c> field is deliberate. An <c>id=</c> would let a terminal treat
    /// split runs as one link for hover highlighting, but ids are only meaningful within a single
    /// stream and inventing them here could collide with ids the program is already using. Every
    /// terminal that supports OSC 8 accepts the id-less form.
    ///
    /// <para>Terminated with ST (ESC \) rather than BEL: OSC 8 URLs may contain characters that
    /// make BEL termination ambiguous, and ST is what the specification uses.</para>
    /// </remarks>
    private static void AppendHyperlink(StringBuilder sb, string? url)
    {
        sb.Append(Esc).Append("]8;;").Append(url ?? string.Empty).Append(Esc).Append('\\');
    }

    /// <summary>
    /// Emits a full SGR sequence for <paramref name="attr"/>.
    /// </summary>
    /// <remarks>
    /// Absolute, not a diff against the previous attributes: it opens with a reset. Diffing would
    /// produce shorter output but has to get every "turn this off" code right (and several have
    /// no reliable single-attribute reset across terminals). For a screen-sized payload the
    /// saving is not worth the class of bug it invites.
    /// </remarks>
    private static void AppendSgr(StringBuilder sb, AttributeData attr)
    {
        sb.Append(Csi).Append('0');

        if (attr.IsBold()) sb.Append(";1");
        if (attr.IsDim()) sb.Append(";2");
        if (attr.IsItalic()) sb.Append(";3");
        // Underline styles in the colon form (4:3 curly, ...), which is what the renderers
        // parse; plain single underline stays ";4".
        var underline = attr.GetUnderlineStyle();
        if (underline == AttributeData.UnderlineSingle) sb.Append(";4");
        else if (underline != 0) sb.Append(";4:").Append(underline);
        if (attr.IsBlink()) sb.Append(";5");
        if (attr.IsInverse()) sb.Append(";7");
        if (attr.IsInvisible()) sb.Append(";8");
        if (attr.IsStrikethrough()) sb.Append(";9");
        if (attr.IsOverline()) sb.Append(";53");

        AppendColor(sb, attr.GetFgColorMode(), attr.GetFgColor(), isForeground: true);
        AppendColor(sb, attr.GetBgColorMode(), attr.GetBgColor(), isForeground: false);
        AppendUnderlineColor(sb, attr);

        sb.Append('m');
    }

    /// <summary>
    /// SGR 58 in the ITU T.416 colon form (<c>58:5:n</c>, <c>58:2::r:g:b</c>): the form the
    /// standard defines for it, and the one xterm.js and this emulator parse.
    /// </summary>
    private static void AppendUnderlineColor(StringBuilder sb, AttributeData attr)
    {
        var color = attr.GetUnderlineColor();
        switch (attr.GetUnderlineColorMode())
        {
            case AttributeData.UnderlineColorPalette:
                sb.Append(";58:5:").Append(color);
                break;
            case AttributeData.UnderlineColorRgb:
                sb.Append(";58:2::").Append((color >> 16) & 0xFF).Append(':')
                  .Append((color >> 8) & 0xFF).Append(':').Append(color & 0xFF);
                break;
        }
    }

    /// <summary>
    /// Appends the colour parameters for one channel.
    /// </summary>
    /// <remarks>
    /// Mirrors how InputHandler stores colours: mode 0 is a palette index where 256 means
    /// "default foreground" and 257 means "default background" (the sentinels SGR 39 / 49 set),
    /// and mode 1 is 24-bit RGB packed as 0xRRGGBB. Getting these sentinels wrong is invisible on
    /// a dark theme and glaring on a light one, because "default" silently becomes colour 0.
    /// </remarks>
    private static void AppendColor(StringBuilder sb, int mode, int color, bool isForeground)
    {
        const int defaultFg = 256;
        const int defaultBg = 257;
        const int rgbMode = 1;

        if (mode == rgbMode)
        {
            var r = (color >> 16) & 0xFF;
            var g = (color >> 8) & 0xFF;
            var b = color & 0xFF;
            sb.Append(isForeground ? ";38;2;" : ";48;2;")
              .Append(r).Append(';').Append(g).Append(';').Append(b);
            return;
        }

        // Palette. The default sentinels need nothing: the leading reset already selected them.
        if (isForeground && color == defaultFg) return;
        if (!isForeground && color == defaultBg) return;

        if (color < 8)
            sb.Append(';').Append((isForeground ? 30 : 40) + color);
        else if (color < 16)
            sb.Append(';').Append((isForeground ? 90 : 100) + (color - 8));
        else
            sb.Append(isForeground ? ";38;5;" : ";48;5;").Append(color);
    }

    /// <summary>
    /// Emits the modes that a repaint does not carry, after the cells and the cursor position.
    /// </summary>
    /// <remarks>
    /// Only modes whose state is observable and restorable are emitted. Mouse tracking only with
    /// <see cref="TerminalSerializeOptions.IncludeMouseModes"/> (see there for why).
    /// </remarks>
    private static void SerializeModes(Terminal terminal, StringBuilder sb, TerminalSerializeOptions options)
    {
        // 25 — cursor visibility. Emitted in both directions: a full-screen program that hid the
        // cursor must not get it back on reattach.
        sb.Append(Csi).Append(terminal.CursorVisible ? "?25h" : "?25l");

        if (terminal.ApplicationCursorKeys) sb.Append(Csi).Append("?1h");
        if (terminal.BracketedPasteMode) sb.Append(Csi).Append("?2004h");
        if (terminal.ReverseVideo) sb.Append(Csi).Append("?5h");
        if (terminal.InsertMode) sb.Append(Csi).Append("4h");
        // 1004 — focus reporting. A program that asked for it (vim's autoread, tmux, neovim)
        // otherwise never hears of focus changes again after a reattach.
        if (terminal.SendFocusEvents) sb.Append(Csi).Append("?1004h");
        // DECKPAM — application keypad (ESC =). The keypad sends different bytes in it.
        if (terminal.ApplicationKeypad) sb.Append(Esc).Append('=');
        // DECSCUSR — the cursor shape the program chose (vim's insert-mode bar). Only when it chose
        // one: 0 means "the renderer's own default", which is not ours to override.
        if (terminal.CursorShape is > 0 and <= 6) sb.Append(Csi).Append(terminal.CursorShape).Append(" q");

        if (options.IncludeMouseModes)
        {
            switch (terminal.MouseTrackingMode)
            {
                case Input.MouseTrackingMode.X10: sb.Append(Csi).Append("?9h"); break;
                case Input.MouseTrackingMode.VT200: sb.Append(Csi).Append("?1000h"); break;
                case Input.MouseTrackingMode.ButtonEvent: sb.Append(Csi).Append("?1002h"); break;
                case Input.MouseTrackingMode.AnyEvent: sb.Append(Csi).Append("?1003h"); break;
            }
            switch (terminal.MouseEncoding)
            {
                case Input.MouseEncoding.Utf8: sb.Append(Csi).Append("?1005h"); break;
                case Input.MouseEncoding.SGR: sb.Append(Csi).Append("?1006h"); break;
                case Input.MouseEncoding.URXVT: sb.Append(Csi).Append("?1015h"); break;
                case Input.MouseEncoding.SGRPixels: sb.Append(Csi).Append("?1016h"); break;
            }
        }

        // DECSET 80 — the image addon's sixel scrolling off. Emitted after the images, which set
        // their own mode around each one.
        if (!terminal.Images.SixelScrolling) sb.Append(Csi).Append("?80h");

        // Kitty keyboard protocol flags, as a push: the receiver's stack then holds one entry, so
        // the program's own pop on exit returns it to none. Emitted after ?1049h (at the top of the
        // snapshot), so it lands on the screen it belongs to.
        var kitty = terminal.KittyKeyboard.Flags;
        if (kitty != 0) sb.Append(Csi).Append('>').Append(kitty).Append('u');

        // DECSTBM and DECOM both move the cursor home, so they come last and the cursor is placed
        // again after them. With origin mode on, CUP is relative to the top margin.
        var buffer = terminal.Buffer;
        var regionSet = buffer.ScrollTop != 0 || buffer.ScrollBottom != terminal.Rows - 1;
        if (regionSet || terminal.OriginMode)
        {
            if (regionSet)
                sb.Append(Csi).Append(buffer.ScrollTop + 1).Append(';').Append(buffer.ScrollBottom + 1).Append('r');
            if (terminal.OriginMode)
                sb.Append(Csi).Append("?6h");
            var row = terminal.OriginMode ? buffer.Y - buffer.ScrollTop : buffer.Y;
            sb.Append(Csi).Append(row + 1).Append(';').Append(buffer.X + 1).Append('H');
        }
    }
}
