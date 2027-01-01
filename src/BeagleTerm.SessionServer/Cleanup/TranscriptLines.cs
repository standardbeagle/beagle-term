namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>Reads a transcript by its lines, as bytes: each with its line feed, the last one perhaps without.</summary>
internal static class TranscriptLines
{
    public static IEnumerable<byte[]> Read(string path, long from = 0)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        file.Position = Math.Min(from, file.Length);
        var buffer = new byte[1 << 18];
        var (start, end) = (0, 0);
        while (true)
        {
            var looked = end;
            if (end == buffer.Length)
            {
                // Room in front first; only a line longer than the buffer makes it grow.
                var next = start > buffer.Length / 2 ? buffer : new byte[checked(buffer.Length * 2)];
                Buffer.BlockCopy(buffer, start, next, 0, end - start);
                (buffer, looked, end, start) = (next, end - start, end - start, 0);
            }
            var n = file.Read(buffer, end, buffer.Length - end);
            if (n == 0) break;
            end += n;
            for (int at; (at = Array.IndexOf(buffer, (byte)'\n', looked, end - looked)) >= 0; start = looked = at + 1) yield return buffer[start..(at + 1)];
        }
        if (end > start) yield return buffer[start..end];
    }
}
