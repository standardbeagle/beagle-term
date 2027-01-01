using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="OutputLineBatch"/>: a command's text leaves the daemon a frame per <see cref="OutputLineBatch.MaxLines"/>,
/// in order, never after its settlement, and never out of order with its rows. REGRESSION GUARD:
/// <c>1..10000 | % { "line $_" }</c> was 10,000 <c>sm.output</c> frames on every hop.
/// </summary>
public sealed class OutputLineBatchTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class Sink
    {
        public readonly List<(string Method, string[] Items)> Frames = new();
        public readonly TaskCompletionSource FirstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Send(string frame)
        {
            using var doc = JsonDocument.Parse(frame);
            var method = doc.RootElement.GetProperty("method").GetString()!;
            var p = doc.RootElement.GetProperty("params");
            Assert.Equal("ex-1", p.GetProperty("executionId").GetString());
            var items = method == "sm.outputs"
                ? p.GetProperty("outputs").EnumerateArray().Select(o => o.GetProperty("content").GetString()!).ToArray()
                : p.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("displayName").GetString()!).ToArray();
            lock (Frames) Frames.Add((method, items));
            FirstFrame.TrySetResult();
        }
    }

    private static OutputBlock Line(int n) => new() { Content = $"line {n}", Stream = OutputStream.Stdout };

    private static (SmExecutionRecord Record, OutputLineBatch Batch, Sink Sink) New(bool timer = false)
    {
        var record = new SmExecutionRecord("sm-1", new CancellationTokenSource());
        var sink = new Sink();
        var batch = new OutputLineBatch(record, "sm-1", "ex-1", sink.Send, timer ? null : Timeout.InfiniteTimeSpan);
        record.Lines = batch;
        return (record, batch, sink);
    }

    [Fact]
    public void ALineWithNoText_IsSentAsAnEmptyOne()
    {
        // A null is left out on the wire, and a line without "content" took the window's whole desktop down.
        var (_, batch, sink) = New();
        batch.AddLocked(new OutputBlock { Content = null!, Stream = OutputStream.Warning });
        batch.FlushLocked();
        Assert.Equal([""], Assert.Single(sink.Frames).Items);
    }

    [Fact]
    public void TenThousandLines_AreTwentyFrames_InOrder()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        for (var i = 0; i < 10_000; i++)
            Assert.True(record.TryReport(i, n => batch.AddLocked(Line(n))));
        record.TrySettle(() => record.FlushHeldLocked());

        Assert.Equal(20, sink.Frames.Count);
        Assert.All(sink.Frames, f => Assert.Equal("sm.outputs", f.Method));
        Assert.Equal(Enumerable.Range(0, 10_000).Select(n => $"line {n}"), sink.Frames.SelectMany(f => f.Items));
    }

    [Fact]
    public void AFrameIsBoundedByCharacters()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        var big = new string('x', 100_000);
        for (var i = 0; i < 5; i++)
            record.TryReport(i, _ => batch.AddLocked(new OutputBlock { Content = big, Stream = OutputStream.Stdout }));
        record.TrySettle(() => record.FlushHeldLocked());

        Assert.Equal(new[] { 3, 2 }, sink.Frames.Select(f => f.Items.Length));
    }

    [Fact]
    public async Task AFewLines_LeaveOnTheTimer()
    {
        var (record, batch, sink) = New(timer: true);
        using var _ = batch;
        for (var i = 0; i < 3; i++) record.TryReport(i, n => batch.AddLocked(Line(n)));

        await sink.FirstFrame.Task.WaitAsync(Bound);

        Assert.Equal(new[] { "line 0", "line 1", "line 2" }, Assert.Single(sink.Frames).Items);
    }

    /// <summary>Lines and rows interleave in the order they were reported: adding to one flushes the other.</summary>
    [Fact]
    public void LinesAndRows_KeepTheirOrder()
    {
        var (record, lines, sink) = New();
        using var rows = new ObjectRowBatch(record, "sm-1", "ex-1", sink.Send, Timeout.InfiniteTimeSpan);
        record.Rows = rows;
        using var _ = lines;

        record.TryReport(0, n => { record.Rows?.FlushLocked(); lines.AddLocked(Line(n)); });
        record.TryReport(1, n => { record.Rows?.FlushLocked(); lines.AddLocked(Line(n)); });
        record.TryReport(2, n => { record.Lines?.FlushLocked(); rows.AddLocked(ObjectRowFramesTests.Row(n)); });
        record.TryReport(3, n => { record.Rows?.FlushLocked(); lines.AddLocked(Line(n)); });
        record.TrySettle(() => record.FlushHeldLocked());

        Assert.Equal(new[] { "sm.outputs", "sm.objects", "sm.outputs" }, sink.Frames.Select(f => f.Method));
        Assert.Equal(new[] { "line 0", "line 1", "row-2", "line 3" }, sink.Frames.SelectMany(f => f.Items));
    }

    [Fact]
    public void ATimedFlush_WhoseSendThrows_DoesNotEscapeTheTimer()
    {
        var time = new FakeTimeProvider();
        var sends = 0;
        var record = new SmExecutionRecord("sm-1", new CancellationTokenSource());
        using var batch = new OutputLineBatch(record, "sm-1", "ex-1",
            _ => { sends++; throw new IOException("client gone"); }, TimeSpan.FromMilliseconds(20), time);
        Assert.True(record.TryReport(0, n => batch.AddLocked(Line(n))));

        time.Advance(TimeSpan.FromMilliseconds(20));

        Assert.Equal(1, sends);
    }
}
