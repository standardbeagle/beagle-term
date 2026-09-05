using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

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
    public void AttachingAgainWhileOwnReplayIsDraining_ReportsIt_AndKeepsTheWindowOpen()
    {
        // A retry from the same client whose first replay is still in flight. It must not start
        // a second replay: the first is still arriving, and both land in one chat.
        var journal = JournalWithSession("s1", "client-a", out var entry);
        journal.DetachClient("client-a");
        journal.RecordAndResolveOwner("s1", "one");

        Assert.NotNull(journal.Attach("s1", "client-b", out var firstInFlight));
        Assert.False(firstInFlight);

        Assert.NotNull(journal.Attach("s1", "client-b", out var secondInFlight));
        Assert.True(secondInFlight);

        // The window is still the first replay's: a live notification is still held, and the
        // drain still delivers exactly one copy.
        Assert.Null(journal.RecordAndResolveOwner("s1", "two"));
        long cursor = 0;
        var batch = entry.TakeReplayBatch("client-b", ref cursor);
        Assert.Equal(new[] { "one", "two" }, batch);
    }

    [Fact]
    public void ADifferentClientAttaching_IsNeverReportedAsARepeat()
    {
        var journal = JournalWithSession("s1", "client-a", out _);
        journal.Attach("s1", "client-b", out _);

        journal.Attach("s1", "client-c", out var inFlight);
        Assert.False(inFlight);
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
