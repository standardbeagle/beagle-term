using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="ObjectRowBatch"/>: a listing's rows leave the daemon a frame per <see cref="ObjectRowBatch.MaxRows"/>,
/// in order, never after the execution's settlement. REGRESSION GUARD: <c>ls</c> of 10,000 entries was 10,000
/// <c>sm.object</c> frames on every hop; if this class stops batching, <see cref="ThousandRows_AreFourFrames_InOrder"/>
/// fails. The end-to-end half (ordering against text, cancel, history) is <c>RowBatchingTests</c> (Integration).
/// </summary>
public sealed class ObjectRowBatchTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class Sink
    {
        public readonly List<string[]> Frames = new();
        public readonly TaskCompletionSource FirstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Each frame as the display names of its rows, in order.
        public void Send(string frame)
        {
            using var doc = JsonDocument.Parse(frame);
            var p = doc.RootElement.GetProperty("params");
            Assert.Equal("sm.objects", doc.RootElement.GetProperty("method").GetString());
            Assert.Equal("ex-1", p.GetProperty("executionId").GetString());
            var names = p.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("displayName").GetString()!).ToArray();
            lock (Frames) Frames.Add(names);
            FirstFrame.TrySetResult();
        }

        public int Count { get { lock (Frames) return Frames.Count; } }
    }

    // The frame-counting tests run without the timer: under the full gate a 1000-row loop can outlast MaxDelay and
    // the timer would (correctly) split a frame. The timer has its own tests.
    private static (SmExecutionRecord Record, ObjectRowBatch Batch, Sink Sink) New(bool timer = false)
    {
        var record = new SmExecutionRecord("sm-1", new CancellationTokenSource());
        var sink = new Sink();
        var batch = new ObjectRowBatch(record, "sm-1", "ex-1", sink.Send, timer ? null : Timeout.InfiniteTimeSpan);
        record.Rows = batch;
        return (record, batch, sink);
    }

    private static ObjectData Row(int n) => ObjectRowFramesTests.Row(n);

    [Fact]
    public void ThousandRows_AreFourFrames_InOrder()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        for (var i = 0; i < 1000; i++)
            Assert.True(record.TryReport(i, n => batch.AddLocked(Row(n))));
        record.TrySettle(() => batch.FlushLocked());

        Assert.Equal(new[] { 256, 256, 256, 232 }, sink.Frames.Select(f => f.Length));
        Assert.Equal(Enumerable.Range(0, 1000).Select(n => $"row-{n}"), sink.Frames.SelectMany(f => f));
    }

    [Fact]
    public async Task AFewRows_LeaveOnTheTimer_WithoutWaitingForMore()
    {
        var (record, batch, sink) = New(timer: true);
        using var _ = batch;
        for (var i = 0; i < 3; i++) record.TryReport(i, n => batch.AddLocked(Row(n)));

        await sink.FirstFrame.Task.WaitAsync(Bound);

        Assert.Equal(new[] { "row-0", "row-1", "row-2" }, Assert.Single(sink.Frames));
    }

    [Fact]
    public async Task TheSettlementFlushes_AndTheTimerThenSendsNothing()
    {
        var (record, batch, sink) = New(timer: true);
        using var _ = batch;
        record.TryReport(1, n => batch.AddLocked(Row(n)));
        record.TrySettle(() => batch.FlushLocked());
        Assert.Equal(1, sink.Count);

        // Past the timer's delay: an armed timer that fires after the settlement must not report.
        await Task.Delay(ObjectRowBatch.MaxDelay * 6);
        Assert.False(record.TryReport(2, n => batch.AddLocked(Row(n))));
        Assert.Equal(1, sink.Count);
    }

    [Fact]
    public void AFlushBeforeOtherOutput_KeepsRowsAheadOfIt()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        var order = new List<string>();
        record.TryReport(1, n => batch.AddLocked(Row(n)));
        // What sm.output's report does first.
        record.TryReport(0, _ => { batch.FlushLocked(); order.Add($"text after {sink.Count} frame(s)"); });
        Assert.Equal(new[] { "text after 1 frame(s)" }, order);
    }

    [Fact]
    public void BigRows_CloseAFrame_ByBytes_BeforeTheRowCount()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        var big = new string('x', 100_000); // ~100 KB a row: MaxBytes (256 KB) of rows is ~3 of them, far under MaxRows
        for (var i = 0; i < 30; i++)
            record.TryReport(i, n => batch.AddLocked(Row(n) with { ColumnValues = [big] }));
        record.TrySettle(() => batch.FlushLocked());
        Assert.True(sink.Frames.Count >= 3, $"{sink.Frames.Count} frames");
        Assert.All(sink.Frames, f => Assert.InRange(f.Length, 1, 3));
        Assert.Equal(30, sink.Frames.Sum(f => f.Length));
    }

    [Fact]
    public void ATimedFlush_WhoseSendThrows_DoesNotEscapeTheTimer()
    {
        var time = new FakeTimeProvider();
        var sends = 0;
        var record = new SmExecutionRecord("sm-1", new CancellationTokenSource());
        using var batch = new ObjectRowBatch(record, "sm-1", "ex-1",
            _ => { sends++; throw new IOException("client gone"); }, TimeSpan.FromMilliseconds(20), time);
        Assert.True(record.TryReport(0, n => batch.AddLocked(Row(n))));

        time.Advance(TimeSpan.FromMilliseconds(20));

        Assert.Equal(1, sends);
    }
}
