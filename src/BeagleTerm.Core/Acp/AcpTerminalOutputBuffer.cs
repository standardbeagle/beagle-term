using System.Text;

namespace BeagleTerm.Acp;

/// <summary>
/// What <c>terminal/output</c> answers with: the text a terminal's command has printed, as the agent
/// should read it, bounded by the terminal's <c>outputByteLimit</c>.
///
/// <para>
/// The bytes are a PTY's, so they carry what a terminal needs and a model does not: colour and
/// cursor sequences, OSC titles and hyperlinks, CRLF line ends. Those are removed here (the chat's
/// terminal block shows the real thing); what remains is the text, with <c>\n</c> line ends. A lone
/// carriage return — a progress bar redrawing its line — becomes a line end, so each state of the
/// line is kept rather than glued onto the next.
/// </para>
/// <para>
/// Truncation follows the spec: once the output exceeds the limit, the EARLIEST output is dropped,
/// at a character boundary (never inside a UTF-8 sequence or a surrogate pair), so the retained text
/// is valid and at most the limit in UTF-8 bytes. <see cref="Truncated"/> says that something was.
/// The buffer trims lazily, with slack, so a fast command is not a copy of the whole buffer per chunk;
/// a read always returns exactly the bounded view.
/// </para>
/// </summary>
public sealed class AcpTerminalOutputBuffer
{
    /// <summary>Kept when the agent names no limit. The spec leaves the default to the client.</summary>
    public const long DefaultByteLimit = 1024 * 1024;

    /// <summary>The most a terminal keeps, whatever the agent asks: every buffer the daemon holds is bounded.</summary>
    public const long MaxByteLimit = 4 * 1024 * 1024;

    private readonly object _lock = new();
    private readonly StringBuilder _text = new();
    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly long _limit;
    private long _bytes;
    private bool _truncated;
    private EscapeState _escape;
    private bool _pendingCr;
    private char[] _scratch = new char[4096];

    public AcpTerminalOutputBuffer(long byteLimit)
    {
        _limit = Math.Clamp(byteLimit, 0, MaxByteLimit);
    }

    /// <summary>The limit this buffer holds to, after clamping.</summary>
    public long ByteLimit => _limit;

    /// <summary>Whether any output was dropped to stay within the limit.</summary>
    public bool Truncated { get { lock (_lock) return _truncated || _bytes > _limit; } }

    /// <summary>The limit an agent's request resolves to: absent or negative is the default, above the maximum is the maximum.</summary>
    public static long ResolveLimit(long? requested)
        => requested is not { } r || r < 0 ? DefaultByteLimit : Math.Min(r, MaxByteLimit);

    /// <summary>Feeds raw terminal bytes, in order. Safe to call from the read loop.</summary>
    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        lock (_lock)
        {
            var need = _decoder.GetCharCount(bytes, flush: false);
            if (_scratch.Length < need) _scratch = new char[Math.Max(need, _scratch.Length * 2)];
            var count = _decoder.GetChars(bytes, _scratch, flush: false);
            for (var i = 0; i < count; i++) Feed(_scratch[i]);
            if (_bytes > _limit + Slack) TrimLocked();
        }
    }

    /// <summary>The retained text and whether any was dropped.</summary>
    public (string Text, bool Truncated) Read()
    {
        lock (_lock)
        {
            TrimLocked();
            // A carriage return still waiting to learn whether a line feed follows is a line end
            // for anyone reading now; it stays pending so a CRLF split across chunks is still one.
            var text = _text.ToString();
            if (_pendingCr && Utf8Length('\n') + _bytes <= _limit) text += "\n";
            return (text, _truncated);
        }
    }

    private long Slack => Math.Max(4096, _limit / 4);

    private void Feed(char c)
    {
        switch (_escape)
        {
            case EscapeState.Esc:
                // ESC [ is CSI; ESC ] OSC; ESC P/X/^/_ a string sequence; ESC + intermediates + final otherwise.
                _escape = c switch
                {
                    '[' => EscapeState.Csi,
                    ']' => EscapeState.Osc,
                    'P' or 'X' or '^' or '_' => EscapeState.Str,
                    >= ' ' and <= '/' => EscapeState.EscIntermediate,
                    _ => EscapeState.None,
                };
                return;
            case EscapeState.EscIntermediate:
                if (c is < ' ' or > '/') _escape = EscapeState.None;
                return;
            case EscapeState.Csi:
                if (c is >= '@' and <= '~') _escape = EscapeState.None;
                return;
            case EscapeState.Osc:
            case EscapeState.Str:
                if (c == '\a' || c == '\u009C') _escape = EscapeState.None;
                else if (c == '\u001B') _escape = EscapeState.StrEsc;
                return;
            case EscapeState.StrEsc:
                // ESC \ ends the string; any other ESC ends it too and starts a new sequence.
                _escape = EscapeState.None;
                if (c != '\\')
                {
                    Feed('\u001B');
                    Feed(c);
                }
                return;
        }

        switch (c)
        {
            case '\u001B': _escape = EscapeState.Esc; return;
            case '\u009B': _escape = EscapeState.Csi; return;
            case '\u009D': _escape = EscapeState.Osc; return;
            case '\u0090' or '\u0098' or '\u009E' or '\u009F': _escape = EscapeState.Str; return;
            case '\r':
                if (_pendingCr) Emit('\n');
                _pendingCr = true;
                return;
            case '\n':
                _pendingCr = false;
                Emit('\n');
                return;
        }

        if (_pendingCr)
        {
            _pendingCr = false;
            Emit('\n');
        }
        // Tab survives; every other control character (bell, backspace, shift in/out, C1) does not.
        if (c == '\t' || (c >= ' ' && c != '\u007F' && (c < '\u0080' || c > '\u009F'))) Emit(c);
    }

    private void Emit(char c)
    {
        _text.Append(c);
        _bytes += Utf8Length(c);
    }

    /// <summary>UTF-8 bytes of one UTF-16 unit; a surrogate half counts 2, so a pair counts 4.</summary>
    private static int Utf8Length(char c) => c switch
    {
        < '\u0080' => 1,
        < 'ࠀ' => 2,
        _ when char.IsSurrogate(c) => 2,
        _ => 3,
    };

    /// <summary>Drops the earliest text until the rest fits, never splitting a surrogate pair.</summary>
    private void TrimLocked()
    {
        if (_bytes <= _limit) return;
        var excess = _bytes - _limit;
        var drop = 0;
        long dropped = 0;
        while (drop < _text.Length && dropped < excess)
        {
            dropped += Utf8Length(_text[drop]);
            drop++;
        }
        // A high surrogate dropped without its low half would leave an unpaired one behind.
        if (drop < _text.Length && char.IsLowSurrogate(_text[drop]) && drop > 0 && char.IsHighSurrogate(_text[drop - 1]))
        {
            dropped += Utf8Length(_text[drop]);
            drop++;
        }
        _text.Remove(0, drop);
        _bytes -= dropped;
        _truncated = true;
    }

    private enum EscapeState { None, Esc, EscIntermediate, Csi, Osc, Str, StrEsc }
}
