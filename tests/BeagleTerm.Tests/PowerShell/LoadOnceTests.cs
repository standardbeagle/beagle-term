using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>What <see cref="LoadOnce"/> promises its callers; the order of two of them is statewalk's (powershell-load-race).</summary>
public sealed class LoadOnceTests
{
    [Fact]
    public void ItRunsOnce_HoweverOftenItIsAsked()
    {
        var runs = 0;
        var load = new LoadOnce(() => runs++, "load");
        load.Ensure();
        load.Ensure();
        Assert.True(load.Done);
        Assert.Equal(1, runs);
    }

    /// <summary>The daemon's prewarm is the usual first caller, at the lowest priority, with sessions waiting for it.</summary>
    [Fact]
    public async Task ItHasAThreadOfItsOwn_WhateverItsFirstCallers()
    {
        Thread? ranOn = null;
        var priority = ThreadPriority.Lowest;
        var pooled = true;
        // Read on the thread itself: an ended thread no longer answers.
        var load = new LoadOnce(() => { ranOn = Thread.CurrentThread; priority = ranOn.Priority; pooled = ranOn.IsThreadPoolThread; }, "load");
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() => { load.Ensure(); ended.SetResult(); }) { IsBackground = true, Priority = ThreadPriority.Lowest };
        caller.Start();
        await ended.Task.WaitAsync(TestTimeouts.Hang);
        Assert.NotSame(caller, ranOn);
        Assert.False(pooled);
        Assert.Equal(ThreadPriority.Normal, priority);
    }

    [Fact]
    public void ManyAtOnce_StillRunItOnce()
    {
        var runs = 0;
        var load = new LoadOnce(() => Interlocked.Increment(ref runs), "load");
        var came = Together(4, load.Ensure);
        Assert.All(came, Assert.Null);
        Assert.Equal(1, runs);
    }

    /// <summary>Whether a caller waited for the attempt or came after it, it hears of the failure.</summary>
    [Fact]
    public void AFailure_ReachesEverybody_AndTheNextCallerTriesAgain()
    {
        var broken = true;
        var load = new LoadOnce(() =>
        {
            if (Volatile.Read(ref broken)) throw new InvalidOperationException("no");
        }, "load");
        Assert.All(Together(4, load.Ensure), e => Assert.IsType<InvalidOperationException>(e));
        Assert.False(load.Done);
        Volatile.Write(ref broken, false);
        load.Ensure();
        Assert.True(load.Done);
    }

    private static Exception?[] Together(int count, Action call)
    {
        var threw = new Exception?[count];
        var callers = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            try { call(); }
            catch (Exception ex) { threw[i] = ex; }
        }) { IsBackground = true }).ToArray();
        foreach (var caller in callers) caller.Start();
        Assert.All(callers, c => Assert.True(c.Join(TestTimeouts.Hang)));
        return threw;
    }

    [Fact]
    public void AFailure_IsNeverTakenForDone()
    {
        var load = new LoadOnce(() => throw new InvalidOperationException("no"), "load");
        Assert.Throws<InvalidOperationException>(load.Ensure);
        Assert.False(load.Done);
        Assert.Throws<InvalidOperationException>(load.Ensure);
    }
}
