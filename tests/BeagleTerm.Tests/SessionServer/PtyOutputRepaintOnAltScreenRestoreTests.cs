using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using XTerm;
using XTerm.Options;
using Xunit;
using BeagleTerm.Tests.Helpers;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's screen stacks nested alternate screens (TerminalAltScreenStackTests); the window's
/// xterm.js cannot, so on a nested exit it drops to its main screen. The pump therefore repaints the
/// holder from the daemon's screen — a reset and the restored layer, on the same path a gap uses —
/// in place of the chunks that held the exit.
/// </summary>
public class PtyOutputRepaintOnAltScreenRestoreTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Esc = "\u001b";

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(sink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        return (client, sink);
    }

    private static readonly ScreenOwner Less = new(200, 2), Vim = new(300, 3);

    /// <summary>The foreground program is whatever the test says (the daemon's is PtyScreenOwners).</summary>
    private sealed class FakeOwners : IScreenOwnerSource
    {
        public ScreenOwner? Foreground { get; set; }
        public ScreenOwner? Current() => Foreground;
        public bool IsAlive(ScreenOwner owner) => true;
    }

    private static (PtyOutputPump Pump, FakeOwners Owners) NewPump()
    {
        var pump = new PtyOutputPump("t", hasScreen: true, 40, 8, ringMaxBytes: 1 << 20, ringMaxChunks: 1024,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var owners = new FakeOwners();
        pump.ScreenOwners = owners;
        return (pump, owners);
    }

    /// <summary>The raw bytes of every process.output notification written to the client, in order.</summary>
    private static List<byte[]> Frames(MemoryStream sink)
    {
        var frames = new List<byte[]>();
        foreach (var line in Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.GetProperty("method").GetString() != "process.output") continue;
            frames.Add(Convert.FromBase64String(doc.RootElement.GetProperty("params").GetProperty("data").GetString()!));
        }
        return frames;
    }

    private static async Task Write(PtyOutputPump pump, FakeOwners owners, ScreenOwner? who, string text)
    {
        owners.Foreground = who;
        var bytes = Encoding.UTF8.GetBytes(text);
        pump.Append(bytes, bytes.Length);
        await pump.DeliverAsync().WaitAsync(Bound);
    }

    /// <summary>A stand-in for the window: an emulator fed every frame the holder received, in order.</summary>
    private static XTermTerminal Window(IEnumerable<byte[]> frames)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(40, 8);
        var feed = new TerminalByteFeed(t);
        foreach (var f in frames) feed.Write(f);
        return t;
    }

    private static string[] Rows(XTermTerminal t) =>
        Enumerable.Range(0, t.Rows)
            .Select(y => t.Buffer.Lines[t.Buffer.YBase + y]?.TranslateToString(trimRight: true) ?? "")
            .ToArray();

    [Fact]
    public async Task ANestedExit_RepaintsTheHolderWithTheRestoredLayer_AndTheLastExitReturnsToTheShell()
    {
        var (pump, owners) = NewPump();
        var (client, sink) = NewClient();
        await using var clientScope = client;
        pump.BindInitial(client);

        await Write(pump, owners, null, "shell$ less file\r\n");
        await Write(pump, owners, Less, $"{Esc}[?1049h{Esc}[H{Esc}[2Jless: line one\r\nless: line two\r\n:");
        await Write(pump, owners, Vim, $"{Esc}[?1049h{Esc}[H{Esc}[2Jvim: editing");
        var before = Frames(sink).Count;

        await Write(pump, owners, Vim, $"{Esc}[?1049l");

        var frames = Frames(sink);
        var repaint = Assert.Single(frames.Skip(before));
        var text = Encoding.UTF8.GetString(repaint);
        Assert.StartsWith($"{Esc}c", text);
        Assert.DoesNotContain("vim: editing", text);
        Assert.DoesNotContain($"{Esc}[?1049l", text); // the exit itself never reaches the holder

        // What the window shows equals the outer program's screen, as a reference that never nested.
        var window = Window(frames);
        var reference = Window([Encoding.UTF8.GetBytes(
            $"shell$ less file\r\n{Esc}[?1049h{Esc}[H{Esc}[2Jless: line one\r\nless: line two\r\n:")]);
        Assert.True(window.IsAlternateBufferActive);
        Assert.Equal(Rows(reference), Rows(window));
        Assert.Equal((reference.Buffer.X, reference.Buffer.Y), (window.Buffer.X, window.Buffer.Y));

        // The daemon's own screen is that same layer.
        Assert.Equal(Rows(reference), pump.TryScreenViewport()!.Lines);

        // The outer exit is an ordinary chunk (depth 1: no repaint), and the window is back on the
        // shell's screen — painted under the alternate one by the repaint.
        await Write(pump, owners, Less, $"{Esc}[?1049l");
        var last = Frames(sink)[^1];
        Assert.Equal($"{Esc}[?1049l", Encoding.UTF8.GetString(last));
        window = Window(Frames(sink));
        Assert.False(window.IsAlternateBufferActive);
        Assert.Equal("shell$ less file", Rows(window)[0]);
    }

    [Fact]
    public async Task ASingleAlternateScreensExit_IsDeliveredAsIs()
    {
        var (pump, owners) = NewPump();
        var (client, sink) = NewClient();
        await using var clientScope = client;
        pump.BindInitial(client);

        await Write(pump, owners, Less, $"prompt{Esc}[?1049hhtop");
        await Write(pump, owners, Less, $"{Esc}[?1049l");

        var frames = Frames(sink).Select(Encoding.UTF8.GetString).ToList();
        Assert.Equal($"{Esc}[?1049l", frames[^1]);
        Assert.DoesNotContain(frames, f => f.StartsWith($"{Esc}c", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANestedExitWhileDetached_IsPaintedByTheAttach_AndNotRepaintedAgain()
    {
        var (pump, owners) = NewPump();
        var (client, sink) = NewClient();
        await using var clientScope = client;

        // Nobody holds it: the output buffers, the screen keeps up.
        await Write(pump, owners, Less, $"shell$ {Esc}[?1049hA outer");
        await Write(pump, owners, Vim, $"{Esc}[?1049hB inner");
        await Write(pump, owners, Vim, $"{Esc}[?1049l");

        Assert.True(pump.TryClaim(client, takeover: null, holdForPaint: true, admit: null, out _));
        await pump.ResumeAsync().WaitAsync(Bound);
        await Write(pump, owners, Less, "more");

        var frames = Frames(sink).Select(Encoding.UTF8.GetString).ToList();
        Assert.Equal(2, frames.Count); // the attach paint, then the live chunk — no second repaint
        // The attach paint is the only reset: it starts from a clean terminal (PtyOutputResyncPaintTests).
        Assert.StartsWith($"{Esc}c", frames[0]);
        Assert.Contains("A outer", frames[0]);
        Assert.DoesNotContain("B inner", frames[0]);
        Assert.Equal("more", frames[1]);
    }

    [Fact]
    public async Task TheSameProgramEnteringTwice_IsNotRepainted_AndItsExitReachesTheWindowAsIs()
    {
        // A redraw that re-asserts the mode is not nesting: nothing is stacked, nothing repainted,
        // and the program's exit takes the window back to the shell as it always did.
        var (pump, owners) = NewPump();
        var (client, sink) = NewClient();
        await using var clientScope = client;
        pump.BindInitial(client);

        await Write(pump, owners, null, "shell$ top\r\n");
        await Write(pump, owners, Less, $"{Esc}[?1049hframe 1");
        await Write(pump, owners, Less, $"{Esc}[?1049hframe 2");
        await Write(pump, owners, Less, $"{Esc}[?1049l");

        var frames = Frames(sink).Select(Encoding.UTF8.GetString).ToList();
        Assert.DoesNotContain(frames, f => f.StartsWith($"{Esc}c", StringComparison.Ordinal));
        Assert.Equal($"{Esc}[?1049l", frames[^1]);
        var window = Window(Frames(sink));
        Assert.False(window.IsAlternateBufferActive);
        Assert.Equal("shell$ top", Rows(window)[0]);
    }
}
