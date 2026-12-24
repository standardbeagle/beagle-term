namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// A line in a pipes process's transcript that says where in the PTY host's stream the lines before it end, so that the
/// next session server can continue the file after a crash without a byte missing or doubled (docs/design/live-upgrade.md
/// §10.7). What the file holds is redacted, so its own length says nothing about the stream.
///
/// <para>The offset is written in binary as spaces (0) and tabs (1). Base64 decoders skip white space, .NET's and the
/// window's alike, so to everything that reads a transcript, builds from before this one too, a mark is a chunk of no bytes.</para>
/// </summary>
internal static class PipeStreamMark
{
    internal static string Of(long offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Convert.ToString(offset, 2).Replace('0', ' ').Replace('1', '\t');
    }

    internal static bool TryRead(string line, out long offset)
    {
        offset = 0;
        if (line.Length is 0 or > 63) return false;
        foreach (var c in line)
        {
            if (c is not (' ' or '\t')) return false;
            offset = offset << 1 | (c == '\t' ? 1L : 0L);
        }
        return true;
    }

    internal static bool Is(string line) => TryRead(line, out _);

    /// <summary>How many of <paramref name="lines"/> stand for the stream up to <paramref name="offset"/>, its mark included; -1 when it has no such mark.</summary>
    internal static int LinesThrough(IReadOnlyList<string> lines, long offset)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
            if (TryRead(lines[i], out var at) && at == offset) return i + 1;
        return -1;
    }
}
