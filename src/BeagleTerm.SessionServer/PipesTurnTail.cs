using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether a <c>/claude</c> pipes transcript (Claude Code's <c>stream-json</c> stdout, kept as base64 chunks by
/// <see cref="ManagedProcess.TranscriptKind"/>) ends inside a turn: a turn's output — an <c>assistant</c> message,
/// a <c>user</c> tool result, a stream event — after the last <c>result</c>. A prompt's own start goes to stdin
/// and is not in the transcript, so a turn that had produced nothing yet reads as not cut: the safe side.
/// Bounded: only the last <see cref="MaxTailBytes"/> of decoded output are read.
/// </summary>
internal static class PipesTurnTail
{
    internal const int MaxTailBytes = 256 * 1024;

    internal static bool CutMidTurn(IReadOnlyList<string> base64Chunks)
    {
        var parts = new List<byte[]>();
        var total = 0;
        for (var i = base64Chunks.Count - 1; i >= 0 && total < MaxTailBytes; i--)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64Chunks[i]); }
            catch (FormatException) { continue; }
            parts.Add(bytes);
            total += bytes.Length;
        }
        parts.Reverse();
        var text = Encoding.UTF8.GetString(parts.SelectMany(p => p).ToArray());
        var lines = text.Split('\n');
        // A tail that starts mid-chunk may start mid-line: a fragment never parses, so it is skipped below.
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            string? type;
            try
            {
                using var doc = JsonDocument.Parse(line);
                type = doc.RootElement.ValueKind == JsonValueKind.Object
                       && doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() : null;
            }
            catch (JsonException) { continue; }
            switch (type)
            {
                case "result": return false;
                case "assistant" or "user" or "stream_event": return true;
            }
        }
        return false;
    }
}
