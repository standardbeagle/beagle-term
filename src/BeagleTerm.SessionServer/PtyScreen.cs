using System.Text;
using System.Text.Json.Serialization;
using XTerm.Buffer;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A run of cells on one preview row that share a style. Colours are left for the client to resolve
/// against ITS theme: a palette index (0-255) is sent as an integer, a true colour (or a palette entry
/// the program redefined with OSC 4) as "#rrggbb", and the default as absent.
/// </summary>
/// <param name="Attrs">Bit set: 1 bold, 2 dim, 4 italic, 8 underline, 16 inverse, 32 strikethrough, 64 invisible.</param>
internal sealed record PreviewRun(
    [property: JsonPropertyName("t")] string Text,
    [property: JsonPropertyName("fg"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Fg,
    [property: JsonPropertyName("bg"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Bg,
    [property: JsonPropertyName("a"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Attrs)
{
    /// <summary>
    /// The run's OSC 8 hyperlink target ("Click here to sign in"), when the program drew one and it is a web
    /// address (<see cref="PtyScreen.WebHref"/>); absent otherwise. What lets a client that has no emulator (the
    /// phone's watch) open the link a desktop terminal would.
    /// </summary>
    [JsonPropertyName("href"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Href { get; init; }
}

/// <summary>The visible panel with its geometry, its plain text, and the same rows as styled runs.</summary>
/// <param name="Foreground">The default foreground the program set with OSC 10, or null.</param>
/// <param name="Background">The default background the program set with OSC 11, or null.</param>
internal sealed record ScreenViewport(
    int Cols, int Rows, string[] Lines, PreviewRun[][] Runs, string? Foreground, string? Background);

/// <summary>
/// A PTY's screen as the server sees it: a terminal emulator fed from the same bytes the client
/// receives, so the daemon can answer "what does this look like now" without a client attached.
///
/// <para>
/// This is the tmux model. A byte ring can only answer "what went past", which is the wrong
/// question for a reattach: replay costs time proportional to history, can begin mid-escape-
/// sequence once the ring evicts its head, and for a full-screen program the history is thousands
/// of redraws of which only the last matters. A screen answers the right question in screen-sized
/// output.
/// </para>
/// <para>
/// Shared by both PTY id-spaces — <c>ManagedSession</c> (<c>session.*</c>) and
/// <c>ManagedProcess</c> (<c>process.*</c>) — so the two cannot drift into different answers for
/// the same contract, which is exactly what happened when only one of them had an emulator.
/// </para>
/// <para>
/// <b>Not thread-safe.</b> The owner serializes access under the same lock that guards its output
/// buffer, so a snapshot taken during an attach cannot observe a half-applied chunk. Every method
/// here assumes that lock is already held.
/// </para>
/// </summary>
internal sealed class PtyScreen
{
    /// <summary>
    /// Scrollback retained per PTY, in lines.
    ///
    /// <para>
    /// Costs memory per SESSION, so it is deliberately modest: a cell carries content, width,
    /// attributes and a hyperlink reference, and a user can leave many terminals detached. The
    /// visible screen is always retained in full; this only bounds how far back a reattached
    /// client can scroll. A setting (<see cref="Settings.ServerSettings.ScreenScrollback"/>) for anyone trading memory for history.
    /// </para>
    /// </summary>
    internal static int ScrollbackLines => Settings.ServerSettings.Current.ScreenScrollback;

    /// <summary>What this screen was made with; a setting changed since is for new ones.</summary>
    internal int Scrollback { get; } = ScrollbackLines;

    private readonly XTerm.Terminal _terminal;
    private readonly XTerm.TerminalByteFeed _feed;
    private readonly string _ownerId;
    /// <summary>To this screen's own terminal, which goes when it does.</summary>
    private readonly BeagleTerm.Utilities.EventSubscriptionTracker _subscriptions = new();

    /// <param name="ownerId">Session or process id, used only to attribute log lines.</param>
    public PtyScreen(string ownerId, int cols, int rows)
    {
        _ownerId = ownerId;
        _terminal = new XTerm.Terminal(new XTerm.Options.TerminalOptions
        {
            Scrollback = Scrollback,
        });
        // The RPC boundary rejects out-of-range geometry; this is the backstop for any path that
        // reaches here without it, so the emulator never allocates an unbounded grid.
        if (!TerminalGeometry.IsValid(cols, rows)) (cols, rows) = (80, 24);
        _terminal.Resize(cols, rows);
        _feed = new XTerm.TerminalByteFeed(_terminal);
        _terminal.OscReceived += payload => OscObserver?.Invoke(payload);
        EventHandler rang = (_, _) => BellObserver?.Invoke();
        _subscriptions.Track(() => _terminal.BellRang += rang, () => _terminal.BellRang -= rang);
        EventHandler<XTerm.Events.TerminalEvents.DataEventArgs> answered = (_, e) => AnswerObserver?.Invoke(e.Data);
        _subscriptions.Track(() => _terminal.DataReceived += answered, () => _terminal.DataReceived -= answered);
        _terminal.FullReset += () =>
        {
            LinesTrimmed = false; // the terminal starts anew, and so does what it can have lost
            ResetObserver?.Invoke();
        };
        // The normal buffer: the alternate one keeps no lines past its screen.
        _terminal.Buffer.Trimmed += _ => LinesTrimmed = true;
        _terminal.AltScreenLayerRestored += () => AltScreenRestores++;
        _terminal.AltScreenLayerDropped += reason => ServerLog.Log($"{_ownerId} screen: {reason}");
    }

    /// <summary>
    /// How many times leaving a nested alternate screen brought the one under it back
    /// (<see cref="XTerm.Terminal.AltScreenLayerRestored"/>). The window's xterm cannot stack
    /// alternate screens and has dropped to its main screen instead, so the owner compares this
    /// across a feed and repaints the holder from this screen when it moved
    /// (<see cref="PtyOutputPump"/>). Under the owner's lock, like everything here.
    /// </summary>
    public long AltScreenRestores { get; private set; }

    /// <summary>
    /// Who draws on the PTY (<see cref="PtyScreenOwners"/>); without one the emulator never stacks
    /// alternate screens. Set once, by the owner, before output flows.
    /// </summary>
    public XTerm.IScreenOwnerSource? ScreenOwners
    {
        get => _terminal.ScreenOwners;
        set => _terminal.ScreenOwners = value;
    }

    /// <summary>
    /// Told when the program sent a full reset (RIS) — never a soft reset (DECSTR) or a screen switch. Runs on the
    /// feeding thread under the owner's lock, in stream order with <see cref="OscObserver"/>.
    /// </summary>
    public Action? ResetObserver { get; set; }

    /// <summary>
    /// Told the raw payload of every OSC sequence in the stream. Runs on the feeding thread under the
    /// owner's lock, so it must only record and return.
    /// </summary>
    public Action<string>? OscObserver { get; set; }

    /// <summary>
    /// Told each bell (BEL) in the stream, not the one that ends an OSC sequence. Runs on the feeding thread under the
    /// owner's lock, so it must only record and return.
    /// </summary>
    public Action? BellObserver { get; set; }

    /// <summary>
    /// Told what this screen would reply to a question in the stream (<see cref="TerminalQuestions"/>), at the point of the question.
    /// Runs on the feeding thread under the owner's lock, so it must only record and return.
    /// </summary>
    public Action<string>? AnswerObserver { get; set; }

    /// <summary>
    /// Applies raw PTY bytes to the screen.
    /// </summary>
    /// <remarks>
    /// Faults are swallowed and logged. Output delivery is the load-bearing path and the screen is
    /// an optimisation on top of it — a parse bug must not take down the read loop that feeds
    /// every attached client.
    /// </remarks>
    public void Feed(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _feed.Write(bytes);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen feed failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Keeps the screen at the PTY's geometry. Wrapped lines are reflowed rather than clipped, so
    /// a resize preserves text instead of truncating it.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (!TerminalGeometry.IsValid(cols, rows)) return;

        try
        {
            _terminal.Resize(cols, rows);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen resize failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The window's cell size in CSS pixels, which an inline image's extent in cells is measured
    /// with (<see cref="XTerm.Images.TerminalImages"/>). Until one is set an image moves nothing on
    /// this screen, as before.
    /// </summary>
    public void SetCellSize(CellPixelSize cell)
    {
        try
        {
            _terminal.Images.SetCellSize(cell.Width, cell.Height);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen cell size failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The last <paramref name="maxLines"/> non-blank lines of the buffer as plain text, newest last,
    /// cut to <paramref name="maxChars"/> from the end. Null when it cannot be produced.
    /// </summary>
    /// <remarks>
    /// What a finished operation leaves behind for someone who was not watching: not the bytes that
    /// went past (the ring answers that, badly) but what the terminal showed at the end. Scrollback
    /// is included so output that scrolled off the visible rows is still reachable.
    /// <para><paramref name="joinWrapped"/>: a line the terminal wrapped over several rows is one line again, as the
    /// program printed it, so an address or path in it is whole. For text shown at another width than the terminal's.</para>
    /// </remarks>
    public string? TryTailText(int maxLines, int maxChars, bool joinWrapped = false)
    {
        try
        {
            var buffer = _terminal.Buffer;
            // Blank rows below the cursor are the empty remainder of the screen, not output.
            var last = buffer.Length - 1;
            while (last >= 0 && (buffer.GetLine(last)?.TranslateToString(trimRight: true) ?? string.Empty).Length == 0) last--;
            if (last < 0 || maxLines <= 0) return string.Empty;
            var first = Math.Max(0, last - maxLines + 1);
            var rows = ReadRows(first, last - first + 1, out _);
            var joined = joinWrapped ? JoinWrapped(rows, first) : string.Join('\n', rows);
            return joined.Length <= maxChars ? joined : joined[^maxChars..];
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen tail failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Rows as read (secrets already masked), with a newline only where the program ended a line.</summary>
    private string JoinWrapped(string[] rows, int first)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0 && _terminal.Buffer.GetLine(first + i)?.IsWrapped != true) text.Append('\n');
            text.Append(rows[i]);
            // A space at the edge was trimmed with the row, and separates two words of the joined line.
            if (i + 1 < rows.Length && _terminal.Buffer.GetLine(first + i + 1)?.IsWrapped == true
                && _terminal.Buffer.GetLine(first + i)?.TranslateToString(trimRight: false) is { } whole)
                text.Append(' ', whole.Length - whole.TrimEnd(' ').Length);
        }
        return text.ToString();
    }

    /// <summary>More lines were printed than the scrollback keeps: a snapshot no longer holds the earliest of them.</summary>
    public bool LinesTrimmed { get; private set; }

    /// <summary>A full-screen program is in front (htop, vim): the alternate buffer is the one shown.</summary>
    public bool IsAlternateScreen => _terminal.IsAlternateBufferActive;

    public int Cols => _terminal.Cols;

    public int Rows => _terminal.Rows;

    /// <summary>
    /// What writes <paramref name="text"/> over the last row of the screen and puts the cursor back. Without DECSC: the
    /// program has one saved cursor, and may still go back to it. The region and the origin mode it set stay as they are;
    /// its colours are reset, as by a repaint. A wrap that was due at the end of a full row is not kept: the program moved
    /// the cursor in the output that is gone, so what follows starts at a place it does not know in any case.
    /// </summary>
    public string OverLastRow(string text)
    {
        var buffer = _terminal.Buffer;
        var origin = _terminal.OriginMode;
        var row = origin ? buffer.Y - buffer.ScrollTop : buffer.Y;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{(origin ? "\u001b[?6l" : "")}\u001b[{_terminal.Rows};1H\u001b[0;2m\u001b[2K{text}\u001b[0m{(origin ? "\u001b[?6h" : "")}\u001b[{row + 1};{buffer.X + 1}H");
    }

    /// <summary>
    /// The text of the row the cursor is on, right-trimmed — where a program that is waiting on a line
    /// of input has left its prompt. Null while the alternate screen is active (a full-screen program's
    /// cursor row is part of its drawing, not a prompt) or when it cannot be produced.
    /// </summary>
    public string? TryCursorLine()
    {
        try
        {
            if (_terminal.IsAlternateBufferActive) return null;
            var buffer = _terminal.Buffer;
            return ReadRows(buffer.YBase + buffer.Y, 1, out _)[0];
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen cursor line failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The line of input the cursor is in, up to the cursor: rows a narrow terminal wrapped it over are joined, and what is
    /// drawn after the cursor (a right-hand prompt, a suggestion, a recalled command) is left out and only said to be there.
    /// Null as for <see cref="TryCursorLine"/>.
    /// </summary>
    public (string? Line, bool TextAfter) TryInputLine()
    {
        const int mostRows = 16;
        try
        {
            if (_terminal.IsAlternateBufferActive) return (null, false);
            var buffer = _terminal.Buffer;
            int last = buffer.YBase + buffer.Y, first = last;
            while (first > 0 && last - first < mostRows - 1 && buffer.GetLine(first)?.IsWrapped == true) first--;
            var rows = ReadRows(first, last - first + 1, out _);
            var upTo = buffer.GetLine(last)?.TranslateToString(false, 0, buffer.X).Length ?? 0;
            var after = last + 1 < buffer.Length && buffer.GetLine(last + 1)?.IsWrapped == true;
            if (rows[^1].Length > upTo)
            {
                after |= !string.IsNullOrWhiteSpace(rows[^1][upTo..]);
                rows[^1] = rows[^1][..upTo];
            }
            return (string.Concat(rows), after);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen input line failed: {ex.GetType().Name}: {ex.Message}");
            return (null, false);
        }
    }

    private TypingField Field(string text, int row, int col, int left, bool box, bool inside)
    {
        var before = _terminal.Buffer.GetLine(_terminal.Buffer.YBase + row)?.TranslateToString(false, 0, col) ?? "";
        var trimmed = before.TrimEnd();
        return new(text, row, col, left, _terminal.Cols, _terminal.Rows, trimmed, box, inside) { Blanks = before.Length - trimmed.Length };
    }

    /// <summary>The shell's command line up to the cursor, as a place that shows typing.</summary>
    public TypingField? TryCommandLine() =>
        TryInputLine() is ({ } line, var textAfter)
            ? Field(line, _terminal.Buffer.Y, _terminal.Buffer.X, 0, box: false, inside: textAfter)
            : null;

    /// <summary>Rows around an agent's box in which a word for a secret says that the box may be for one.</summary>
    private const int RowsAboveBox = 3, RowsBelowBox = 2;

    /// <summary>
    /// An agent's input box: the rows between the last two horizontal rules, as <see cref="ActivityClassifier.InputBoxText"/>
    /// reads them, with the cell its next letter goes to. A dim text in it is a hint and not typed. The caret is the one the
    /// agent draws (an inverse cell), else the terminal's own, else the end of the text. Null when no box is on the screen.
    /// </summary>
    /// <param name="agent">Whose box it is: whether it is that agent's known message box (<see cref="TypingField.Message"/>).</param>
    public TypingField? TryAgentBox(string? agent)
    {
        try
        {
            var buffer = _terminal.Buffer;
            var rows = ReadRows(buffer.YBase, _terminal.Rows, out var masked);
            var bottom = Array.FindLastIndex(rows, ActivityClassifier.IsRule);
            var top = bottom <= 0 ? -1 : Array.FindLastIndex(rows, bottom - 1, ActivityClassifier.IsRule);
            if (top < 0 || bottom - top - 1 is < 1 or > ActivityClassifier.MaxInputBoxRows) return null;
            if (masked is not null && masked.Skip(top).Take(bottom - top).Any(m => m)) return null;

            var text = new StringBuilder();
            (int Row, int Col)? caret = null;
            (int Row, int Col) end = default;
            var left = 0;
            int plain = 0, dim = 0;
            var (sign, hint) = ("", new StringBuilder());
            for (var r = top + 1; r < bottom; r++)
            {
                if (buffer.GetLine(buffer.YBase + r) is not { } line) return null;
                int first = 0, last = _terminal.Cols - 1;
                while (first <= last && line[first].Content is "" or " " or "│" or "|" && !line[first].Attributes.IsInverse()) first++;
                while (last >= first && line[last].Content is "" or " " or "│" or "|" && !line[last].Attributes.IsInverse()) last--;
                if (r == top + 1)
                {
                    if (first <= last && line[first].Content is "❯" or ">" or "›" or "▌") sign = line[first++].Content;
                    // Where the text starts, also in a box that is empty.
                    if (first < _terminal.Cols && line[first].Content is "" or " " && !line[first].Attributes.IsInverse()) first++;
                    (left, end) = (first, (r, first));
                }
                else text.Append('\n');
                for (var c = Math.Min(first, left); c <= last; c++)
                {
                    var cell = line[c];
                    if (cell.Width == 0) continue;
                    var blank = cell.Content is "" or " ";
                    if (caret is null && cell.Attributes.IsInverse()) caret = (r, c);
                    text.Append(blank ? " " : cell.Content);
                    if (blank || cell.Attributes.IsDim()) hint.Append(blank ? " " : cell.Content);
                    if (blank) continue;
                    if (cell.Attributes.IsDim()) dim++;
                    else plain++;
                    end = (r, c + cell.Width);
                }
            }
            // The hint's first letter is under the caret, so it alone is not dim.
            var onlyHint = dim > 0 && plain <= 1;
            var message = ActivityClassifier.IsMessageSign(agent, sign)
                && !ActivityClassifier.MentionsSecret((onlyHint ? text : hint).ToString())
                && !rows[Math.Max(0, top - RowsAboveBox)..top].Concat(rows.Skip(bottom + 1).Take(RowsBelowBox)).Any(ActivityClassifier.MentionsSecret);
            if (onlyHint)
                return Field("", top + 1, left, left, box: true, inside: false) with { Message = message };
            if (caret is null && _terminal.CursorVisible && buffer.Y > top && buffer.Y < bottom) caret = (buffer.Y, buffer.X);
            var at = caret ?? end;
            return Field(text.ToString().Trim(), at.Row, at.Col, left, box: true, inside: at.CompareTo(end) < 0) with { Message = message };
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} input box failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// What the terminal shows right now — the visible rows, top to bottom, at the PTY's own
    /// geometry — so a card can draw a miniature of the SAME shape rather than a tail of text.
    /// Rows keep their position (blank ones too): that is what makes the copy proportional.
    /// Null when it cannot be produced.
    /// </summary>
    public (int Cols, int Rows, string[] Lines)? TryViewportText() =>
        TryViewportRows() is { } v ? (v.Cols, v.Rows, v.Lines) : null;

    /// <summary><see cref="TryViewportText"/>, saying which rows had a process token masked (null for none).</summary>
    private (int Cols, int Rows, string[] Lines, bool[]? Masked)? TryViewportRows()
    {
        try
        {
            var buffer = _terminal.Buffer;
            // YBase is the buffer index of the active screen's first row; the rows above it are
            // scrollback, which a miniature of the visible panel does not show.
            var lines = ReadRows(buffer.YBase, _terminal.Rows, out var masked);
            return (_terminal.Cols, _terminal.Rows, lines, masked);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen viewport failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// <see cref="TryViewportText"/> plus the same rows as styled runs, read in one pass so the text
    /// and the colours always describe the same frame. Null when it cannot be produced.
    /// </summary>
    public ScreenViewport? TryViewport()
    {
        try
        {
            if (TryViewportRows() is not { } text) return null;
            var buffer = _terminal.Buffer;
            var runs = new PreviewRun[text.Rows][];
            for (var i = 0; i < text.Rows; i++)
                runs[i] = RunsFor(text, i, buffer.GetLine(buffer.YBase + i));

            return new ScreenViewport(
                text.Cols, text.Rows, text.Lines, runs,
                _terminal.ForegroundOverride is { } fg ? Hex(fg) : null,
                _terminal.BackgroundOverride is { } bg ? Hex(bg) : null);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen viewport runs failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// What a <c>process.watch</c> subscriber is shown (<see cref="ScreenWatchHub"/>): the visible rows,
    /// the cursor, the geometry and which buffer is up, read in one pass so they describe one frame.
    /// Styled runs only when <paramref name="styles"/> asks for them. Null when it cannot be produced.
    /// </summary>
    public WatchFrame? TryWatchFrame(bool styles)
    {
        try
        {
            if (TryViewportRows() is not { } text) return null;
            var buffer = _terminal.Buffer;
            PreviewRun[][]? runs = null;
            if (styles)
            {
                runs = new PreviewRun[text.Rows][];
                for (var i = 0; i < text.Rows; i++)
                    runs[i] = RunsFor(text, i, buffer.GetLine(buffer.YBase + i));
            }
            // X reaches Cols while a wrap is pending (the next character goes to the next row): the
            // cursor is drawn on the last column, as a terminal shows it.
            var col = Math.Clamp(buffer.X, 0, Math.Max(0, text.Cols - 1));
            var row = Math.Clamp(buffer.Y, 0, Math.Max(0, text.Rows - 1));
            bool[]? wrapped = null;
            // Row 0 may continue a row in the scrollback; that is still a continuation to the reader.
            for (var i = 0; i < text.Rows; i++)
                if (buffer.GetLine(buffer.YBase + i)?.IsWrapped == true) (wrapped ??= new bool[text.Rows])[i] = true;
            return new WatchFrame(text.Cols, text.Rows, text.Lines, runs, row, col,
                _terminal.CursorVisible, _terminal.IsAlternateBufferActive, wrapped,
                WatchInput.From(_terminal.MouseTrackingMode, _terminal.MouseEncoding, _terminal.ApplicationCursorKeys));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen watch frame failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string Hex(int rgb) => $"#{rgb & 0xFFFFFF:x6}";

    /// <summary>
    /// Row <paramref name="i"/>'s styled runs; a row that had a process token masked is one unstyled run
    /// of its masked text, since a token can span runs and a run that kept half of it would leak that half.
    /// </summary>
    private PreviewRun[] RunsFor((int Cols, int Rows, string[] Lines, bool[]? Masked) text, int i, BufferLine? line) =>
        text.Masked?[i] == true ? [new PreviewRun(text.Lines[i], null, null, 0)] : RunsOf(line, text.Cols);

    /// <summary>
    /// Rows <paramref name="first"/> .. +<paramref name="count"/> as right-trimmed text, with every live
    /// process token masked (<see cref="ProcessTokens.MaskInPlace"/>) — the one way screen text leaves
    /// here. A token is looked for across every row break it could cross: the text above ends in one of
    /// a token's characters, and the row begins with one. Not by the wrap marks: a line feed through the rows
    /// ends those and leaves the token standing, and a resize then splits it anew. Rows outside the range are
    /// read only as far as a token could reach. <paramref name="masked"/> marks the rows that changed (null: none).
    /// The holder's attach snapshot (<see cref="TrySerializeUtf8"/>) does not come through here: it goes
    /// only to the client that can type into the terminal, and the stream it shows was already redacted
    /// where it entered (<see cref="Secrets.SecretRedactor"/>).
    /// </summary>
    private string[] ReadRows(int first, int count, out bool[]? masked)
    {
        masked = null;
        var buffer = _terminal.Buffer;
        var lines = new string[count];
        for (var i = 0; i < count; i++)
            lines[i] = buffer.GetLine(first + i)?.TranslateToString(trimRight: true) ?? string.Empty;
        if (!ProcessTokens.AnyLive) return lines;

        // Asked of the text, not of the cells: half a wide character left in a cell is no text, and no break in a token.
        string Text(int row) => row >= first && row < first + count
            ? lines[row - first]
            : buffer.GetLine(row)?.TranslateToString(trimRight: true) ?? string.Empty;
        bool Joins(int row) => row > 0 && row < buffer.Length
            && Text(row - 1) is [.., var last] && ProcessTokens.IsTokenChar(last)
            && Text(row) is [var next, ..] && ProcessTokens.IsTokenChar(next);

        // A token with one character inside the range has the rest of them outside it at most.
        const int reach = ProcessTokens.TokenChars - 1;
        var lo = first;
        for (var read = 0; read < reach && Joins(lo); read += Text(lo).Length) lo--;
        var hi = first + count;
        for (var read = 0; read < reach && Joins(hi); hi++) read += Text(hi).Length;

        for (var row = lo; row < hi;)
        {
            var end = row + 1;
            while (end < hi && Joins(end)) end++;
            if (end - row == 1)
            {
                // One row on its own: the common case, scanned in place and copied only on a hit.
                var i = row - first;
                if (ProcessTokens.ContainsLive(lines[i]))
                {
                    var chars = lines[i].ToCharArray();
                    ProcessTokens.MaskInPlace(chars);
                    lines[i] = new string(chars).TrimEnd();
                    (masked ??= new bool[count])[i] = true;
                }
            }
            else MaskLogicalLine(row, end, first, lines, ref masked);
            row = end;
        }
        MaskWholeRows(first, lines, ref masked);
        return lines;
    }

    /// <summary>
    /// The same for rows a narrower pane cut (<see cref="BufferLine.WholeText"/>), read as they were before the cut. Beside the
    /// reading above, not instead of it: a program may have drawn on since, and then the cells are what counts.
    /// </summary>
    private void MaskWholeRows(int first, string[] lines, ref bool[]? masked)
    {
        var buffer = _terminal.Buffer;
        var lo = Math.Max(0, first - ProcessTokens.TokenChars);
        var hi = Math.Min(buffer.Length, first + lines.Length + ProcessTokens.TokenChars);
        var cut = false;
        for (var row = lo; row < hi && !cut; row++) cut = buffer.GetLine(row)?.IsCut == true;
        if (!cut) return;

        var text = new StringBuilder();
        var starts = new int[hi - lo];
        for (var row = lo; row < hi; row++)
        {
            var whole = buffer.GetLine(row)?.WholeText() ?? string.Empty;
            if (text.Length > 0 && !(whole.Length > 0 && ProcessTokens.IsTokenChar(text[^1]) && ProcessTokens.IsTokenChar(whole[0])))
                text.Append('\n');
            starts[row - lo] = text.Length;
            text.Append(whole);
        }
        var before = text.ToString();
        var after = before.ToCharArray();
        if (!ProcessTokens.MaskInPlace(after)) return;
        for (var i = 0; i < lines.Length && first + i < hi; i++)
        {
            var start = starts[first + i - lo];
            char[]? row = null;
            for (var c = 0; c < lines[i].Length && start + c < after.Length; c++)
                if (after[start + c] != before[start + c] && lines[i][c] == before[start + c]) (row ??= lines[i].ToCharArray())[c] = after[start + c];
            if (row is null) continue;
            lines[i] = new string(row).TrimEnd();
            (masked ??= new bool[lines.Length])[i] = true;
        }
    }

    /// <summary>Masks a token anywhere in rows <paramref name="row"/>..<paramref name="end"/>, read as one line.</summary>
    private void MaskLogicalLine(int row, int end, int first, string[] lines, ref bool[]? masked)
    {
        var buffer = _terminal.Buffer;
        // Right-trimmed, so a row's text starts where the previous one's ended: a token holds no blank.
        var parts = new string[end - row];
        for (var r = row; r < end; r++)
            parts[r - row] = buffer.GetLine(r)?.TranslateToString(trimRight: true) ?? string.Empty;
        var joined = string.Concat(parts).ToCharArray();
        if (!ProcessTokens.MaskInPlace(joined)) return;
        var offset = 0;
        for (var r = row; r < end; r++)
        {
            var length = parts[r - row].Length;
            var i = r - first;
            if (i >= 0 && i < lines.Length)
            {
                var text = new string(joined, offset, length).TrimEnd();
                if (!string.Equals(text, lines[i], StringComparison.Ordinal))
                {
                    lines[i] = text;
                    (masked ??= new bool[lines.Length])[i] = true;
                }
            }
            offset += length;
        }
    }

    private PreviewRun[] RunsOf(BufferLine? line, int cols)
    {
        if (line is null) return [];

        // Trailing cells matter when they CARRY style: a status bar is blank text on a coloured
        // background, and trimming by content alone would draw it as nothing.
        var last = -1;
        for (var col = 0; col < cols; col++)
        {
            var cell = line[col];
            if (cell.Width == 0) continue;
            var blank = cell.Content.Length == 0 || cell.Content == " ";
            if (!blank || HasVisibleStyle(cell.Attributes)) last = col;
        }

        var runs = new List<PreviewRun>();
        var sb = new StringBuilder();
        AttributeData? open = null;
        string? openHref = null;
        var links = line.HasHyperlinks;

        void Flush()
        {
            if (open is not { } a || sb.Length == 0) return;
            runs.Add(new PreviewRun(
                sb.ToString(),
                PreviewColor(a.GetFgColorMode(), a.GetFgColor(), isForeground: true),
                PreviewColor(a.GetBgColorMode(), a.GetBgColor(), isForeground: false),
                AttrBits(a)) { Href = openHref });
            sb.Clear();
        }

        for (var col = 0; col <= last; col++)
        {
            var cell = line[col];
            if (cell.Width == 0) continue;
            var href = links ? WebHref(line.GetHyperlink(col)) : null;
            if (open is null || !cell.Attributes.Equals(open.Value) || !string.Equals(href, openHref, StringComparison.Ordinal))
            {
                Flush();
                open = cell.Attributes;
                openHref = href;
            }
            sb.Append(cell.Content.Length > 0 ? cell.Content : " ");
        }
        Flush();
        return runs.ToArray();
    }

    /// <summary>
    /// An OSC 8 target a reader may be handed: an absolute http(s) address with no live process token in it.
    /// Anything else (<c>file://</c>, a scheme a browser would run, a malformed or token-bearing address) is
    /// dropped and the run reads as its plain text — the same rule the desktop's link handler applies
    /// (<c>isWebUri</c>), decided once here for every client that reads runs.
    /// </summary>
    internal static string? WebHref(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || uri.Length > 2083) return null;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return null;
        if (ProcessTokens.AnyLive && ProcessTokens.ContainsLive(uri)) return null;
        return uri;
    }

    /// <summary>Does this cell look different from empty space even when it holds no text?</summary>
    private static bool HasVisibleStyle(AttributeData a) =>
        a.IsInverse() || a.IsUnderline() || a.IsStrikethrough()
        || PreviewColorIsSet(a.GetBgColorMode(), a.GetBgColor(), defaultSentinel: 257);

    private static bool PreviewColorIsSet(int mode, int color, int defaultSentinel) =>
        mode == 1 || (color != defaultSentinel && color <= 255);

    private object? PreviewColor(int mode, int color, bool isForeground)
    {
        // Mode 1 is 24-bit RGB; otherwise a palette index, where 256 / 257 are the default fg / bg.
        if (mode == 1) return Hex(color);
        if (!PreviewColorIsSet(mode, color, isForeground ? 256 : 257)) return null;
        return _terminal.PaletteOverrides.TryGetValue(color, out var redefined) ? Hex(redefined) : color;
    }

    private static int AttrBits(AttributeData a) =>
        (a.IsBold() ? 1 : 0) | (a.IsDim() ? 2 : 0) | (a.IsItalic() ? 4 : 0) | (a.IsUnderline() ? 8 : 0)
        | (a.IsInverse() ? 16 : 0) | (a.IsStrikethrough() ? 32 : 0) | (a.IsInvisible() ? 64 : 0);

    /// <summary>
    /// The last lines of the normal screen and its scrollback as text and colours (<see cref="Shutdown.PastText"/> makes sure of
    /// it), or null when they cannot be read. Never logged with what it read.
    /// </summary>
    public string? TryPastRows(int maxRows)
    {
        try { return XTerm.TerminalSerializer.SerializePastRows(_terminal, maxRows); }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} past lines were not read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// The current screen as a base64 payload of replayable escape sequences, or null when it
    /// cannot be produced.
    /// </summary>
    /// <remarks>
    /// Null rather than throwing: a snapshot is the fast path, and a fault must degrade to
    /// draining the caller's buffer rather than leave a client with nothing. Scrollback is
    /// included so a restored terminal has history to scroll through, not just the visible rows.
    /// </remarks>
    public string? TrySerialize()
    {
        var utf8 = TrySerializeUtf8(out var length);
        if (utf8 is null) return null;
        try { return Convert.ToBase64String(utf8, 0, length); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(utf8); }
    }

    /// <summary>
    /// The current screen as the raw UTF-8 of its replayable escape sequences, in a buffer rented
    /// from <see cref="System.Buffers.ArrayPool{T}.Shared"/> (the first <paramref name="length"/>
    /// bytes; the caller returns it), or null when it cannot be produced. The attach path's form:
    /// the bytes go straight into the notification frame as base64 (<see cref="OutputNotificationFrame"/>),
    /// with no base64 string and no JSON string in between. The serializer itself still returns a
    /// string — it is the vendored emulator's API.
    /// </summary>
    public byte[]? TrySerializeUtf8(out int length)
    {
        length = 0;
        try
        {
            var text = XTerm.TerminalSerializer.Serialize(_terminal, new XTerm.TerminalSerializeOptions
            {
                ScrollbackLines = Scrollback,
                // Safe here, and the reason a reattach no longer loses the mouse in lazygit / btop /
                // yazi / neovim: the only caller is PtyOutputPump.ResumeAsync, which serializes for
                // the screen's current HOLDER only — the one client the program's output (its
                // DECSET 1000/1006 included) is delivered to live, the frontend's xterm, which acts
                // on mouse modes itself. The snapshot reaches no reader the live stream would not.
                IncludeMouseModes = true,
                // The shell's screen under a full-screen program: a repaint (a nested alternate
                // screen's exit, a gap) or an attach in the middle of vim otherwise leaves the window
                // an empty main screen to return to when the program exits.
                IncludeNormalUnderAlternate = true,
            });
            if (string.IsNullOrEmpty(text)) return null;

            var utf8 = System.Text.Encoding.UTF8;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(utf8.GetByteCount(text));
            length = utf8.GetBytes(text, buffer);
            return buffer;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen snapshot failed: {ex.GetType().Name}: {ex.Message}");
            length = 0;
            return null;
        }
    }
}
