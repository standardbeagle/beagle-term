using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every held claim is followed by exactly one resume, written after that claim's reply. When a
/// second claim lands before the first claim's resume runs (a takeover, or the same bridge
/// re-attaching after a reload), the FIRST resume used to paint the newer holder and release its
/// hold — before the newer holder's attach reply was written, so live output overtook that reply
/// and the GUI, which drops output for a process it has not bound yet, lost it. Only the resume
/// that settles the last outstanding claim paints and releases now.
/// </summary>
public class PtyOutputStaleResumeTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(sink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        return (client, sink);
    }

    private static int OutputFrames(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(l => JsonDocument.Parse(l).RootElement.GetProperty("method").GetString() == "process.output");

    [Fact]
    public async Task AStaleResume_NeitherPaintsTheNewerHolder_NorReleasesItsHold()
    {
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24, ringMaxBytes: 64 * 1024, ringMaxChunks: 256,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (first, firstSink) = NewClient();
        var (second, secondSink) = NewClient();
        await using var _a = first;
        await using var _b = second;

        var drawn = Encoding.UTF8.GetBytes("screen-content\r\n");
        pump.Append(drawn, drawn.Length);

        Assert.True(pump.TryClaim(first, null, holdForPaint: true, admit: null, out _));
        Assert.True(pump.TryClaim(second, first.Id, holdForPaint: true, admit: null, out _));

        // The first claim's resume, late: the second claim's reply has not been written yet.
        await pump.ResumeAsync().WaitAsync(Bound);
        var live = Encoding.UTF8.GetBytes("live-output\r\n");
        pump.Append(live, live.Length);
        await pump.DeliverAsync().WaitAsync(Bound);

        Assert.Equal(0, OutputFrames(secondSink));
        Assert.Equal(0, OutputFrames(firstSink));

        // The second claim's own resume paints it and releases the hold.
        await pump.ResumeAsync().WaitAsync(Bound);
        Assert.True(OutputFrames(secondSink) > 0);
        Assert.Contains("live-output", DecodeAll(secondSink));
    }

    [Fact]
    public async Task ASingleClaim_IsPaintedByItsResume()
    {
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24, ringMaxBytes: 64 * 1024, ringMaxChunks: 256,
            new OutputNotificationFrame("process.output", "processId", "t"));
        var (client, sink) = NewClient();
        await using var held = client;
        var drawn = Encoding.UTF8.GetBytes("screen-content\r\n");
        pump.Append(drawn, drawn.Length);

        Assert.True(pump.TryClaim(client, null, holdForPaint: true, admit: null, out _));
        await pump.ResumeAsync().WaitAsync(Bound);

        Assert.Contains("screen-content", DecodeAll(sink));
    }

    private static string DecodeAll(MemoryStream sink)
    {
        var sb = new StringBuilder();
        foreach (var line in Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.GetProperty("method").GetString() != "process.output") continue;
            sb.Append(Encoding.UTF8.GetString(Convert.FromBase64String(
                doc.RootElement.GetProperty("params").GetProperty("data").GetString()!)));
        }
        return sb.ToString();
    }
}
