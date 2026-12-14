namespace BeagleTerm.SessionServer.WindowsShells;

/// <summary>
/// The question WSL interop opens every Windows terminal with — where is the cursor (<c>ESC[6n</c>)? — answered
/// here, by the daemon, and kept out of the output.
///
/// <para>
/// Interop starts the program only once it has an answer inside the screen. Measured: with none, and with a row or
/// column past the edge, the shell never starts and never says why. So a window cannot be what answers: a shell
/// opened from the phone, a split or <c>beaglectl op start</c> may have no window, and one that attached later
/// would answer a question already settled. The terminal is new, so the answer is always the first cell.
/// </para>
/// </summary>
internal sealed class OpeningCursorQuery
{
    private static ReadOnlySpan<byte> Question => "\x1b[6n"u8;
    internal static readonly byte[] Answer = "\x1b[1;1R"u8.ToArray();

    private int _matched;
    private bool _done;

    /// <summary>
    /// Takes the question off the front of the stream, split across reads or not, and returns how many bytes of
    /// <paramref name="buffer"/> are output. <paramref name="answer"/> is set on the read that completes it. Output
    /// that does not open with it passes untouched, then and from then on.
    /// </summary>
    public int Filter(byte[] buffer, int count, out bool answer)
    {
        answer = false;
        if (_done || count == 0) return count;
        var i = 0;
        while (i < count && _matched < Question.Length && buffer[i] == Question[_matched]) { i++; _matched++; }
        if (_matched == Question.Length)
        {
            _done = answer = true;
            Array.Copy(buffer, i, buffer, 0, count - i);
            return count - i;
        }
        if (i == count) return 0; // so far so good: the rest is in the next read
        // Not the question: give back what an earlier read held of it.
        _done = true;
        var held = _matched - i;
        if (held == 0) return count;
        var give = Math.Min(held, buffer.Length - count);
        Array.Copy(buffer, 0, buffer, give, count);
        Question[..give].CopyTo(buffer);
        return count + give;
    }
}
