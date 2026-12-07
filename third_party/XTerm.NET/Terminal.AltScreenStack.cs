using XTerm.Buffer;
using XTerm.Common;
using XTerm.Events;
using XTerm.Input;

namespace XTerm;

/// <summary>
/// Nested alternate screens (local, not in the fork; a deliberate divergence from xterm — see
/// EMULATOR-GAPS.md, "Nested alternate screens").
/// </summary>
/// <remarks>
/// <para>
/// xterm has ONE alternate screen and no stack. When a full-screen program starts another one
/// (vim from less, an agent opening <c>$EDITOR</c>, a pager inside a TUI), the inner program's
/// <c>CSI ? 1049 l</c> drops to the main screen and the outer program's frame is gone until it
/// redraws — and a program that drew once never does.
/// </para>
/// <para>
/// Here, an alternate screen is OWNED by the program that entered it (<see cref="ScreenOwners"/>,
/// supplied by the host: the daemon names the youngest process of the PTY's foreground process
/// group). Entering the alternate screen while in it saves the current one as a layer (its cells
/// and cursor — the buffer itself — the keyboard flags, the modes, the attribute the cursor writes
/// with and the images on it) and starts a FRESH alternate screen ONLY when the entry is genuine
/// nesting: the entering program is not the owner, and the owner is still alive. A program that
/// enters again (<c>tput smcup</c> twice, a curses program calling <c>initscr</c> again, a redraw
/// that re-asserts the mode) gets the xterm behaviour — the same screen, cleared or reused — and
/// so does every entry when no owner source is set or it cannot say. A naive stack would leave
/// such a program a stale layer between its one exit and the shell, which is worse than xterm.
/// </para>
/// <para>
/// An exit pops a layer only when the program leaving owns it: the active screen's owner (or that
/// owner has already exited — it wrote its exit and was gone by the time the bytes were parsed),
/// or the owner of a saved layer, in which case everything above that layer goes with it. Any other
/// exit is the old one, to the main screen. A saved layer whose owner has gone is dropped. The
/// daemon repaints the window from the restored screen (<see cref="AltScreenLayerRestored"/>):
/// xterm.js cannot stack, so it has already dropped to its main screen by the time the exit
/// reaches it.
/// </para>
/// <para>
/// An alternate screen with nothing on it is not saved: there is nothing to bring back. Bounded: at
/// most <see cref="MaxSavedAltScreens"/> saved layers and <see cref="MaxSavedAltScreenCells"/>
/// cells across them; past either the oldest is dropped (<see cref="AltScreenLayerDropped"/>). RIS
/// drops them all.
/// </para>
/// </remarks>
public partial class Terminal
{
    /// <summary>Most alternate screens kept under the active one.</summary>
    public const int MaxSavedAltScreens = 8;

    /// <summary>Most cells kept across the saved alternate screens (each is one screen, no scrollback).</summary>
    public const long MaxSavedAltScreenCells = 1_000_000;

    /// <summary><see cref="MaxSavedAltScreenCells"/>, lowered by tests that would otherwise allocate a million-cell screen.</summary>
    internal long SavedAltScreenCellBudget { get; set; } = MaxSavedAltScreenCells;

    /// <summary>The modes a layer keeps: what the outer program set and the inner one may change.</summary>
    private readonly record struct ScreenModes(
        bool Insert, bool AppCursorKeys, bool AppKeypad, bool BracketedPaste, bool Origin,
        bool CursorVisible, bool ReverseWraparound, bool ReverseVideo, bool SendFocusEvents,
        bool Wraparound, bool Win32Input, MouseTrackingMode Mouse, MouseEncoding MouseEncoding,
        bool MouseFocus, int CursorShape, bool SixelScrolling);

    private sealed record AltScreenLayer(
        Buffer.TerminalBuffer Buffer, KittyKeyboardState Kitty, ScreenModes Modes, AttributeData Attr,
        int ImageLayer, ScreenOwner Owner);

    /// <summary>
    /// Who draws on the screen, asked at each alternate-screen switch. Null (the default): nothing
    /// is ever stacked, every switch is xterm's. Called on the feeding thread, under whatever the
    /// feeder holds: it must be quick and must not feed this terminal.
    /// </summary>
    public IScreenOwnerSource? ScreenOwners { get; set; }

    // The program that entered the active alternate screen, or null when unknown.
    private ScreenOwner? _altOwner;

    // Oldest first; the active alternate screen is NOT in it.
    private readonly List<AltScreenLayer> _savedAltScreens = new();

    // The image layer of the active alternate screen (0 is the normal screen). Every alternate
    // screen gets its own, so a saved layer's images survive while it is under another one.
    private int _altImageLayer;
    private int _lastImageLayer;

    /// <summary>
    /// Alternate screens currently stacked: 0 on the main screen, 1 in a plain alternate screen,
    /// 2+ when a full-screen program runs inside another.
    /// </summary>
    public int AltScreenDepth => _usingAltBuffer ? _savedAltScreens.Count + 1 : 0;

    /// <summary>
    /// Fired when leaving an alternate screen brought a saved one back (not when it returned to the
    /// main screen). A renderer that cannot stack has dropped to its main screen instead and must
    /// be repainted from this screen. Runs on the feeding thread: keep it cheap.
    /// </summary>
    public event Action? AltScreenLayerRestored;

    /// <summary>A saved alternate screen was dropped to stay within the bounds; the text says why. For a log.</summary>
    public event Action<string>? AltScreenLayerDropped;

    /// <summary>The image layer the active screen draws on (0: the normal screen).</summary>
    internal int ActiveImageLayer => _usingAltBuffer ? _altImageLayer : 0;

    /// <summary>The image layer of <paramref name="buffer"/> when it is the normal or the active alternate screen.</summary>
    internal int ImageLayerOf(Buffer.TerminalBuffer buffer) =>
        ReferenceEquals(buffer, _normalBuffer) ? 0 : _altImageLayer;

    /// <summary>Every screen an image can have tiles on: the normal one, the active alternate one and the saved ones.</summary>
    internal IEnumerable<Buffer.TerminalBuffer> BuffersForImages()
    {
        if (_normalBuffer is not null) yield return _normalBuffer;
        if (_altBuffer is not null) yield return _altBuffer;
        foreach (var layer in _savedAltScreens) yield return layer.Buffer;
    }

    /// <summary>The normal screen, for a snapshot that paints it under the alternate one.</summary>
    internal Buffer.TerminalBuffer? NormalBuffer => _normalBuffer;

    private int NewImageLayer() => _lastImageLayer = _lastImageLayer == int.MaxValue ? 1 : _lastImageLayer + 1;

    /// <summary>
    /// Entering the alternate screen while in it: saves the active one and starts a fresh one.
    /// False — and nothing changes — when not in the alternate screen or when the active one is
    /// blank (nothing to bring back); the caller then does what a single alternate screen does.
    /// </summary>
    internal bool TryPushAltScreenLayer(AttributeData attr)
    {
        if (!_usingAltBuffer || _altBuffer is null)
            return false;

        var source = ScreenOwners;
        var entering = SafeCurrent(source);
        DropVanishedSavedLayers(source);
        var owner = _altOwner;
        var nested = entering is { } who && owner is { } held && who != held && SafeAlive(source, held)
                     && !IsBlank(_altBuffer);
        if (!nested)
        {
            // The owner again, an owner that has gone, or nobody can say: one screen, as in xterm.
            // A known newcomer takes over a screen whose owner has gone.
            if (entering is not null && (owner is null || !SafeAlive(source, owner.Value)))
                _altOwner = entering;
            return false;
        }

        _savedAltScreens.Add(new AltScreenLayer(_altBuffer, _kittyKeyboardAlt, CaptureModes(), attr, _altImageLayer, owner!.Value));
        _altOwner = entering;
        _altBuffer = new Buffer.TerminalBuffer(Cols, Rows, 0);
        _kittyKeyboardAlt = new KittyKeyboardState();
        _altImageLayer = NewImageLayer();
        _buffer = _altBuffer;
        _inputHandler.SetBuffer(_buffer);
        EnforceAltScreenBounds();
        BufferChanged?.Invoke(this, new TerminalEvents.BufferChangedEventArgs(BufferType.Alternate));
        return true;
    }

    /// <summary>
    /// Leaving the alternate screen with a saved one under it: the active screen and its images are
    /// dropped and the saved one comes back with its cursor, flags and modes. Returns the attribute
    /// the cursor wrote with, or null when there is no saved screen (the caller then leaves to the
    /// main screen, as before).
    /// </summary>
    internal AttributeData? TryPopAltScreenLayer()
    {
        if (!_usingAltBuffer || _savedAltScreens.Count == 0)
            return null;

        var source = ScreenOwners;
        var leaving = SafeCurrent(source);
        DropVanishedSavedLayers(source);
        if (_savedAltScreens.Count == 0)
            return null;

        // How many screens this exit removes, the active one included; the one under them comes back.
        int remove;
        if (leaving is { } who && who == _altOwner)
            remove = 1; // the nested program leaving its own screen
        else if (_altOwner is { } owner && !SafeAlive(source, owner))
            // The owner wrote its exit and was gone before it was parsed — vim's last bytes and its
            // exit are microseconds apart. (Indistinguishable from the owner having been killed
            // without leaving and the outer program then leaving; the far more common case wins.)
            remove = 1;
        else if (leaving is { } w && _savedAltScreens.FindLastIndex(l => l.Owner == w) is var index and >= 0)
            remove = 1 + (_savedAltScreens.Count - index); // an outer program leaving: what it ran on top goes too
        else
            return null; // not the owner's exit: the old behaviour, to the main screen

        if (remove > _savedAltScreens.Count)
            return null; // the bottom screen's owner is leaving: to the main screen

        Images.RemoveLayer(_altImageLayer);
        for (var i = 1; i < remove; i++)
        {
            Images.RemoveLayer(_savedAltScreens[^1].ImageLayer);
            _savedAltScreens.RemoveAt(_savedAltScreens.Count - 1);
        }
        var layer = _savedAltScreens[^1];
        _savedAltScreens.RemoveAt(_savedAltScreens.Count - 1);
        _altOwner = layer.Owner;

        _altBuffer = layer.Buffer;
        _kittyKeyboardAlt = layer.Kitty;
        _altImageLayer = layer.ImageLayer;
        _buffer = _altBuffer;
        _inputHandler.SetBuffer(_buffer);
        // Saved before the resize that may have happened since; the buffer was resized with the
        // terminal, so only its cursor may be out of range.
        _buffer.SetCursor(Math.Min(_buffer.X, Cols - 1), Math.Min(_buffer.Y, Rows - 1));
        RestoreModes(layer.Modes);
        BufferChanged?.Invoke(this, new TerminalEvents.BufferChangedEventArgs(BufferType.Alternate));
        try { AltScreenLayerRestored?.Invoke(); }
        catch { /* a host observer must never break the parse */ }
        return layer.Attr;
    }

    /// <summary>
    /// Records who entered the alternate screen from the main one (Terminal.SwitchToAltBuffer).
    /// </summary>
    private void OnEnteredAltScreen() => _altOwner = SafeCurrent(ScreenOwners);

    /// <summary>Saved layers whose owner has exited are owed to nobody: they go.</summary>
    private void DropVanishedSavedLayers(IScreenOwnerSource? source)
    {
        if (source is null) return;
        for (var i = _savedAltScreens.Count - 1; i >= 0; i--)
        {
            var layer = _savedAltScreens[i];
            if (SafeAlive(source, layer.Owner)) continue;
            _savedAltScreens.RemoveAt(i);
            Images.RemoveLayer(layer.ImageLayer);
        }
    }

    private static ScreenOwner? SafeCurrent(IScreenOwnerSource? source)
    {
        if (source is null) return null;
        try { return source.Current(); }
        catch { return null; } // a host fault means "cannot say", never a broken parse
    }

    private static bool SafeAlive(IScreenOwnerSource? source, ScreenOwner owner)
    {
        // With no source nothing was stacked, and an owner nobody can check is presumed alive: the
        // presumption only ever chooses xterm's behaviour or keeps a layer.
        if (source is null) return true;
        try { return source.IsAlive(owner); }
        catch { return true; }
    }

    /// <summary>Forgets every saved alternate screen (RIS, and leaving the alternate screen for the main one).</summary>
    private void ClearSavedAltScreens()
    {
        foreach (var layer in _savedAltScreens) Images.RemoveLayer(layer.ImageLayer);
        _savedAltScreens.Clear();
        _altOwner = null;
    }

    private void ResizeSavedAltScreens(int cols, int rows)
    {
        // Like the active alternate screen: not reflowed — the program that owns it repaints it
        // on SIGWINCH, and the daemon repaints the window from it when it comes back.
        foreach (var layer in _savedAltScreens) layer.Buffer.Resize(cols, rows, reflow: false);
        EnforceAltScreenBounds();
    }

    private void EnforceAltScreenBounds()
    {
        var cellsPerScreen = (long)Cols * Rows;
        while (_savedAltScreens.Count > 0
               && (_savedAltScreens.Count > MaxSavedAltScreens
                   || _savedAltScreens.Count * cellsPerScreen > SavedAltScreenCellBudget))
        {
            var reason = _savedAltScreens.Count > MaxSavedAltScreens
                ? $"more than {MaxSavedAltScreens} nested alternate screens"
                : $"{_savedAltScreens.Count} saved alternate screens of {Cols}x{Rows} exceed {SavedAltScreenCellBudget} cells";
            var oldest = _savedAltScreens[0];
            _savedAltScreens.RemoveAt(0);
            Images.RemoveLayer(oldest.ImageLayer);
            try { AltScreenLayerDropped?.Invoke($"dropped the oldest saved alternate screen: {reason}"); }
            catch { /* a host observer must never break the parse */ }
        }
    }

    private ScreenModes CaptureModes() => new(
        InsertMode, ApplicationCursorKeys, ApplicationKeypad, BracketedPasteMode, OriginMode,
        CursorVisible, ReverseWraparound, ReverseVideo, SendFocusEvents, Options.Wraparound,
        Win32InputMode, _mouseTracker.TrackingMode, _mouseTracker.Encoding, _mouseTracker.FocusEvents,
        CursorShape, Images.SixelScrolling);

    private void RestoreModes(ScreenModes m)
    {
        InsertMode = m.Insert;
        ApplicationCursorKeys = m.AppCursorKeys;
        ApplicationKeypad = m.AppKeypad;
        BracketedPasteMode = m.BracketedPaste;
        OriginMode = m.Origin;
        CursorVisible = m.CursorVisible;
        ReverseWraparound = m.ReverseWraparound;
        ReverseVideo = m.ReverseVideo;
        SendFocusEvents = m.SendFocusEvents;
        Options.Wraparound = m.Wraparound;
        Win32InputMode = m.Win32Input;
        _mouseTracker.TrackingMode = m.Mouse;
        _mouseTracker.Encoding = m.MouseEncoding;
        _mouseTracker.FocusEvents = m.MouseFocus;
        CursorShape = m.CursorShape;
        Images.SixelScrolling = m.SixelScrolling;
    }

    /// <summary>Nothing drawn: no text, no image and no coloured or inverse cell on any row.</summary>
    private static bool IsBlank(Buffer.TerminalBuffer buffer)
    {
        var lines = buffer.Lines;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line is null) continue;
            if (line.HasImageTiles) return false;
            for (var c = 0; c < line.Length; c++)
            {
                var cell = line[c];
                if (!cell.IsEmpty() && !cell.IsSpace()) return false;
                if (cell.Attributes.GetBgColorMode() != 0 || cell.Attributes.IsInverse()) return false;
            }
        }
        return true;
    }
}

/// <summary>
/// A program, as the host identifies it: a process id and its start time, so a reused id is not the
/// same program. What the numbers mean is the host's business; the emulator only compares them.
/// </summary>
public readonly record struct ScreenOwner(int Pid, long StartTime);

/// <summary>
/// Tells the emulator who is drawing (<see cref="Terminal.ScreenOwners"/>): the program in the
/// terminal's foreground at this moment, and whether a program seen before still runs.
/// </summary>
public interface IScreenOwnerSource
{
    /// <summary>The program in the foreground now, or null when it cannot be said.</summary>
    ScreenOwner? Current();

    /// <summary>Whether <paramref name="owner"/> is still running.</summary>
    bool IsAlive(ScreenOwner owner);
}
