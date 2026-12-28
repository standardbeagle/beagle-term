using BeagleTerm.Utilities;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Operations;

/// <summary>
/// The operation record is what lets a client that was not attached when something finished still
/// learn how it ended. These pin the lifecycle: exit is recorded once, a wait settles on it, a cancel
/// is reported as a cancel, and the table is bounded.
/// </summary>
public class OperationStoreTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero));

    private OperationStore NewStore() => new(_time);

    [Fact]
    public void Begin_RecordsARunningOperation()
    {
        var store = NewStore();

        var op = store.Begin("process", "p1", "sm1", "make");

        Assert.Equal("op-p1", op.Id);
        Assert.Equal(OperationStore.States.Running, op.State);
        Assert.False(op.IsDone);
        Assert.Null(op.ExitCode);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, op.StartedAt);
    }

    [Fact]
    public void Begin_SameResourceTwice_ReturnsTheSameRecord()
    {
        var store = NewStore();
        Assert.Same(store.Begin("process", "p1", "sm1", "a"), store.Begin("process", "p1", "sm1", "b"));
    }

    [Fact]
    public void Complete_RecordsExitCodeTailAndTime()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", "make");

        _time.Advance(TimeSpan.FromSeconds(5));
        store.Complete("p1", 3, "boom");

        Assert.Equal(OperationStore.States.Exited, op.State);
        Assert.Equal(3, op.ExitCode);
        Assert.Equal("boom", op.Tail);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, op.FinishedAt);
    }

    [Fact]
    public void Complete_OfAProgramThatNeverStarted_IsNoExitOfIts()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", "make");
        store.Complete("p1", -1, null, neverRan: true);
        Assert.Equal((RunOutcome.InfraFailed, ProgramNeverRan.Cause), (op.Outcome!.Outcome, op.Outcome.Cause));
    }

    [Fact]
    public void Complete_Twice_KeepsTheFirstOutcome()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);

        store.Complete("p1", 0, "first");
        store.Complete("p1", 9, "second");

        Assert.Equal(0, op.ExitCode);
        Assert.Equal("first", op.Tail);
    }

    [Fact]
    public void Complete_ForAnUnknownResource_IsIgnored()
    {
        var store = NewStore();
        store.Complete("never-begun", 1, null);
        Assert.Empty(store.List());
    }

    [Fact]
    public void Complete_AfterACancelRequest_IsReportedAsCancelled()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);

        store.RequestCancel(op.Id);
        store.Complete("p1", 137, null);

        Assert.Equal(OperationStore.States.Cancelled, op.State);
        Assert.Equal(137, op.ExitCode);
    }

    [Fact]
    public void RequestCancel_OnAFinishedOperation_DoesNotRewriteIt()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);
        store.Complete("p1", 0, null);

        store.RequestCancel(op.Id);

        Assert.Equal(OperationStore.States.Exited, op.State);
    }

    [Fact]
    public async Task WaitAsync_ReturnsAtOnce_ForAnOperationThatAlreadyEnded()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);
        store.Complete("p1", 0, null);

        Assert.True(await store.WaitAsync(op, TimeSpan.FromHours(1), CancellationToken.None).WaitAsync(Bound));
    }

    [Fact]
    public async Task WaitAsync_SettlesWhenTheOperationEnds_ForEveryWaiter()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);

        // Two independent waiters: the point of a pull record is that a second client resolves too.
        var first = store.WaitAsync(op, TimeSpan.FromHours(1), CancellationToken.None);
        var second = store.WaitAsync(op, TimeSpan.FromHours(1), CancellationToken.None);
        Assert.False(first.IsCompleted);

        store.Complete("p1", 7, null);

        Assert.True(await first.WaitAsync(Bound));
        Assert.True(await second.WaitAsync(Bound));
        Assert.Equal(7, op.ExitCode);
    }

    [Fact]
    public async Task WaitAsync_TimesOut_ReportingNotDone_WithoutThrowing()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);

        var wait = store.WaitAsync(op, TimeSpan.FromSeconds(30), CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(31));

        Assert.False(await wait.WaitAsync(Bound));
        Assert.False(op.IsDone);
    }

    [Fact]
    public async Task WaitAsync_HonoursCancellation()
    {
        var store = NewStore();
        var op = store.Begin("process", "p1", "sm1", null);
        using var cts = new CancellationTokenSource();

        var wait = store.WaitAsync(op, TimeSpan.FromHours(1), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Bound));
    }

    [Fact]
    public void Reap_DropsOnlyFinishedRecordsOlderThanTheCutoff()
    {
        var store = NewStore();
        store.Begin("process", "old", "sm1", null);
        store.Complete("old", 0, null);
        store.Begin("process", "running", "sm1", null);

        _time.Advance(TimeSpan.FromMinutes(20));
        store.Begin("process", "recent", "sm1", null);
        store.Complete("recent", 0, null);

        var reaped = store.Reap(_time.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(10));

        Assert.Equal(1, reaped);
        Assert.Null(store.Get("op-old"));
        Assert.NotNull(store.Get("op-running"));
        Assert.NotNull(store.Get("op-recent"));
    }

    [Fact]
    public void List_RunningOnly_ExcludesFinished_AndIsNewestFirst()
    {
        var store = NewStore();
        store.Begin("process", "a", "sm1", null);
        _time.Advance(TimeSpan.FromSeconds(1));
        store.Begin("process", "b", "sm1", null);
        store.Begin("process", "c", "sm1", null);
        store.Complete("c", 0, null);

        // b and c started at the same instant, so only a's place (last) is fixed.
        Assert.Equal("op-a", store.List().Last().Id);
        Assert.Equal(new[] { "op-a", "op-b" }, store.List(runningOnly: true).Select(o => o.Id).Order());
    }

    [Fact]
    public void Begin_AtTheCap_EvictsFinishedRecords_NeverRunningOnes()
    {
        var store = NewStore();
        var running = store.Begin("process", "running", "sm1", null);
        for (var i = 0; i < OperationStore.MaxRecords - 1; i++)
        {
            store.Begin("process", $"done-{i}", "sm1", null);
            store.Complete($"done-{i}", 0, null);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal(OperationStore.MaxRecords, store.List().Count);

        store.Begin("process", "one-more", "sm1", null);

        Assert.Equal(OperationStore.MaxRecords, store.List().Count);
        Assert.Same(running, store.Get("op-running"));
        Assert.Null(store.Get("op-done-0"));
    }

    /// <summary>
    /// The cap is a hard promise. Records stuck at Running (an exit nobody reported) are never
    /// reaped, and "never evict a running one" let the store grow past MaxRecords for the daemon's
    /// lifetime. With nothing finished to drop, the OLDEST running record goes.
    /// </summary>
    [Fact]
    public void Begin_AtTheCapWithEveryRecordRunning_StaysAtTheCap_EvictingTheOldest()
    {
        var store = NewStore();
        for (var i = 0; i < OperationStore.MaxRecords; i++)
        {
            store.Begin("process", $"stuck-{i}", "sm1", null);
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal(OperationStore.MaxRecords, store.RunningCount);

        var fresh = store.Begin("process", "fresh", "sm1", null);

        Assert.Equal(OperationStore.MaxRecords, store.Count);
        Assert.Null(store.Get("op-stuck-0"));
        Assert.NotNull(store.Get("op-stuck-1"));
        Assert.Same(fresh, store.Get("op-fresh"));
    }

    /// <summary>
    /// An evicted running record must SETTLE, not vanish: a waiter on it used to sit out its whole
    /// timeout (operation.wait allows an hour) and a subscriber was never told anything. It ends as
    /// Lost — the record is gone, not the process — and is announced once, like any other ending.
    /// </summary>
    [Fact]
    public async Task EvictingARunningRecord_SettlesItsWaiters_AndAnnouncesItAsLost()
    {
        var store = NewStore();
        var announced = new List<OperationStore.Operation>();
        store.Finished = announced.Add;
        var oldest = store.Begin("process", "stuck-0", "sm1", null);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        for (var i = 1; i < OperationStore.MaxRecords; i++) store.Begin("process", $"stuck-{i}", "sm1", null);

        var waiter = store.WaitAsync(oldest, TimeSpan.FromHours(1), CancellationToken.None);
        Assert.False(waiter.IsCompleted);

        store.Begin("process", "fresh", "sm1", null);

        Assert.True(await waiter.WaitAsync(Bound));
        Assert.Equal(OperationStore.States.Lost, oldest.State);
        Assert.True(oldest.IsDone);
        Assert.NotNull(oldest.FinishedAt);
        Assert.Same(oldest, Assert.Single(announced));

        // A late exit for the evicted resource is not a second ending.
        store.Complete("stuck-0", 0, null);
        Assert.Equal(OperationStore.States.Lost, oldest.State);
        Assert.Single(announced);
    }
}
