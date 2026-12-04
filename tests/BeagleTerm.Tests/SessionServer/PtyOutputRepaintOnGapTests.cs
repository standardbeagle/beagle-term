using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A screen-mode holder whose stream has a gap is repainted, not told about the gap.
///
/// <para>
/// The ring evicts its head when it overflows, and the pump used to fill the hole with
/// <c>[beagleterm: N bytes of detached output dropped]</c>. In a full-screen program that marker is
/// written into the middle of someone's UI, and the bytes that were lost — the escape sequences
/// that drew the screen — are gone for good: a program that drew once (a menu, a picker, a sign-in
/// prompt) showed a broken screen until it happened to redraw. The daemon has the screen, so the
/// holder gets it: a reset and the current screen, as one frame, with the gap settled.
/// </para>
/// </summary>
public class PtyOutputRepaintOnGapTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(sink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        return (client, sink);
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

    [Fact]
    public async Task AHeldScreenThatOverflowed_IsRepaintedFromTheScreen_WithNoMarker()
    {
        // A ring of ~2 KB: the first chunks — the ones that switch to the alternate screen and draw
        // the menu — are evicted before anything is delivered.
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24, ringMaxBytes: 2048, ringMaxChunks: 64,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (client, sink) = NewClient();
        await using var _ = client;
        pump.BindInitial(client);

        var draw = Encoding.UTF8.GetBytes("\u001b[?1049h\u001b[H\u001b[2J  draw-once-menu\r\n > 1. First\r\n");
        pump.Append(draw, draw.Length);
        var idle = Encoding.UTF8.GetBytes("\u001b[?2004h");
        for (var i = 0; i < 400; i++) pump.Append(idle, idle.Length);

        await pump.DeliverAsync().WaitAsync(Bound);

        var frames = Frames(sink);
        Assert.NotEmpty(frames);
        var all = Encoding.UTF8.GetString(frames.SelectMany(f => f).ToArray());
        Assert.DoesNotContain("bytes of detached output dropped", all);

        // The first frame is the repaint: a reset, then a screen that holds what was drawn even
        // though the bytes that drew it were evicted.
        var first = Encoding.UTF8.GetString(frames[0]);
        Assert.StartsWith("\u001bc", first);
        Assert.Contains("draw-once-menu", first);
        Assert.Contains("\u001b[?1049h", first);
    }

    [Fact]
    public async Task APipeThatOverflowed_IsNeverRepainted()
    {
        // A pipe has no screen: its bytes are a line protocol, and neither a reset nor a marker
        // may be spliced into them.
        var pump = new PtyOutputPump("t", hasScreen: false, 80, 24, ringMaxBytes: 2048, ringMaxChunks: 64,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (client, sink) = NewClient();
        await using var _ = client;
        pump.BindInitial(client);

        var line = Encoding.UTF8.GetBytes("{\"type\":\"x\"}\n");
        for (var i = 0; i < 400; i++) pump.Append(line, line.Length);
        await pump.DeliverAsync().WaitAsync(Bound);

        var all = Encoding.UTF8.GetString(Frames(sink).SelectMany(f => f).ToArray());
        Assert.DoesNotContain("\u001bc", all);
        Assert.DoesNotContain("bytes of detached output dropped", all);
    }
}
