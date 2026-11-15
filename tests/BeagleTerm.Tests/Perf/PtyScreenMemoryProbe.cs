using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What one PTY's server-side screen costs to keep, and what feeding it allocates.
///
/// <para>
/// Every daemon PTY in both id-spaces holds a <see cref="PtyScreen"/> for its whole life, attached
/// or not, so the emulator's retained size is paid once per terminal a user leaves open, and its
/// allocation rate is paid on every chunk of output. Reported, never asserted: retained size moves
/// with the runtime's object layout and the allocation figure is what a change is judged by, not a
/// gate (a bound here would be a flake generator on a shared machine).
/// </para>
/// <code>
/// tman testf "FullyQualifiedName~PtyScreenMemoryProbe"
/// </code>
/// The numbers are also written to <c>%TEMP%\xterm-memory-probe.txt</c>, because a passing test's
/// output is not shown by every runner.
/// </summary>
[Trait("Category", "Perf")]
public class PtyScreenMemoryProbe
{
    private const int Cols = 200;
    private const int Rows = 50;
    private const int ChunkSize = 4096;
    private readonly ITestOutputHelper _out;

    public PtyScreenMemoryProbe(ITestOutputHelper output) => _out = output;

    [Fact]
    public void RetainedAndAllocatedBytes()
    {
        var report = new StringBuilder();
        void Line(string s)
        {
            _out.WriteLine(s);
            report.AppendLine(s);
        }

        Line($"scrollback {PtyScreen.ScrollbackLines} lines, {Cols}x{Rows}");
        Line($"retained, empty screen      {Retained(_ => { }),12:N0} bytes");
        var lines = Rows + PtyScreen.ScrollbackLines + 10;
        Line($"retained, ascii-filled      {Retained(s => Fill(s, AsciiLines(lines))),12:N0} bytes");
        Line($"retained, tui-filled        {Retained(s => Fill(s, TuiLines(lines))),12:N0} bytes");

        var stream = TuiRedrawStream(1024 * 1024);
        var chunks = Split(stream);
        var screen = new PtyScreen("probe", Cols, Rows);
        foreach (var c in chunks) screen.Feed(c); // warm-up: JIT, caches, the alt screen
        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var c in chunks) screen.Feed(c);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(screen);
        Line($"allocated, {stream.Length:N0} B tui redraw   {allocated,12:N0} bytes " +
             $"({(double)allocated / stream.Length:F2} B per input byte)");

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "xterm-memory-probe.txt"), report.ToString());
    }

    /// <summary>
    /// Bytes still reachable after building <c>Count</c> screens and filling each, divided by the
    /// count — several, so one stray allocation elsewhere in the process is noise, not the answer.
    /// </summary>
    private static long Retained(Action<PtyScreen> fill)
    {
        const int count = 4;
        var screens = new PtyScreen[count];
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < count; i++)
        {
            screens[i] = new PtyScreen("probe", Cols, Rows);
            fill(screens[i]);
        }
        var after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(screens);
        return (after - before) / count;
    }

    private static void Fill(PtyScreen screen, string text)
    {
        foreach (var c in Split(Encoding.UTF8.GetBytes(text))) screen.Feed(c);
    }

    private static string AsciiLines(int lines)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            var row = $"{i:D6} " + new string((char)('a' + i % 26), Cols - 8);
            sb.Append(row).Append("\r\n");
        }
        return sb.ToString();
    }

    private const string Braille = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";

    /// <summary>Lines shaped like a TUI's output: box borders, a spinner, colour, some accents.</summary>
    private static string TuiLines(int lines)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            sb.Append("\x1b[36m│\x1b[0m ").Append(Braille[i % Braille.Length]).Append(' ');
            sb.Append("\x1b[32mcafé résumé\x1b[0m ");
            sb.Append(new string('─', 60)).Append(' ');
            sb.Append(new string('░', 20)).Append(new string('█', 20)).Append(' ');
            var used = 2 + 2 + 12 + 61 + 41;
            sb.Append(new string('x', Cols - used - 1)).Append("\x1b[36m│\x1b[0m\r\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// A full-screen program's redraw: home, then every row repainted at its position with a box
    /// border, a braille spinner, coloured segments and box-drawing rules.
    /// </summary>
    internal static byte[] TuiRedrawStream(int targetBytes)
    {
        var rng = new Random(7);
        var sb = new StringBuilder(targetBytes + 8192);
        sb.Append("\x1b[?1049h\x1b[?25l");
        var frame = 0;
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < targetBytes)
        {
            sb.Append("\x1b[H");
            for (var r = 1; r <= Rows; r++)
            {
                sb.Append("\x1b[").Append(r).Append(";1H");
                if (r == 1 || r == Rows)
                {
                    sb.Append("\x1b[34m").Append(r == 1 ? '┌' : '└').Append(new string('─', Cols - 2))
                      .Append(r == 1 ? '┐' : '┘').Append("\x1b[0m");
                    continue;
                }
                sb.Append("\x1b[34m│\x1b[0m");
                sb.Append("\x1b[33m").Append(Braille[(frame + r) % Braille.Length]).Append("\x1b[0m ");
                var col = 4;
                while (col < Cols - 30)
                {
                    var seg = $"{rng.Next(100000):D5} {(frame + r) % 97,3}% ";
                    sb.Append(r % 3 == 0 ? "\x1b[32m" : "\x1b[38;5;208m").Append(seg);
                    col += seg.Length;
                }
                var bar = (frame + r) % 20;
                sb.Append("\x1b[0m").Append(new string('█', bar)).Append(new string('░', 20 - bar));
                sb.Append("\x1b[K\x1b[").Append(r).Append(';').Append(Cols).Append("H\x1b[34m│\x1b[0m");
            }
            frame++;
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static List<byte[]> Split(byte[] data)
    {
        var chunks = new List<byte[]>();
        for (var off = 0; off < data.Length; off += ChunkSize)
            chunks.Add(data.AsSpan(off, Math.Min(ChunkSize, data.Length - off)).ToArray());
        return chunks;
    }
}
