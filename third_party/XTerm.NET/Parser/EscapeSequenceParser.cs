using System.Buffers;
using System.Diagnostics;
using System.Text;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Events.Parser;

namespace XTerm.Parser;

/// <summary>
/// VT100/ANSI escape sequence parser implementing a state machine.
/// Based on Paul Williams' ANSI parser state machine.
/// </summary>
public class EscapeSequenceParser
{
    private ParserState _state;
    private readonly Params _params;
    private readonly StringBuilder _collect;
    private StringBuilder _osc;
    private readonly StringBuilder _dcs;

    // ---- Hard caps. The parser runs in the session daemon's PTY read loop for every terminal, so
    // ---- nothing a program prints — a hostile escape sequence, or `cat` of a binary — may make it
    // ---- accumulate without bound. Past a cap the sequence is dropped, never grown.

    /// <summary>
    /// Longest OSC payload, in UTF-16 chars, that is kept. A longer one stops accumulating at the
    /// cap and is dropped when it terminates (xterm.js does the same, at 10 MB). OSC 52 / 1337
    /// payloads are the only legitimate large ones, and neither is used by this emulator.
    /// </summary>
    public const int MaxOscPayloadChars = 1 << 20;

    /// <summary>
    /// Capacity above which the OSC builder is replaced rather than cleared after a sequence, so
    /// one large payload does not pin its buffer for the life of the terminal.
    /// </summary>
    private const int OscRetainedCapacity = 4096;

    /// <summary>
    /// Most intermediates / private markers collected for one ESC or CSI sequence. Real ones use at
    /// most two (<c>CSI ? $ p</c>); a sequence with more is not one any handler knows, so it is
    /// dropped rather than dispatched.
    /// </summary>
    public const int MaxCollectChars = 4;

    private const int Can = 0x18;
    private const int Sub = 0x1A;
    private const int StC1 = 0x9C;

    private bool _oscOverflow;
    private bool _collectOverflow;
    private bool _paramsFull;

    /// <summary>The digits being read belong to a sub-parameter (a ':' came after the last ';').</summary>
    private bool _inSubParam;

    /// <summary>The current sub-parameter was past <see cref="Params.MaxSubParams"/>; its digits are dropped.</summary>
    private bool _subParamDropped;

    /// <summary>What the parser is holding right now — for the bounds tests.</summary>
    internal int OscBufferCapacity => _osc.Capacity;
    internal int CollectLength => _collect.Length;
    internal int ParamCount => _params.Length;
    internal ParserState State => _state;

    // Parser events - Standard C# event pattern
    /// <summary>
    /// Fired when printable characters are parsed.
    /// </summary>
    public event EventHandler<PrintEventArgs>? Print;

    /// <summary>
    /// Fired when control characters are executed.
    /// </summary>
    public event EventHandler<ExecuteEventArgs>? Execute;

    /// <summary>
    /// Fired when CSI sequences are parsed.
    /// </summary>
    public event EventHandler<CsiEventArgs>? Csi;

    /// <summary>
    /// Fired when ESC sequences are parsed.
    /// </summary>
    public event EventHandler<EscEventArgs>? Esc;

    /// <summary>
    /// Fired when OSC sequences are parsed.
    /// </summary>
    public event EventHandler<OscEventArgs>? Osc;

    /// <summary>
    /// Never raised: a DCS payload is streamed to <see cref="DcsHandler"/> instead, and only when
    /// it asks for it. Retained for source compatibility.
    /// </summary>
#pragma warning disable CS0067
    [Obsolete("Never raised; DCS payloads go to DcsHandler. Retained for source compatibility.")]
    public event EventHandler<DcsEventArgs>? Dcs;
#pragma warning restore CS0067

    /// <summary>
    /// Offered every complete DCS introducer (its intermediates, parameters and final byte). When
    /// its <see cref="IDcsHandler.Hook"/> accepts, the payload is streamed to it character by
    /// character and ended with <see cref="IDcsHandler.Unhook"/>; otherwise the payload is skipped
    /// as before. The handler owns any bound on what it keeps; the parser keeps nothing.
    /// </summary>
    public IDcsHandler? DcsHandler { get; set; }

    /// <summary>
    /// The prefix of an OSC payload that is streamed to <see cref="InlineImageHandler"/> instead of
    /// being accumulated: iTerm2's inline image protocol, whose payload is a whole base64 file and
    /// may legitimately exceed <see cref="MaxOscPayloadChars"/>.
    /// </summary>
    public const string InlineImageOscPrefix = "1337;File=";

    /// <summary>
    /// Receives OSC payloads that begin with <see cref="InlineImageOscPrefix"/> (everything after
    /// the prefix, streamed) in place of an <see cref="Osc"/> event. Null keeps them on the
    /// ordinary OSC path and its cap.
    /// </summary>
    public IOscStreamHandler? InlineImageHandler { get; set; }

    /// <summary>The DCS handler that accepted the sequence in progress, or null (payload skipped).</summary>
    private IDcsHandler? _dcsActive;

    /// <summary>The OSC in progress is being streamed to <see cref="InlineImageHandler"/>.</summary>
    private bool _oscStreaming;

    public EscapeSequenceParser()
    {
        _state = ParserState.Ground;
        _params = new Params();
        _collect = new StringBuilder();
        _osc = new StringBuilder();
        _dcs = new StringBuilder();
    }

    /// <summary>
    /// Fired, in place of one <see cref="Print"/> per character, for a run of printable ASCII
    /// (0x20-0x7E) read in the Ground state. Only raised while it has a subscriber; without one,
    /// every character of the run goes through <see cref="Print"/> exactly as before.
    /// </summary>
    /// <remarks>
    /// The bulk path exists because <see cref="Print"/> costs a string, an event-args object and
    /// an event per character, and printable ASCII is nearly all of what a terminal prints. A
    /// run never contains a control character, DEL, or anything outside ASCII, so it can never
    /// need the parser's state machine, combining-character handling, or a width other than 1.
    /// </remarks>
    public event PrintAsciiRunHandler? PrintAsciiRun;

    // The allocation-free events. Each is raised BESIDE its classic EventArgs twin (the classic
    // event allocates its args only when it has a subscriber, so an owner that subscribes to these
    // alone pays nothing per character). A handler must not be subscribed to both twins, or it runs
    // twice.

    /// <summary>
    /// Raised with the code point for every character <see cref="Print"/> is raised for — no
    /// string and no <see cref="PrintEventArgs"/> per character.
    /// </summary>
    public event PrintCodePointHandler? PrintCodePoint;

    /// <summary>Raised with the code for every control <see cref="Execute"/> is raised for.</summary>
    public event ExecuteCodeHandler? ExecuteCode;

    /// <summary>Raised for every sequence <see cref="Csi"/> is raised for, with the same arguments.</summary>
    public event CsiSequenceHandler? CsiSequence;

    /// <summary>Raised for every sequence <see cref="Esc"/> is raised for, with the same arguments.</summary>
    public event EscSequenceHandler? EscSequence;

    /// <summary>
    /// When true, <see cref="Csi"/> handlers receive the parser's own <see cref="Params"/>
    /// instance rather than a copy, valid only for the duration of the call: the parser resets
    /// and refills it for the next sequence. Off by default, so a handler that keeps the
    /// parameters is safe; turn it on only when every handler is done with them on return.
    /// </summary>
    /// <remarks>
    /// The copy is a <see cref="Params"/> and two lists per sequence — more than half of what a
    /// colour-heavy stream allocates.
    /// </remarks>
    public bool ShareCsiParams { get; set; }

    /// <summary>
    /// Parses input data byte by byte.
    /// </summary>
    public void Parse(string data) => Parse(data.AsSpan());

    /// <summary>
    /// Printable ASCII (0x20-0x7E), for the Ground-state run scan.
    /// </summary>
    /// <remarks>
    /// A <see cref="SearchValues{T}"/> rather than <c>IndexOfAnyExceptInRange(' ', '~')</c>: the
    /// range overload allocated 96 B on every call that FOUND a non-printable char when run under
    /// the vstest host (0 B in a console app with the same assembly), and that call happens once
    /// per control char, escape and non-ASCII char, ~15 B per input byte of a TUI redraw. This
    /// overload measured 0 B in both, and vectorises the same way.
    /// </remarks>
    private static readonly SearchValues<char> PrintableAscii = SearchValues.Create(
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");

    /// <summary>
    /// Parses input data code point by code point, with runs of printable ASCII in the Ground
    /// state handed over in bulk (<see cref="PrintAsciiRun"/>).
    /// </summary>
    public void Parse(ReadOnlySpan<char> data)
    {
        var i = 0;
        while (i < data.Length)
        {
            if (_state == ParserState.Ground)
            {
                var rest = data[i..];
                var run = rest.IndexOfAnyExcept(PrintableAscii);
                if (run < 0) run = rest.Length;
                if (run > 0)
                {
                    OnPrintAsciiRun(rest[..run]);
                    i += run;
                    continue;
                }
            }

            // Same decoding EnumerateRunes does: an unpaired surrogate is one U+FFFD.
            System.Text.Rune.DecodeFromUtf16(data[i..], out var rune, out var consumed);
            ParseChar(rune.Value);
            i += consumed;
        }
    }

    /// <summary>
    /// Parses a single character/code point.
    /// </summary>
    private void ParseChar(int code)
    {
        var currentState = _state;

        // C0/C1 control characters
        if (code < 0x20 || (code >= 0x80 && code < 0xA0))
        {
            switch (currentState)
            {
                case ParserState.Ground:
                case ParserState.Escape:
                case ParserState.CsiEntry:
                case ParserState.CsiParam:
                case ParserState.CsiIntermediate:
                case ParserState.CsiIgnore:
                    OnExecute(code);
                    if (code == 0x1B) // ESC
                    {
                        Transition(ParserState.Escape);
                    }
                    else if ((code == Can || code == Sub) && currentState != ParserState.Ground)
                    {
                        // CAN/SUB abort the sequence in progress (VT500, xterm.js).
                        Transition(ParserState.Ground);
                    }
                    return;

                case ParserState.OscString:
                    if (code == 0x1B || code == 0x07 || code == StC1) // ESC, BEL or 8-bit ST
                    {
                        DispatchOsc();
                        Transition(code == 0x1B ? ParserState.Escape : ParserState.Ground);
                    }
                    else if (code == Can || code == Sub)
                    {
                        // Aborted: nothing is dispatched.
                        EndOscStream(success: false);
                        Transition(ParserState.Ground);
                    }
                    else if (code >= 0x20)
                    {
                        OscPut(code);
                    }
                    return;

                case ParserState.SosPmApcString:
                    // SOS / PM / APC payloads are not interpreted and never accumulated. Before this
                    // the state had no exit at all, so a stray ESC _ swallowed every later byte the
                    // terminal received until a full reset.
                    if (code == 0x1B)
                        Transition(ParserState.Escape); // ESC \ (ST) then dispatches as a no-op ESC
                    else if (code == 0x07 || code == StC1 || code == Can || code == Sub)
                        Transition(ParserState.Ground);
                    return;

                case ParserState.DcsEntry:
                case ParserState.DcsParam:
                case ParserState.DcsIntermediate:
                case ParserState.DcsIgnore:
                case ParserState.DcsPassthrough:
                    // ESC goes to Escape, not Ground, so the '\' of an ESC \ terminator is consumed
                    // as part of the ST rather than printed. ESC and ST end an accepted payload
                    // successfully; CAN / SUB abort it (xterm.js: unhook(false)).
                    if (code == 0x1B)
                    {
                        EndDcs(success: true);
                        Transition(ParserState.Escape);
                    }
                    else if (code == StC1)
                    {
                        EndDcs(success: true);
                        Transition(ParserState.Ground);
                    }
                    else if (code == Can || code == Sub)
                    {
                        EndDcs(success: false);
                        Transition(ParserState.Ground);
                    }
                    else if (currentState == ParserState.DcsPassthrough && code < 0x20)
                    {
                        // Other C0 controls inside a payload are data to its handler (xterm.js
                        // DCS_PUT); a sixel decoder ignores them.
                        _dcsActive?.Put(code);
                    }
                    return;
            }
        }

        // Normal state machine processing
        switch (_state)
        {
            case ParserState.Ground:
                if (code >= 0x20)
                {
                    OnPrint(code);
                }
                break;

            case ParserState.Escape:
                switch (code)
                {
                    case 0x5B: // [
                        Transition(ParserState.CsiEntry);
                        break;
                    case 0x5D: // ]
                        Transition(ParserState.OscString);
                        break;
                    case 0x50: // P
                        Transition(ParserState.DcsEntry);
                        break;
                    case 0x5E: // ^
                    case 0x5F: // _
                    case 0x58: // X
                        Transition(ParserState.SosPmApcString);
                        break;
                    case >= 0x20 and < 0x30:
                        Collect(code);
                        Transition(ParserState.EscapeIntermediate);
                        break;
                    case >= 0x30 and < 0x7F:
                        DispatchEsc(code);
                        Transition(ParserState.Ground);
                        break;
                    default:
                        Transition(ParserState.Ground);
                        break;
                }
                break;

            case ParserState.EscapeIntermediate:
                if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                }
                else if (code >= 0x30 && code < 0x7F)
                {
                    DispatchEsc(code);
                    Transition(ParserState.Ground);
                }
                break;

            case ParserState.CsiEntry:
                if (code >= 0x3C && code <= 0x3F) // Private parameter markers (<, =, >, ?)
                {
                    Collect(code);
                }
                else if (code >= 0x30 && code < 0x3C) // 0-9, :, ;
                {
                    Param(code);
                    Transition(ParserState.CsiParam);
                }
                else if (code >= 0x40 && code < 0x7F)
                {
                    DispatchCsi(code);
                    Transition(ParserState.Ground);
                }
                else if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                    Transition(ParserState.CsiIntermediate);
                }
                break;

            case ParserState.CsiParam:
                // 0-9, ':' (sub-parameter separator) and ';'. ':' used to be sent here too, but
                // Param ignored it, so the digits either side merged: CSI 4:3 m read as 43 (a
                // yellow background) and colon true colour (38:2::r:g:b) was lost. A private
                // marker after the first parameter byte (< = > ?) is still ignored, as before.
                if (code >= 0x30 && code < 0x40)
                {
                    Param(code);
                }
                else if (code >= 0x40 && code < 0x7F)
                {
                    DispatchCsi(code);
                    Transition(ParserState.Ground);
                }
                else if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                    Transition(ParserState.CsiIntermediate);
                }
                break;

            case ParserState.CsiIntermediate:
                if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                }
                else if (code >= 0x40 && code < 0x7F)
                {
                    DispatchCsi(code);
                    Transition(ParserState.Ground);
                }
                break;

            case ParserState.CsiIgnore:
                if (code >= 0x40 && code < 0x7F)
                {
                    Transition(ParserState.Ground);
                }
                break;

            case ParserState.OscString:
                OscPut(code);
                break;

            case ParserState.DcsEntry:
                if (code >= 0x3C && code <= 0x3F) // private marker (< = > ?)
                {
                    Collect(code);
                }
                else if (code >= 0x30 && code < 0x3C) // 0-9, :, ;
                {
                    Param(code);
                    Transition(ParserState.DcsParam);
                }
                else if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                    Transition(ParserState.DcsIntermediate);
                }
                else if (code >= 0x40 && code < 0x7F)
                {
                    HookDcs(code);
                }
                break;

            case ParserState.DcsParam:
                if (code >= 0x30 && code < 0x3C)
                {
                    Param(code);
                }
                else if (code >= 0x3C && code <= 0x3F)
                {
                    Transition(ParserState.DcsIgnore); // a private marker after a parameter
                }
                else if (code >= 0x20 && code < 0x30)
                {
                    Collect(code);
                    Transition(ParserState.DcsIntermediate);
                }
                else if (code >= 0x40 && code < 0x7F)
                {
                    HookDcs(code);
                }
                break;

            case ParserState.DcsIntermediate:
                if (code >= 0x20 && code < 0x30)
                    Collect(code);
                else if (code >= 0x30 && code < 0x40)
                    Transition(ParserState.DcsIgnore);
                else if (code >= 0x40 && code < 0x7F)
                    HookDcs(code);
                break;

            case ParserState.DcsPassthrough:
                // Skipped (nobody accepted it) unless a handler did; the handler bounds what it keeps.
                _dcsActive?.Put(code);
                break;

            // DcsIgnore and SosPmApcString: every printable is discarded; their terminators are all
            // controls, handled above.
        }
    }

    private void Transition(ParserState newState)
    {
        // Exit actions
        switch (_state)
        {
            case ParserState.CsiEntry:
            case ParserState.CsiParam:
            case ParserState.CsiIntermediate:
            case ParserState.CsiIgnore:
                if (newState != ParserState.CsiParam && newState != ParserState.CsiIntermediate && newState != ParserState.CsiIgnore)
                {
                    ClearSequence();
                }
                break;
        }

        _state = newState;

        // Entry actions
        switch (newState)
        {
            case ParserState.Escape:
                // ESC starts a new sequence (xterm.js: CLEAR). Without this an ESC sequence's
                // intermediates were never cleared: `ESC ( B` left "(" behind, the next `ESC 7`
                // dispatched as "(7", and a run of them grew the collect buffer without bound.
                ClearSequence();
                break;

            case ParserState.CsiEntry:
            case ParserState.DcsEntry:
                ClearSequence();
                _params.AddParam(0);
                break;

            case ParserState.OscString:
                ClearOsc();
                break;
        }
    }

    /// <summary>
    /// The DCS introducer is complete: offer it to <see cref="DcsHandler"/> and stream the payload
    /// to it if it accepts. Either way the state is passthrough until a terminator.
    /// </summary>
    private void HookDcs(int finalChar)
    {
        _dcsActive = null;
        var handler = DcsHandler;
        if (handler is not null && !_collectOverflow)
        {
            try
            {
                if (handler.Hook(_collect.ToString(), _params, finalChar))
                    _dcsActive = handler;
            }
            catch
            {
                _dcsActive = null; // a handler fault must not break the parse
            }
        }
        Transition(ParserState.DcsPassthrough);
    }

    private void EndDcs(bool success)
    {
        var active = _dcsActive;
        _dcsActive = null;
        if (active is null) return;
        try { active.Unhook(success); }
        catch { /* a handler fault must not break the parse */ }
    }

    private void EndOscStream(bool success)
    {
        if (!_oscStreaming) return;
        _oscStreaming = false;
        try { InlineImageHandler?.End(success); }
        catch { /* a handler fault must not break the parse */ }
    }

    private void ClearSequence()
    {
        _params.Reset();
        _collect.Clear();
        _collectOverflow = false;
        _paramsFull = false;
        _inSubParam = false;
        _subParamDropped = false;
    }

    private void ClearOsc()
    {
        if (_osc.Capacity > OscRetainedCapacity)
            _osc = new StringBuilder();
        else
            _osc.Clear();
        _oscOverflow = false;
    }

    /// <summary>
    /// Raises the Print event.
    /// </summary>
    protected virtual void OnPrint(int code)
    {
        PrintCodePoint?.Invoke(code);
        Print?.Invoke(this, new PrintEventArgs(CellStrings.Get(code)));
    }

    /// <summary>
    /// Raises <see cref="PrintAsciiRun"/> for a run of printable ASCII, or — with no subscriber —
    /// <see cref="OnPrint"/> for each character of it, which is what the parser did before the
    /// bulk path existed.
    /// </summary>
    protected virtual void OnPrintAsciiRun(ReadOnlySpan<char> run)
    {
        var handler = PrintAsciiRun;
        if (handler is not null)
        {
            handler(run);
            return;
        }

        foreach (var c in run)
            OnPrint(c);
    }

    /// <summary>
    /// Raises the Execute event.
    /// </summary>
    protected virtual void OnExecute(int code)
    {
        ExecuteCode?.Invoke(code);
        Execute?.Invoke(this, new ExecuteEventArgs(code));
    }

    private void Collect(int code)
    {
        if (_collect.Length >= MaxCollectChars)
        {
            _collectOverflow = true; // the sequence will be dropped at its final byte
            return;
        }
        _collect.Append((char)code);
    }

    private void Param(int code)
    {
        if (code == 0x3B) // ;
        {
            _inSubParam = false;
            _subParamDropped = false;
            if (_params.Length >= Params.MaxLength)
            {
                // Past the cap every further parameter of this sequence is ignored (xterm.js
                // rejects them the same way); the first MaxLength still dispatch.
                _paramsFull = true;
                return;
            }
            _params.AddParam(0);
        }
        else if (code == 0x3A) // : — a sub-parameter of the current parameter follows
        {
            if (_paramsFull)
                return;
            _inSubParam = true;
            // Empty until a digit arrives (-1), so "38:2::1:2:3" keeps its empty colour-space id.
            // Past MaxSubParams the digits that follow are dropped rather than credited to the
            // previous sub-parameter.
            _subParamDropped = !_params.AddSubParam(-1);
        }
        else if (code >= 0x30 && code <= 0x39) // 0-9
        {
            if (_paramsFull)
                return;

            var digit = code - 0x30;

            if (_inSubParam)
            {
                if (_subParamDropped)
                    return;
                var currentSub = Math.Max(_params.LastSubParam, 0);
                _params.UpdateLastSubParam(Accumulate(currentSub, digit));
                return;
            }

            // Get current value of last parameter and update it, saturating rather than
            // overflowing into a negative count (xterm.js clamps too).
            var currentValue = _params.GetParam(_params.Length - 1, 0);
            _params.UpdateLastParam(Accumulate(currentValue, digit));
        }
        // < = > ? after the first parameter byte: ignored (they are only meaningful as a prefix).
    }

    private static int Accumulate(int current, int digit) =>
        current > (Params.MaxValue - digit) / 10 ? Params.MaxValue : current * 10 + digit;

    private void DispatchCsi(int code)
    {
        if (_collectOverflow)
            return; // more intermediates than any real sequence has: not one we know
        // Clone params so handlers get their own copy — unless the owner has said its handlers
        // never keep them (ShareCsiParams).
        var paramsClone = ShareCsiParams ? _params : _params.Clone();
        // Collected characters come BEFORE the final character (e.g., "?" before "h" gives "?h").
        // With nothing collected — nearly every sequence: SGR, cursor movement, erase — the
        // identifier is the final character alone, and that string is cached rather than built.
        string identifier;
        if (code < FinalCharStrings.Length && _collect.Length == 0)
            identifier = FinalCharStrings[code];
        else if (code < FinalCharStrings.Length && _collect.Length == 1 && _collect[0] == '?')
            identifier = PrivateFinalCharStrings[code]; // DEC private modes: ?h ?l ?r ?s ...
        else
            identifier = _collect.ToString() + (char)code;
        OnCsi(identifier, paramsClone);
    }

    /// <summary>'?' followed by each possible final character — the DEC private-mode identifiers.</summary>
    private static readonly string[] PrivateFinalCharStrings = CreatePrivateFinalCharStrings();

    private static string[] CreatePrivateFinalCharStrings()
    {
        var strings = new string[0x7F];
        for (var c = 0; c < strings.Length; c++)
            strings[c] = "?" + (char)c;
        return strings;
    }

    /// <summary>One cached string per possible CSI final character (0x40-0x7E).</summary>
    private static readonly string[] FinalCharStrings = CreateFinalCharStrings();

    private static string[] CreateFinalCharStrings()
    {
        var strings = new string[0x7F];
        for (var c = 0; c < strings.Length; c++)
            strings[c] = ((char)c).ToString();
        return strings;
    }

    /// <summary>
    /// Raises the Csi event.
    /// </summary>
    protected virtual void OnCsi(string identifier, Params parameters)
    {
        CsiSequence?.Invoke(identifier, parameters);
        Csi?.Invoke(this, new CsiEventArgs(identifier, parameters));
    }

    private void DispatchEsc(int code)
    {
        if (_collectOverflow)
            return;
        // Cached strings for the common shapes: no intermediate (ESC 7, ESC M, ESC =) or one
        // (the charset designations, ESC ( B, ESC ) 0, and ESC # 8).
        var finalChar = code < FinalCharStrings.Length ? FinalCharStrings[code] : ((char)code).ToString();
        var collected = _collect.Length switch
        {
            0 => string.Empty,
            1 when _collect[0] < FinalCharStrings.Length => FinalCharStrings[_collect[0]],
            _ => _collect.ToString(),
        };
        OnEsc(finalChar, collected);
    }

    /// <summary>
    /// Raises the Esc event.
    /// </summary>
    protected virtual void OnEsc(string finalChar, string collected)
    {
        EscSequence?.Invoke(finalChar, collected);
        Esc?.Invoke(this, new EscEventArgs(finalChar, collected));
    }

    private void OscPut(int code)
    {
        if (_oscStreaming)
        {
            InlineImageHandler?.Put(code);
            return;
        }

        if (_oscOverflow)
            return;

        var needed = code > 0xFFFF ? 2 : 1;
        if (_osc.Length + needed > MaxOscPayloadChars)
        {
            // Stop accumulating and let the buffer go now, not at the terminator — which may
            // never come. The sequence is dropped when (if) it terminates.
            ClearOsc();
            _oscOverflow = true;
            return;
        }

        if (needed == 1)
        {
            _osc.Append((char)code);
        }
        else
        {
            Span<char> pair = stackalloc char[2];
            new System.Text.Rune(code).EncodeToUtf16(pair);
            _osc.Append(pair);
        }

        // An inline image (OSC 1337;File=...) is a whole base64 file: hand it to its handler from
        // here on instead of growing the builder toward a cap it is likely to exceed.
        if (_osc.Length == InlineImageOscPrefix.Length && InlineImageHandler is not null && OscIsInlineImage())
        {
            ClearOsc();
            _oscStreaming = true;
            try { InlineImageHandler.Start(); }
            catch { _oscStreaming = false; _oscOverflow = true; }
        }
    }

    private bool OscIsInlineImage()
    {
        for (var i = 0; i < InlineImageOscPrefix.Length; i++)
            if (_osc[i] != InlineImageOscPrefix[i]) return false;
        return true;
    }

    private void DispatchOsc()
    {
        if (_oscStreaming)
        {
            EndOscStream(success: true);
            ClearOsc();
            return;
        }
        if (!_oscOverflow)
            OnOsc(_osc.ToString());
        ClearOsc();
    }

    /// <summary>
    /// Raises the Osc event.
    /// </summary>
    protected virtual void OnOsc(string data)
    {
        Osc?.Invoke(this, new OscEventArgs(data));
    }

    /// <summary>
    /// Resets the parser to initial state.
    /// </summary>
    public void Reset()
    {
        _state = ParserState.Ground;
        EndDcs(success: false);
        EndOscStream(success: false);
        ClearSequence();
        ClearOsc();
        _dcs.Clear();
    }
}
