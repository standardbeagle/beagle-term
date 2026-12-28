using XTerm.Buffer;
using XTerm.Common;
using XTerm.Parser;
using XTerm.Options;
using XTerm.Input;
using XTerm.Events.Parser;
using XTerm.Events;
using XTerm.Selection;

namespace XTerm;

/// <summary>
/// Main terminal class - the core of xterm.js functionality.
/// Manages buffer, parser, input handler, and terminal state.
/// </summary>
public partial class Terminal
{
    private readonly EscapeSequenceParser _parser;
    private readonly InputHandler _inputHandler;
    private readonly KeyboardInputGenerator _keyboardInput;
    private readonly MouseTracker _mouseTracker;
    private readonly SelectionManager _selectionManager;
    private Buffer.TerminalBuffer _buffer;
    private Buffer.TerminalBuffer? _normalBuffer;
    private Buffer.TerminalBuffer? _altBuffer;
    private bool _usingAltBuffer;

    public TerminalOptions Options { get; }
    public Buffer.TerminalBuffer Buffer => _buffer;
    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public BufferType ActiveBuffer => _usingAltBuffer ? BufferType.Alternate : BufferType.Normal;
    public bool IsAlternateBufferActive => _usingAltBuffer;

    // Terminal state
    public bool InsertMode { get; set; }
    public bool ApplicationCursorKeys { get; set; }
    public bool ApplicationKeypad { get; set; }
    public bool BracketedPasteMode { get; set; }
    public bool OriginMode { get; set; }
    public bool CursorVisible { get; set; }
    public bool ReverseWraparound { get; set; }
    public bool ReverseVideo { get; set; }
    public bool SendFocusEvents { get; set; }
    public bool Win32InputMode { get; set; }
    
    /// <summary>
    /// When enabled, the eighth bit of input characters is used for Meta key.
    /// Mode 1034 (eightBitInput).
    /// </summary>
    public bool EightBitInput { get; set; }
    
    /// <summary>
    /// When enabled, pressing Meta+key sends ESC followed by the key.
    /// Mode 1036 (metaSendsEscape).
    /// </summary>
    public bool MetaSendsEscape { get; set; }
    
    /// <summary>
    /// When enabled, pressing Alt+key sends ESC followed by the key.
    /// Mode 1039 (altSendsEscape).
    /// </summary>
    public bool AltSendsEscape { get; set; }
    
    /// <summary>
    /// The DECSCUSR parameter the program last set (<c>CSI Ps SP q</c>, 1-6), or 0 when it never set
    /// one or asked for the default (<c>Ps = 0</c>). Kept as the raw parameter, not as
    /// <see cref="Options"/>' style and blink, so a snapshot can tell "the program chose a blinking
    /// block" from "the program chose nothing" and leave the renderer's own preference alone.
    /// </summary>
    public int CursorShape { get; internal set; }

    private readonly KittyKeyboardState _kittyKeyboardNormal = new();
    // Not readonly: a nested alternate screen keeps the outer screen's flags with its saved layer
    // and starts a fresh stack of its own (see PushAltScreenLayer).
    private KittyKeyboardState _kittyKeyboardAlt = new();

    /// <summary>
    /// The kitty keyboard protocol flags of the ACTIVE screen. The specification keeps one stack per
    /// screen, so a full-screen program's flags do not outlive its alternate screen.
    /// </summary>
    public KittyKeyboardState KittyKeyboard => _usingAltBuffer ? _kittyKeyboardAlt : _kittyKeyboardNormal;

    public string Title { get; set; }
    public string? CurrentDirectory { get; set; }
    public string? CurrentHyperlink { get; set; }
    public string? HyperlinkId { get; set; }

    private readonly SortedDictionary<int, int> _paletteOverrides = new();

    /// <summary>
    /// Palette entries a program changed with OSC 4, as 0xRRGGBB keyed by index (0-255). Empty when
    /// nothing was changed. Kept so a screen snapshot can carry them: a repaint that drops them
    /// shows the program's colours in the wrong palette.
    /// </summary>
    public IReadOnlyDictionary<int, int> PaletteOverrides => _paletteOverrides;

    /// <summary>Default foreground set by OSC 10 as 0xRRGGBB, or null.</summary>
    public int? ForegroundOverride { get; internal set; }

    /// <summary>Default background set by OSC 11 as 0xRRGGBB, or null.</summary>
    public int? BackgroundOverride { get; internal set; }

    /// <summary>Cursor colour set by OSC 12 as 0xRRGGBB, or null.</summary>
    public int? CursorColorOverride { get; internal set; }

    internal void SetPaletteOverride(int index, int rgb) => _paletteOverrides[index] = rgb;

    internal void ResetPaletteOverride(int? index)
    {
        if (index is null) _paletteOverrides.Clear();
        else _paletteOverrides.Remove(index.Value);
    }

    internal void ClearColorOverrides()
    {
        _paletteOverrides.Clear();
        ForegroundOverride = null;
        BackgroundOverride = null;
        CursorColorOverride = null;
    }

    /// <summary>
    /// Fired when the cursor style or blink setting changes.
    /// </summary>
    public event EventHandler<TerminalEvents.CursorStyleChangedEventArgs>? CursorStyleChanged;

    // Events - Standard C# EventHandler pattern
    /// <summary>
    /// Fired when the terminal wants to send data back to the application.
    /// </summary>
    public event EventHandler<TerminalEvents.DataEventArgs>? DataReceived;

    /// <summary>
    /// Fired when the terminal title changes.
    /// </summary>
    public event EventHandler<TerminalEvents.TitleChangeEventArgs>? TitleChanged;

    /// <summary>
    /// Fired with the raw payload (<c>"9;text"</c>, <c>"777;notify;t;b"</c>) of EVERY OSC sequence,
    /// before the built-in handling. Lets a host act on sequences the emulator has no screen effect for
    /// (notifications, progress, app-defined state). Handlers run on the feeding thread: keep them cheap.
    /// </summary>
    public event Action<string>? OscReceived;

    /// <summary>
    /// Fired after a full reset (RIS, <c>ESC c</c>) has been applied — never for a soft reset (DECSTR). Lets a host
    /// drop state a full reset ends that the emulator does not hold (the daemon's program-status records).
    /// Runs on the feeding thread, in stream order with <see cref="OscReceived"/>: keep it cheap.
    /// </summary>
    public event Action? FullReset;

    internal void RaiseFullReset()
    {
        try { FullReset?.Invoke(); }
        catch { /* a host observer must never break the parse */ }
    }

    /// <summary>
    /// Fired when the terminal bell is activated.
    /// </summary>
    public event EventHandler? BellRang;

    /// <summary>
    /// Fired when the terminal is resized.
    /// </summary>
    public event EventHandler<TerminalEvents.ResizeEventArgs>? Resized;

    /// <summary>
    /// Fired when the viewport scrolls.
    /// </summary>
    public event EventHandler? Scrolled;

    /// <summary>
    /// Fired when a line feed occurs.
    /// </summary>
    public event EventHandler<TerminalEvents.LineFeedEventArgs>? LineFed;

    /// <summary>
    /// Fired when the current directory changes.
    /// </summary>
    public event EventHandler<TerminalEvents.DirectoryChangeEventArgs>? DirectoryChanged;

    /// <summary>
    /// Fired when a hyperlink is encountered.
    /// </summary>
    public event EventHandler<TerminalEvents.HyperlinkEventArgs>? HyperlinkChanged;

    // Window manipulation events
    /// <summary>
    /// Fired when a window move command is received.
    /// </summary>
    public event EventHandler<TerminalEvents.WindowMovedEventArgs>? WindowMoved;

    /// <summary>
    /// Fired when a window resize command is received.
    /// </summary>
    public event EventHandler<TerminalEvents.WindowResizedEventArgs>? WindowResized;

    /// <summary>
    /// Fired when a window minimize command is received.
    /// </summary>
    public event EventHandler? WindowMinimized;

    /// <summary>
    /// Fired when a window maximize command is received.
    /// </summary>
    public event EventHandler? WindowMaximized;

    /// <summary>
    /// Fired when a window restore command is received.
    /// </summary>
    public event EventHandler? WindowRestored;

    /// <summary>
    /// Fired when a window raise command is received.
    /// </summary>
    public event EventHandler? WindowRaised;

    /// <summary>
    /// Fired when a window lower command is received.
    /// </summary>
    public event EventHandler? WindowLowered;

    /// <summary>
    /// Fired when a window refresh command is received.
    /// </summary>
    public event EventHandler? WindowRefreshed;

    /// <summary>
    /// Fired when a window fullscreen command is received.
    /// </summary>
    public event EventHandler? WindowFullscreened;

    /// <summary>
    /// Fired when window information is requested.
    /// </summary>
    public event EventHandler<TerminalEvents.WindowInfoRequestedEventArgs>? WindowInfoRequested;

    /// <summary>
    /// Fired when the active buffer is changed.
    /// </summary>
    public event EventHandler<TerminalEvents.BufferChangedEventArgs>? BufferChanged;

    /// <summary>
    /// Inline images (sixel, iTerm2 OSC 1337 File) drawn on this terminal: where they sit and,
    /// within a byte bound, their payloads for <see cref="TerminalSerializer"/> to re-emit. Local,
    /// not in the fork. Inert until a cell pixel size is set (<see cref="XTerm.Images.TerminalImages.SetCellSize"/>):
    /// an image's extent in cells depends on it, so without one an image moves nothing.
    /// </summary>
    public XTerm.Images.TerminalImages Images { get; }

    public Terminal(TerminalOptions? options = null)
    {
        Options = options ?? new TerminalOptions();
        Cols = Options.Cols;
        Rows = Options.Rows;
        Title = string.Empty;

        // Initialize buffers
        _normalBuffer = new Buffer.TerminalBuffer(Cols, Rows, Options.Scrollback);
        // The alternate buffer is created on first use (SwitchToAltBuffer) and released when a
        // full-screen program leaves it (1049l) or the terminal is reset: a shell that never runs
        // one should not keep a whole screen of cells for it.
        _altBuffer = null;
        _buffer = _normalBuffer;
        _usingAltBuffer = false;

        // Initialize parser and input handler
        // InputHandler.HandleCsi reads its parameters and returns; nothing keeps them, so the
        // per-sequence copy buys nothing here.
        _parser = new EscapeSequenceParser { ShareCsiParams = true };
        _inputHandler = new InputHandler(this);
        _keyboardInput = new KeyboardInputGenerator(this);
        _mouseTracker = new MouseTracker(this);
        _selectionManager = new SelectionManager(this);

        // Subscribe to the parser's allocation-free events rather than their EventArgs twins
        // (Print/Execute/Csi/Esc), which would cost an object per character or sequence. OSC is
        // rare enough to keep its classic event.
        _parser.PrintCodePoint += _inputHandler.PrintCodePoint;
        _parser.PrintAsciiRun += OnParserPrintAsciiRun;
        _parser.ExecuteCode += HandleExecute;
        _parser.CsiSequence += _inputHandler.HandleCsi;
        _parser.EscSequence += _inputHandler.HandleEsc;
        _parser.Osc += OnParserOsc;

        Images = new XTerm.Images.TerminalImages(this);
        _parser.DcsHandler = Images.SixelHandler;
        _parser.InlineImageHandler = Images.InlineImageHandler;

        InsertMode = false;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        BracketedPasteMode = false;
        OriginMode = false;
        CursorVisible = true;
        ReverseWraparound = false;
        SendFocusEvents = false;
    }

    private void OnParserPrintAsciiRun(ReadOnlySpan<char> run)
    {
        _inputHandler.PrintAsciiRun(run);
    }

    /// <summary>
    /// The bulk ASCII print path (<see cref="EscapeSequenceParser.PrintAsciiRun"/>). On by
    /// default; switching it off sends every printable character through the per-character
    /// <see cref="InputHandler.PrintCodePoint"/>, which is the reference the bulk path is tested against.
    /// </summary>
    internal bool AsciiFastPath
    {
        get => _asciiFastPath;
        set
        {
            if (value == _asciiFastPath) return;
            _asciiFastPath = value;
            if (value) _parser.PrintAsciiRun += OnParserPrintAsciiRun;
            else _parser.PrintAsciiRun -= OnParserPrintAsciiRun;
        }
    }

    private bool _asciiFastPath = true;

    /// <summary>
    /// Handles OSC events from the parser.
    /// </summary>
    private void OnParserOsc(object? sender, OscEventArgs e)
    {
        try { OscReceived?.Invoke(e.Data); }
        catch { /* a host observer must never break the parse */ }
        _inputHandler.HandleOsc(e.Data);
    }

    /// <summary>
    /// Writes data to the terminal.
    /// </summary>
    public void Write(string data)
    {
        if (string.IsNullOrEmpty(data))
            return;

        _parser.Parse(data.AsSpan());
    }

    /// <summary>
    /// Writes data to the terminal without requiring it to be a string.
    /// </summary>
    public void Write(ReadOnlySpan<char> data)
    {
        if (data.IsEmpty)
            return;

        _parser.Parse(data);
    }

    /// <summary>
    /// Writes data to the terminal as a line (adds line feed).
    /// </summary>
    public void WriteLine(string data)
    {
        Write(data + "\r\n");
    }

    /// <summary>
    /// Resizes the terminal.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols == Cols && rows == Rows)
            return;

        var oldCols = Cols;
        var oldRows = Rows;

        Cols = cols;
        Rows = rows;

        // Resize buffers. Only the normal buffer reflows: the alternate buffer belongs to a
        // full-screen program that repaints it on SIGWINCH, so rearranging its cells would show a
        // frame the program never drew and is about to overwrite.
        _normalBuffer?.Resize(cols, rows, reflow: true);
        _altBuffer?.Resize(cols, rows, reflow: false);
        ResizeSavedAltScreens(cols, rows);

        // A column change reflows the normal buffer, splitting and joining the rows an image's
        // tiles sit on; the picture that would describe is not one anyone drew. Drop them.
        if (cols != oldCols)
            Images.Clear();

        Resized?.Invoke(this, new TerminalEvents.ResizeEventArgs(cols, rows));
    }

    /// <summary>
    /// Resets the terminal to initial state.
    /// </summary>
    public void Reset()
    {
        // Reset to normal buffer
        if (_usingAltBuffer)
        {
            _buffer = _normalBuffer!;
            _usingAltBuffer = false;
            _inputHandler.SetBuffer(_buffer);
        }
        // RIS ends every alternate screen, the saved ones included.
        ClearSavedAltScreens();
        ReleaseAltBuffer();

        // Reset parser
        _parser.Reset();
        Images.Reset();

        // Reset modes
        InsertMode = false;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        BracketedPasteMode = false;
        OriginMode = false;
        CursorVisible = true;
        ReverseWraparound = false;
        ReverseVideo = false;
        SendFocusEvents = false;
        EightBitInput = false;
        MetaSendsEscape = false;  // Default is disabled
        AltSendsEscape = false;
        Win32InputMode = false;
        ClearColorOverrides();
        // Mouse reporting, focus reporting, the cursor shape and the keyboard protocol are modes
        // too: RIS ends them (xterm does), or a snapshot after a reset re-arms what it turned off.
        _mouseTracker.TrackingMode = MouseTrackingMode.None;
        _mouseTracker.Encoding = MouseEncoding.Default;
        _mouseTracker.FocusEvents = false;
        CursorShape = 0;
        _kittyKeyboardNormal.Reset();
        _kittyKeyboardAlt.Reset();

        // Reset cursor
        _buffer.SetCursor(0, 0);
        _buffer.ResetScrollRegion();

        // Clear buffers
        ClearBuffer();
    }

    /// <summary>
    /// Clears the entire buffer.
    /// </summary>
    public void Clear()
    {
        ClearBuffer();
    }

    private void ClearBuffer()
    {
        // Clear all lines in the buffer (including scrollback)
        // and reset line attributes (double-width/double-height) to normal
        for (int i = 0; i < _buffer.Lines.Length; i++)
        {
            var line = _buffer.Lines[i];
            if (line != null)
            {
                line.Fill(BufferCell.Space);
                line.LineAttribute = LineAttribute.Normal;
            }
        }
        _buffer.SetCursor(0, 0);
    }

    /// <summary>
    /// Scrolls the viewport by a specified number of lines.
    /// </summary>
    public void ScrollLines(int lines)
    {
        _buffer.ScrollDisp(lines);
        Scrolled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Scrolls the viewport to the top.
    /// </summary>
    public void ScrollToTop()
    {
        _buffer.ScrollToTop();
        Scrolled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Scrolls the viewport to the bottom.
    /// </summary>
    public void ScrollToBottom()
    {
        _buffer.ScrollToBottom();
        Scrolled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Gets the content of a line as a string.
    /// </summary>
    public string GetLine(int line)
    {
        if (line < 0 || line >= _buffer.Lines.Length)
            return string.Empty;
            
        var bufferLine = _buffer.Lines[line];
        return bufferLine?.TranslateToString(true) ?? string.Empty;
    }

    /// <summary>
    /// Gets all visible lines as strings.
    /// </summary>
    public string[] GetVisibleLines()
    {
        var lines = new string[Rows];
        for (int i = 0; i < Rows; i++)
        {
            lines[i] = GetLine(_buffer.YDisp + i);
        }
        return lines;
    }

    /// <summary>
    /// Generates an escape sequence for a key press.
    /// </summary>
    /// <param name="key">The key that was pressed</param>
    /// <param name="modifiers">Modifier keys (Shift, Alt, Control)</param>
    /// <returns>The escape sequence string to send to the application</returns>
    public string GenerateKeyInput(Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        return _keyboardInput.GenerateKeySequence(key, modifiers);
    }

    /// <summary>
    /// Generates an escape sequence for a character with modifiers.
    /// </summary>
    /// <param name="c">The character that was typed</param>
    /// <param name="modifiers">Modifier keys (Shift, Alt, Control)</param>
    /// <returns>The escape sequence string to send to the application</returns>
    public string GenerateCharInput(char c, KeyModifiers modifiers = KeyModifiers.None)
    {
        return _keyboardInput.GenerateCharSequence(c, modifiers);
    }

    /// <summary>
    /// Generates an escape sequence for a mouse event.
    /// </summary>
    /// <param name="button">The mouse button</param>
    /// <param name="x">The column position (0-based)</param>
    /// <param name="y">The row position (0-based)</param>
    /// <param name="eventType">The type of mouse event</param>
    /// <param name="modifiers">Modifier keys held during the event</param>
    /// <returns>The escape sequence string to send to the application</returns>
    public string GenerateMouseEvent(MouseButton button, int x, int y, MouseEventType eventType, KeyModifiers modifiers = KeyModifiers.None)
    {
        return _mouseTracker.GenerateMouseEvent(button, x, y, eventType, modifiers);
    }

    /// <summary>
    /// Generates an escape sequence for a focus event (focus in/out).
    /// </summary>
    /// <param name="focused">True if focused, false if lost focus</param>
    /// <returns>The escape sequence string to send to the application</returns>
    public string GenerateFocusEvent(bool focused)
    {
        return _mouseTracker.GenerateFocusEvent(focused);
    }

    /// <summary>
    /// Gets the current mouse tracking mode.
    /// </summary>
    public MouseTrackingMode MouseTrackingMode => _mouseTracker.TrackingMode;

    /// <summary>
    /// Gets the current mouse encoding format.
    /// </summary>
    public MouseEncoding MouseEncoding => _mouseTracker.Encoding;

    /// <summary>
    /// Gets the selection manager for text selection.
    /// </summary>
    public SelectionManager Selection => _selectionManager;

    /// <summary>
    /// Gets the mouse tracker (internal use for mode setting).
    /// </summary>
    internal MouseTracker GetMouseTracker() => _mouseTracker;

    // Internal methods for raising events (called by InputHandler)
    internal void RaiseDataReceived(string data) => 
        DataReceived?.Invoke(this, new TerminalEvents.DataEventArgs(data));
    
    internal void RaiseTitleChanged(string title) => 
        TitleChanged?.Invoke(this, new TerminalEvents.TitleChangeEventArgs(title));
    
    internal void RaiseDirectoryChanged(string directory) => 
        DirectoryChanged?.Invoke(this, new TerminalEvents.DirectoryChangeEventArgs(directory));

    internal void RaiseHyperlinkChanged(string? url) =>
        HyperlinkChanged?.Invoke(this, new TerminalEvents.HyperlinkEventArgs(url ?? string.Empty, url == null));
    
    internal void RaiseWindowMoved(int x, int y) => 
        WindowMoved?.Invoke(this, new TerminalEvents.WindowMovedEventArgs(x, y));
    
    internal void RaiseWindowResized(int width, int height) => 
        WindowResized?.Invoke(this, new TerminalEvents.WindowResizedEventArgs(width, height));
    
    internal void RaiseWindowMinimized() => 
        WindowMinimized?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowMaximized() => 
        WindowMaximized?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowRestored() => 
        WindowRestored?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowRaised() => 
        WindowRaised?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowLowered() => 
        WindowLowered?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowRefreshed() => 
        WindowRefreshed?.Invoke(this, EventArgs.Empty);
    
    internal void RaiseWindowFullscreened() => 
        WindowFullscreened?.Invoke(this, EventArgs.Empty);
    
    internal TerminalEvents.WindowInfoRequestedEventArgs RaiseWindowInfoRequested(WindowInfoRequest request)
    {
        var args = new TerminalEvents.WindowInfoRequestedEventArgs(request);
        WindowInfoRequested?.Invoke(this, args);
        return args;
    }

    /// <summary>
    /// Updates cursor style and blink settings and notifies listeners if changed.
    /// </summary>
    /// <param name="style">Cursor rendering style.</param>
    /// <param name="blink">Whether the cursor should blink.</param>
    public void SetCursorStyle(CursorStyle style, bool blink)
    {
        var changed = Options.CursorStyle != style || Options.CursorBlink != blink;
        Options.CursorStyle = style;
        Options.CursorBlink = blink;

        if (changed)
        {
            CursorStyleChanged?.Invoke(this, new TerminalEvents.CursorStyleChangedEventArgs(style, blink));
        }
    }

    /// <summary>
    /// Switches to the alternate buffer.
    /// </summary>
    public void SwitchToAltBuffer()
    {
        if (_usingAltBuffer)
            return;

        _altBuffer ??= new Buffer.TerminalBuffer(Cols, Rows, 0); // Alt buffer has no scrollback
        _buffer = _altBuffer;
        _usingAltBuffer = true;
        _inputHandler.SetBuffer(_buffer);
        Images.OnBufferChanged();
        _altImageLayer = NewImageLayer();
        OnEnteredAltScreen();
        BufferChanged?.Invoke(this, new TerminalEvents.BufferChangedEventArgs(BufferType.Alternate));
    }

    /// <summary>
    /// Switches to the normal buffer.
    /// </summary>
    public void SwitchToNormalBuffer()
    {
        if (!_usingAltBuffer)
            return;

        _buffer = _normalBuffer!;
        _usingAltBuffer = false;
        _inputHandler.SetBuffer(_buffer);
        // The mode handlers pop a saved alternate screen before coming here; anything still saved
        // has no screen to return to.
        ClearSavedAltScreens();
        Images.OnBufferChanged();
        BufferChanged?.Invoke(this, new TerminalEvents.BufferChangedEventArgs(BufferType.Normal));
    }

    /// <summary>
    /// Drops the alternate buffer while the normal one is active, so it is not retained between
    /// full-screen programs; the next <see cref="SwitchToAltBuffer"/> creates a fresh one. Called
    /// on leaving mode 1049 (whose entry clears the alternate screen anyway, so nothing visible is
    /// lost) and on reset. Modes 47 and 1047 keep it: their alternate screen is not cleared on
    /// entry, so its contents are still owed to the next switch.
    /// </summary>
    internal void ReleaseAltBuffer()
    {
        if (!_usingAltBuffer)
        {
            _altBuffer = null;
            // The keyboard flags belong to the screen: a fresh alternate screen starts with none.
            _kittyKeyboardAlt.Reset();
        }
    }

    /// <summary>True while an alternate buffer exists (it is created lazily and released). For tests.</summary>
    internal bool HasAltBuffer => _altBuffer is not null;


    /// <summary>
    /// Handles C0 control characters.
    /// </summary>
    private void HandleExecute(int code)
    {
        switch (code)
        {
            case 0x07: // BEL
                BellRang?.Invoke(this, EventArgs.Empty);
                break;

            case 0x08: // BS - Backspace
                if (_buffer.X > 0)
                {
                    _buffer.SetCursor(_buffer.X - 1, _buffer.Y);
                }
                break;

            case 0x09: // HT - Tab
                {
                    var nextTabStop = ((_buffer.X + 8) / 8) * 8;
                    _buffer.SetCursor(Math.Min(nextTabStop, Cols - 1), _buffer.Y);
                }
                break;

            case 0x0A: // LF - Line Feed
            case 0x0B: // VT - Vertical Tab
            case 0x0C: // FF - Form Feed
                LineFeed();
                break;

            case 0x0D: // CR - Carriage Return
                _buffer.SetCursor(0, _buffer.Y);
                break;

            case 0x0E: // SO - Shift Out (select G1 charset)
                _inputHandler.ShiftOut();
                break;
                
            case 0x0F: // SI - Shift In (select G0 charset)
                _inputHandler.ShiftIn();
                break;
        }
    }

    /// <summary>A line feed exactly as LF performs it, for image placement (the addon calls xterm's own lineFeed).</summary>
    internal void ImageLineFeed() => LineFeed();

    /// <summary>
    /// Performs a line feed operation.
    /// </summary>
    private void LineFeed()
    {
        if (_buffer.Y == _buffer.ScrollBottom)
        {
            // Scroll up
            _buffer.ScrollUp(1);
        }
        else
        {
            // Move cursor down
            var from = _buffer.Y;
            _buffer.SetCursor(_buffer.X, _buffer.Y + 1);
            // An explicit line feed: the row begins a line, whatever it once continued (xterm.js, lineFeed).
            if (_buffer.Y != from && _buffer.Lines[_buffer.YBase + _buffer.Y] is { } row) row.IsWrapped = false;
        }

        // If ConvertEol is enabled, also do a carriage return (move to column 0)
        if (Options.ConvertEol)
        {
            _buffer.SetCursor(0, _buffer.Y);
        }

        LineFed?.Invoke(this, new TerminalEvents.LineFeedEventArgs("\n"));
    }

    /// <summary>
    /// Disposes the terminal and releases resources.
    /// </summary>
    public void Dispose()
    {
        // Unsubscribe from parser events
        _parser.PrintCodePoint -= _inputHandler.PrintCodePoint;
        _parser.PrintAsciiRun -= OnParserPrintAsciiRun;
        _parser.ExecuteCode -= HandleExecute;
        _parser.CsiSequence -= _inputHandler.HandleCsi;
        _parser.EscSequence -= _inputHandler.HandleEsc;
        _parser.Osc -= OnParserOsc;

        // Clear all event subscriptions
        DataReceived = null;
        TitleChanged = null;
        OscReceived = null;
        FullReset = null;
        BellRang = null;
        Resized = null;
        Scrolled = null;
        LineFed = null;
        DirectoryChanged = null;
        HyperlinkChanged = null;
        
        // Clear window manipulation events
        WindowMoved = null;
        WindowResized = null;
        WindowMinimized = null;
        WindowMaximized = null;
        WindowRestored = null;
        WindowRaised = null;
        WindowLowered = null;
        WindowRefreshed = null;
        WindowFullscreened = null;
        WindowInfoRequested = null;
    }
}
