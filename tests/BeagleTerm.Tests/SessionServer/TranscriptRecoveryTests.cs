using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What a daemon restart preserves, at the level where it is decided: a console timeline seeded
/// from the store the previous daemon wrote, and an agent journal that reads back the chats that
/// daemon was holding. Both are the "restore reads records with nothing behind them" problem
/// from AGENTS.md, answered — the record now has a transcript behind it.
///
/// <para>
/// Acceptance coverage: a timeline persisted by one <see cref="ConsoleProcess"/> comes back in a
/// second one bound to the same key, with the cut named (<see cref="ConsoleRecovery"/>), open
/// executions closed as interrupted, and the file rewritten so a THIRD daemon recovers the
/// second's view; a journal rebuilt from the store lists its sessions as exited-and-recovered,
/// replays them on attach, never sweeps them by the exit TTL, and deletes the file on forget.
/// </para>
/// </summary>
public sealed class TranscriptRecoveryTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "recovery-" + Guid.NewGuid().ToString("N"));
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static TranscriptHeader Header(string daemon) => new() { Command = "Local", DaemonInstanceId = daemon };

    // ---- console timeline ----

    [Fact]
    public async Task Console_SecondDaemon_RecoversTheFirstDaemonsTimeline()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "key:desk-1", Header("d-1"));
        first.AppendCommand("Get-Date", "x1");
        first.AppendOutput("Mon", "x1");
        first.AppendComplete(0, "x1");

        // "Daemon restart": a new ConsoleProcess (new session manager id) under the same key.
        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "key:desk-1", Header("d-2"));

        var history = second.GetHistory();
        Assert.Equal(HistoryEntryKind.Command, history[0].Kind);
        Assert.Equal("x1", history[0].ExecutionId);
        Assert.Equal(HistoryEntryKind.Output, history[1].Kind);
        Assert.Equal(HistoryEntryKind.Complete, history[2].Kind);
        // Re-sequenced from 1 so GetHistory's monotonic promise holds for the new timeline.
        Assert.Equal(new long[] { 1, 2, 3, 4 }, history.Select(h => h.Seq));

        var recovery = second.Recovery;
        Assert.NotNull(recovery);
        Assert.Equal("d-1", recovery!.PreviousDaemonInstanceId);
        // The cut is at the last RECOVERED entry; the System marker after it happened here.
        Assert.Equal(3, recovery.ThroughSeq);
        Assert.Equal(HistoryEntryKind.System, history[3].Kind);
        Assert.Null(history[3].ExecutionId);
    }

    [Fact]
    public async Task Console_RecoveredData_SurvivesAsJson()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendObject(new { kind = "FileInfo", rows = new[] { 1, 2 } }, "x1");

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "k", Header("d-2"));

        var data = Assert.IsType<JsonElement>(second.GetHistory()[0].Data);
        Assert.Equal("FileInfo", data.GetProperty("kind").GetString());
        // And it re-serializes the way sm.getHistory sends it: as the object, not as a string.
        var wire = JsonSerializer.Serialize(new { data = second.GetHistory()[0].Data });
        Assert.Contains("\"kind\":\"FileInfo\"", wire);
    }

    [Fact]
    public async Task Console_OpenExecution_IsClosedAsInterrupted()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendCommand("sleep 999", "x-open");
        first.AppendOutput("still going", "x-open");
        // No Complete: the daemon died under it.

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "k", Header("d-2"));

        var forOpen = second.GetHistory().Where(h => h.ExecutionId == "x-open").ToList();
        var last = forOpen[^1];
        Assert.Equal(HistoryEntryKind.Error, last.Kind);
        Assert.Contains("restarted", (string)last.Data!);
        // Deliberately NOT a Complete with an invented exit code: the client renders a Command
        // with no Complete as interrupted, which is the truth.
        Assert.DoesNotContain(forOpen, h => h.Kind == HistoryEntryKind.Complete);
    }

    [Fact]
    public async Task Console_ThirdDaemon_RecoversTheSecondsView_NotTheFirstsPlusASuffix()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendCommand("a", "x1");
        first.AppendComplete(0, "x1");

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "k", Header("d-2"));
        second.AppendCommand("b", "x2");
        second.AppendComplete(0, "x2");

        var third = new ConsoleProcess("sm-3");
        await third.BindPersistenceAsync(_store, "k", Header("d-3"));

        var kinds = third.GetHistory().Select(h => (h.Kind, h.ExecutionId)).ToList();
        // a, complete, [restart marker from d-2's recovery], b, complete, [d-3's marker]
        Assert.Equal((HistoryEntryKind.Command, "x1"), kinds[0]);
        Assert.Equal((HistoryEntryKind.Complete, "x1"), kinds[1]);
        Assert.Equal((HistoryEntryKind.System, null), kinds[2]);
        Assert.Equal((HistoryEntryKind.Command, "x2"), kinds[3]);
        Assert.Equal((HistoryEntryKind.Complete, "x2"), kinds[4]);
        Assert.Equal((HistoryEntryKind.System, null), kinds[5]);
        Assert.Equal("d-2", third.Recovery!.PreviousDaemonInstanceId);
    }

    [Fact]
    public async Task Console_TranscriptFromThisDaemon_IsNotRecovered()
    {
        // A manager closed or swept on THIS daemon leaves a transcript stamped with this
        // daemon's id. The next connect under the same key — a new session to the same remote
        // host, keyed by URI — must start clean, as it always did, not inherit that history.
        var self = BeagleTerm.SessionServer.SessionServer.InstanceId;
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "uri:ssh://host", new TranscriptHeader { DaemonInstanceId = self });
        first.AppendCommand("Write-Error boom", "x1");
        first.AppendError("boom", "x1");

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "uri:ssh://host", new TranscriptHeader { DaemonInstanceId = self });

        Assert.Null(second.Recovery);
        Assert.Empty(second.GetHistory());
    }

    [Fact]
    public async Task Console_TranscriptWithUnknownProvenance_IsNotRecovered()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", new TranscriptHeader { DaemonInstanceId = null });
        first.AppendCommand("a", "x1");

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "k", new TranscriptHeader { DaemonInstanceId = "d-2" });

        Assert.Null(second.Recovery);
        Assert.Empty(second.GetHistory());
    }

    [Fact]
    public async Task Console_NothingPersisted_MeansNoRecovery()
    {
        var console = new ConsoleProcess("sm-1");
        await console.BindPersistenceAsync(_store, "fresh", Header("d-1"));

        Assert.Null(console.Recovery);
        Assert.Empty(console.GetHistory());
    }

    [Fact]
    public async Task Console_AlreadyPopulated_IsNotSeededOverTheTop()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendCommand("old", "x1");

        var second = new ConsoleProcess("sm-2");
        second.AppendSystem("already live");
        await second.BindPersistenceAsync(_store, "k", Header("d-2"));

        // Seeding only fills an EMPTY timeline — the same rule the frontend applies to its
        // transcript. A live timeline is never clobbered by history.
        Assert.Null(second.Recovery);
        Assert.Single(second.GetHistory());
    }

    // ---- agent journal ----

    [Fact]
    public void Journal_RecoversPersistedSessions_AsExitedDetachedAndRecovered()
    {
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", "opencode", "/w");
        before.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\",\"n\":1}");
        before.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\",\"n\":2}");

        var after = new AgentSessionJournal("acp", _store);
        Assert.Equal(1, after.RecoverFromStore());

        var s = Assert.Single(after.List());
        Assert.Equal("s1", s.SessionId);
        Assert.Equal("opencode", s.Command);
        Assert.Equal("/w", s.Cwd);
        Assert.False(s.Attached);
        Assert.True(s.Exited);
        Assert.True(s.Recovered);
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId, s.RecoveredFromDaemonInstanceId);
        Assert.Equal(2, s.BufferedNotifications);
    }

    [Fact]
    public void Journal_RecoveredSession_ReplaysItsTranscriptOnAttach()
    {
        var before = new AgentSessionJournal("copilot", _store);
        before.Register("s1", "client-a", "gpt", null);
        before.RecordAndResolveOwner("s1", "first");
        before.RecordAndResolveOwner("s1", "second");

        var after = new AgentSessionJournal("copilot", _store);
        after.RecoverFromStore();

        var entry = after.Attach("s1", "client-b");
        Assert.NotNull(entry);
        long cursor = 0;
        var batch = entry!.TakeReplayBatch("client-b", ref cursor);
        Assert.Equal(new[] { "first", "second" }, batch);
    }

    [Fact]
    public void Journal_RecoveredSession_IsNotSweptByTheExitTtl()
    {
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", null, null);

        var after = new AgentSessionJournal("acp", _store);
        after.RecoverFromStore();

        // The exit window is for a client that missed an exit by minutes; a recovered transcript
        // is kept until the user closes it or the store's retention takes it.
        Assert.Equal(0, after.PruneExited(DateTime.UtcNow.AddDays(1)));
        Assert.Equal(1, after.Count);
    }

    [Fact]
    public async Task Journal_Forget_DeletesThePersistedTranscript()
    {
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", null, null);
        await _store.FlushAsync();
        Assert.NotNull(await _store.LoadAsync("acp", "s1"));

        before.Forget("s1");

        Assert.Null(await _store.LoadAsync("acp", "s1"));
        Assert.Equal(0, new AgentSessionJournal("acp", _store).RecoverFromStore());
    }

    [Fact]
    public async Task Journal_ExitedSweep_DeletesThePersistedTranscript()
    {
        var journal = new AgentSessionJournal("acp", _store);
        journal.Register("s1", "client-a", null, null);
        journal.MarkExited("s1");

        Assert.Equal(1, journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));

        Assert.Null(await _store.LoadAsync("acp", "s1"));
    }

    [Fact]
    public void Journal_LiveSession_IsNotRecovered()
    {
        var journal = new AgentSessionJournal("acp", _store);
        journal.Register("s1", "client-a", null, null);

        // The same daemon's own sessions are live, not recovered; reading the store back must
        // not shadow them.
        Assert.Equal(0, journal.RecoverFromStore());
        Assert.False(journal.List()[0].Recovered);
    }

    [Fact]
    public async Task Journal_AgentSessionId_SurvivesIntoTheRecoveredEntry()
    {
        // The agent's own id arrives only after the agent has answered session/new, so it is
        // amended into the header rather than written at Register. A recovered entry offers it
        // back, which is what lets a restart ask the agent to session/load the conversation.
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", "opencode", "/w");
        before.RecordAndResolveOwner("s1", "line-1");
        before.SetAgentSessionId("s1", "agent-abc");
        before.RecordAndResolveOwner("s1", "line-2");
        await _store.FlushAsync();

        var after = new AgentSessionJournal("acp", _store);
        after.RecoverFromStore();

        var s = Assert.Single(after.List());
        Assert.Equal("agent-abc", s.AgentSessionId);
        // Amending the header kept the lines on both sides of it.
        Assert.Equal(2, s.BufferedNotifications);
    }

    [Fact]
    public void Journal_WithoutAStore_IsMemoryOnly()
    {
        var journal = new AgentSessionJournal("acp");
        journal.Register("s1", "client-a", null, null);
        Assert.Equal(0, journal.RecoverFromStore());
        Assert.True(journal.Forget("s1"));
    }
}
