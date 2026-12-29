using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What compressed output saves on the link, and what it costs the host: bytes sent, CPU time and memory, for the settings in
/// <see cref="CompressedOutput"/> and the ones beside them. Reported, never asserted, as in <see cref="PtyScreenThroughputProbe"/>,
/// which says how to run it (in Release).
/// </summary>
[Trait("Category", "Perf")]
public class CompressedOutputCostProbe(ITestOutputHelper output)
{
    private const int Total = 4 * 1024 * 1024;

    [Fact]
    public void Cost_BySetting()
    {
        var lines = new List<string>
        {
            $"build: {(PtyScreenThroughputProbe.IsOptimized() ? "Release" : "Debug (NOT representative)")}",
            "sent = bytes on the wire in % of the plain notifications; CPU in ms for each MB of output, compressing only (best of 3)",
        };
        foreach (var (name, data) in new[]
                 {
                     ("plain-ascii", PtyScreenThroughputProbe.PlainAscii(Total)),
                     ("ansi-colored", PtyScreenThroughputProbe.AnsiColored(Total)),
                     ("fullscreen-redraw", PtyScreenThroughputProbe.FullScreenRedraw(Total, cols: 120, rows: 40)),
                 })
        foreach (var chunk in new[] { 256, 4096 })
        {
            var plain = Plain(data, chunk);
            foreach (var (quality, window) in new[] { (1, 18), (3, 18), (4, 16), (4, 18), (4, 20), (5, 18), (6, 18) })
            {
                var best = double.MaxValue;
                long sent = 0;
                for (var i = 0; i < 3; i++)
                {
                    var before = Process.GetCurrentProcess().TotalProcessorTime;
                    sent = Compressed(data, chunk, quality, window);
                    best = Math.Min(best, (Process.GetCurrentProcess().TotalProcessorTime - before).TotalMilliseconds);
                }
                lines.Add($"{name,-18} {chunk,5} B  quality {quality} window {window}: sent {100.0 * sent / plain,5:F1} %, " +
                    $"{best / (data.Length / 1048576.0),6:F1} ms/MB");
            }
        }

        var redraw = PtyScreenThroughputProbe.FullScreenRedraw(1024 * 1024, cols: 120, rows: 40);
        foreach (var (quality, window) in new[] { (1, 18), (4, 16), (4, 18), (4, 20), (5, 18) })
        {
            var before = Private();
            var encoders = new BrotliEncoder[CompressedOutput.MaxStreams];
            var into = new byte[BrotliEncoder.GetMaxCompressedLength(4096) + 64];
            for (var i = 0; i < encoders.Length; i++)
            {
                encoders[i] = new BrotliEncoder(quality, window);
                for (var at = 0; at < redraw.Length; at += 4096) One(ref encoders[i], redraw.AsSpan(at, Math.Min(4096, redraw.Length - at)), into);
            }
            lines.Add($"memory of {encoders.Length} streams, quality {quality} window {window}: {(Private() - before) / 1048576.0:F1} MB");
            for (var i = 0; i < encoders.Length; i++) encoders[i].Dispose();
        }

        // The product's own path, both halves: what one line costs from bytes to the window's notification.
        using var compressor = new OutputCompressor();
        using var decompressor = new OutputDecompressor();
        var all = Stopwatch.StartNew();
        var count = 0;
        for (var at = 0; at < redraw.Length; at += 4096, count++)
        {
            var made = compressor.Encode(this, "process.output", "processId", "p1", redraw.AsSpan(at, Math.Min(4096, redraw.Length - at)), count);
            foreach (var range in made.Span[..^1].Split((byte)'\n'))
            {
                var line = made.Span[range];
                if (OutputDecompressor.IsLine(line)) decompressor.Decode(line);
                else decompressor.Begin(JsonDocument.Parse(line.ToArray()).RootElement.GetProperty("params"));
            }
        }
        lines.Add($"both halves together: {all.Elapsed.TotalMilliseconds / count:F3} ms for a line of 4096 B");

        foreach (var line in lines) output.WriteLine(line);
        ProbeReport.Replace("compressed-output-cost.txt", string.Join('\n', lines) + "\n");
    }

    /// <summary>What the same output takes in plain notifications: base64 in JSON.</summary>
    private static long Plain(byte[] data, int chunk)
    {
        long sent = 0;
        for (var at = 0; at < data.Length; at += chunk)
            sent += "{\"jsonrpc\":\"2.0\",\"method\":\"process.output\",\"params\":{\"processId\":\"0123456789abcdef\",\"data\":\"\",\"seq\":1767000000000000}}\n".Length
                + (Math.Min(chunk, data.Length - at) + 2) / 3 * 4;
        return sent;
    }

    private static long Compressed(byte[] data, int chunk, int quality, int window)
    {
        var encoder = new BrotliEncoder(quality, window);
        var into = new byte[BrotliEncoder.GetMaxCompressedLength(chunk) + 64];
        long sent = 0;
        try
        {
            for (var at = 0; at < data.Length; at += chunk)
                sent += "~0 1767000000000000 \n".Length + (One(ref encoder, data.AsSpan(at, Math.Min(chunk, data.Length - at)), into) + 2) / 3 * 4;
        }
        finally { encoder.Dispose(); }
        return sent;
    }

    private static int One(ref BrotliEncoder encoder, ReadOnlySpan<byte> raw, byte[] into)
    {
        encoder.Compress(raw, into, out _, out var written, isFinalBlock: false);
        encoder.Flush(into.AsSpan(written), out var flushed);
        return written + flushed;
    }

    private static long Private()
    {
        GC.Collect();
        using var me = Process.GetCurrentProcess();
        return me.PrivateMemorySize64;
    }
}
