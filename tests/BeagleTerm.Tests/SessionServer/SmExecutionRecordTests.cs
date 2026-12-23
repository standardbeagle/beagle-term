using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// An execution's reports and its settlement are ordered: nothing is reported about an execution
/// after its terminal report.
///
/// <para>
/// The pipeline's output callbacks checked <c>record.IsSettled</c> and then appended — two steps.
/// The cancel watchdog (<c>AbandonIfStillRunningAsync</c>) could settle the execution between them,
/// writing Error + Complete, and the callback then appended its Output AFTER the Complete, in the
/// console transcript and on the wire. <c>TryReport</c> and <c>TrySettle</c> now share one lock.
/// </para>
/// </summary>
public sealed class SmExecutionRecordTests
{
    // A hang bound, not a speed limit: the threads below block, and under full-suite load the pool
    // stalls for 8-20s before it runs them.
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task Settle_WaitsForAReportInProgress_AndNothingIsReportedAfterIt()
    {
        using var cts = new CancellationTokenSource();
        var record = new SmExecutionRecord("sm", cts);
        var order = new List<string>();
        using var inReport = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        // A report that has passed the "not settled" check and is mid-append.
        // Dedicated threads: both block, and a blocked pool thread waits on pool growth to be replaced.
        var reporter = Task.Factory.StartNew(() => record.TryReport(() =>
        {
            inReport.Set();
            release.Wait(Bound);
            lock (order) order.Add("output");
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(inReport.Wait(Bound));

        var settler = Task.Factory.StartNew(() => record.TrySettle(() => { lock (order) order.Add("complete"); }),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        release.Set();
        Assert.True(await reporter.WaitAsync(Bound));
        Assert.True(await settler.WaitAsync(Bound));

        // The settlement is the LAST report, whichever thread got there first.
        Assert.Equal(["output", "complete"], order);
        Assert.False(record.TryReport(() => { lock (order) order.Add("late"); }));
        Assert.False(record.TrySettle(() => { lock (order) order.Add("second-complete"); }));
        Assert.Equal(["output", "complete"], order);
    }

    /// <summary>A command that caught its prompt's end asks again; how the second prompt ends is not why it stopped.</summary>
    [Fact]
    public void TheFirstCancelReasonStays()
    {
        using var cts = new CancellationTokenSource();
        var record = new SmExecutionRecord("sm-1", cts);
        Assert.Null(record.CancelReason);

        record.RecordCancelReason("Cancelled by user at the prompt.");
        record.RecordCancelReason("Nobody answered.");

        Assert.Equal("Cancelled by user at the prompt.", record.CancelReason);
    }
}
