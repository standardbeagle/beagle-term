using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Reattach paints the current SCREEN from the server-side emulator, rather than replaying the
/// byte transcript.
///
/// <para>
/// The transcript could only ever answer "what bytes went past", which is the wrong question. For
/// a full-screen program its history is thousands of redraws of which only the last matters; the
/// replay cost grows with history rather than screen size; and once the ring evicts its head the
/// replay can begin in the middle of an escape sequence. These tests pin the properties that
/// motivated moving to an emulator, using a scripted fake PTY so they are deterministic and run
/// on every platform.
/// </para>
/// </summary>
public class ScreenSnapshotReattachTests
{
    private readonly ITestOutputHelper _out;

    public ScreenSnapshotReattachTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Reattach_ShowsTheFinalFrame_NotEveryRedrawThatPrecededIt()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());

        // A full-screen program repainting: each frame clears and redraws. Only the last is
        // the state; the rest are history that a transcript replay would faithfully re-render.
        for (var frame = 0; frame < 50; frame++)
            h.Pty.Reader.Emit(Bytes($"[2J[Hframe {frame:D2} of output"));

        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        _out.WriteLine($"painted {Encoding.UTF8.GetByteCount(painted)} bytes for 50 frames");

        Assert.Contains("frame 49", painted, StringComparison.Ordinal);
        Assert.DoesNotContain("frame 00", painted, StringComparison.Ordinal);
        Assert.DoesNotContain("frame 25", painted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reattach_PayloadScalesWithScreen_NotWithHowMuchWasWritten()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());

        // Far more output than a screen, and more than the ring's byte budget.
        for (var i = 0; i < 2000; i++)
            h.Pty.Reader.Emit(Bytes($"line {i} with enough text to be a realistic terminal row\r\n"));

        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        var bytes = Encoding.UTF8.GetByteCount(painted);
        _out.WriteLine($"2000 lines -> {bytes} bytes on reattach");

        // The last line written is present...
        Assert.Contains("line 1999", painted, StringComparison.Ordinal);

        // ...and the payload is bounded by screen + configured scrollback rather than by the
        // 2000 lines behind it. The old ring replayed up to its full 2 MB budget.
        Assert.True(bytes < 512 * 1024, $"reattach payload was {bytes}B; expected screen-sized");
    }

    [Fact]
    public async Task Reattach_PreservesTrueColorAndAttributes()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());

        // 24-bit colour is what a modern CLI emits; a snapshot that downgraded it would restore
        // the text and lose what the user actually notices.
        h.Pty.Reader.Emit(Bytes("[38;2;255;128;64m[1mcolored-and-bold[0m"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        Assert.Contains("colored-and-bold", painted, StringComparison.Ordinal);
        Assert.Contains("38;2;255;128;64", painted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reattach_RestoresAlternateScreenAndHiddenCursor()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());

        // The shape htop and vim leave the terminal in.
        h.Pty.Reader.Emit(Bytes("[?1049h[?25l[2J[Halt screen content"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        Assert.Contains("?1049h", painted, StringComparison.Ordinal);
        Assert.Contains("?25l", painted, StringComparison.Ordinal);
        Assert.Contains("alt screen content", painted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reattach_DoesNotAlsoReplayTheTranscript()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());

        h.Pty.Reader.Emit(Bytes("unique-marker-text"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);

        // Exactly once: the painted screen. If the ring were still drained afterwards the client
        // would see the screen and then the same output again behind it.
        var occurrences = painted.Split("unique-marker-text").Length - 1;
        Assert.Equal(1, occurrences);
        Assert.Equal(0, h.Process.BufferedChunkCount);
    }

    [Fact]
    public async Task LiveOutputAfterReattach_StillFlows()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());
        h.Pty.Reader.Emit(Bytes("before"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        // Restored, not merely repainted: the pipe has to keep working afterwards.
        h.Pty.Reader.Emit(Bytes("after"));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.Contains("after", string.Concat(h.Delivered), StringComparison.Ordinal);
    }

    /// <summary>
    /// Foregrounding a backgrounded process paints the screen, exactly as attach does.
    ///
    /// <para>
    /// These two used to differ — attach painted while foreground replayed the ring — which is
    /// the kind of split that grows two behaviours for one concept. Both now ask the same
    /// question ("what does this look like now") and get the same answer.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Foreground_PaintsTheScreen_LikeAttachDoes()
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Background());

        // A full-screen program repainting while backgrounded.
        for (var frame = 0; frame < 30; frame++)
            h.Pty.Reader.Emit(Bytes($"[2J[Hbg frame {frame:D2}"));

        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);

        Assert.True(await h.Process.ForegroundAsync());
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        Assert.Contains("bg frame 29", painted, StringComparison.Ordinal);
        Assert.DoesNotContain("bg frame 00", painted, StringComparison.Ordinal);
        Assert.Equal(0, h.Process.BufferedChunkCount);
    }

    /// <summary>
    /// Blanks at the end of a row that show something (a status bar's colour, an underline) come back, each on
    /// its own cells and nowhere else.
    /// </summary>
    [Theory]
    [InlineData("\u001b[44m status\u001b[K\u001b[0m\r\nplain")]                                  // erased with a colour
    [InlineData("\u001b[48;2;10;20;30m\u001b[2K\u001b[0m\r\nplain")]                            // nothing but colour
    [InlineData("a\u001b[41m   \u001b[0m\r\nplain")]                                           // typed, short of the margin
    [InlineData("a\u001b[41m  \u001b[0m  \u001b[42m  \u001b[43m\u001b[K\u001b[0m\r\nplain")]       // several, with a gap
    [InlineData("a\u001b[7m    \u001b[0m\r\n\u001b[4mb   \u001b[0m\r\n\u001b[9m  \u001b[0m\r\n\u001b[53m  \u001b[0m")]
    [InlineData("\u001b[44m\u4e2d  \u001b[0m  \u001b[42m  \u001b[0m\r\nplain")]                      // after a wide character
    [InlineData("a\u001b[4m  \u001b[0;45m\u001b[K\u001b[0m")]                                    // styled, then coloured
    [InlineData("\u001b[24;1H\u001b[46mbottom\u001b[K\u001b[0m\u001b[H")]                       // full-width last row
    [InlineData("\u001b[?1049h\u001b[24;1H\u001b[7m\u001b[80X bar\u001b[44m\u001b[K\u001b[0m")]     // full-screen program
    public async Task Reattach_KeepsWhatBlanksAtTheEndOfARowShow(string output)
    {
        var (original, repainted, _) = await ReattachedScreens(output);
        AssertSameLook(original, repainted);
    }

    /// <summary>
    /// xterm.js fills a row it scrolls in with the active background, so a line break is never sent while one is
    /// active. (The emulator here does not fill, so the bytes are checked.)
    /// </summary>
    [Fact]
    public async Task Reattach_AColouredRowEnd_DoesNotColourTheRowsThatScrollIn()
    {
        var (original, repainted, painted) = await ReattachedScreens(
            string.Concat(Enumerable.Range(0, 40).Select(i => $"\u001b[44mrow {i}\u001b[K\u001b[0m\r\nplain {i}\r\n")));

        AssertSameLook(original, repainted);
        foreach (var before in painted.Split("\r\n")[..^1])
        {
            var lastSgr = System.Text.RegularExpressions.Regex.Matches(before, "\u001b\\[([0-9;:]*)m").LastOrDefault();
            Assert.True(lastSgr is null || lastSgr.Groups[1].Value == "0", $"a line break follows {lastSgr}");
        }
    }

    /// <summary>A row the receiver enters by wrapping is filled the same way, by its first cell's colour: the rest is erased.</summary>
    [Fact]
    public async Task Reattach_AWrappedColouredText_DoesNotColourTheRestOfItsLastRow()
    {
        var (original, repainted, painted) = await ReattachedScreens($"\u001b[41m{new string('x', 83)}\u001b[0m\r\nplain");

        AssertSameLook(original, repainted);
        Assert.Contains("xxx\u001b[0m\u001b[77X", painted, StringComparison.Ordinal);
    }

    /// <summary>A wrapped row of blanks alone must still make the receiver wrap, or everything below moves up one row.</summary>
    [Theory]
    [InlineData(" ")]
    [InlineData("\u001b[42m \u001b[K\u001b[0m")]
    public async Task Reattach_AWrappedRowOfBlanks_KeepsItsPlace(string wrapped)
    {
        var (original, repainted, _) = await ReattachedScreens(new string('x', 80) + wrapped + "\r\nplain");
        AssertSameLook(original, repainted);
    }

    /// <summary>
    /// Coloured blanks come back as erased cells, not as spaces: a terminal made narrower wraps spaces and drops erased
    /// cells, so a full-width bar sent as spaces would take two rows in the window and one here.
    /// </summary>
    [Fact]
    public async Task Reattach_SendsColouredBlanksAsAnErase()
    {
        var (_, _, painted) = await ReattachedScreens("\u001b[44mbar\u001b[K\u001b[0m");
        Assert.Contains("bar\u001b[77X", painted, StringComparison.Ordinal);
    }

    /// <summary>The screen <paramref name="output"/> makes, the one a reattach paints from it, and the bytes of that paint.</summary>
    private static async Task<(XTerm.Terminal Original, XTerm.Terminal Repainted, string Painted)> ReattachedScreens(string output)
    {
        using var h = Harness.Create();
        Assert.True(h.Process.Detach());
        h.Pty.Reader.Emit(Bytes(output));
        await h.Pty.Reader.WaitDrainedAsync();
        await Settle(h);
        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await Settle(h);

        var painted = string.Concat(h.Delivered);
        return (Screen(output), Screen(painted), painted);

        static XTerm.Terminal Screen(string written)
        {
            var t = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Scrollback = 500 });
            t.Resize(80, 24);
            new XTerm.TerminalByteFeed(t).Write(Bytes(written));
            return t;
        }
    }

    /// <summary>Same characters, and on every blank the same visible styling. A blank's text colour shows nothing.</summary>
    private static void AssertSameLook(XTerm.Terminal expected, XTerm.Terminal actual)
    {
        for (var row = 0; row < 24; row++)
            Assert.Equal(Look(expected, row), Look(actual, row));

        static string Look(XTerm.Terminal t, int row)
        {
            var line = t.Buffer.Lines[t.Buffer.YBase + row]!;
            return string.Join('|', Enumerable.Range(0, 80).Select(col =>
            {
                var a = line[col].Attributes;
                return $"{line[col].Content}{a.GetBgColorMode()}:{a.GetBgColor()}"
                       + (a.IsInverse() ? "i" : "") + (a.IsStrikethrough() ? "s" : "") + (a.IsOverline() ? "o" : "") + a.GetUnderlineStyle();
            }));
        }
    }

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>Waits until the delivered-payload count stops changing.</summary>
    private static async Task Settle(Harness h)
    {
        var last = -1;
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && last != h.Delivered.Count;)
        {
            last = h.Delivered.Count;
            await Task.Delay(20);
        }
    }

    private sealed class Harness : IDisposable
    {
        public required ScriptedPty Pty { get; init; }
        public required ManagedProcess Process { get; init; }
        public required ServerClient Client { get; init; }
        public required MemoryStream Sink { get; init; }

        /// <summary>Decoded payloads of the <c>process.output</c> notifications written so far.</summary>
        public List<string> Delivered
        {
            get
            {
                var raw = Encoding.UTF8.GetString(Sink.ToArray());
                var result = new List<string>();
                foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); }
                    catch (JsonException) { continue; } // a partially-flushed final line
                    using (doc)
                    {
                        if (!doc.RootElement.TryGetProperty("method", out var m) ||
                            m.GetString() != "process.output")
                            continue;
                        var data = doc.RootElement.GetProperty("params").GetProperty("data").GetString()!;
                        result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
                    }
                }
                return result;
            }
        }

        public static Harness Create()
        {
            var pty = new ScriptedPty();
            var model = new ProcessModel
            {
                Id = "proc-screen",
                SessionManagerId = "sm",
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                Cols = 80,
                Rows = 24,
                StartedAt = DateTime.UtcNow
            };
            var sink = new MemoryStream();
            var client = new ServerClient(
                new StreamReader(Stream.Null),
                new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });

            var process = new ManagedProcess(model, pty, onExited: null);
            process.AttachAndStartReading(client);

            return new Harness { Pty = pty, Process = process, Client = client, Sink = sink };
        }

        public void Dispose()
        {
            Process.Dispose();
            Sink.Dispose();
        }
    }

    private sealed class ScriptedReader : Stream
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly SemaphoreSlim _available = new(0);
        private volatile bool _eof;
        public bool Ended => _eof;

        public void Emit(byte[] data)
        {
            _pending.Enqueue(data);
            _available.Release();
        }

        public void SignalEof()
        {
            _eof = true;
            _available.Release();
        }

        public async Task WaitDrainedAsync()
        {
            var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (!_pending.IsEmpty && Environment.TickCount64 < deadline)
                await Task.Delay(5);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                await _available.WaitAsync(ct);
                if (_pending.TryDequeue(out var chunk))
                {
                    var n = Math.Min(chunk.Length, buffer.Length);
                    chunk.AsMemory(0, n).CopyTo(buffer);
                    return n;
                }
                if (_eof) return 0;
            }
        }

        public override int Read(byte[] b, int o, int c) =>
            ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class ScriptedPty : IPtyConnection
    {
        public ScriptedReader Reader { get; } = new();

        public int Pid => 4321;
        public int ExitCode => 0;
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();

#pragma warning disable CS0067 // Not needed by these tests.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => Reader.Ended;
        public void Dispose() { Reader.SignalEof(); Reader.Dispose(); WriterStream.Dispose(); }
    }
}
