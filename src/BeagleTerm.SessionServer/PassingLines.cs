namespace BeagleTerm.SessionServer;

/// <summary>
/// Tells a pipes process's passing lines from its lasting ones. A passing line only says how far something is that a later
/// line says whole: the <c>stream_event</c> records of Claude Code's <c>--include-partial-messages</c>, one per piece of
/// text while it is written. The window that watches gets them; the replay and the transcript keep only what lasts.
///
/// <para>
/// A chunk is whatever one read returned, so a line can be cut anywhere. A line that is, or could still become, a passing
/// one is held back until it is whole. All other bytes go on at once, as they came. Not thread-safe: the pump's lock guards it.
/// </para>
/// </summary>
internal sealed class PassingLines
{
    /// <summary>How a passing line begins. The CLI writes compact JSON with the type first.</summary>
    private static ReadOnlySpan<byte> Start => "{\"type\":\"stream_event\""u8;

    /// <summary>A line longer than this without its end is no small piece of text: it lasts.</summary>
    internal const int MaxHeldBytes = 64 * 1024;

    /// <summary>A run of whole passing lines, or of lasting bytes, in what <see cref="Split"/> returned.</summary>
    internal readonly record struct Piece(int Offset, int Length, bool Passing);

    private byte[] _held = [];
    private bool _inLastingLine;

    /// <summary>Whether bytes are held back: the start of a line that may be a passing one.</summary>
    public bool HasHeld => _held.Length > 0;

    /// <summary>Whether the bytes seen so far end inside a line, so that nothing else may be put after them.</summary>
    public bool InsideLine => _inLastingLine || HasHeld;

    /// <summary>Whether the next byte goes on in a line that lasts, whose beginning is on its way already.</summary>
    public bool InLastingLine => _inLastingLine;

    /// <summary>The next byte continues a line whose beginning is not known here, or has gone on as lasting.</summary>
    public void ContinuesLine() => _inLastingLine = true;

    /// <summary>Splits what was held and <paramref name="chunk"/>. The pieces are ranges of the returned bytes, in order.</summary>
    public ReadOnlySpan<byte> Split(ReadOnlySpan<byte> chunk, List<Piece> pieces)
    {
        pieces.Clear();
        ReadOnlySpan<byte> data = chunk;
        if (HasHeld)
        {
            data = (byte[])[.. _held, .. chunk];
            _held = [];
        }

        for (var at = 0; at < data.Length;)
        {
            var rest = data[at..];
            var newline = rest.IndexOf((byte)'\n');
            var line = newline < 0 ? rest : rest[..(newline + 1)];
            var passing = !_inLastingLine && line.StartsWith(Start);
            if (newline < 0 && line.Length <= MaxHeldBytes && (passing || (!_inLastingLine && Start.StartsWith(line))))
            {
                _held = line.ToArray();
                break;
            }

            passing &= newline >= 0;
            _inLastingLine = newline < 0;
            if (pieces.Count > 0 && pieces[^1].Passing == passing) pieces[^1] = pieces[^1] with { Length = pieces[^1].Length + line.Length };
            else pieces.Add(new Piece(at, line.Length, passing));
            at += line.Length;
        }
        return data;
    }

    /// <summary>What was held back, when nothing will complete it here (the end, a handover, a gap). It lasts, and so does the rest of its line.</summary>
    public byte[] Release()
    {
        var held = _held;
        _held = [];
        if (held.Length > 0) _inLastingLine = true;
        return held;
    }
}
