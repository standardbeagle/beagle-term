using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

// Namespace matches the folder's existing convention (ManagedProcessReattachTests et al):
// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace for
// every other file in the assembly.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's read loop used to await each dispatch, so one slow handler blocked every later
/// request on the same connection — an agent turn waiting on a rate-limited API held up the
/// <c>sm.connect</c> for a new tab until the client's deadline killed it. These pin the two
/// halves of the fix that have to hold together: independent streams really do run
/// concurrently, and the streams that must stay ordered still do.
/// </summary>
public class ClientDispatchSchedulerTests
{
    private static ClientDispatchScheduler NewScheduler() => new(_ => { });

    [Fact]
    public async Task RequestMemoryBudgetAnswersBusyWithoutStartingWork()
    {
        var scheduler = new ClientDispatchScheduler(_ => { }, new DispatchCapacity(maxRetainedChars: 100));
        var ran = false;
        var busy = 0;
        var cleaned = 0;
        var admitted = await scheduler.RunAsync(null,
            () => { ran = true; return Task.CompletedTask; }, CancellationToken.None,
            () => { cleaned++; return ValueTask.CompletedTask; }, retainedChars: 101,
            onBusy: () => { busy++; return Task.CompletedTask; });

        Assert.False(admitted);
        Assert.False(ran);
        Assert.Equal(1, busy);
        Assert.Equal(1, cleaned);

        // The refusal cost nothing: the next request fits and runs.
        Assert.True(await scheduler.RunAsync(null, () => Task.CompletedTask, CancellationToken.None,
            retainedChars: 100));
        await scheduler.DrainAsync(TestTimeouts.Hang);
        Assert.Equal(0, scheduler.PendingCount);
    }

    [Fact]
    public async Task ExecutionSlotsCapConcurrencyButAdmissionNeverBlocksTheReader()
    {
        var scheduler = NewScheduler();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var peak = 0;
        var extraRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (var i = 0; i < ClientDispatchScheduler.MaxOutstanding; i++)
            {
                Assert.True(await scheduler.RunAsync(null, async () =>
                {
                    var now = Interlocked.Increment(ref running);
                    InterlockedMax(ref peak, now);
                    if (now == ClientDispatchScheduler.MaxOutstanding) allRunning.TrySetResult();
                    await release.Task;
                    Interlocked.Decrement(ref running);
                }, CancellationToken.None));
            }
            // Every slot is held before the extra request exists, so it cannot win a slot race.
            await allRunning.Task.WaitAsync(TestTimeouts.Hang);

            // Admission returns at once even with every slot taken: the read loop is never parked.
            var admission = scheduler.RunAsync(null,
                () => { extraRan.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None);
            Assert.True(admission.IsCompleted);
            Assert.True(await admission);

            await Task.Delay(100);
            Assert.False(extraRan.Task.IsCompleted, "the 33rd request must wait for a slot");

            release.SetResult();
            await extraRan.Task.WaitAsync(TestTimeouts.Hang);
            await scheduler.DrainAsync(TestTimeouts.Hang);
            Assert.True(peak <= ClientDispatchScheduler.MaxOutstanding, $"peak {peak}");
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ByteStreamInputBypassesTheExecutionSlotWait_AndIsNeverAnsweredBusy()
    {
        // Every execution slot held by a slow request (the file.serve/sm.stop/acp.create case
        // from the review): typing must still be delivered, in order, and never answered busy —
        // a notification has no reply channel for "busy", so it used to vanish silently.
        var scheduler = new ClientDispatchScheduler(_ => { },
            slotTimeout: TimeSpan.FromMilliseconds(150));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        try
        {
            for (var i = 0; i < ClientDispatchScheduler.MaxOutstanding; i++)
            {
                Assert.True(await scheduler.RunAsync(null, async () =>
                {
                    if (Interlocked.Increment(ref running) == ClientDispatchScheduler.MaxOutstanding)
                        allRunning.TrySetResult();
                    await release.Task;
                }, CancellationToken.None));
            }
            await allRunning.Task.WaitAsync(TestTimeouts.Hang);

            var delivered = new List<int>();
            var allDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = 0;
            for (var i = 0; i < 4; i++)
            {
                var n = i;
                Assert.True(await scheduler.RunAsync("session:pty-1",
                    () =>
                    {
                        lock (delivered) delivered.Add(n);
                        if (delivered.Count == 4) allDelivered.TrySetResult();
                        return Task.CompletedTask;
                    },
                    CancellationToken.None,
                    onBusy: () => { Interlocked.Increment(ref busy); return Task.CompletedTask; },
                    bypassExecutionSlot: true));
            }

            // A non-bypass request would have hit the 150ms slot deadline and been answered busy.
            await allDelivered.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(0, busy);
            Assert.Equal(new[] { 0, 1, 2, 3 }, delivered);
        }
        finally
        {
            release.TrySetResult();
            await scheduler.DrainAsync(TestTimeouts.Hang);
        }
    }

    [Theory]
    [InlineData("session.input", true)]
    [InlineData("process.input", true)]
    [InlineData("session.resize", true)]
    [InlineData("process.resize", true)]
    [InlineData("acp.input", false)]
    [InlineData("sm.exec", false)]
    [InlineData("file.read", false)]
    public void IsByteStreamInput_ClassifiesInteractiveTraffic(string method, bool expected)
        => Assert.Equal(expected, DispatchOrdering.IsByteStreamInput(method));

    [Fact]
    public async Task FortyRequestsBehindAStuckStreamDoNotStarveUnorderedRequests()
    {
        // Slots used to be taken at admission, so requests merely QUEUED behind one stuck chain
        // held them: 32 keystrokes behind a wedged agent turn used up the client's allowance, the
        // next admission timed out, and its cancellation tore the connection down.
        var scheduler = NewScheduler();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(await scheduler.RunAsync("acp:stuck",
                () => { started.TrySetResult(); return stuck.Task; }, CancellationToken.None));
            await started.Task.WaitAsync(TestTimeouts.Hang);

            for (var i = 0; i < 40; i++)
                Assert.True(await scheduler.RunAsync("acp:stuck", () => Task.CompletedTask, CancellationToken.None));

            var unordered = Enumerable.Range(0, ClientDispatchScheduler.MaxOutstanding)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            foreach (var done in unordered)
            {
                Assert.True(await scheduler.RunAsync(null,
                    () => { done.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None));
            }

            await Task.WhenAll(unordered.Select(t => t.Task)).WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            stuck.TrySetResult();
            await scheduler.DrainAsync(TestTimeouts.Hang);
        }
        Assert.Equal(0, scheduler.PendingCount);
    }

    [Fact]
    public async Task AFullStreamQueueAnswersBusyAndLeavesOtherStreamsAdmissible()
    {
        var scheduler = NewScheduler();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (var i = 0; i < ClientDispatchScheduler.MaxPendingPerKey; i++)
                Assert.True(await scheduler.RunAsync("process:p", () => stuck.Task, CancellationToken.None));

            var busy = 0;
            var ran = false;
            Assert.False(await scheduler.RunAsync("process:p",
                () => { ran = true; return Task.CompletedTask; }, CancellationToken.None,
                onBusy: () => { busy++; return Task.CompletedTask; }));
            Assert.Equal(1, busy);

            var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(await scheduler.RunAsync("process:q",
                () => { other.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None));
            await other.Task.WaitAsync(TestTimeouts.Hang);
            Assert.False(ran);
        }
        finally
        {
            stuck.TrySetResult();
            await scheduler.DrainAsync(TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task ASlotWaitThatExpiresIsAnsweredBusy_NotDropped()
    {
        var capacity = new DispatchCapacity(maxExecuting: 1);
        var holder = new ClientDispatchScheduler(_ => { }, capacity);
        var waiter = new ClientDispatchScheduler(_ => { }, capacity, TimeSpan.FromMilliseconds(100));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await holder.RunAsync(null, () => { started.TrySetResult(); return release.Task; }, CancellationToken.None);
            await started.Task.WaitAsync(TestTimeouts.Hang);

            var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ran = false;
            Assert.True(await waiter.RunAsync(null, () => { ran = true; return Task.CompletedTask; },
                CancellationToken.None,
                () => { cleaned.TrySetResult(); return ValueTask.CompletedTask; },
                onBusy: () => { busy.TrySetResult(); return Task.CompletedTask; }));

            await busy.Task.WaitAsync(TestTimeouts.Hang);
            await cleaned.Task.WaitAsync(TestTimeouts.Hang);
            Assert.False(ran);
        }
        finally
        {
            release.TrySetResult();
            await holder.DrainAsync(TestTimeouts.Hang);
            await waiter.DrainAsync(TestTimeouts.Hang);
        }
        Assert.Equal(1, capacity.Slots.CurrentCount);
    }

    /// <summary>A program that waits keeps its slot for as long as it waits: enough of them must not leave a window without one.</summary>
    [Fact]
    public async Task WithEveryOtherSlotTaken_AWindowsRequestRuns()
    {
        var capacity = new DispatchCapacity(maxExecuting: 1);
        var programs = new ClientDispatchScheduler(_ => { }, capacity);
        var window = new ClientDispatchScheduler(_ => { }, capacity);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            foreach (var kind in new[] { PlaceKind.Wait, PlaceKind.Call })
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await programs.RunAsync(null, () => { started.TrySetResult(); return release.Task; }, CancellationToken.None,
                    serverSlots: capacity.SlotsFor(kind));
                await started.Task.WaitAsync(TestTimeouts.Hang);
            }

            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await window.RunAsync(null, () => { ran.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None,
                serverSlots: capacity.SlotsFor(PlaceKind.Window));
            await ran.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            release.TrySetResult();
            await programs.DrainAsync(TestTimeouts.Hang);
            await window.DrainAsync(TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task ServerCapacityIsPerInstance_NotShared()
    {
        // The global pool was static: every in-process test daemon drew from one set of slots.
        var a = new DispatchCapacity(maxExecuting: 1);
        var b = new DispatchCapacity(maxExecuting: 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onA = new ClientDispatchScheduler(_ => { }, a);
        var onB = new ClientDispatchScheduler(_ => { }, b);
        var bRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await onA.RunAsync(null, () => release.Task, CancellationToken.None);
            await onB.RunAsync(null, () => { bRan.TrySetResult(); return Task.CompletedTask; }, CancellationToken.None);
            await bRan.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            release.TrySetResult();
            await onA.DrainAsync(TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task DisconnectCancelsQueuedWorkBehindAStuckHandler_AndRunsItsCleanup()
    {
        var scheduler = NewScheduler();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ct = new CancellationTokenSource();
        const int queued = 40;
        var ran = 0;
        var cleanupCount = 0;
        try
        {
            await scheduler.RunAsync("stream", () => { started.SetResult(); return release.Task; }, ct.Token);
            await started.Task.WaitAsync(TestTimeouts.Hang);
            for (var i = 0; i < queued; i++)
                await scheduler.RunAsync("stream", () => { Interlocked.Increment(ref ran); return Task.CompletedTask; },
                    ct.Token, () =>
                    {
                        if (Interlocked.Increment(ref cleanupCount) == queued)
                            cleaned.SetResult();
                        return ValueTask.CompletedTask;
                    });
            await ct.CancelAsync();
            await cleaned.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(0, ran);
            Assert.False(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await scheduler.DrainAsync(TestTimeouts.Hang);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value
            && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    private static JsonRpcRequest Request(string method, string? paramsJson = null)
        => JsonRpcProtocol.TryParseRequest(paramsJson is null
            ? $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}"}"""
            : $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}""")!;

    [Fact]
    public async Task AStuckRequestDoesNotBlockAnUnrelatedOne()
    {
        // The reported failure, reduced: an agent turn that never returns must not stop a new
        // tab's connect from being served.
        var scheduler = NewScheduler();
        var stuck = new TaskCompletionSource();
        var unrelatedRan = new TaskCompletionSource();

        scheduler.Run("acp:session-a", () => stuck.Task);
        scheduler.Run(null, () => { unrelatedRan.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(unrelatedRan.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(finished == unrelatedRan.Task,
            "an unordered request must run while another stream is wedged");

        stuck.SetResult();
    }

    [Fact]
    public async Task RequestsOnOneStreamKeepTheirOrder()
    {
        // Keystrokes. Concurrency here would reorder what the user typed.
        var scheduler = NewScheduler();
        var order = new ConcurrentQueue<int>();
        var done = new TaskCompletionSource();

        for (var i = 0; i < 25; i++)
        {
            var n = i;
            scheduler.Run("process:pty-1", async () =>
            {
                // Yield so a scheduler that merely started tasks in order would still be caught:
                // the ordering has to survive an await, not just the dispatch call.
                await Task.Yield();
                order.Enqueue(n);
                if (n == 24) done.TrySetResult();
            });
        }

        await done.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(Enumerable.Range(0, 25), order);
    }

    [Fact]
    public async Task DifferentStreamsDoNotWaitForEachOther()
    {
        var scheduler = NewScheduler();
        var blockA = new TaskCompletionSource();
        var bRan = new TaskCompletionSource();

        scheduler.Run("process:pty-a", () => blockA.Task);
        scheduler.Run("process:pty-b", () => { bRan.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(bRan.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(finished == bRan.Task, "one PTY's backlog must not stall another PTY");

        blockA.SetResult();
    }

    [Fact]
    public async Task AFaultedRequestDoesNotStrandTheRestOfItsStream()
    {
        // A handler that throws must not leave the chain permanently broken — the next
        // keystroke on that PTY still has to be delivered.
        var scheduler = NewScheduler();
        var afterFault = new TaskCompletionSource();

        scheduler.Run("process:pty-1", () => throw new InvalidOperationException("boom"));
        scheduler.Run("process:pty-1", () => { afterFault.TrySetResult(); return Task.CompletedTask; });

        var finished = await Task.WhenAny(afterFault.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(finished == afterFault.Task, "a faulted request must not block its successors");
    }

    [Fact]
    public async Task DrainWaitsForInFlightWorkBeforeCleanup()
    {
        // Disconnect cleanup tears down session state; it must not do so underneath a handler
        // that is still writing to it.
        var scheduler = NewScheduler();
        var finished = false;

        scheduler.Run("process:pty-1", async () =>
        {
            await Task.Delay(150);
            finished = true;
        });

        await scheduler.DrainAsync(TestTimeouts.Hang);
        Assert.True(finished, "drain must not return while a request is still running");
    }

    [Fact]
    public async Task DrainIsBoundedSoAWedgedHandlerCannotBlockCleanupForever()
    {
        var scheduler = NewScheduler();
        var wedged = new TaskCompletionSource();
        scheduler.Run("acp:session-a", () => wedged.Task);

        // The verdict: the drain returns at all while the handler is still wedged (an unbounded drain
        // never would, and the hang bound fails it). How promptly is a budget, reported not failed.
        var started = DateTime.UtcNow;
        await scheduler.DrainAsync(TimeSpan.FromMilliseconds(300)).WaitAsync(TestTimeouts.Hang);
        PerfBudget.Check("drain giving up on a wedged handler", DateTime.UtcNow - started, TimeSpan.FromSeconds(3));

        Assert.False(wedged.Task.IsCompleted);
        wedged.SetResult();
    }

    // --- ordering keys -------------------------------------------------------------------

    /// <summary>What a phone types can be held for a terminal that is still to be taken over: nothing may wait behind it.</summary>
    [Fact]
    public void WhatAPhoneTypes_HasNoChain()
    {
        Assert.Null(DispatchOrdering.KeyFor(Request("msg.send", """{"to":"p1","text":"x","device":true}"""), true));
        Assert.NotNull(DispatchOrdering.KeyFor(Request("msg.send", """{"to":"p1","text":"x"}"""), true));
    }

    [Fact]
    public void SessionScopedMethodsOrderPerSession()
    {
        var a = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);
        var c = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s2"}"""), true);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void StopBySessionKeyJoinsTheLiveManagersChain()
    {
        // sm.stop may name its manager only by the persisted key. Keyed on the client's default
        // chain instead, it could overtake an sm.exec already queued on the manager it stops.
        string? IndexKeyOf(string id) => id == "sm-live" ? "key:saved-1" : null;
        var exec = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm-live"}"""), true, IndexKeyOf);
        var stop = DispatchOrdering.KeyFor(Request("sm.stop", """{"sessionKey":"saved-1"}"""), true, IndexKeyOf);
        var coldA = DispatchOrdering.KeyFor(Request("sm.stop", """{"sessionKey":"saved-2"}"""), true, IndexKeyOf);
        var coldB = DispatchOrdering.KeyFor(Request("sm.stop", """{"sessionKey":"saved-2"}"""), true, IndexKeyOf);
        var fallback = DispatchOrdering.KeyFor(Request("sm.exec", "{}"), true, IndexKeyOf);

        Assert.Equal(exec, stop);
        Assert.Equal(coldA, coldB);
        Assert.NotEqual(fallback, coldA);
    }

    [Fact]
    public void ConnectStopAndDisconnectForOneSessionKeyShareOneChain()
    {
        // The GUI's sm.connect names only a sessionKey. Its stop (desktop shutdown) names the
        // same key — or, once the connect has answered, the manager id. All of them, and the
        // manager's own traffic, must be one chain: a stop that overtook a connect still queued
        // for the key found nothing, deleted the key's transcript, answered found:false, and the
        // connect then built a runspace for a desktop whose layout was already gone.
        string? IndexKeyOf(string id) => id == "sm-live" ? "key:desk-1" : null;
        var connect = DispatchOrdering.KeyFor(Request("sm.connect",
            """{"connectionKind":"local","sessionKey":"desk-1"}"""), true, IndexKeyOf);
        var stopByKey = DispatchOrdering.KeyFor(Request("sm.stop", """{"sessionKey":"desk-1"}"""), true, IndexKeyOf);
        var stopById = DispatchOrdering.KeyFor(Request("sm.stop", """{"sessionManagerId":"sm-live"}"""), true, IndexKeyOf);
        var disconnect = DispatchOrdering.KeyFor(Request("sm.disconnect", """{"sessionManagerId":"sm-live"}"""), true, IndexKeyOf);
        var exec = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm-live"}"""), true, IndexKeyOf);

        Assert.NotNull(connect);
        Assert.Equal(connect, stopByKey);
        Assert.Equal(connect, stopById);
        Assert.Equal(connect, disconnect);
        Assert.Equal(connect, exec);

        // A keyless (URI-indexed) connect and the manager it publishes are one chain too.
        string? UriKeyOf(string id) => id == "sm-uri" ? "uri:local://localhost" : null;
        Assert.Equal(
            DispatchOrdering.KeyFor(Request("sm.connect", """{"connectionKind":"local"}"""), true, UriKeyOf),
            DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm-uri"}"""), true, UriKeyOf));
    }

    [Fact]
    public void ConnectsForDifferentSessionKeysDoNotQueueBehindEachOther()
    {
        // The GUI bridge is ONE client for every desktop. Keyed on the client's default chain,
        // every desktop's sm.connect waited for every other one: a restore of N desktops took the
        // sum of their cold connects, and a reattach that needs milliseconds sat behind a cold
        // build of seconds. (Host construction is serialized where it matters, by
        // PowerShellWarmup, not by the dispatcher.)
        var a = DispatchOrdering.KeyFor(Request("sm.connect",
            """{"connectionKind":"local","sessionKey":"desk-1"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("sm.connect",
            """{"connectionKind":"local","sessionKey":"desk-2"}"""), true);
        var unnamed = DispatchOrdering.KeyFor(Request("sm.exec", """{"command":"ls"}"""), true);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, unnamed);
    }

    [Fact]
    public void PsAndSmRequestsForOneManagerShareOneChain()
    {
        // ps.* and sm.* drive the same runspace and the same command queue; namespacing their
        // chains by method family let a ps.execute and an sm.exec for one manager reorder.
        foreach (var indexKey in new[] { "key:desk-1", null })
        {
            string? IndexKeyOf(string id) => id == "m1" ? indexKey : null;
            var smExec = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"m1"}"""), true, IndexKeyOf);
            Assert.NotNull(smExec);
            Assert.Equal(smExec, DispatchOrdering.KeyFor(Request("ps.execute", """{"sessionId":"m1"}"""), true, IndexKeyOf));
            Assert.Equal(smExec, DispatchOrdering.KeyFor(Request("ps.getCompletions", """{"sessionId":"m1"}"""), true, IndexKeyOf));
            Assert.Equal(smExec, DispatchOrdering.KeyFor(Request("sm.getCompletions", """{"sessionManagerId":"m1"}"""), true, IndexKeyOf));
            Assert.Equal(smExec, DispatchOrdering.KeyFor(Request("sm.jobs.list", """{"sessionManagerId":"m1"}"""), true, IndexKeyOf));
            Assert.Equal(smExec, DispatchOrdering.KeyFor(Request("sm.jobs.seen", """{"sessionManagerId":"m1"}"""), true, IndexKeyOf));
        }
        // The unnamed default session is one stream across both families as well.
        Assert.Equal(DispatchOrdering.KeyFor(Request("sm.exec", "{}"), true),
            DispatchOrdering.KeyFor(Request("ps.execute", "{}"), true));
    }

    [Fact]
    public void MarkClearedRidesItsSessionsChain()
    {
        // It appends to the timeline execs append to and history reads snapshot, so it must be
        // ordered against both — and must not hold up another session.
        var clear = DispatchOrdering.KeyFor(Request("sm.markCleared", """{"sessionId":"sm-1"}"""), true);
        var exec = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm-1"}"""), true);
        var read = DispatchOrdering.KeyFor(Request("sm.getHistory", """{"sessionId":"sm-1"}"""), true);
        var other = DispatchOrdering.KeyFor(Request("sm.markCleared", """{"sessionId":"sm-2"}"""), true);

        Assert.NotNull(clear);
        Assert.Equal(exec, clear);
        Assert.Equal(read, clear);
        Assert.NotEqual(other, clear);
    }

    [Fact]
    public void NetWatchAndUnwatchShareOneChain_ListenersStayUnordered()
    {
        // watch then unwatch must apply in that order or the poller unwatch missed leaks.
        var watch = DispatchOrdering.KeyFor(Request("net.watch", "{}"), true);
        var unwatch = DispatchOrdering.KeyFor(Request("net.unwatch", "{}"), true);
        var listeners = DispatchOrdering.KeyFor(Request("net.listeners", "{}"), true);

        Assert.NotNull(watch);
        Assert.Equal(watch, unwatch);
        Assert.Null(listeners);
    }

    [Fact]
    public void ANewTabsConnectIsNotOnAnAgentsChain()
    {
        // The property the original hang was about: a new tab must not queue behind a stuck
        // agent turn. That comes from being a different FAMILY, not from being unordered —
        // sm.connect is still keyed: by the reattach key it builds or reattaches.
        var connect = DispatchOrdering.KeyFor(Request("sm.connect", """{"connectionKind":"wsl"}"""), true);
        var agent = DispatchOrdering.KeyFor(Request("acp.input", """{"sessionId":"s1"}"""), true);

        Assert.NotEqual(connect, agent);
    }

    [Fact]
    public void OnlyStreamlessFamiliesAreUnordered()
    {
        // These own no session state, so ordering them buys nothing and costs latency.
        Assert.Null(DispatchOrdering.KeyFor(Request("health"), true));
        Assert.Null(DispatchOrdering.KeyFor(Request("file.read", """{"path":"/x"}"""), true));
        Assert.Null(DispatchOrdering.KeyFor(Request("git.status", """{"cwd":"/x"}"""), true));
    }

    [Fact]
    public void WatchAndUnwatchShareOneChainPerSessionAndPath()
    {
        // The pair mutates the handler's per-client watch table: an unwatch that overtakes its
        // watch leaves the watcher registered until the client disconnects, eating the
        // 64-per-client cap. Reads of the same tree stay unordered.
        var watch = DispatchOrdering.KeyFor(Request("filetree.watch", """{"sessionId":"s1","path":"/a"}"""), true);
        var unwatch = DispatchOrdering.KeyFor(Request("filetree.unwatch", """{"sessionId":"s1","path":"/a"}"""), true);
        var otherPath = DispatchOrdering.KeyFor(Request("filetree.watch", """{"sessionId":"s1","path":"/b"}"""), true);
        var list = DispatchOrdering.KeyFor(Request("filetree.list", """{"sessionId":"s1","path":"/a"}"""), true);

        Assert.Equal(watch, unwatch);
        Assert.NotEqual(watch, otherPath);
        Assert.Null(list);
    }

    [Fact]
    public void MutatingGitOpsSerializePerWorktree_ReadsStayUnordered()
    {
        // stage-then-commit issued together must not race: a commit running before its stage
        // commits the wrong tree, and concurrent writers fight over index.lock.
        var stage = DispatchOrdering.KeyFor(Request("git.stage", """{"cwd":"/repo"}"""), true);
        var commit = DispatchOrdering.KeyFor(Request("git.commit", """{"cwd":"/repo"}"""), true);
        var merge = DispatchOrdering.KeyFor(Request("git.merge", """{"cwd":"/repo"}"""), true);
        var otherRepo = DispatchOrdering.KeyFor(Request("git.stage", """{"cwd":"/other"}"""), true);
        var read = DispatchOrdering.KeyFor(Request("git.statusRefresh", """{"cwd":"/repo"}"""), true);

        Assert.Equal(stage, commit);
        Assert.Equal(stage, merge);
        Assert.NotEqual(stage, otherRepo);
        Assert.Null(read);
    }

    [Fact]
    public void FileWritesSerializePerResolvedPath_ReadsStayUnordered()
    {
        // Two saves to one file must land in the order they were sent; unordered, the older
        // content could be written last. The relative and absolute spellings of one file are one
        // chain, because the key is the path file.write itself resolves.
        var root = Path.GetFullPath(AppContext.BaseDirectory); // only a name: nothing is written there
        var file = Path.Combine(root, "notes.txt");
        var abs = DispatchOrdering.KeyFor(Request("file.write",
            JsonSerializer.Serialize(new { path = file, content = "a" })), true);
        var rel = DispatchOrdering.KeyFor(Request("file.write",
            JsonSerializer.Serialize(new { path = "notes.txt", cwd = root, content = "b" })), true);
        var other = DispatchOrdering.KeyFor(Request("file.write",
            JsonSerializer.Serialize(new { path = Path.Combine(root, "other.txt"), content = "c" })), true);
        var read = DispatchOrdering.KeyFor(Request("file.read",
            JsonSerializer.Serialize(new { path = file })), true);

        Assert.NotNull(abs);
        Assert.Equal(abs, rel);
        Assert.NotEqual(abs, other);
        Assert.Null(read);
    }

    [Fact]
    public void SpawnsIntoDifferentManagersDoNotQueueBehindEachOther()
    {
        // process.spawn names no process, so it used to share ONE default chain for the whole
        // client — and the GUI bridge is one client for every desktop. A spawn stuck behind a
        // slow stop stalled every desktop's new tile.
        var spawnA1 = DispatchOrdering.KeyFor(Request("process.spawn", """{"sessionManagerId":"a","command":"x"}"""), true);
        var spawnA2 = DispatchOrdering.KeyFor(Request("process.spawn", """{"sessionManagerId":"a","command":"y"}"""), true);
        var spawnB = DispatchOrdering.KeyFor(Request("process.spawn", """{"sessionManagerId":"b","command":"x"}"""), true);
        var input = DispatchOrdering.KeyFor(Request("process.input", "{}"), true);

        Assert.Equal(spawnA1, spawnA2);
        Assert.NotEqual(spawnA1, spawnB);
        Assert.NotEqual(spawnA1, input);
        // A one-shot run owns no stream: it must not sit behind a spawn either.
        Assert.Null(DispatchOrdering.KeyFor(Request("process.run", """{"command":"git"}"""), true));
    }

    [Fact]
    public void AMissingSessionIdMeansTheDefaultSession_NotNoSession()
    {
        // The regression this pins: ps.resolveCommand with no sessionId resolves to the client's
        // default session and USES ITS RUNSPACE. Treating the absent id as "unordered" let two
        // such calls run concurrently on one runspace, and PowerShell — which is not reentrant —
        // failed them as "ps.resolveCommand failed: Internal error".
        var a = DispatchOrdering.KeyFor(Request("ps.resolveCommand", """{"command":"git status"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("ps.resolveCommand", """{"command":"ls"}"""), true);

        Assert.NotNull(a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheDefaultSessionIsNotSharedWithAnExplicitlyNamedOne()
    {
        // Different sessions still proceed independently; only the unnamed ones collapse
        // together, because they are all the same default session.
        var byDefault = DispatchOrdering.KeyFor(Request("ps.getEnvironment"), true);
        var named = DispatchOrdering.KeyFor(Request("ps.getEnvironment", """{"sessionId":"s9"}"""), true);

        Assert.NotEqual(byDefault, named);
    }

    [Fact]
    public void ExecsOnOneSessionManagerStayOrdered()
    {
        // Two commands submitted in order must run in that order.
        var a = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm1","command":"a"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"sm1","command":"b"}"""), true);
        Assert.NotNull(a);
        Assert.Equal(a, b);
    }

    [Fact]
    public void StopByChildIdSharesTheProcessStream()
    {
        var stop = DispatchOrdering.KeyFor(Request("sm.stop", """{"processId":"child"}"""), true);
        var input = DispatchOrdering.KeyFor(Request("process.input", """{"processId":"child"}"""), true);
        Assert.Equal(input, stop);
    }

    [Fact]
    public void TheSameIdInDifferentIdSpacesDoesNotShareAChain()
    {
        // process.* and session.* are separate id-spaces; an id colliding across them must not
        // serialize two unrelated streams against each other.
        var process = DispatchOrdering.KeyFor(Request("process.input", """{"processId":"x"}"""), true);
        var session = DispatchOrdering.KeyFor(Request("session.input", """{"sessionId":"x"}"""), true);

        Assert.NotEqual(process, session);
    }

    [Fact]
    public void QueriesOnOneDatabaseConnectionStayOrdered()
    {
        // A SqliteConnection is not thread-safe. Two db.query calls on the same connectionId
        // used to run concurrently (db.* was unordered), and a timeout on one of them
        // sqlite3_interrupt-ed the other mid-statement.
        var a = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1","sql":"select 1"}"""), true);
        var b = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1","sql":"select 2"}"""), true);
        var other = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c2","sql":"select 1"}"""), true);

        Assert.NotNull(a);
        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
    }

    [Fact]
    public void CloseQueuesBehindTheQueriesOfItsOwnConnection()
    {
        // db.close disposes the SqliteConnection; running it beside a query on the same id would
        // pull the handle out from under a statement mid-step.
        var query = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1","sql":"select 1"}"""), true);
        var close = DispatchOrdering.KeyFor(Request("db.close", """{"connectionId":"c1"}"""), true);
        var otherClose = DispatchOrdering.KeyFor(Request("db.close", """{"connectionId":"c2"}"""), true);

        Assert.NotNull(close);
        Assert.Equal(query, close);
        Assert.NotEqual(close, otherClose);
    }

    [Fact]
    public void ADatabaseRequestWithoutAConnectionIdIsStillOrdered()
    {
        // db.connect names no connection yet; it falls onto the client's default db chain
        // instead of being unordered — the same "absent id is not no stream" rule as ps.*.
        var connect = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/x.db"}"""), true);
        var another = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/y.db"}"""), true);
        var named = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"c1"}"""), true);

        Assert.NotNull(connect);
        Assert.Equal(connect, another);
        Assert.NotEqual(connect, named);
    }

    [Fact]
    public void ADatabaseConnectIgnoresAStrayConnectionIdAndStaysOnTheDefaultChain()
    {
        // A connectionId on db.connect used to give each connect its own chain, so N connects
        // ran in parallel against DbRpcHandler's per-client cap check.
        var plain = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/x.db"}"""), true);
        var strayA = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/x.db","connectionId":"a"}"""), true);
        var strayB = DispatchOrdering.KeyFor(Request("db.connect", """{"path":"/x.db","connectionId":"b"}"""), true);

        Assert.Equal(plain, strayA);
        Assert.Equal(plain, strayB);
    }

    [Fact]
    public void ADatabaseConnectionDoesNotShareAChainWithASessionOfTheSameId()
    {
        // Different id-spaces: a db connection id colliding with a session id must not
        // serialize a query against a PowerShell exec.
        var db = DispatchOrdering.KeyFor(Request("db.query", """{"connectionId":"x"}"""), true);
        var sm = DispatchOrdering.KeyFor(Request("sm.exec", """{"sessionId":"x"}"""), true);

        Assert.NotEqual(db, sm);
    }

    [Fact]
    public void EverythingIsOrderedUntilTheClientIsAuthenticated()
    {
        // Auth is a state every later request reads; racing it would let a method be refused by
        // a check that was about to pass.
        var auth = DispatchOrdering.KeyFor(Request("auth"), false);
        var other = DispatchOrdering.KeyFor(Request("file.read", """{"path":"/x"}"""), false);

        Assert.NotNull(auth);
        Assert.Equal(auth, other);
    }
}
