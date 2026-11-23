using System.Collections.Concurrent;
using BeagleTerm.Agents;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// The daemon's count of an agent's turns (B11, sidebar spec §3.7 with IMPL-NOTES 3, 4, 6, 7).
/// Pure logic, so it lives in a gate-run namespace — never under <c>.Acp.</c>/<c>.Copilot.</c>,
/// which the gate excludes.
/// </summary>
public class AgentTurnStateTests
{
    private sealed class Recorder
    {
        public readonly List<AgentTurnAnnouncement> Seen = [];
        public void Sink(AgentTurnAnnouncement a) { lock (Seen) Seen.Add(a); }
        public string[] Kinds { get { lock (Seen) return Seen.Select(a => a.Kind).ToArray(); } }
        public long[] Versions { get { lock (Seen) return Seen.Select(a => a.State.StateVersion).ToArray(); } }
    }

    [Fact]
    public void BeginAndEnd_CountOrdinals_AndBumpTheVersionOnEachChange()
    {
        var t = new AgentTurnState();
        Assert.Equal(AgentTurnSnapshot.Initial, t.Snapshot());

        Assert.Equal(1, t.Begin());
        var running = t.Snapshot();
        Assert.True(running.Running);
        Assert.Equal((1L, 1L, 0L), (running.StateVersion, running.TurnOrdinal, running.CompletedOrdinal));

        Assert.Equal(1, t.End(AgentTurnOutcomes.Done));
        var ended = t.Snapshot();
        Assert.False(ended.Running);
        Assert.Equal(2, ended.StateVersion);
        Assert.Equal(new AgentTurnLastOutcome(1, AgentTurnOutcomes.Done, false), ended.LastOutcome);
    }

    [Fact]
    public void BeginWhileOpen_AndEndWhileIdle_AreNoChange_NotRefusals()
    {
        var t = new AgentTurnState();
        Assert.Null(t.End(AgentTurnOutcomes.Done));
        t.Begin();
        var before = t.Snapshot();
        Assert.Null(t.Begin());
        Assert.Equal(before, t.Snapshot());
    }

    [Fact]
    public void AReportedFailure_EndsTheTurnFailed_AndTheFlagsClearOnEnd()
    {
        var t = new AgentTurnState();
        Assert.False(t.NoteFailure()); // no turn open
        t.Begin();
        Assert.True(t.NoteFailure());
        Assert.False(t.NoteFailure()); // already set: no second version
        Assert.True(t.Snapshot().ErrorReported);

        t.End(AgentTurnOutcomes.Done);
        var s = t.Snapshot();
        Assert.Equal(AgentTurnOutcomes.Failed, s.LastOutcome!.Outcome);
        Assert.False(s.ErrorReported);
        Assert.Equal(3, s.StateVersion); // begin, failure, end
    }

    [Fact]
    public void Uncertain_IsCarriedOntoTheDurableReturn()
    {
        var t = new AgentTurnState();
        t.Begin();
        Assert.True(t.MarkUncertain());
        Assert.False(t.MarkUncertain()); // false→true only
        t.End(AgentTurnOutcomes.Done);
        var s = t.Snapshot();
        Assert.False(s.Uncertain);
        Assert.True(s.LastOutcome!.Uncertain);

        var wire = s.ToWire();
        var last = Assert.IsType<Dictionary<string, object?>>(wire["lastOutcome"]);
        Assert.Equal(true, last["uncertain"]);
    }

    [Fact]
    public void TheWireShape_OmitsAnUnknownOutcome_AndCertainty()
    {
        var t = new AgentTurnState();
        t.Begin();
        t.End(null);
        var wire = t.Snapshot().ToWire(("processId", "p"));
        Assert.Equal("p", wire["processId"]);
        Assert.Equal(2L, wire["stateVersion"]);
        var last = Assert.IsType<Dictionary<string, object?>>(wire["lastOutcome"]);
        Assert.False(last.ContainsKey("outcome"));
        Assert.False(last.ContainsKey("uncertain"));
        Assert.False(AgentTurnSnapshot.Initial.ToWire().ContainsKey("lastOutcome"));
    }

    // ── /claude ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ACleanTurnStart_BeginsACertainTurn_AndAResultEndsIt_WithItsOutputSeq()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        Assert.False(t.PrepareTurnStart());
        t.CommitTurnStart(overlapped: false, r.Sink);
        t.OnResult(AgentTurnOutcomes.Done, outputSeq: 7, r.Sink);

        Assert.Equal(["began", "ended"], r.Kinds);
        Assert.False(r.Seen[0].State.Uncertain);
        Assert.Equal(7, r.Seen[1].OutputSeq);
        Assert.Equal(new AgentTurnLastOutcome(1, AgentTurnOutcomes.Done, false), t.Snapshot().LastOutcome);
    }

    [Fact]
    public void AResultWithNoTurnAndNoStart_IsIgnored()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.OnResult(AgentTurnOutcomes.Done, 1, r.Sink);
        Assert.Empty(r.Seen);
        Assert.Equal(AgentTurnSnapshot.Initial, t.Snapshot());
    }

    /// <summary>IMPL-NOTES 4: <c>queuedStart</c> is a count. Two prompts behind one open turn are two turns.</summary>
    [Fact]
    public void TwoPromptsBehindAnOpenTurn_AreCounted_AndEachResultBeginsTheNextUncertainOne()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.PrepareTurnStart();
        t.CommitTurnStart(false, r.Sink);            // A
        Assert.True(t.PrepareTurnStart());
        t.CommitTurnStart(true, r.Sink);             // B, queued
        Assert.True(t.PrepareTurnStart());
        t.CommitTurnStart(true, r.Sink);             // C, queued
        Assert.Equal(2, t.QueuedStartForTest);
        Assert.Equal(["began"], r.Kinds);            // nothing announced for a queued prompt

        t.OnResult(AgentTurnOutcomes.Done, 1, r.Sink);   // ends A, begins B
        Assert.Equal(1, t.QueuedStartForTest);
        t.OnResult(AgentTurnOutcomes.Done, 2, r.Sink);   // ends B, begins C
        Assert.Equal(0, t.QueuedStartForTest);
        t.OnResult(AgentTurnOutcomes.Done, 3, r.Sink);   // ends C

        Assert.Equal(["began", "ended", "began", "ended", "began", "ended"], r.Kinds);
        Assert.False(r.Seen[1].State.LastOutcome!.Uncertain);   // A
        Assert.True(r.Seen[2].State.Uncertain);                  // B began uncertain
        Assert.True(r.Seen[3].State.LastOutcome!.Uncertain);     // B
        Assert.True(r.Seen[5].State.LastOutcome!.Uncertain);     // C
        Assert.Equal(3, t.Snapshot().CompletedOrdinal);
        AssertStrictlyIncreasing(r.Versions);
    }

    /// <summary>
    /// IMPL-NOTES 6, the acceptance: A/B/C then D, with a reload (a fresh read of the daemon's
    /// state, which is all a reload has) between results. Once a prompt overlapped, no newer work
    /// in this process incarnation ever becomes an ordinary finished return.
    /// </summary>
    [Fact]
    public void UncertaintyLatches_ForTheIncarnation_AcrossReloadsBetweenResults()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        foreach (var overlapped in new[] { false, true, true })
        {
            var o = t.PrepareTurnStart();
            Assert.Equal(overlapped, o);
            t.CommitTurnStart(o, r.Sink);
        }
        Assert.True(t.LatchedForTest);

        var returns = new List<AgentTurnLastOutcome>();
        for (var seq = 1; seq <= 3; seq++)
        {
            t.OnResult(AgentTurnOutcomes.Done, seq, r.Sink);
            var reloaded = t.Snapshot();                 // "reload"
            returns.Add(reloaded.LastOutcome!);
        }
        Assert.False(t.Snapshot().Running);

        // D: no turn open, no overlap — and still uncertain, because the stream lost count.
        var od = t.PrepareTurnStart();
        Assert.False(od);
        t.CommitTurnStart(od, r.Sink);
        Assert.True(t.Snapshot().Uncertain);
        t.OnResult(AgentTurnOutcomes.Done, 4, r.Sink);
        returns.Add(t.Snapshot().LastOutcome!);

        Assert.Equal([false, true, true, true], returns.Select(x => x.Uncertain).ToArray());
        Assert.Equal([1L, 2L, 3L, 4L], returns.Select(x => x.Ordinal).ToArray());
    }

    [Fact]
    public void ALatchIsPerInstance_ANewIncarnationStartsCertain()
    {
        var first = new AgentTurnState();
        first.PrepareTurnStart(); first.CommitTurnStart(false, null);
        first.CommitTurnStart(first.PrepareTurnStart(), null);
        Assert.True(first.LatchedForTest);

        var restarted = new AgentTurnState();
        restarted.CommitTurnStart(restarted.PrepareTurnStart(), null);
        Assert.False(restarted.Snapshot().Uncertain);
    }

    /// <summary>A result that lands while the start's write is still in flight is applied right after the begin.</summary>
    [Fact]
    public void AnEarlyResult_IsAppliedAfterTheBegin_InTheSameHold()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.PrepareTurnStart();
        t.OnResult(AgentTurnOutcomes.Failed, 11, r.Sink);
        t.OnResult(AgentTurnOutcomes.Done, 12, r.Sink);  // the first one only
        Assert.Empty(r.Seen);

        t.CommitTurnStart(false, r.Sink);
        Assert.Equal(["began", "ended"], r.Kinds);
        Assert.Equal(11, r.Seen[1].OutputSeq);
        Assert.Equal(AgentTurnOutcomes.Failed, t.Snapshot().LastOutcome!.Outcome);
        Assert.Equal(r.Seen[0].State.StateVersion + 1, r.Seen[1].State.StateVersion);
    }

    [Fact]
    public void AnAbortedStart_ForgetsItsEarlyResult()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.PrepareTurnStart();
        t.OnResult(AgentTurnOutcomes.Done, 3, r.Sink);
        t.AbortTurnStart();
        Assert.Equal(AgentTurnSnapshot.Initial, t.Snapshot());

        t.PrepareTurnStart();
        t.CommitTurnStart(false, r.Sink);
        Assert.Equal(["began"], r.Kinds);  // the stale result did not end the new turn
        Assert.True(t.Snapshot().Running);
    }

    /// <summary>IMPL-NOTES 3: the write threw with an early result recorded — Begin(uncertain) then End, one hold.</summary>
    [Fact]
    public void AnUncertainDelivery_WithAnEarlyResult_BeginsUncertain_ThenEndsWithIt()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.PrepareTurnStart();
        t.OnResult(AgentTurnOutcomes.Done, 5, r.Sink);
        t.TurnStartDeliveryUncertain(processExited: false, r.Sink);

        Assert.Equal(["began", "ended"], r.Kinds);
        Assert.True(r.Seen[0].State.Uncertain);
        Assert.Equal(5, r.Seen[1].OutputSeq);
        Assert.True(t.Snapshot().LastOutcome!.Uncertain);

        // Cleared on that exit: the next clean start is not ended by it again.
        t.PrepareTurnStart();
        t.CommitTurnStart(false, r.Sink);
        Assert.True(t.Snapshot().Running);
    }

    [Fact]
    public void AnUncertainDelivery_MarksAnOpenTurn_OrBeginsAnUncertainOne_OrNothingOnceExited()
    {
        var open = new AgentTurnState();
        open.Begin();
        open.PrepareTurnStart();
        open.TurnStartDeliveryUncertain(false, null);
        Assert.True(open.Snapshot().Uncertain);
        Assert.Equal(1, open.Snapshot().TurnOrdinal);

        var idle = new AgentTurnState();
        idle.PrepareTurnStart();
        idle.TurnStartDeliveryUncertain(false, null);
        Assert.True(idle.Snapshot().Running);
        Assert.True(idle.Snapshot().Uncertain);

        var dead = new AgentTurnState();
        dead.PrepareTurnStart();
        dead.TurnStartDeliveryUncertain(processExited: true, null);
        Assert.Equal(AgentTurnSnapshot.Initial, dead.Snapshot());
    }

    [Fact]
    public void Exit_EndsTheOpenTurnExited_AndADeadProcessBeginsNothing()
    {
        var t = new AgentTurnState();
        var r = new Recorder();
        t.CommitTurnStart(t.PrepareTurnStart(), r.Sink);
        t.CommitTurnStart(t.PrepareTurnStart(), r.Sink); // queued behind
        t.OnExited(r.Sink);

        Assert.Equal(AgentTurnOutcomes.Exited, t.Snapshot().LastOutcome!.Outcome);
        Assert.Equal(0, t.QueuedStartForTest);
        var version = t.Snapshot().StateVersion;

        t.CommitTurnStart(t.PrepareTurnStart(), r.Sink);
        t.OnResult(AgentTurnOutcomes.Done, 9, r.Sink);
        Assert.Equal(version, t.Snapshot().StateVersion);
        Assert.Equal(["began", "ended"], r.Kinds);
    }

    // ── IMPL-NOTES 7: enqueue-only under the state lock ──────────────────────────────────────

    /// <summary>
    /// A controllable sink: it asserts the producer's lock is not held while it runs (on the
    /// calling thread, AND by proving another thread can take it meanwhile), for the first
    /// notification and for one queued behind a completed chain link, in version order.
    /// </summary>
    [Fact]
    public async Task NoSinkRunsUnderTheStateLock_FirstOrAfterACompletedLink_AndOrderIsByVersion()
    {
        var t = new AgentTurnState();
        var seen = new ConcurrentQueue<(long Version, bool HeldHere, bool OtherThreadCouldRead)>();
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        var calls = 0;

        void Sink(AgentTurnAnnouncement a)
        {
            var heldHere = t.IsHeldByCurrentThread;
            // Another thread reads the state while this sink runs: it can only if the lock is free.
            var read = Task.Run(() => t.Snapshot());
            var otherCouldRead = read.Wait(TimeSpan.FromSeconds(5));
            seen.Enqueue((a.State.StateVersion, heldHere, otherCouldRead));
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstEntered.Set();
                Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(10)));
            }
        }

        // First notification: its sink blocks, holding the drainer.
        var producer = Task.Run(() => t.Begin(sink: Sink));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(10)));

        // While that link is in flight, a second producer changes state. It must neither run its
        // sink (the drainer is claimed) nor wait for the first sink to finish.
        var second = Task.Run(() => t.End(AgentTurnOutcomes.Done, sink: Sink));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(seen);

        releaseFirst.Set();
        await producer.WaitAsync(TimeSpan.FromSeconds(10));

        // A third, after the chain has completed: delivered on the producer's own thread, outside the lock.
        t.Begin(sink: Sink);

        var all = seen.ToArray();
        Assert.Equal(3, all.Length);
        Assert.All(all, x => Assert.False(x.HeldHere));
        Assert.All(all, x => Assert.True(x.OtherThreadCouldRead));
        Assert.Equal([1L, 2L, 3L], all.Select(x => x.Version).ToArray());
    }

    /// <summary>A sink that starts the next turn (an idle handler) queues behind itself, never recurses under the lock.</summary>
    [Fact]
    public void AReentrantProducer_QueuesBehindTheDrainer_InVersionOrder()
    {
        var t = new AgentTurnState();
        var versions = new List<long>();
        void Sink(AgentTurnAnnouncement a)
        {
            Assert.False(t.IsHeldByCurrentThread);
            versions.Add(a.State.StateVersion);
            if (a.Kind == AgentTurnKinds.Ended && versions.Count < 4) t.Begin(sink: Sink);
            else if (a.Kind == AgentTurnKinds.Began) t.End(AgentTurnOutcomes.Done, sink: Sink);
        }

        t.Begin(sink: Sink);
        Assert.Equal([1L, 2L, 3L, 4L], versions.ToArray());
    }

    [Fact]
    public void AThrowingSink_DoesNotStopTheOnesBehindIt()
    {
        var t = new AgentTurnState();
        var delivered = new List<string>();
        t.Begin(sink: _ => throw new InvalidOperationException("socket gone"));
        t.End(AgentTurnOutcomes.Done, sink: a => delivered.Add(a.Kind));
        Assert.Equal(["ended"], delivered);
    }

    private static void AssertStrictlyIncreasing(long[] versions)
    {
        for (var i = 1; i < versions.Length; i++)
            Assert.True(versions[i] > versions[i - 1], $"version {versions[i]} after {versions[i - 1]}");
    }
}
