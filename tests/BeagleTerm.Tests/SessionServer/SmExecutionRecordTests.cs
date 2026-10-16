using BeagleTerm.SessionServer;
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
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Settle_WaitsForAReportInProgress_AndNothingIsReportedAfterIt()
    {
        using var cts = new CancellationTokenSource();
        var record = new SmExecutionRecord("sm", cts);
        var order = new List<string>();
        using var inReport = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        // A report that has passed the "not settled" check and is mid-append.
        var reporter = Task.Run(() => record.TryReport(() =>
        {
            inReport.Set();
            release.Wait(Bound);
            lock (order) order.Add("output");
        }));
        Assert.True(inReport.Wait(Bound));

        var settler = Task.Run(() => record.TrySettle(() => { lock (order) order.Add("complete"); }));

        release.Set();
        Assert.True(await reporter.WaitAsync(Bound));
        Assert.True(await settler.WaitAsync(Bound));

        // The settlement is the LAST report, whichever thread got there first.
        Assert.Equal(["output", "complete"], order);
        Assert.False(record.TryReport(() => { lock (order) order.Add("late"); }));
        Assert.False(record.TrySettle(() => { lock (order) order.Add("second-complete"); }));
        Assert.Equal(["output", "complete"], order);
    }
}
