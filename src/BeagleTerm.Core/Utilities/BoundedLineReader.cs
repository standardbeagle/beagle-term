using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>One line from a <see cref="BoundedLineReader"/>. <see cref="Text"/> holds at most the reader's limit.</summary>
public readonly record struct BoundedLine(string Text, bool Overflowed);

/// <summary>
/// Line reader that enforces its limit WHILE consuming, never after. <c>TextReader.ReadLineAsync</c>
/// materializes a whole line before the caller can look at its length, so a newline-less multi-GB
/// file or a chatty stderr allocates the whole thing first (AGENTS.md security requirement 2).
/// Characters past <c>maxChars</c> on a line are consumed and discarded without being stored; the
/// line is reported as <see cref="BoundedLine.Overflowed"/> with the retained prefix.
/// Line terminators match <c>StreamReader</c>: <c>\n</c>, <c>\r</c>, <c>\r\n</c>.
/// </summary>
public sealed class BoundedLineReader
{
    private readonly TextReader _reader;
    private readonly int _maxChars;
    private readonly char[] _buffer = new char[4096];
    private int _pos;
    private int _len;
    private bool _skipLeadingLf;

    public BoundedLineReader(TextReader reader, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 0);
        _reader = reader;
        _maxChars = maxChars;
    }

    /// <summary>Next line, or null at end of input. With <paramref name="keep"/> false nothing is stored.</summary>
    public async Task<BoundedLine?> ReadLineAsync(bool keep = true, CancellationToken ct = default)
    {
        StringBuilder? sb = null;
        var count = 0;
        var overflowed = false;
        var sawAny = false;

        while (true)
        {
            if (_pos >= _len)
            {
                _len = await _reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                _pos = 0;
                if (_len == 0)
                    return sawAny ? new BoundedLine(sb?.ToString() ?? "", overflowed) : null;
            }

            if (_skipLeadingLf)
            {
                _skipLeadingLf = false;
                if (_buffer[_pos] == '\n') { _pos++; continue; }
            }

            var start = _pos;
            while (_pos < _len && _buffer[_pos] != '\n' && _buffer[_pos] != '\r') _pos++;
            var chunk = _pos - start;
            if (chunk > 0)
            {
                sawAny = true;
                var room = _maxChars - count;
                var take = Math.Min(chunk, room);
                if (take < chunk) overflowed = true;
                if (take > 0 && keep)
                    (sb ??= new StringBuilder()).Append(_buffer, start, take);
                count += take;
            }

            if (_pos < _len)
            {
                if (_buffer[_pos] == '\r') _skipLeadingLf = true;
                _pos++;
                return new BoundedLine(sb?.ToString() ?? "", overflowed);
            }
        }
    }
}
