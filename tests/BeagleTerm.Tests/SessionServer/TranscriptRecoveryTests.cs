using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
/// replays them on attach, never sweeps them by the exit TTL, and deletes the file on forget
/// only — the exited sweep retires a live chat to the same recovered entry and keeps its file.
/// </para>
/// </summary>
public sealed class TranscriptRecoveryTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("recovery");
    private string _root => _temp.File("transcripts");
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        _temp.Dispose();
    }

    private static TranscriptHeader Header(string daemon) => new() { Command = "Local", DaemonInstanceId = daemon };

    // ---- console timeline ----

    /// <summary>
    /// A CLI command's place in the CLI's order (docs/features/cli.md) rides its Command entry, and survives a
    /// restart: the list is sorted by it on every machine, so a recovered timeline must keep it.
    /// </summary>
    [Fact]
    public async Task Console_CliOrderOnACommand_SurvivesARestart()
    {
        var first = new ConsoleProcess("sm-cli");
        await first.BindPersistenceAsync(_store, "cli", Header("d-1"));
        first.AppendCommand("uname -a", "x1", consoleSeq: 7, acceptId: "a-7");
        first.AppendCommand("ls", "x2");
        await _store.FlushAsync();

        var second = new ConsoleProcess("sm-cli-2");
        await second.BindPersistenceAsync(_store, "cli", Header("d-2"));
        var commands = second.GetHistory().Where(e => e.Kind == HistoryEntryKind.Command).ToList();
        Assert.Equal(7, commands.Single(e => e.ExecutionId == "x1").ConsoleSeq);
        Assert.Equal("a-7", commands.Single(e => e.ExecutionId == "x1").AcceptId);
        Assert.Null(commands.Single(e => e.ExecutionId == "x2").ConsoleSeq);
    }

    /// <summary>
    /// A seed took the newest 10,000 lines of the file whatever their size, so a reconnect
    /// could put far more in memory than the live timeline would ever have held. It now takes the
    /// newest entries that fit the byte budget as well.
    /// </summary>
    [Fact]
    public async Task Console_SeedFromALargeTranscript_RespectsTheByteBudget()
    {
        var first = new ConsoleProcess("sm-big", maxHistoryBytes: 64L * 1024 * 1024);
        await first.BindPersistenceAsync(_store, "big", Header("d-1"));
        var chunk = new string('s', 8 * 1024);
        for (var i = 0; i < 100; i++) first.AppendOutput($"{i}:{chunk}");
        await _store.FlushAsync();

        const long budget = 64 * 1024;
        var second = new ConsoleProcess("sm-small", maxHistoryBytes: budget);
        await second.BindPersistenceAsync(_store, "big", Header("d-2"));

        Assert.NotNull(second.Recovery);
        Assert.InRange(second.HistoryBytes, 1, budget);
        var history = second.GetHistory();
        Assert.InRange(history.Count, 2, 20);
        Assert.Contains(history, e => JsonSerializer.Serialize(e.Data).Contains("99:", StringComparison.Ordinal));
        Assert.DoesNotContain(history, e => JsonSerializer.Serialize(e.Data).Contains("\"0:", StringComparison.Ordinal));
    }

    /// <summary>
    /// The seed keeps only the newest window in memory, and the rewrite that followed wrote that
    /// window alone — so every older entry on disk was deleted by the first connect after a
    /// restart. Nothing may delete a transcript by size: what the seed leaves out is archived.
    /// </summary>
    [Fact]
    public async Task Console_SeedFromALargeTranscript_ArchivesWhatItDoesNotHold()
    {
        var first = new ConsoleProcess("sm-big", maxHistoryBytes: 64L * 1024 * 1024);
        await first.BindPersistenceAsync(_store, "big", Header("d-1"));
        var chunk = new string('s', 8 * 1024);
        for (var i = 0; i < 100; i++) first.AppendOutput($"{i}:{chunk}");
        await _store.FlushAsync();

        var second = new ConsoleProcess("sm-small", maxHistoryBytes: 64 * 1024);
        await second.BindPersistenceAsync(_store, "big", Header("d-2"));
        await _store.FlushAsync();

        var all = await _store.LoadAsync(ConsoleProcess.TranscriptKind, "big", includeArchive: true);
        Assert.NotNull(all);
        var text = string.Join("\n", all!.Lines);
        for (var i = 0; i < 100; i++)
            Assert.Contains($"\"{i}:", text);
        // The live file still holds just the seeded window.
        var live = await _store.LoadAsync(ConsoleProcess.TranscriptKind, "big");
        Assert.DoesNotContain(live!.Lines, l => l.Contains("\"0:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Console_UnreadableTranscript_ConnectsWithoutHistory_AndNextConnectRetries(bool accessDenied)
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendCommand("original", "x1");
        first.AppendComplete(0, "x1");
        await _store.FlushAsync();
        var path = _store.PathFor("console", "k");
        var original = await File.ReadAllBytesAsync(path);
        var unreadable = true;
        // Inject only the file-open boundary; the existing file and all writes remain real.
        await using var reader = new TranscriptStore(_root, openRead: file =>
        {
            if (unreadable)
                throw accessDenied ? new UnauthorizedAccessException("Read denied") : new IOException("Read failed");
            return File.OpenRead(file);
        });

        // "Cannot verify" is not "cannot connect": one unreadable transcript file used to fail
        // the whole sm.connect, making the key unconnectable for as long as the file stayed
        // unreadable. The bind now succeeds unseeded, names the gap on the timeline, and leaves
        // the file untouched.
        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(reader, "k", Header("d-2"));
        var marker = Assert.Single(second.GetHistory());
        Assert.Equal(HistoryEntryKind.System, marker.Kind);
        Assert.Contains("history-unavailable", JsonSerializer.Serialize(marker.Data));
        Assert.Null(second.Recovery);
        await reader.FlushAsync();
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        // The NEXT connect under the key (a fresh console, as sm.connect mints one) retries the
        // read and recovers.
        unreadable = false;
        var third = new ConsoleProcess("sm-3");
        await third.BindPersistenceAsync(reader, "k", Header("d-3"));
        Assert.Equal("d-1", third.Recovery!.PreviousDaemonInstanceId);
        Assert.Equal("x1", third.GetHistory()[0].ExecutionId);
        third.AppendCommand("after retry", "x2");
        var recovered = await reader.LoadAsync("console", "k");
        Assert.Equal("d-3", recovered!.Header.DaemonInstanceId);
        Assert.Contains(recovered.Lines, line => line.Contains("original"));
        Assert.Contains(recovered.Lines, line => line.Contains("after retry"));
    }

    /// <summary>
    /// A clear is a line in the transcript, not a rewrite of it: everything before it is still on
    /// disk, and a restart seeds the line in its place, so the window opens folded where the user
    /// cleared — with nothing deleted.
    /// </summary>
    [Fact]
    public async Task Console_Clear_IsALineThatSurvivesARestart_AndDeletesNothing()
    {
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(_store, "k", Header("d-1"));
        first.AppendCommand("cleared-command", "x1");
        first.AppendOutput("cleared-output", "x1");
        first.AppendComplete(0, "x1");
        first.MarkViewCleared();
        first.AppendCommand("later-command", "x2");
        await _store.FlushAsync();

        var onDisk = await _store.LoadAsync("console", "k");
        Assert.Contains(onDisk!.Lines, l => l.Contains("cleared-command"));
        Assert.Contains(onDisk.Lines, l => l.Contains(ConsoleProcess.ViewClearedEvent));

        // The daemon restarts: a new console under the same key seeds from the file.
        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "k", Header("d-2"));

        var history = second.GetHistory();
        var line = ConsoleProcess.ViewClearedThroughSeq(history);
        Assert.True(line > 0);
        Assert.True(history.Single(e => e.Kind == HistoryEntryKind.Command && e.ExecutionId == "x1").Seq < line);
        Assert.True(history.Single(e => e.Kind == HistoryEntryKind.Command && e.ExecutionId == "x2").Seq > line);
    }

    /// <summary>
    /// The user's clear deletes the finished output it covers: from memory, from the live file and from the archive the
    /// live file overflowed into, so no restart, reload or transcript read brings it back. What still runs is kept
    /// whole wherever it is, and the commands stay for recall.
    /// </summary>
    [Fact]
    public async Task Console_ClearOutput_DeletesFinishedOutputOnDiskToo_AndKeepsWhatRuns()
    {
        var root = Path.Combine(_root, "clear");
        await using var store = new TranscriptStore(root, maxFileBytes: 2_000);
        var first = new ConsoleProcess("sm-1");
        await first.BindPersistenceAsync(store, "k", Header("d-1"));
        first.AppendCommand("long-runner", "run");
        first.AppendOutput("running-early", "run");
        for (var i = 0; i < 40; i++)
        {
            first.AppendCommand($"make {i}", $"x{i}");
            first.AppendOutput($"finished-output-{i}", $"x{i}");
            first.AppendComplete(0, $"x{i}");
        }
        first.AppendOutput("running-late", "run");
        await store.FlushAsync();
        var archive = TranscriptStore.ArchivePathOf(store.PathFor("console", "k"));
        Assert.Contains("finished-output-0", await File.ReadAllTextAsync(archive));

        var cleared = first.ClearOutput(only: null, clearing: null, isRunning: _ => false);
        await cleared.Persisted;

        Assert.Equal(40, cleared.ExecutionIds.Count);
        Assert.Equal("run", Assert.Single(cleared.Running));
        var all = (await store.LoadAsync("console", "k", includeArchive: true))!.Lines;
        Assert.DoesNotContain(all, l => l.Contains("finished-output"));
        Assert.Contains(all, l => l.Contains("running-early"));
        Assert.Contains(all, l => l.Contains("running-late"));
        Assert.DoesNotContain("finished-output", await File.ReadAllTextAsync(archive));

        // A restart seeds from the file: nothing cleared comes back, the commands are still recalled.
        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(store, "k", Header("d-2"));
        Assert.DoesNotContain(second.GetHistory(), e => e.ExecutionId is { } id && id != "run");
        Assert.Contains("make 39", ConsoleProcess.ClearedCommands(second.GetHistory()));
    }

    /// <summary>The <c>clear</c> that asks is itself finished output: it has not completed yet, and leaves nothing behind when it does.</summary>
    [Fact]
    public async Task Console_ClearOutput_TakesTheClearCommandWithIt()
    {
        var console = new ConsoleProcess("sm-1");
        await console.BindPersistenceAsync(_store, "k", Header("d-1"));
        console.AppendCommand("clear", "c1");
        await console.ClearOutput(only: null, clearing: "c1", isRunning: _ => true).Persisted;
        console.AppendOutput("late", "c1");
        console.AppendComplete(0, "c1");
        await _store.FlushAsync();

        Assert.DoesNotContain(console.GetHistory(), e => e.ExecutionId == "c1");
        Assert.DoesNotContain((await _store.LoadAsync("console", "k"))!.Lines, l => l.Contains("\"c1\""));
    }

    [Fact]
    public async Task Console_ClearOutput_OfNamedExecutions_NeverTakesOneThatRuns()
    {
        var console = new ConsoleProcess("sm-1");
        await console.BindPersistenceAsync(_store, "k", Header("d-1"));
        foreach (var id in new[] { "a", "b" })
        {
            console.AppendCommand(id, id);
            console.AppendComplete(0, id);
        }
        console.AppendCommand("still going", "r");

        var cleared = console.ClearOutput(only: ["a", "r"], clearing: null, isRunning: _ => false);
        await cleared.Persisted;

        Assert.Equal("a", Assert.Single(cleared.ExecutionIds));
        Assert.Equal(new[] { "b", "r" }, console.GetHistory().Where(e => e.Kind == HistoryEntryKind.Command).Select(e => e.ExecutionId!).ToArray());
    }

    /**
     * A full writer queue rejects Reset explicitly, and binding anyway would mirror live appends
     * over a file that still holds the old transcript. The console connects unpersisted, names
     * the gap, and the file keeps what it had.
     */
    [Fact]
    public async Task Console_RejectedReset_ConnectsUnpersisted_AndLeavesTheFile()
    {
        var root = Path.Combine(_root, "reset-full");
        await using (var seed = new TranscriptStore(root))
        {
            seed.Begin("console", "k", Header("d-1"));
            await seed.FlushAsync();
        }
        await using var store = new TranscriptStore(root, queueCapacity: 1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "k", header =>
        {
            entered.Set();
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        Assert.True(entered.Wait(TestTimeouts.Hang));
        // Fill the one queue slot so the bind's LoadAsync is REJECTED, not queued behind the
        // blocked header update (the SaturatedQueue recipe: running op + one queued op).
        store.Append("console", "k", "occupant");

        var console = new ConsoleProcess("sm");
        await console.BindPersistenceAsync(store, "k", Header("d-2"));

        var marker = Assert.Single(console.GetHistory());
        Assert.Equal(HistoryEntryKind.System, marker.Kind);
        Assert.Contains("history-unavailable", JsonSerializer.Serialize(marker.Data));
        Assert.Null(console.Recovery);

        release.Set();
        // Dispose drains the writer before the read — the same hand-off SaturatedQueue uses.
        await store.DisposeAsync();
        await using var reader = new TranscriptStore(store.Root);
        var file = await reader.LoadAsync("console", "k");
        Assert.Equal("d-1", file!.Header.DaemonInstanceId);
    }

    [Fact]
    public async Task Console_RejectedBinding_DoesNotPublishPersistence()
    {
        await _store.DisposeAsync();
        var console = new ConsoleProcess("sm");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => console.BindPersistenceAsync(_store, "k", Header("d")));
        console.AppendCommand("kept-in-memory", "x");
        Assert.Single(console.GetHistory());
        Assert.Equal(0, _store.DroppedWrites);
    }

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

    /// <summary>
    /// Two appends racing: the one numbered first must be persisted first.
    ///
    /// <para>
    /// <c>Append</c> took its seq under the timeline lock, serialized OUTSIDE it, and re-took the
    /// lock to enqueue — so an appender whose payload was slow to serialize (a large object) was
    /// overtaken by the next one, and the file held N+1 before N. Seed re-sequences in file order,
    /// so a daemon restart made the swap permanent.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Console_ConcurrentAppends_ArePersistedInSeqOrder()
    {
        var console = new ConsoleProcess("sm-order");
        await console.BindPersistenceAsync(_store, "order", Header("d-1"));

        var slow = new SlowToSerialize();
        var first = Task.Run(() => console.AppendObject(slow, "x1"));
        Assert.True(slow.Entered.Wait(TestTimeouts.Hang), "the slow payload never began serializing");

        console.AppendOutput("overtaker", "x1"); // lands while the first is mid-serialize
        slow.Release.Set();
        await first.WaitAsync(TestTimeouts.Hang);
        await _store.FlushAsync();

        var loaded = await _store.LoadAsync("console", "order");
        var seqs = loaded!.Lines
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("seq").GetInt64())
            .ToList();
        Assert.Equal(2, seqs.Count);
        Assert.Equal(seqs.OrderBy(s => s), seqs);
        // And the in-memory timeline agrees with the file.
        Assert.Equal(seqs, console.GetHistory().Select(h => h.Seq));
    }

    /// <summary>A file a previous build wrote out of order is recovered in seq order.</summary>
    [Fact]
    public async Task Console_TranscriptWrittenOutOfSeqOrder_IsRecoveredInSeqOrder()
    {
        static string Line(long seq, string kind, object data) => JsonSerializer.Serialize(new
        {
            id = "e" + seq, seq, timestamp = DateTime.UtcNow, kind, data, executionId = "x1"
        });
        _store.Reset("console", "swapped", Header("d-old"),
        [
            Line(1, "command", "Get-Date"),
            Line(3, "complete", 0), // landed ahead of the output it follows
            Line(2, "output", "Mon"),
        ]);
        await _store.FlushAsync();

        var second = new ConsoleProcess("sm-2");
        await second.BindPersistenceAsync(_store, "swapped", Header("d-2"));

        Assert.Equal(
            new[] { HistoryEntryKind.Command, HistoryEntryKind.Output, HistoryEntryKind.Complete, HistoryEntryKind.System },
            second.GetHistory().Select(h => h.Kind));
    }

    /// <summary>Blocks the first time its property is read — i.e. mid-serialization.</summary>
    private sealed class SlowToSerialize
    {
        [System.Text.Json.Serialization.JsonIgnore] public ManualResetEventSlim Entered { get; } = new();
        [System.Text.Json.Serialization.JsonIgnore] public ManualResetEventSlim Release { get; } = new();
        private int _reads;

        public string Value
        {
            get
            {
                if (Interlocked.Increment(ref _reads) == 1)
                {
                    Entered.Set();
                    Release.Wait(TestTimeouts.Hang * 2);
                }
                return "slow";
            }
        }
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

    [Theory]
    [InlineData("acp")]
    [InlineData("ai")]
    public async Task Journal_UnreadableTranscript_IsSkipped_LeftOnDisk_AndRecoveredOnRetry(string kind)
    {
        _store.Begin(kind, "readable", Header("d-1"));
        _store.Append(kind, "readable", "first");
        _store.Begin(kind, "unreadable", Header("d-1"));
        _store.Append(kind, "unreadable", "second");
        await _store.FlushAsync();
        var path = _store.PathFor(kind, "unreadable");
        var original = await File.ReadAllBytesAsync(path);
        var unreadable = true;
        await using var reader = new TranscriptStore(_root, openRead: file =>
        {
            if (unreadable && file == path) throw new IOException("Read failed");
            return File.OpenRead(file);
        });
        var journal = new AgentSessionJournal(kind, reader);
        var live = journal.Register("live", "client", "agent", null);

        // Recovery runs at daemon start: an unreadable file costs only itself (logged, skipped,
        // left on disk), never the daemon — it used to throw out of the handler constructors.
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.False(journal.TryGet("unreadable", out _));
        Assert.True(journal.TryGet("readable", out _));
        Assert.True(journal.TryGet("live", out var retained));
        Assert.Same(live, retained);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        unreadable = false;
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.Equal(0, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.Equal(3, journal.Count);
        var entry = journal.Attach("unreadable", "client");
        Assert.NotNull(entry);
        long cursor = 0;
        Assert.Equal(new[] { "second" }, entry.TakeReplayBatch(entry.LastAttach, ref cursor)!);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public void Journal_RecoversPersistedSessions_AsExitedDetachedAndRecovered()
    {
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", "opencode", "/w");
        before.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\",\"n\":1}");
        before.RecordAndResolveOwner("s1", "{\"method\":\"acp.delta\",\"n\":2}");

        var after = new AgentSessionJournal("acp", _store);
        Assert.Equal(1, after.RecoverFromStore(TestTimeouts.Hang));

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
        var before = new AgentSessionJournal("ai", _store);
        before.Register("s1", "client-a", "gpt", null);
        before.RecordAndResolveOwner("s1", "first");
        before.RecordAndResolveOwner("s1", "second");

        var after = new AgentSessionJournal("ai", _store);
        after.RecoverFromStore(TestTimeouts.Hang);

        var entry = after.Attach("s1", "client-b");
        Assert.NotNull(entry);
        long cursor = 0;
        var batch = entry!.TakeReplayBatch(entry.LastAttach, ref cursor)!;
        Assert.Equal(new[] { "first", "second" }, batch);
    }

    [Fact]
    public void Journal_RecoveredSession_IsNotSweptByTheExitTtl()
    {
        var before = new AgentSessionJournal("acp", _store);
        before.Register("s1", "client-a", null, null);

        var after = new AgentSessionJournal("acp", _store);
        after.RecoverFromStore(TestTimeouts.Hang);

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

        await before.ForgetAsync("s1");

        Assert.Null(await _store.LoadAsync("acp", "s1"));
        Assert.Equal(0, new AgentSessionJournal("acp", _store).RecoverFromStore(TestTimeouts.Hang));
    }

    /// <summary>
    /// The exited sweep retires a chat to the recovered entry a restart would have read back, and
    /// never deletes its transcript. It used to delete the file ten minutes after the agent exited
    /// — so an agent that finished while the GUI was away lost its conversation, which AGENTS.md
    /// rules out ("nothing deletes a transcript by age"). This replaced a test that asserted the
    /// deletion.
    /// </summary>
    [Theory]
    [InlineData("acp")]
    [InlineData("ai")]
    public async Task Journal_ExitedSweep_KeepsTheTranscript_AndTheChatComesBackRecovered(string kind)
    {
        var journal = new AgentSessionJournal(kind, _store);
        var reserved = journal.ReserveCreate("s1", "client-a", "agent", "/w", out _)!;
        journal.CommitCreate(reserved, "provider-7");
        journal.RecordAndResolveOwner("s1", "first");
        journal.RecordAndResolveOwner("s1", "second");
        journal.DetachClient("client-a");
        journal.MarkExited("s1");

        Assert.Equal(1, journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
        // Retired once: a recovered entry is not on the exit clock.
        Assert.Equal(0, journal.PruneExited(DateTime.UtcNow.AddDays(1)));

        await _store.FlushAsync();
        var file = await _store.LoadAsync(kind, "s1");
        Assert.NotNull(file);
        Assert.Equal(new[] { "first", "second" }, file!.Lines);

        // Listed and attachable exactly as a restart would have left it — without one.
        var restarted = new AgentSessionJournal(kind, _store);
        Assert.Equal(1, restarted.RecoverFromStore(TestTimeouts.Hang));
        var afterSweep = Assert.Single(journal.List());
        var afterRestart = Assert.Single(restarted.List());
        foreach (var s in new[] { afterSweep, afterRestart })
        {
            Assert.Equal("s1", s.SessionId);
            Assert.True(s.Recovered);
            Assert.True(s.Exited);
            Assert.False(s.Attached);
            Assert.Equal("agent", s.Command);
            Assert.Equal("/w", s.Cwd);
            Assert.Equal("provider-7", s.AgentSessionId);
            Assert.Equal(2, s.BufferedNotifications);
            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId, s.RecoveredFromDaemonInstanceId);
        }

        var entry = journal.Attach("s1", "client-b");
        Assert.NotNull(entry);
        Assert.True(entry!.Recovered);
        long cursor = 0;
        Assert.Equal(new[] { "first", "second" }, entry.TakeReplayBatch(entry.LastAttach, ref cursor)!);

        // The user's close is still the one delete.
        Assert.True(await journal.ForgetAsync("s1"));
        Assert.Null(await _store.LoadAsync(kind, "s1"));
    }

    [Fact]
    public void Journal_ExitedSweep_WithNoStore_DropsTheMemoryOnlyEntry()
    {
        // Nothing was persisted (ai.* runs without a store), so there is nothing to come back as.
        var journal = new AgentSessionJournal("ai");
        journal.Register("s1", "client-a", null, null);
        journal.MarkExited("s1");

        Assert.Equal(1, journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
        Assert.Empty(journal.List());
    }

    [Fact]
    public void Journal_LiveSession_IsNotRecovered()
    {
        var journal = new AgentSessionJournal("acp", _store);
        journal.Register("s1", "client-a", null, null);

        // The same daemon's own sessions are live, not recovered; reading the store back must
        // not shadow them.
        Assert.Equal(0, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.False(journal.List()[0].Recovered);
    }

    [Fact]
    public async Task Journal_AgentSessionId_SurvivesIntoTheRecoveredEntry()
    {
        // The agent's own id arrives only after the agent has answered session/new, so it is
        // written when the create commits rather than when it is reserved. A recovered entry
        // offers it back, which is what lets a restart ask the agent to session/load the
        // conversation.
        var before = new AgentSessionJournal("acp", _store);
        var entry = before.ReserveCreate("s1", "client-a", "opencode", "/w", out _)!;
        before.RecordAndResolveOwner("s1", "line-1"); // said during the handshake
        before.CommitCreate(entry, "agent-abc");
        before.RecordAndResolveOwner("s1", "line-2");
        await _store.FlushAsync();

        var after = new AgentSessionJournal("acp", _store);
        after.RecoverFromStore(TestTimeouts.Hang);

        var s = Assert.Single(after.List());
        Assert.Equal("agent-abc", s.AgentSessionId);
        // Amending the header kept the lines on both sides of it.
        Assert.Equal(2, s.BufferedNotifications);
    }

    /// <summary>
    /// Startup recovery is bounded, and a read that outlasts the bound returns what it had. The
    /// ids it had not read yet were then answered on attach as "not found on this session server"
    /// with the typed SessionGone — the one proof the frontend acts on by forgetting the chat's
    /// desktop record for good. Until recovery completes, an unknown id is unverified, not gone;
    /// and an attach that needs one particular transcript reads that one.
    /// </summary>
    [Fact]
    public async Task Journal_ATimedOutRecovery_IsNotProofOfGone_AndAnAttachReadsTheTranscriptItNeeds()
    {
        var root = Path.Combine(_root, "slow-recovery");
        await using (var writer = new TranscriptStore(root))
        {
            foreach (var id in new[] { "a", "b" })
            {
                writer.Begin("acp", id, new TranscriptHeader { Command = "agent", DaemonInstanceId = "previous" });
                writer.Append("acp", id, $"{{\"method\":\"acp.delta\",\"params\":{{\"sessionId\":\"{id}\",\"content\":\"said-{id}\"}}}}");
            }
            await writer.FlushAsync();
        }

        using var release = new ManualResetEventSlim();
        var armed = false;
        await using var store = new TranscriptStore(root, openRead: path =>
        {
            // Every read blocks until released, so the bounded recovery read finds nothing in
            // time — deterministically, however loaded the machine is.
            if (Volatile.Read(ref armed)) release.Wait(TestTimeouts.Hang * 2);
            return File.OpenRead(path);
        });
        await store.FlushAsync(); // the writer is running, so the read below is not done inline
        Volatile.Write(ref armed, true);
        var journal = new AgentSessionJournal("acp", store);
        const string unread = "b";
        try
        {
            Assert.Equal(0, journal.RecoverFromStore(TimeSpan.FromMilliseconds(100)));
            Assert.False(journal.RecoveryComplete);
            Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, journal.MissingCode(unread));
            Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, journal.MissingCode("never-existed"));
            Assert.Contains("still reading", journal.DescribeMissing(unread), StringComparison.Ordinal);
        }
        finally { release.Set(); }

        // The attach of the unread chat reads its transcript rather than answering "gone".
        var clients = new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>();
        var surface = new AgentSurface("acp", journal, clients);
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        clients[client.Id] = client;
        var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(BeagleTerm.Terminal.JsonRpcProtocol
            .SerializeRequest(1, "acp.attach", new { sessionId = unread, correlationId = "c" }))!;
        await surface.AttachAsync(client, request, unread,
            response: v => new { v.SessionId }, attached: v => new { v.SessionId }, CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(JsonDocument.Parse(lines[0]).RootElement.TryGetProperty("result", out _), lines[0]);
        Assert.Contains(lines, l => l.Contains($"said-{unread}", StringComparison.Ordinal));

        // Once the read completes, an id it never found is proof again.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!journal.RecoveryComplete)
        {
            Assert.True(DateTime.UtcNow < deadline, "recovery never completed");
            await Task.Delay(20);
        }
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.SessionGone, journal.MissingCode("never-existed"));
        Assert.Equal(2, journal.Count);
    }

    /// <summary>
    /// An attach whose own read fails too, while the startup read is still running, has no proof
    /// either way: the wire answer is "still reading", never SessionGone, which would make the
    /// client forget the chat. The same attach succeeds once the recovery has finished.
    /// </summary>
    [Fact]
    public async Task Journal_AnAttachDuringAnUnfinishedRecovery_IsRefusedAsUnverified_AndSucceedsOnceItFinishes()
    {
        var root = Path.Combine(_root, "unverified-attach");
        await using (var writer = new TranscriptStore(root))
        {
            writer.Begin("acp", "a", new TranscriptHeader { Command = "agent", DaemonInstanceId = "previous" });
            writer.Append("acp", "a", "{\"method\":\"acp.delta\",\"params\":{\"sessionId\":\"a\",\"content\":\"said-a\"}}");
            await writer.FlushAsync();
        }

        var unreadable = false;
        await using var store = new TranscriptStore(root, openRead: path =>
            Volatile.Read(ref unreadable) ? throw new IOException("Read failed") : File.OpenRead(path));
        var saved = store.LoadAll("acp", TestTimeouts.Hang);
        Assert.Single(saved);
        Volatile.Write(ref unreadable, true);

        var journal = new AgentSessionJournal("acp", store);
        var startupRead = new TaskCompletionSource<IReadOnlyList<RecoveredTranscript>>();
        var recovery = journal.StartLateRecoveryForTest(startupRead.Task);

        var clients = new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>();
        var surface = new AgentSurface("acp", journal, clients);
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        clients[client.Id] = client;

        async Task<JsonElement> AttachAsync(int id)
        {
            var from = (int)output.Length;
            var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(BeagleTerm.Terminal.JsonRpcProtocol
                .SerializeRequest(id, "acp.attach", new { sessionId = "a", correlationId = "c" }))!;
            await surface.AttachAsync(client, request, "a",
                response: v => new { v.SessionId }, attached: v => new { v.SessionId }, CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            var written = System.Text.Encoding.UTF8.GetString(output.ToArray().AsSpan(from));
            return JsonDocument.Parse(written.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;
        }

        var refused = (await AttachAsync(1)).GetProperty("error");
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, refused.GetProperty("code").GetInt32());
        Assert.Contains("still reading", refused.GetProperty("message").GetString(), StringComparison.Ordinal);

        startupRead.SetResult(saved);
        await recovery.WaitAsync(TestTimeouts.Hang);

        Assert.True((await AttachAsync(2)).TryGetProperty("result", out _));
        Assert.Contains("said-a", System.Text.Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
    }

    /// <summary>
    /// The late recovery can land between an attach's first claim (a miss) and its own read of
    /// the one transcript. That read then finds the entry already present and reports "nothing
    /// new", and the attach used to answer from its stale miss — refusing a recovered chat as
    /// "the acp agent ... exited; start a new one". Seen under a loaded gate; forced here by
    /// holding the startup read until the attach's own read is queued behind it, and holding
    /// that read until the late recovery has added the entry.
    /// </summary>
    [Fact]
    public async Task Journal_ALateRecoveryLandingDuringAnAttachsOwnRead_StillAttaches()
    {
        var root = Path.Combine(_root, "late-recovery-race");
        await using (var writer = new TranscriptStore(root))
        {
            foreach (var id in new[] { "a", "b" })
            {
                writer.Begin("acp", id, new TranscriptHeader { Command = "agent", DaemonInstanceId = "previous" });
                writer.Append("acp", id, $"{{\"method\":\"acp.delta\",\"params\":{{\"sessionId\":\"{id}\",\"content\":\"said-{id}\"}}}}");
            }
            await writer.FlushAsync();
        }

        using var releaseStartupRead = new ManualResetEventSlim();
        AgentSessionJournal? journalRef = null;
        var armed = false;
        var reads = 0;
        await using var store = new TranscriptStore(root, openRead: path =>
        {
            if (Volatile.Read(ref armed))
            {
                if (Interlocked.Increment(ref reads) <= 2)
                {
                    // The startup read of "a" and "b": held until the attach is under way.
                    releaseStartupRead.Wait(TestTimeouts.Hang * 2);
                }
                else
                {
                    // The attach's own read of "b": held until the late recovery has added it.
                    var until = DateTime.UtcNow + TestTimeouts.Hang;
                    while (Volatile.Read(ref journalRef)!.Count < 2 && DateTime.UtcNow < until)
                        Thread.Sleep(5);
                }
            }
            return File.OpenRead(path);
        });
        await store.FlushAsync();
        Volatile.Write(ref armed, true);
        var journal = new AgentSessionJournal("acp", store);
        Volatile.Write(ref journalRef, journal);
        try
        {
            Assert.Equal(0, journal.RecoverFromStore(TimeSpan.FromMilliseconds(100)));
            Assert.False(journal.RecoveryComplete);

            var clients = new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>();
            var surface = new AgentSurface("acp", journal, clients);
            var output = new MemoryStream();
            await using var client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(output, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
            clients[client.Id] = client;
            var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(BeagleTerm.Terminal.JsonRpcProtocol
                .SerializeRequest(1, "acp.attach", new { sessionId = "b", correlationId = "c" }))!;
            var attach = surface.AttachAsync(client, request, "b",
                response: v => new { v.SessionId }, attached: v => new { v.SessionId }, CancellationToken.None);

            // The first claim misses at once and the attach's read queues behind the held startup
            // read. Releasing it now lets the late recovery add "b" while that read is held.
            await Task.Delay(300);
            releaseStartupRead.Set();
            await attach.WaitAsync(TestTimeouts.Hang);

            var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(JsonDocument.Parse(lines[0]).RootElement.TryGetProperty("result", out _), lines[0]);
            Assert.Contains(lines, l => l.Contains("said-b", StringComparison.Ordinal));
        }
        finally { releaseStartupRead.Set(); }
    }

    /// <summary>
    /// A late recovery whose read failed ended there, with the journal still "incomplete" — and
    /// every close (<c>ForgetAsync</c>) and individual read for the rest of the daemon's life added
    /// an id to <c>_settledDuringRecovery</c> that only the SUCCESS path ever cleared. The read is
    /// now retried, and a recovery that cannot finish is abandoned: its settled set is cleared and
    /// no longer fed. Unknown ids stay unverified — that half of the intent is unchanged.
    /// </summary>
    [Fact]
    public async Task Journal_ARecoveryWhoseReadFails_IsRetried_ThenStopsGrowingItsBookkeeping()
    {
        var journal = new AgentSessionJournal("acp") { RecoveryRetryDelays = [TimeSpan.Zero] };
        var rereads = 0;
        journal.RereadAllForTest = () =>
        {
            Interlocked.Increment(ref rereads);
            return Task.FromException<IReadOnlyList<RecoveredTranscript>>(new IOException("disk"));
        };

        await journal.StartLateRecoveryForTest(
            Task.FromException<IReadOnlyList<RecoveredTranscript>>(new IOException("disk")))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, Volatile.Read(ref rereads));
        Assert.True(journal.RecoveryAbandoned);
        Assert.False(journal.RecoveryComplete);
        for (var i = 0; i < 100; i++) await journal.ForgetAsync($"closed-{i}");
        Assert.Equal(0, journal.RecoverySetCounts.Settled);
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, journal.MissingCode("unknown"));
    }

    /// <summary>A retried read that succeeds completes recovery exactly as a first read would.</summary>
    [Fact]
    public async Task Journal_ARecoveryWhoseRetrySucceeds_Completes()
    {
        var journal = new AgentSessionJournal("acp") { RecoveryRetryDelays = [TimeSpan.Zero] };
        journal.RereadAllForTest = () => Task.FromResult<IReadOnlyList<RecoveredTranscript>>([]);

        await journal.StartLateRecoveryForTest(
            Task.FromException<IReadOnlyList<RecoveredTranscript>>(new IOException("disk")))
            .WaitAsync(TestTimeouts.Hang);

        Assert.True(journal.RecoveryComplete);
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.SessionGone, journal.MissingCode("unknown"));
    }

    /// <summary>
    /// A bulk read that never returns never fails either, so no retry fires; the sets it would be
    /// checked against are capped instead. Settled ids past the cap abandon the bulk read;
    /// proven-absent ids past the cap forget their oldest (which costs only a re-read).
    /// </summary>
    [Fact]
    public async Task Journal_AHungRecovery_KeepsItsBookkeepingUnderTheCap()
    {
        const int cap = 8;
        var journal = new AgentSessionJournal("acp", _store) { MaxRecoverySetEntries = cap };
        var hung = new TaskCompletionSource<IReadOnlyList<RecoveredTranscript>>();
        _ = journal.StartLateRecoveryForTest(hung.Task);

        for (var i = 0; i < 40; i++)
            Assert.False(await journal.TryRecoverAsync($"absent-{i}").WaitAsync(TestTimeouts.Hang));
        for (var i = 0; i < 40; i++) await journal.ForgetAsync($"closed-{i}").WaitAsync(TestTimeouts.Hang);

        var (settled, provenAbsent) = journal.RecoverySetCounts;
        Assert.InRange(settled, 0, cap);
        Assert.InRange(provenAbsent, 0, cap);
        Assert.True(journal.RecoveryAbandoned);
        // The newest proven-absent id is still proof; an evicted one is merely unverified again.
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.SessionGone, journal.MissingCode("absent-39"));
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, journal.MissingCode("absent-0"));

        hung.SetResult([]);
    }

    [Fact]
    public async Task Journal_WithoutAStore_IsMemoryOnly()
    {
        var journal = new AgentSessionJournal("acp");
        journal.Register("s1", "client-a", null, null);
        Assert.Equal(0, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.True(await journal.ForgetAsync("s1"));
    }

    /// <summary>
    /// The journal owns the verdict on an ended chat for every surface: an agent that EXITED with its
    /// conversation persisted reports <c>transcriptKept</c>, so restore reopens it read-only instead
    /// of each chat deciding on exit whether to forget it. Only Close (ForgetAsync) removes it.
    /// </summary>
    [Fact]
    public async Task Journal_AnExitedChat_ReportsItsTranscriptKept_UntilClosed()
    {
        var journal = new AgentSessionJournal("acp", _store);
        journal.Register("kept-1", "client-a", "agent", null);
        journal.RecordAndResolveOwner("kept-1", "{\"method\":\"acp.update\"}");
        Assert.False(journal.List().Single().TranscriptKept); // running: nothing has ended

        journal.MarkExited("kept-1");
        Assert.True(journal.List().Single().TranscriptKept);
        await _store.FlushAsync();
        Assert.True(_store.Exists("acp", "kept-1"));

        Assert.True(await journal.ForgetAsync("kept-1"));
        Assert.False(_store.Exists("acp", "kept-1"));
    }

    [Fact]
    public void Journal_WithoutAStore_AnExitedChatKeepsNothing()
    {
        var journal = new AgentSessionJournal("ai");
        journal.Register("gone-1", "client-a", null, null);
        journal.MarkExited("gone-1");
        Assert.False(journal.List().Single().TranscriptKept);
    }
}
