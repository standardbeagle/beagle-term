namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Newline framing with a ceiling on one frame — the GUI side of what
/// <c>ServerClient.ReadLineAsync</c> does in the daemon.
///
/// <para>
/// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/> has no bound: a peer that writes
/// bytes and never a newline grows its buffer until the process runs out of memory. The daemon
/// side was bounded for exactly that reason; the GUI side read every bridge (local, WSL, SSH) with
/// the unbounded call, so a daemon or relay emitting garbage — a wedged <c>--attach</c>, a login
/// banner of binary noise, a bug — could take the GUI down with every desktop in it. Overrunning
/// the bound is a broken channel, reported as an <see cref="IOException"/>, which is how the bridge
/// read loop already ends a dead channel: pending requests fail, <c>Disconnected</c> fires, the
/// manager reconnects.
/// </para>
/// <para>
/// Only <c>'\n'</c> terminates, with a trailing <c>'\r'</c> stripped — the framing every daemon
/// writes (a Windows local daemon writes CRLF). A lone CR is not a terminator, as in the daemon.
/// Single consumer: the bridge's read loop is the only caller, and it uses one of
/// <see cref="ReadLineAsync"/> / <see cref="ReadLineUtf8Async"/>, never both.
/// </para>
/// </summary>
internal sealed class BoundedLineReader
{
    /// <summary>
    /// The same ceiling as the daemon's <c>ServerClient.MaxFrameChars</c>: it clears the largest
    /// legitimate frame (a <c>file.read</c> at the 50 MB cap, JSON-escaped) with room to spare.
    /// </summary>
    internal const int MaxFrameChars = BeagleTerm.Terminal.JsonRpcProtocol.MaxFrameChars;

    private readonly TextReader _reader;
    private readonly int _maxFrameChars;
    private readonly char[] _buffer = new char[8192];
    private int _pos;
    private int _len;

    public BoundedLineReader(TextReader reader, int maxFrameChars = MaxFrameChars)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameChars, 1);
        _reader = reader;
        _maxFrameChars = maxFrameChars;
    }

    /// <summary>The next line, without its terminator; null at end of stream.</summary>
    /// <exception cref="IOException">A frame exceeded the ceiling without a newline.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        System.Text.StringBuilder? pending = null;

        while (true)
        {
            if (_pos >= _len)
            {
                _len = await _reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                _pos = 0;
                if (_len == 0)
                {
                    // End of stream: a trailing unterminated fragment is still a frame, as with
                    // StreamReader.ReadLine.
                    return pending is { Length: > 0 } ? TrimCr(pending.ToString()) : null;
                }
            }

            var available = _buffer.AsSpan(_pos, _len - _pos);
            var newline = available.IndexOf('\n');
            var take = newline >= 0 ? newline : available.Length;

            if ((pending?.Length ?? 0) + take > _maxFrameChars)
                throw new IOException($"Bridge frame exceeded {_maxFrameChars} characters without a newline");

            if (newline >= 0)
            {
                _pos += newline + 1;
                if (pending is null) return TrimCr(new string(available[..newline]));
                pending.Append(available[..newline]);
                return TrimCr(pending.ToString());
            }

            (pending ??= new System.Text.StringBuilder()).Append(available);
            _pos = _len;
        }
    }

    private static string TrimCr(string line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    // ── UTF-8 framing (the bridge's hot path) ────────────────────────────────────────────────
    //
    // ReadLineAsync hands every frame out as a string, which the bridge then transcodes back to
    // UTF-8 to parse: a PTY chunk of output paid a UTF-16 copy of its whole line just to be read.
    // ReadLineUtf8Async encodes the line straight into one buffer this reader owns and reuses, so
    // the only per-line allocation left is whatever the caller makes of the bytes. Same framing,
    // same ceiling (counted in characters, as above), same end-of-stream rule.

    /// <summary>Buffers bigger than this are given back after the line that needed them.</summary>
    private const int RetainedUtf8Bytes = 1024 * 1024;

    private readonly System.Text.Encoder _encoder = new System.Text.UTF8Encoding(false).GetEncoder();
    private byte[] _utf8 = [];
    private int _utf8Len;

    /// <summary>
    /// The next line as UTF-8, without its terminator; null at end of stream. The memory is this
    /// reader's and is valid only until the next call — copy (or parse) it before reading again.
    /// </summary>
    /// <exception cref="IOException">A frame exceeded the ceiling without a newline.</exception>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<ReadOnlyMemory<byte>?> ReadLineUtf8Async(CancellationToken ct)
    {
        BeginUtf8Line();
        var chars = 0;

        while (true)
        {
            if (_pos >= _len)
            {
                _len = await _reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                _pos = 0;
                if (_len == 0)
                {
                    if (chars == 0)
                    {
                        _encoder.Reset();
                        return null;
                    }
                    AppendUtf8(ReadOnlySpan<char>.Empty, flush: true);
                    return TrimCrUtf8();
                }
            }

            var available = _buffer.AsSpan(_pos, _len - _pos);
            var newline = available.IndexOf('\n');
            var take = newline >= 0 ? newline : available.Length;

            if (chars + take > _maxFrameChars)
                throw new IOException($"Bridge frame exceeded {_maxFrameChars} characters without a newline");

            AppendUtf8(available[..take], flush: newline >= 0);
            chars += take;

            if (newline >= 0)
            {
                _pos += newline + 1;
                return TrimCrUtf8();
            }
            _pos = _len;
        }
    }

    private void BeginUtf8Line()
    {
        _utf8Len = 0;
        // One oversized frame (a file.read near the cap) must not pin its buffer for the life of
        // the bridge.
        if (_utf8.Length > RetainedUtf8Bytes)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_utf8);
            _utf8 = [];
        }
    }

    private void AppendUtf8(ReadOnlySpan<char> chars, bool flush)
    {
        // A UTF-16 unit is at most 3 UTF-8 bytes, plus room for a surrogate carried in the encoder.
        var needed = _utf8Len + System.Text.Encoding.UTF8.GetMaxByteCount(chars.Length);
        if (needed > _utf8.Length)
        {
            var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(needed, Math.Max(16 * 1024, _utf8.Length * 2)));
            _utf8.AsSpan(0, _utf8Len).CopyTo(grown);
            if (_utf8.Length > 0) System.Buffers.ArrayPool<byte>.Shared.Return(_utf8);
            _utf8 = grown;
        }
        _utf8Len += _encoder.GetBytes(chars, _utf8.AsSpan(_utf8Len), flush);
    }

    private ReadOnlyMemory<byte> TrimCrUtf8()
    {
        // CR is one byte in UTF-8 and never part of a multi-byte sequence.
        var len = _utf8Len > 0 && _utf8[_utf8Len - 1] == (byte)'\r' ? _utf8Len - 1 : _utf8Len;
        return _utf8.AsMemory(0, len);
    }
}
