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
/// An attach's paint replaces what the holder's terminal shows; it never adds to it.
///
/// <para>
/// A window that resyncs a terminal it already shows (a reconnect's reattach, a block still blank
/// after it bound, a gap) resets its xterm and sends <c>process.attach</c>. Output this pump had
/// already delivered before that attach was claimed is still on its way, so it lands on the reset
/// terminal first — and the paint, a snapshot of a screen that already holds those bytes, used to
/// be written after it as if onto a fresh terminal. A shell restarted from a tombstone showed its
/// prompt twice on one line, the cursor after the second. The paint now starts with its own reset.
/// </para>
/// </summary>
public class PtyOutputResyncPaintTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Esc = "\u001b";
    private const string Prompt = "beagle@host:~/work/client/x$ ";

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(sink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        return (client, sink);
    }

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

    /// <summary>The window: its own reset (resyncFromScreen), then every frame in the order it arrived.</summary>
    private static XTermTerminal WindowAfterReset(IEnumerable<byte[]> frames)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(80, 8);
        var feed = new TerminalByteFeed(t);
        feed.Write(Encoding.UTF8.GetBytes($"{Esc}c"));
        foreach (var f in frames) feed.Write(f);
        return t;
    }

    private static string Row(XTermTerminal t, int y) =>
        t.Buffer.Lines[t.Buffer.YBase + y]?.TranslateToString(trimRight: true) ?? "";

    [Fact]
    public async Task OutputDeliveredBeforeAResyncClaim_IsNotPaintedTwice()
    {
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 8, ringMaxBytes: 1 << 20, ringMaxChunks: 1024,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (client, sink) = NewClient();
        await using var clientScope = client;
        pump.BindInitial(client);

        // The shell's first prompt goes out live, while the window's resync is in flight.
        var prompt = Encoding.UTF8.GetBytes(Prompt);
        pump.Append(prompt, prompt.Length);
        await pump.DeliverAsync().WaitAsync(Bound);

        // The resync reaches the daemon: an attach by the holder, then the paint.
        Assert.True(pump.TryClaim(client, takeover: null, holdForPaint: true, admit: null, out _));
        await pump.ResumeAsync().WaitAsync(Bound);

        var frames = Frames(sink);
        Assert.Equal(2, frames.Count);
        Assert.StartsWith($"{Esc}c", Encoding.UTF8.GetString(frames[1]));

        var window = WindowAfterReset(frames);
        Assert.Equal(Prompt.TrimEnd(), Row(window, 0));
        Assert.Equal("", Row(window, 1));
        Assert.Equal(0, window.Buffer.Y);
        Assert.Equal(Prompt.Length, window.Buffer.X);
    }

    [Fact]
    public async Task AFirstAttach_PaintsTheScreenOnce()
    {
        // Nobody held it yet (a restored block): the paint alone draws the screen, exactly once.
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 8, ringMaxBytes: 1 << 20, ringMaxChunks: 1024,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (client, sink) = NewClient();
        await using var clientScope = client;

        var prompt = Encoding.UTF8.GetBytes(Prompt);
        pump.Append(prompt, prompt.Length);
        Assert.True(pump.TryClaim(client, takeover: null, holdForPaint: true, admit: null, out _));
        await pump.ResumeAsync().WaitAsync(Bound);

        var frames = Frames(sink);
        Assert.Single(frames);
        var window = WindowAfterReset(frames);
        Assert.Equal(Prompt.TrimEnd(), Row(window, 0));
        Assert.Equal(Prompt.Length, window.Buffer.X);
    }
}
