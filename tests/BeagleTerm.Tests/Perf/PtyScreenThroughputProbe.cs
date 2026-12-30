using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// Measures how fast the server-side emulator eats terminal output, in MB/s, for the three shapes
/// of output a terminal actually sees.
///
/// <para>
/// It matters because the emulator sits IN the PTY read loop: <c>PtyOutputPump.Append</c> feeds
/// <see cref="PtyScreen"/> under the pump's lock before the chunk is delivered, so the emulator's
/// speed is a ceiling on live throughput for every PTY — <c>cat</c> of a big file, a build log,
/// <c>ls -R</c>. The <c>pump</c> rows measure that whole read-loop step (ring + screen; base64 is
/// now done when a chunk is SENT, not when it is read) so the emulator's share of it is visible,
/// not guessed.
/// </para>
/// <para>
/// Reported, never asserted (a timing bound in a shared run is a flake generator). Run it in
/// Release — Debug numbers are several times lower and not what the daemon ships:
/// </para>
/// <code>
/// dotnet test tests/BeagleTerm.Tests/ -c Release -p:SkipSessionServer=true -p:SkipFrontend=true \
///   --filter "FullyQualifiedName~PtyScreenThroughputProbe" -l "console;verbosity=detailed"
/// </code>
/// </summary>
[Trait("Category", "Perf")]
public class PtyScreenThroughputProbe
{
    private const int ChunkSize = 4096; // a PTY read

    // Each measured run feeds the workload this many times. Process CPU time ticks at 15.6 ms on
    // Windows; a run has to be long enough that one tick is noise, not the answer.
    private const int Repeats = 4;
    private readonly ITestOutputHelper _out;

    public PtyScreenThroughputProbe(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Throughput_ByWorkload()
    {
        var workloads = new (string Name, byte[] Data)[]
        {
            ("plain-ascii", PlainAscii(8 * 1024 * 1024)),
            ("ansi-colored", AnsiColored(8 * 1024 * 1024)),
            ("fullscreen-redraw", FullScreenRedraw(8 * 1024 * 1024, cols: 120, rows: 40)),
        };

        _out.WriteLine($"build: {(IsOptimized() ? "Release (optimized)" : "Debug (NOT representative)")}");
        _out.WriteLine("MB/s is input consumed per second of process CPU (best of 7; wall time on a loaded " +
                       "machine measures the machine). alloc = bytes allocated per input byte.");
        foreach (var (name, data) in workloads)
        {
            var chunks = Split(data);
            var screen = Measure(() =>
            {
                var s = new PtyScreen("perf", 120, 40);
                for (var r = 0; r < Repeats; r++)
                    foreach (var c in chunks) s.Feed(c);
            });
            var pump = Measure(() =>
            {
                var p = new PtyOutputPump("perf", hasScreen: true, 120, 40,
                    DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
                    new OutputNotificationFrame("process.output", "processId", "perf"));
                for (var r = 0; r < Repeats; r++)
                    foreach (var c in chunks) p.Append(c, c.Length);
            });
            var mb = Repeats * data.Length / (1024.0 * 1024.0);
            var bytes = (double)Repeats * data.Length;
            _out.WriteLine($"{name,-18} {mb,4:F1} MB  screen {mb / screen.Cpu.TotalSeconds,6:F1} MB/s " +
                           $"(wall {mb / screen.Wall.TotalSeconds,6:F1}, alloc {screen.Alloc / bytes,5:F1} B/B)" +
                           $"   pump(ring+screen) {mb / pump.Cpu.TotalSeconds,6:F1} MB/s " +
                           $"(wall {mb / pump.Wall.TotalSeconds,6:F1}, alloc {pump.Alloc / bytes,5:F1} B/B)");
        }
    }

    internal static bool IsOptimized() =>
        !(typeof(PtyScreen).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false)
            is [DebuggableAttribute { IsJITOptimizerDisabled: true }]);

    /// <summary>
    /// One warm-up, then the best of seven by process CPU time — the run is single-threaded, so
    /// CPU time is its cost plus the GC's, without the wait for a core that contention adds to wall
    /// time. Allocation is per-thread and deterministic, so it is the noise-free signal.
    /// </summary>
    private static (TimeSpan Cpu, TimeSpan Wall, long Alloc) Measure(Action run)
    {
        run();
        var process = Process.GetCurrentProcess();
        var best = (Cpu: TimeSpan.MaxValue, Wall: TimeSpan.MaxValue, Alloc: long.MaxValue);
        for (var i = 0; i < 7; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            process.Refresh();
            var cpu0 = process.TotalProcessorTime;
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            run();
            sw.Stop();
            var alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            process.Refresh();
            var cpu = process.TotalProcessorTime - cpu0;
            best = (cpu < best.Cpu ? cpu : best.Cpu, sw.Elapsed < best.Wall ? sw.Elapsed : best.Wall,
                Math.Min(alloc, best.Alloc));
        }
        return best;
    }

    private static List<byte[]> Split(byte[] data)
    {
        var chunks = new List<byte[]>();
        for (var off = 0; off < data.Length; off += ChunkSize)
            chunks.Add(data.AsSpan(off, Math.Min(ChunkSize, data.Length - off)).ToArray());
        return chunks;
    }

    /// <summary><c>cat</c> of a log file: printable ASCII lines of varying length, CRLF.</summary>
    internal static byte[] PlainAscii(int targetBytes)
    {
        var rng = new Random(1);
        var sb = new StringBuilder(targetBytes + 256);
        var n = 0;
        while (sb.Length < targetBytes)
        {
            sb.Append("2026-10-16T12:00:").Append((n % 60).ToString("D2")).Append(" INFO  [worker-")
              .Append(n % 8).Append("] ");
            var words = rng.Next(4, 12);
            for (var w = 0; w < words; w++)
                sb.Append("lorem ipsum dolor sit amet consectetur"[..rng.Next(3, 12)]).Append(' ');
            sb.Append("\r\n");
            n++;
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>
    /// <c>ls --color</c> / compiler diagnostics: short runs of text between SGR sequences, a mix of
    /// 16-colour, bold, 256-colour and true-colour.
    /// </summary>
    internal static byte[] AnsiColored(int targetBytes)
    {
        var rng = new Random(2);
        var sgr = new[]
        {
            "\x1b[01;34m", "\x1b[32m", "\x1b[1;31m", "\x1b[38;5;208m", "\x1b[38;2;120;200;80m",
            "\x1b[4m", "\x1b[33;44m",
        };
        var sb = new StringBuilder(targetBytes + 256);
        while (sb.Length < targetBytes)
        {
            var items = rng.Next(3, 8);
            for (var i = 0; i < items; i++)
            {
                sb.Append(sgr[rng.Next(sgr.Length)])
                  .Append("src/module_").Append(rng.Next(1000)).Append(".cs")
                  .Append("\x1b[0m").Append("  ");
            }
            sb.Append("\r\n");
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>
    /// htop / vim: every frame homes the cursor and repaints each row with positioned, coloured
    /// segments and an erase-to-end-of-line — the output is all overwrite, no scrolling.
    /// </summary>
    internal static byte[] FullScreenRedraw(int targetBytes, int cols, int rows)
    {
        var rng = new Random(3);
        var sb = new StringBuilder(targetBytes + 4096);
        sb.Append("\x1b[?1049h\x1b[?25l");
        var frame = 0;
        while (sb.Length < targetBytes)
        {
            sb.Append("\x1b[H");
            for (var r = 1; r <= rows; r++)
            {
                sb.Append("\x1b[").Append(r).Append(";1H");
                sb.Append(r == 1 ? "\x1b[7m" : "\x1b[0m");
                var col = 0;
                while (col < cols - 12)
                {
                    var seg = $"{rng.Next(100000):D5} {(frame + r) % 97,3}% ";
                    sb.Append(r % 3 == 0 ? "\x1b[32m" : "\x1b[36m").Append(seg);
                    col += seg.Length;
                }
                sb.Append("\x1b[0m\x1b[K");
            }
            frame++;
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
