using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="ObjectRowBatch"/>: a listing's rows leave the daemon a frame per <see cref="ObjectRowBatch.MaxRows"/>,
/// in order, never after the execution's settlement. REGRESSION GUARD: <c>ls</c> of 10,000 entries was 10,000
/// <c>sm.object</c> frames on every hop; if this class stops batching, <see cref="ThousandRows_AreFourFrames_InOrder"/>
/// fails. The end-to-end half (ordering against text, cancel, history) is <c>RowBatchingTests</c> (Integration).
/// </summary>
public sealed class ObjectRowBatchTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Sink
    {
        public readonly List<object[]> Frames = new();
        public readonly TaskCompletionSource FirstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Send(object[] rows)
        {
            lock (Frames) Frames.Add(rows);
            FirstFrame.TrySetResult();
        }

        public int Count { get { lock (Frames) return Frames.Count; } }
    }

    private static (SmExecutionRecord Record, ObjectRowBatch Batch, Sink Sink) New()
    {
        var record = new SmExecutionRecord("sm-1", new CancellationTokenSource());
        var sink = new Sink();
        var batch = new ObjectRowBatch(record, sink.Send);
        record.Rows = batch;
        return (record, batch, sink);
    }

    [Fact]
    public void ThousandRows_AreFourFrames_InOrder()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        for (var i = 0; i < 1000; i++)
            Assert.True(record.TryReport(i, n => batch.AddLocked(n)));
        record.TrySettle(() => batch.FlushLocked());

        Assert.Equal(new[] { 256, 256, 256, 232 }, sink.Frames.Select(f => f.Length));
        Assert.Equal(Enumerable.Range(0, 1000), sink.Frames.SelectMany(f => f).Cast<int>());
    }

    [Fact]
    public async Task AFewRows_LeaveOnTheTimer_WithoutWaitingForMore()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        for (var i = 0; i < 3; i++) record.TryReport(i, n => batch.AddLocked(n));

        await sink.FirstFrame.Task.WaitAsync(Bound);

        Assert.Equal(new object[] { 0, 1, 2 }, Assert.Single(sink.Frames));
    }

    [Fact]
    public async Task TheSettlementFlushes_AndTheTimerThenSendsNothing()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        record.TryReport(1, n => batch.AddLocked(n));
        record.TrySettle(() => batch.FlushLocked());
        Assert.Equal(1, sink.Count);

        // Past the timer's delay: an armed timer that fires after the settlement must not report.
        await Task.Delay(ObjectRowBatch.MaxDelay * 6);
        Assert.False(record.TryReport(2, n => batch.AddLocked(n)));
        Assert.Equal(1, sink.Count);
    }

    [Fact]
    public void AFlushBeforeOtherOutput_KeepsRowsAheadOfIt()
    {
        var (record, batch, sink) = New();
        using var _ = batch;
        var order = new List<string>();
        record.TryReport(1, n => batch.AddLocked(n));
        // What sm.output's report does first.
        record.TryReport(0, _ => { batch.FlushLocked(); order.Add($"text after {sink.Count} frame(s)"); });
        Assert.Equal(new[] { "text after 1 frame(s)" }, order);
    }
}
