using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.Pty;

/// <summary>
/// Terminal rendering mode
/// </summary>
public enum TerminalMode
{
    /// <summary>
    /// Rich mode - parse output, strip ANSI, render structured UI
    /// </summary>
    Rich,

    /// <summary>
    /// Raw mode - pass through to xterm.js for full terminal emulation
    /// </summary>
    Raw
}

/// <summary>
/// Monitors PTY output stream to detect when to switch between rich and raw terminal modes.
/// Processes output chunks, detects TUI triggers, and routes output to appropriate handlers.
/// </summary>
public sealed class PtyStreamMonitor
{
    private readonly object _lock = new();
    private readonly StringBuilder _buffer = new();

    // Terminal state tracking
    private bool _alternateScreenActive;
    private bool _mouseTrackingEnabled;
    private bool _cursorPositionRequested;
    private int _lastCursorRow;

    // These are tracked for future use but not currently used in mode decisions
#pragma warning disable CS0414 // Field is assigned but never used
#pragma warning restore CS0414

    // Debounce rapid mode changes
    private DateTime _lastModeChange = DateTime.MinValue;
    private static readonly TimeSpan ModeChangeDebounce = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Current terminal mode
    /// </summary>
    public TerminalMode CurrentMode { get; private set; } = TerminalMode.Rich;

    /// <summary>
    /// Event fired when terminal mode changes
    /// </summary>
    public event Action<TerminalMode, TerminalModeReason>? ModeChanged;

    /// <summary>
    /// Event fired with stripped/parsed output for rich mode rendering
    /// </summary>
    public event Action<string>? RichOutput;

    /// <summary>
    /// Event fired with raw output for xterm.js passthrough
    /// </summary>
    public event Action<string>? RawOutput;

    /// <summary>
    /// Process output from the PTY and route to appropriate handlers
    /// </summary>
    public void ProcessOutput(string data)
    {
        if (string.IsNullOrEmpty(data))
            return;

        lock (_lock)
        {
            _buffer.Append(data);
            var content = _buffer.ToString();

            // Analyze for mode transitions
            var (newMode, reason) = AnalyzeForModeChange(content);

            if (newMode != CurrentMode && DateTime.UtcNow - _lastModeChange > ModeChangeDebounce)
            {
                CurrentMode = newMode;
                _lastModeChange = DateTime.UtcNow;
                ModeChanged?.Invoke(newMode, reason);
            }

            // Route output based on current mode
            if (CurrentMode == TerminalMode.Raw)
            {
                // In raw mode, pass everything through immediately
                RawOutput?.Invoke(content);
                _buffer.Clear();
            }
            else
            {
                // In rich mode, process and emit when we have complete units
                if (TryExtractRichContent(content, out var rich, out var remainder))
                {
                    if (!string.IsNullOrEmpty(rich))
                    {
                        RichOutput?.Invoke(rich);
                    }
                    _buffer.Clear();
                    _buffer.Append(remainder);
                }

                // A partial line is held until its newline (or a prompt) arrives, and every chunk
                // re-reads all of it: output that never ends a line (a progress bar, a stream of
                // dots, a binary dump) grew this without bound and made each chunk cost the whole
                // backlog — quadratic in the line's length. Past the cap the partial line is
                // emitted as it stands; rich output then shows it split, and nothing is lost.
                if (_buffer.Length > MaxPendingChars)
                {
                    var pending = AnsiParser.StripSequences(_buffer.ToString());
                    _buffer.Clear();
                    if (!string.IsNullOrEmpty(pending)) RichOutput?.Invoke(pending);
                }
            }
        }
    }

    /// <summary>The longest partial line held back in rich mode before it is emitted anyway.</summary>
    internal const int MaxPendingChars = 4096;

    /// <summary>Characters currently held back (tests).</summary>
    internal int PendingLength
    {
        get { lock (_lock) return _buffer.Length; }
    }

    /// <summary>
    /// Force flush any buffered content
    /// </summary>
    public void Flush()
    {
        lock (_lock)
        {
            var content = _buffer.ToString();
            if (string.IsNullOrEmpty(content))
                return;

            if (CurrentMode == TerminalMode.Raw)
            {
                RawOutput?.Invoke(content);
            }
            else
            {
                var stripped = AnsiParser.StripSequences(content);
                if (!string.IsNullOrEmpty(stripped))
                {
                    RichOutput?.Invoke(stripped);
                }
            }
            _buffer.Clear();
        }
    }

    /// <summary>
    /// Reset monitor state (e.g., when process exits)
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _buffer.Clear();
            _alternateScreenActive = false;
            _mouseTrackingEnabled = false;
            _cursorPositionRequested = false;
            _lastCursorRow = 0;

            if (CurrentMode != TerminalMode.Rich)
            {
                CurrentMode = TerminalMode.Rich;
                ModeChanged?.Invoke(TerminalMode.Rich, TerminalModeReason.ProcessExited);
            }
        }
    }

    private (TerminalMode mode, TerminalModeReason reason) AnalyzeForModeChange(string content)
    {
        // Tokenize and analyze ANSI sequences
        foreach (var token in AnsiParser.Tokenize(content))
        {
            UpdateStateFromToken(token);
        }

        // Determine mode based on accumulated state
        if (_alternateScreenActive)
        {
            return (TerminalMode.Raw, TerminalModeReason.AlternateScreen);
        }

        if (_mouseTrackingEnabled)
        {
            return (TerminalMode.Raw, TerminalModeReason.MouseTracking);
        }

        if (_cursorPositionRequested)
        {
            // App is probing terminal - likely a TUI
            return (TerminalMode.Raw, TerminalModeReason.CursorPositionRequest);
        }

        // Heuristic: cursor positioning to row > 1 suggests TUI layout
        if (_lastCursorRow > 1)
        {
            return (TerminalMode.Raw, TerminalModeReason.CursorPositioning);
        }

        return (TerminalMode.Rich, TerminalModeReason.None);
    }

    private void UpdateStateFromToken(AnsiToken token)
    {
        switch (token.Type)
        {
            case AnsiTokenType.AlternateScreenOn:
                _alternateScreenActive = true;
                break;

            case AnsiTokenType.AlternateScreenOff:
                _alternateScreenActive = false;
                // Also reset other TUI indicators when leaving alternate screen
                _cursorPositionRequested = false;
                _lastCursorRow = 0;
                break;

            case AnsiTokenType.MouseTrackingOn:
                _mouseTrackingEnabled = true;
                break;

            case AnsiTokenType.MouseTrackingOff:
                _mouseTrackingEnabled = false;
                break;

            case AnsiTokenType.CursorPositionRequest:
                _cursorPositionRequested = true;
                break;

            case AnsiTokenType.CursorPosition:
                var pos = token.GetCursorPosition();
                if (pos.HasValue)
                {
                    _lastCursorRow = Math.Max(_lastCursorRow, pos.Value.row);
                }
                break;
        }
    }

    private bool TryExtractRichContent(string content, out string rich, out string remainder)
    {
        // Strip ANSI sequences for rich mode display
        var stripped = AnsiParser.StripSequences(content);

        // Wait for complete lines before emitting
        var lastNewline = stripped.LastIndexOf('\n');
        if (lastNewline >= 0)
        {
            rich = stripped[..(lastNewline + 1)];
            remainder = stripped[(lastNewline + 1)..];
            return true;
        }

        // Check for prompt patterns (line ending with common prompt chars)
        if (IsLikelyPrompt(stripped))
        {
            rich = stripped;
            remainder = "";
            return true;
        }

        // Buffer incomplete content
        rich = "";
        remainder = stripped;
        return false;
    }

    private static bool IsLikelyPrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.TrimEnd();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        // Common prompt endings
        var lastChar = trimmed[^1];
        return lastChar is '$' or '>' or '#' or '%' or ':' or '?' or '→' or '❯';
    }
}

/// <summary>
/// Reason for terminal mode change
/// </summary>
public enum TerminalModeReason
{
    None,
    AlternateScreen,
    MouseTracking,
    CursorPositionRequest,
    CursorPositioning,
    ProcessExited
}
