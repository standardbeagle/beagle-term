using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The tmux contract for agent chats (ACP / Claude / Copilot), at the level where it is decided.
///
/// <para>
/// Every one of these three surfaces used to KILL the sessions a disconnecting client owned,
/// because ownership and lifetime were the same field: <c>_sessionOwners.TryRemove</c> was
/// immediately followed by closing the agent. A GUI reload or a VPN blip therefore destroyed a
/// running agent — the most expensive thing in the app to lose — while the PTY sessions and PTY
/// processes beside it survived by design.
/// </para>
/// <para>
/// Acceptance coverage: a disconnect DETACHES, the transcript accumulates while nobody is
/// attached, a reattach is replayed that transcript in order, and neither the buffer nor the
/// journal grows without bound.
/// </para>
/// </summary>
public class AgentSessionJournalTests
{
    private static ServerClient MemoryClient() =>
        new(new StreamReader(new MemoryStream()),
            new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });

    private static AgentSessionJournal JournalWithSession(
        string sessionId, string ownerId, out AgentSessionEntry entry)
    {
        var journal = new AgentSessionJournal("acp");
        entry = journal.Register(sessionId, ownerId, "opencode", "/home/u/proj");
        return journal;
    }

    [Fact]
    public void DisconnectingClient_DetachesItsSessions_WithoutForgettingThem()
    {
        var journal = JournalWithSession("s1", "client-a", out _);

        journal.DetachClient("client-a");

        // Alive and listed — just unowned. This is the whole fix: the session outlives its client.
        var listed = Assert.Single(journal.List());
        Assert.Equal("s1", listed.SessionId);
        Assert.False(listed.Attached);
        Assert.Null(journal.OwnerOf("s1"));
    }

    [Fact]
    public void DetachClient_LeavesSessionsOwnedByOtherClientsAlone()
    {
        var journal = new AgentSessionJournal("acp");
        journal.Register("mine", "client-a", null, null);
        journal.Register("theirs", "client-b", null, null);

        journal.DetachClient("client-a");

        Assert.Null(journal.OwnerOf("mine"));
        Assert.Equal("client-b", journal.OwnerOf("theirs"));
    }

    [Fact]
    public void DetachIf_DoesNotStripAClientThatHasAlreadyReattached()
    {
        // The race a plain owner-equals-then-clear loses: B attaches between A's disconnect being
        // noticed and its cleanup running, and the cleanup then unowns B's live session.
        var journal = JournalWithSession("s1", "client-a", out var entry);
        entry.Attach("client-b");

        journal.DetachClient("client-a");

        Assert.Equal("client-b", journal.OwnerOf("s1"));
    }

    [Fact]
    public void NotificationsRaisedWhileDetached_AreBufferedRatherThanDropped()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");

        // No owner to send to: the return value says "do not send", and the content is kept.
        Assert.Null(journal.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\"}"));

        var listed = Assert.Single(journal.List());
        Assert.Equal(1, listed.BufferedNotifications);
    }

    [Fact]
    public void NotificationsRaisedWhileAttached_AreAddressedToTheOwner()
    {
        var journal = JournalWithSession("s1", "client-a", out _);

        Assert.Equal("client-a", journal.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\"}"));
    }

    [Fact]
    public void RecordingAgainstAnUnknownSession_IsIgnored()
    {
        var journal = new AgentSessionJournal("acp");

        Assert.Null(journal.RecordAndResolveOwner("never-existed", "{}"));
        Assert.Empty(journal.List());
    }

    [Fact]
    public async Task Reattaching_ReplaysWhatArrivedWhileDetached_InOrder()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "first");
        journal.RecordAndResolveOwner("s1", "second");
        journal.RecordAndResolveOwner("s1", "third");

        var entry = journal.Attach("s1", "client-b");
        Assert.NotNull(entry);

        var replayed = await DrainReplayAsync(entry!, "client-b");

        Assert.Equal(["first", "second", "third"], replayed);
        Assert.Equal("client-b", journal.OwnerOf("s1"));
    }

    [Fact]
    public async Task DuringAReplay_LiveNotificationsAreHeldSoTheyCannotOvertakeTheBacklog()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "old");

        var entry = journal.Attach("s1", "client-b")!;

        // Raised mid-replay: it must be queued behind "old", not sent past it.
        Assert.Null(journal.RecordAndResolveOwner("s1", "new"));

        var replayed = await DrainReplayAsync(entry, "client-b");
        Assert.Equal(["old", "new"], replayed);

        // Replay window closed: live sends resume.
        Assert.Equal("client-b", journal.RecordAndResolveOwner("s1", "later"));
    }

    [Fact]
    public void AttachingAnUnknownSession_ReportsNotFoundRatherThanInventingOne()
    {
        var journal = new AgentSessionJournal("acp");

        Assert.Null(journal.Attach("never-existed", "client-a"));
    }

    [Fact]
    public void TheTranscriptIsBounded_SoADetachedAgentCannotGrowWithoutLimit()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");

        // A chunk sized so a handful of them blow the byte budget on their own.
        var chunk = new string('x', (int)(AgentTranscriptLimits.MaxBytes / sizeof(char) / 4));
        for (var i = 0; i < 40; i++)
            journal.RecordAndResolveOwner("s1", chunk);

        var listed = Assert.Single(journal.List());
        Assert.True(listed.BufferedNotifications < 40,
            "the ring must evict, or an overnight agent OOMs the daemon");
        Assert.True(listed.DroppedNotifications > 0, "eviction must be reported, not silent");
    }

    [Fact]
    public void AnExitedAgentIsRetained_SoAClientThatWasAwayStillLearnsOfTheExit()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "{\"method\":\"acp.exited\"}");

        journal.MarkExited("s1");

        var listed = Assert.Single(journal.List());
        Assert.True(listed.Exited);
        Assert.Equal(1, listed.BufferedNotifications);
    }

    [Fact]
    public void ExitedSessionsArePrunedAfterTheirRetentionWindow()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.MarkExited("s1");

        // Nothing to prune while the window is open.
        Assert.Equal(0, journal.PruneExited(DateTime.UtcNow.AddMinutes(-10)));
        Assert.Single(journal.List());

        Assert.Equal(1, journal.PruneExited(DateTime.UtcNow.AddMinutes(10)));
        Assert.Empty(journal.List());
    }

    [Fact]
    public void ARunningButDetachedSessionIsNeverPruned()
    {
        // The distinction the whole feature rests on: reaping a detached-but-live agent is the
        // loss this retention exists to prevent, so only EXITED sessions age out.
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");

        Assert.Equal(0, journal.PruneExited(DateTime.UtcNow.AddYears(1)));
        Assert.Single(journal.List());
    }

    [Fact]
    public async Task ReplayStopsWhenTheAttachingClientsTransportIsDead()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "buffered");

        var client = MemoryClient();
        await client.DisposeAsync(); // faulted transport

        var entry = journal.Attach("s1", client.Id)!;
        await AgentSessionAttach.ReplayAsync(entry, client, CancellationToken.None);

        // The session survives a failed replay — it is still there for the next attempt.
        Assert.Single(journal.List());
    }

    [Fact]
    public void EveryAttachOpensItsOwnWindow_AndADrainOfAnOlderOneStops()
    {
        // Attaches are serialised per (client, session), so a window still open when the same
        // client attaches again was abandoned, not running. The new attach owns a new window; a
        // drain still holding the old id stops, so the transcript is never handed out twice at once.
        var journal = JournalWithSession("s1", "client-a", out var entry);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "one");

        var first = journal.TryAttach("s1", "client-b", null).ReplayWindow;
        var second = journal.TryAttach("s1", "client-b", null).ReplayWindow;
        Assert.NotEqual(first, second);

        long stale = 0, cursor = 0;
        Assert.Null(entry.TakeReplayBatch(first, ref stale));
        Assert.Equal(new[] { "one" }, entry.TakeReplayBatch(second, ref cursor));

        // Drained but not ended: live sends are still held, so a closing statement written now
        // cannot be overtaken — and whatever arrives meanwhile is still replayed in order.
        Assert.Null(journal.RecordAndResolveOwner("s1", "two"));
        Assert.False(entry.TryEndReplay(second, cursor));
        Assert.Equal(new[] { "two" }, entry.TakeReplayBatch(second, ref cursor));
        Assert.True(entry.TryEndReplay(second, cursor));
        Assert.Equal("client-b", journal.RecordAndResolveOwner("s1", "three"));
    }

    [Fact]
    public void ADifferentClientAttaching_SupersedesTheWindow()
    {
        var journal = JournalWithSession("s1", "client-a", out var entry);
        var b = journal.TryAttach("s1", "client-b", null, _ => false).ReplayWindow;

        var c = journal.TryAttach("s1", "client-c", null, _ => false).ReplayWindow;
        Assert.NotEqual(b, c);
        long cursor = 0;
        Assert.Null(entry.TakeReplayBatch(b, ref cursor));
        Assert.Equal("client-c", journal.OwnerOf("s1"));
    }

    [Fact]
    public void HasRunningSessions_IgnoresExitedOnes()
    {
        var journal = new AgentSessionJournal("acp");
        Assert.False(journal.HasRunningSessions());

        journal.Register("s1", "client-a", null, null);
        journal.DetachClient("client-a");
        Assert.True(journal.HasRunningSessions()); // detached, still running: keeps the daemon up

        journal.MarkExited("s1");
        Assert.False(journal.HasRunningSessions());
    }

    /// <summary>
    /// Attach used to hand a session to whoever asked. A second window restoring the same desktop
    /// took every chat from the first, which was never told. Now a live holder keeps it unless
    /// the caller names that holder — the contract PTY attach already had.
    /// </summary>
    [Fact]
    public void TryAttach_RefusesASessionALiveClientHolds_UnlessThatHolderIsNamed()
    {
        var journal = JournalWithSession("s1", "client-a", out var entry);
        static bool Live(string _) => true;

        var refused = journal.TryAttach("s1", "client-b", takeover: null, Live);
        Assert.Null(refused.Entry);
        Assert.Equal("client-a", refused.HeldBy);
        Assert.Equal("client-a", journal.OwnerOf("s1"));

        // Naming somebody else displaces nobody.
        Assert.Equal("client-a", journal.TryAttach("s1", "client-b", "client-z", Live).HeldBy);

        var taken = journal.TryAttach("s1", "client-b", "client-a", Live);
        Assert.Same(entry, taken.Entry);
        Assert.Equal("client-a", taken.Displaced);
        Assert.Equal("client-b", journal.OwnerOf("s1"));
    }

    [Fact]
    public void TryAttach_NeedsNoTakeover_ForItsOwnSession_ADetachedOne_OrADeadHolders()
    {
        var journal = JournalWithSession("s1", "client-a", out _);

        // The holder itself (a reload re-attaches through the same bridge client).
        var own = journal.TryAttach("s1", "client-a", null, _ => true);
        Assert.NotNull(own.Entry);
        Assert.Null(own.Displaced);

        // A holder whose connection is gone but whose cleanup has not run yet.
        var afterDeath = journal.TryAttach("s1", "client-b", null, id => id != "client-a");
        Assert.NotNull(afterDeath.Entry);
        Assert.Null(afterDeath.Displaced);

        // Nobody holds it.
        journal.DetachClient("client-b");
        Assert.NotNull(journal.TryAttach("s1", "client-c", null, _ => true).Entry);

        // Unknown is neither attached nor "held".
        var unknown = journal.TryAttach("never-existed", "client-c", null, _ => true);
        Assert.Null(unknown.Entry);
        Assert.Null(unknown.HeldBy);
    }

    /// <summary>
    /// Closing a chat used to queue the transcript delete and drop the entry in the same breath,
    /// so "closed" was answered for a file the writer then failed to remove — and the next daemon
    /// read it back as a recovered conversation. The entry now outlives a failed delete.
    /// </summary>
    [Fact]
    public async Task Forget_WhoseTranscriptDeleteFails_KeepsTheEntry_AndCanBeRetried()
    {
        var root = Path.Combine(Path.GetTempPath(), $"beagle-journal-forget-{Guid.NewGuid():N}");
        try
        {
            await using var store = new TranscriptStore(root);
            var journal = new AgentSessionJournal("acp", store);
            journal.Register("s1", "client-a", null, null);
            await store.FlushAsync().WaitAsync(TestTimeouts.Hang);

            // A non-empty directory where the transcript file was: File.Delete refuses it on
            // every platform, which an open handle does not (Unix unlinks an open file).
            var file = Assert.Single(Directory.GetFiles(Path.Combine(root, "acp")));
            File.Delete(file);
            Directory.CreateDirectory(file);
            File.WriteAllText(Path.Combine(file, "blocker"), "");

            await Assert.ThrowsAnyAsync<Exception>(
                () => journal.ForgetAsync("s1").WaitAsync(TestTimeouts.Hang));
            Assert.True(journal.TryGet("s1", out _));

            Directory.Delete(file, recursive: true);
            Assert.True(await journal.ForgetAsync("s1").WaitAsync(TestTimeouts.Hang));
            Assert.False(journal.TryGet("s1", out _));

            // The failed delete is also remembered for the next flush; consume it so disposal is clean.
            try { await store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Drains a replay the way <see cref="AgentSessionAttach"/> does, capturing it.</summary>
    private static Task<List<string>> DrainReplayAsync(AgentSessionEntry entry, string clientId)
    {
        var all = new List<string>();
        long cursor = 0;
        while (true)
        {
            var batch = entry.TakeReplayBatch(clientId, ref cursor);
            if (batch.Count == 0) break;
            all.AddRange(batch);
        }
        return Task.FromResult(all);
    }
}
