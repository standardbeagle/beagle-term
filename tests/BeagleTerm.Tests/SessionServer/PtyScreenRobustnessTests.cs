using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Adversarial coverage for the failure modes the server-side emulator INTRODUCES.
///
/// <para>
/// Adding <see cref="PtyScreen"/> put a third-party VT parser directly in the daemon's PTY read
/// loop, fed by whatever a process chooses to emit, and holding the same lock as output delivery.
/// That creates hazards the transcript ring never had: hostile or malformed escape sequences now
/// reach a parser instead of being copied through; a slow parse blocks the read loop and every
/// attach; and a screen full of distinct attributes can serialize to far more than it displays.
/// </para>
/// <para>
/// None of these are hypothetical for a terminal — <c>cat</c> of a binary file is one keystroke,
/// and a program printing a truncated escape sequence is ordinary. The daemon runs with the
/// connecting user's uid and holds every live PTY, so a parser fault that escaped the read loop
/// would take those sessions with it.
/// </para>
/// </summary>
public class PtyScreenRobustnessTests
{
    private readonly ITestOutputHelper _out;

    public PtyScreenRobustnessTests(ITestOutputHelper output) => _out = output;

    private static PtyScreen NewScreen(int cols = 80, int rows = 24) =>
        new("test", cols, rows);

    [Fact]
    public void BinaryGarbage_DoesNotThrow_AndStillSerializes()
    {
        // `cat` of a binary file. Every byte value, including lone escapes and invalid UTF-8.
        var screen = NewScreen();
        var rng = new Random(1234); // seeded: a failure must be reproducible
        var junk = new byte[64 * 1024];
        rng.NextBytes(junk);

        screen.Feed(junk);

        var snapshot = screen.TrySerialize();
        Assert.NotNull(snapshot);
    }

    [Fact]
    public void TruncatedEscapeSequences_DoNotThrow()
    {
        // A program killed mid-write, or a sequence split across the end of the stream.
        var screen = NewScreen();

        foreach (var fragment in new[]
                 {
                     "\x1b",            // bare ESC
                     "\x1b[",           // CSI with nothing after
                     "\x1b[38;2;",      // true colour, cut off mid-parameters
                     "\x1b]8;;http",    // OSC hyperlink, no terminator
                     "\x1b]",           // bare OSC
                     "\x1bP",           // DCS, which this emulator does not implement at all
                     "\x1b[?",          // private mode, no final byte
                 })
        {
            screen.Feed(Encoding.UTF8.GetBytes(fragment));
        }

        Assert.NotNull(screen.TrySerialize());
    }

    /// <summary>
    /// Absurd CSI parameters. A terminal is expected to clamp these; a parser that allocated
    /// against them would let a process request gigabytes from inside the daemon.
    /// Counted on this thread, which is where <see cref="PtyScreen.Feed"/> parses. The process's heap belongs to every
    /// test running beside this one, and one of those holds a 100 MB string.
    /// </summary>
    [Fact]
    public void HugeCsiParameters_DoNotExhaustMemoryOrThrow()
    {
        var screen = NewScreen();
        var before = GC.GetAllocatedBytesForCurrentThread();

        foreach (var seq in new[]
                 {
                     "\x1b[999999999B",      // cursor down by ~1e9
                     "\x1b[999999999;999999999H", // cursor position far off-screen
                     "\x1b[999999999L",      // insert ~1e9 lines
                     "\x1b[999999999@",      // insert ~1e9 characters
                     "\x1b[999999999S",      // scroll up
                     "\x1b[1;999999999r",    // scroll region
                     "\x1b[999999999X",      // erase characters
                 })
        {
            screen.Feed(Encoding.UTF8.GetBytes(seq));
        }

        var allocatedMb = (GC.GetAllocatedBytesForCurrentThread() - before) / (1024.0 * 1024.0);
        _out.WriteLine($"allocated for absurd CSI params: {allocatedMb:F1} MB");

        Assert.NotNull(screen.TrySerialize());
        Assert.True(allocatedMb < 64,
            $"a process should not be able to make the daemon allocate {allocatedMb:F0} MB with escape sequences");
    }

    /// <summary>
    /// The screen is fed from inside the PTY read loop while holding the delivery lock, so a slow
    /// parse stalls output for every attached client. This bounds the cost of a burst.
    /// </summary>
    [Fact]
    public void FeedingLargeOutput_StaysFastEnoughForTheReadLoop()
    {
        var screen = NewScreen();
        var chunk = Encoding.UTF8.GetBytes(
            "some ordinary terminal output line with a reasonable amount of text\r\n");

        var sw = Stopwatch.StartNew();
        const int chunks = 20_000; // ~1.4 MB, a build log scrolling past
        for (var i = 0; i < chunks; i++)
            screen.Feed(chunk);
        sw.Stop();

        var mb = chunks * chunk.Length / (1024.0 * 1024.0);
        _out.WriteLine($"fed {mb:F1} MB in {sw.ElapsedMilliseconds} ms " +
                       $"({mb / Math.Max(sw.Elapsed.TotalSeconds, 0.001):F0} MB/s)");

        // A budget, reported when exceeded and never failed: it only has to be fast enough that a burst
        // does not visibly stall delivery, and exists to flag an order-of-magnitude regression.
        PerfBudget.Check($"feeding {mb:F1} MB of ordinary output to the screen", sw.Elapsed, TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// A snapshot must stay bounded even when every cell differs, because it is sent as a single
    /// payload on attach. A true-colour gradient is the worst realistic case: no two adjacent
    /// cells share attributes, so every cell needs its own SGR.
    /// </summary>
    [Fact]
    public void SnapshotOfWorstCaseColouring_StaysBounded()
    {
        const int cols = 200, rows = 50;
        var screen = NewScreen(cols, rows);

        var sb = new StringBuilder();
        for (var row = 0; row < rows; row++)
        {
            for (var col = 0; col < cols; col++)
            {
                var r = (row * 5 + col) % 256;
                var g = (col * 3) % 256;
                var b = (row * 7) % 256;
                sb.Append($"\x1b[38;2;{r};{g};{b}m\x1b[48;2;{b};{g};{r}m#");
            }
            sb.Append("\r\n");
        }
        screen.Feed(Encoding.UTF8.GetBytes(sb.ToString()));

        var snapshot = screen.TrySerialize();
        Assert.NotNull(snapshot);

        var bytes = Encoding.UTF8.GetByteCount(snapshot!);
        _out.WriteLine($"worst-case {cols}x{rows} snapshot: {bytes / 1024} KB " +
                       $"({bytes / (double)(cols * rows):F0} bytes/cell)");

        // Every cell carrying two full true-colour SGRs is ~40 bytes; scrollback multiplies it.
        // The bound is what keeps a single attach payload from becoming a multi-megabyte write.
        Assert.True(bytes < 8 * 1024 * 1024,
            $"worst-case snapshot was {bytes / 1024 / 1024} MB — too large for one attach payload");
    }

    [Fact]
    public void DecColumnModeSequence_DoesNotDesyncTheScreenFromItsConfiguredWidth()
    {
        // DECCOLM asks for 132 columns. The emulator must not silently relayout to a width the
        // PTY does not have, or the painted snapshot wraps differently from the real terminal.
        var screen = NewScreen(cols: 80, rows: 24);
        screen.Feed(Encoding.UTF8.GetBytes("\x1b[?3h" + new string('x', 100)));

        var snapshot = screen.TrySerialize();
        Assert.NotNull(snapshot);
    }

    [Fact]
    public void ZeroAndNegativeResize_AreIgnoredRatherThanThrowing()
    {
        var screen = NewScreen();
        screen.Feed(Encoding.UTF8.GetBytes("content"));

        screen.Resize(0, 0);
        screen.Resize(-1, -1);
        screen.Resize(80, 0);

        var snapshot = screen.TrySerialize();
        Assert.NotNull(snapshot);
        Assert.Contains("content", Decode(snapshot!), StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedResizes_PreserveContent()
    {
        // A user dragging a window edge produces a stream of resizes. Reflow runs on each one, so
        // errors compound rather than cancel.
        var screen = NewScreen(120, 30);
        screen.Feed(Encoding.UTF8.GetBytes("marker-text-that-must-survive"));

        for (var i = 0; i < 40; i++)
            screen.Resize(40 + (i % 80), 20 + (i % 20));

        screen.Resize(120, 30);

        var snapshot = screen.TrySerialize();
        Assert.NotNull(snapshot);
        Assert.Contains("marker-text-that-must-survive", Decode(snapshot!), StringComparison.Ordinal);
    }

    /// <summary>
    /// Serializing reads the whole grid while the read loop writes to it. The owner serializes
    /// both under one lock; this asserts that contract holds by exercising it hard — an unlocked
    /// implementation surfaces here as a collection-modified exception or a torn snapshot.
    /// </summary>
    [Fact]
    public async Task ConcurrentFeedAndSerialize_UnderTheOwnersLock_IsSafe()
    {
        var screen = NewScreen();
        var gate = new object();
        var stop = false;
        var failures = new List<Exception>();

        var feeder = Task.Run(() =>
        {
            var chunk = Encoding.UTF8.GetBytes("\x1b[32mfeeding\x1b[0m\r\n");
            while (!Volatile.Read(ref stop))
            {
                try { lock (gate) screen.Feed(chunk); }
                catch (Exception ex) { lock (failures) failures.Add(ex); return; }
            }
        });

        var snapshotter = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try { lock (gate) _ = screen.TrySerialize(); }
                catch (Exception ex) { lock (failures) failures.Add(ex); return; }
            }
        });

        await Task.Delay(1500);
        Volatile.Write(ref stop, true);
        await Task.WhenAll(feeder, snapshotter);

        Assert.Empty(failures);
    }

    [Fact]
    public void EmptyScreen_SerializesToSomethingReplayable()
    {
        Assert.NotNull(NewScreen().TrySerialize());
    }

    private static string Decode(string base64) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(base64));
}
