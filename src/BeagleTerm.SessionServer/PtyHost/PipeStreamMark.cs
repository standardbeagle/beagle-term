namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// A line in a pipes process's transcript that says where in the PTY host's stream the lines before it end, so that the
/// next session server can continue the file after a crash without a byte missing or doubled (docs/design/live-upgrade.md
/// §10.7). What the file holds is redacted, so its own length says nothing about the stream. Each chunk is written with
/// its mark in one record: a line behind the last mark is one the redactor still held the end of.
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

    /// <summary>What stands in the transcript where it could not take <paramref name="bytes"/> bytes of output: a line of its own, which readers of the protocol skip.</summary>
    internal static byte[] Gap(long bytes) =>
        System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\n[beagleterm: {bytes} bytes could not be written here]\n"));

    /// <summary>Whether <paramref name="chunk"/> is what <see cref="Gap"/> writes, and nothing else.</summary>
    internal static bool IsGap(ReadOnlySpan<byte> chunk) =>
        chunk.StartsWith("\n[beagleterm: "u8) && chunk.EndsWith(" bytes could not be written here]\n"u8);

    /// <summary>
    /// What <paramref name="lines"/> say of one stream: how many of them end at a known place in it (the last mark
    /// included; what follows it was never vouched for), and that place. A mark of 0 is where a stream begins, so one
    /// before it belongs to an earlier process of the same chat. Null when there is no mark.
    /// </summary>
    internal static (int Lines, long Offset)? End(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
            if (TryRead(lines[i], out var at)) return (i + 1, at);
        return null;
    }

    /// <summary>
    /// The first of <paramref name="lines"/> that lies behind <paramref name="offset"/> of the stream they end in, and
    /// whether a line ends exactly there. Without such a mark it is the first line behind the next one after it.
    /// </summary>
    internal static (int Line, bool Exact) Behind(IReadOnlyList<string> lines, long offset)
    {
        var next = lines.Count;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (!TryRead(lines[i], out var at)) continue;
            if (at == offset) return (i + 1, true);
            if (at < offset) break;
            next = i + 1;
            if (at == 0) break;
        }
        return (next, false);
    }
}
