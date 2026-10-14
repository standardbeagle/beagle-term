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
/// Single consumer: the bridge's read loop is the only caller.
/// </para>
/// </summary>
internal sealed class BoundedLineReader
{
    /// <summary>
    /// The same ceiling as the daemon's <c>ServerClient.MaxFrameChars</c>: it clears the largest
    /// legitimate frame (a <c>file.read</c> at the 50 MB cap, JSON-escaped) with room to spare.
    /// </summary>
    internal const int MaxFrameChars = 128 * 1024 * 1024;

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
}
