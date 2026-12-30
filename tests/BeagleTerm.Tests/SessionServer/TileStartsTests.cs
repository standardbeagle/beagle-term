using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What a request to start a tile's command may do (<see cref="TileStarts"/>). The requests that race are
/// tests/Statewalk/models/tile-start-race.kdl's.
/// </summary>
public class TileStartsTests : IDisposable
{
    private readonly HashSet<string> _live = [];
    private (string ProcessId, string? Instance)? _row;
    private readonly TileStarts _starts;

    public TileStartsTests() => _starts = On(new TileStarts());

    private readonly TestTempDir _temp = TestTempDir.Create("tile-starts");
    private string _dir => _temp.Path;

    public void Dispose() => _temp.Dispose();

    private TileStarts Daemon(string instance) => On(new TileStarts
    {
        Instance = instance,
        OpenFile = () =>
        {
            var db = new SqliteConnection($"Data Source={Path.Combine(_dir, "posts.db")};Pooling=False");
            db.Open();
            return db;
        },
    });

    private TileStarts On(TileStarts starts)
    {
        starts.IsLive = _live.Contains;
        starts.RowProcess = _ => _row;
        return starts;
    }

    private static IReadOnlyList<TileStarts.Key> Keys(string? tile = "t1", string? replaces = null, string? continueOf = null, bool usePty = true)
    {
        var args = new Dictionary<string, object?>();
        if (tile is not null) args["startOf"] = tile;
        if (replaces is not null) args["replaces"] = replaces;
        return TileStarts.KeysOf(JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.spawn", args))!, continueOf, usePty);
    }

    private void Run(string id, IReadOnlyList<TileStarts.Key> keys, string argv = "a", TileStarts? on = null)
    {
        var mine = (on ?? _starts).Take(keys, argv).Mine;
        Assert.NotNull(mine);
        Assert.True(mine!.Begin(id));
        _live.Add(id);
        mine.StartedAs(id);
        mine.Finish(abandoned: false);
    }

    private void End(string id, int? code = 0)
    {
        _live.Remove(id);
        _starts.Ended(id, code);
    }

    [Fact]
    public void ACommandThatEnded_IsNotStartedAgain_ForAWindowThatAsksLate()
    {
        Run("p1", Keys());
        End("p1", 3);
        var late = _starts.Take(Keys(), "a");
        Assert.Null(late.Mine);
        Assert.Equal(("p1", true, (int?)3), (late.Current!.ProcessId, late.Current.Ended, late.Current.ExitCode));
    }

    [Fact]
    public void ARestart_StartsOnce_ForEveryWindowThatSawTheSameProcessGo()
    {
        Run("p1", Keys());
        End("p1");
        Run("p2", Keys(replaces: "p1"));
        Assert.Equal("p2", _starts.Take(Keys(replaces: "p1"), "a").Current!.ProcessId);
        End("p2");
        Assert.Equal("p2", _starts.Take(Keys(replaces: "p1"), "a").Current!.ProcessId);
        Run("p3", Keys(replaces: "p2"));
    }

    /// <summary>What a desktop's shutdown ends: the restart its row does not name yet, but the row's where the row is ahead.</summary>
    [Fact]
    public void ATilesProcess_IsTheOneStartedLast_WhateverItsRowStillNames()
    {
        Assert.Equal((null, false), _starts.Of("t1"));
        Run("p1", Keys());
        Assert.Equal(("p1", false), _starts.Of("t1"));
        _row = ("p1", null);
        End("p1");
        var restart = _starts.Take(Keys(replaces: "p1"), "a").Mine!;
        Assert.Equal(("p1", true), _starts.Of("t1"));
        Assert.True(restart.Begin("p2"));
        restart.StartedAs("p2");
        restart.Finish(abandoned: false);
        Assert.Equal(("p2", false), _starts.Of("t1"));
        _row = ("p9", null);
        Assert.Equal(("p9", false), _starts.Of("t1"));
    }

    [Fact]
    public void AFailedStart_LeavesTheTileToBeStarted()
    {
        var failed = _starts.Take(Keys(), "a").Mine!;
        Assert.True(failed.Begin("p0"));
        failed.Finish(abandoned: false);
        Assert.Equal(TileStarts.Outcome.Failed, failed.Done.Result);
        Run("p1", Keys());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStartNobodyCanBeSureOf_IsNotMadeAgain_UntilItIsAskedForByName(bool byTheNextDaemon)
    {
        var first = Daemon("d1");
        var mine = first.Take(Keys(), "a").Mine!;
        Assert.True(mine.Begin("p1"));
        mine.Unsure("It may be running.");
        mine.Finish(abandoned: false);
        Assert.Equal(TileStarts.Outcome.Failed, mine.Done.Result);
        Assert.Equal("start-unsure", mine.Refusal?.Reason);

        var starts = byTheNextDaemon ? Daemon("d2") : first;
        if (byTheNextDaemon) starts.Load();
        var again = starts.Take(Keys(), "a");
        Assert.Null(again.Mine);
        Assert.Equal("p1", again.Current?.ProcessId);
        Assert.NotNull(starts.Take(Keys(replaces: "p1"), "a").Mine);
    }

    [Theory]
    [InlineData(false, TileStarts.Outcome.Abandoned)]
    [InlineData(true, TileStarts.Outcome.Failed)]
    public void AWindowThatWentAway_LeavesTheStartToAnother_OnlyWhenNothingCanHaveRun(bool reached, object outcome)
    {
        var mine = _starts.Take(Keys(), "a").Mine!;
        if (reached) Assert.True(mine.Begin("p0"));
        mine.Finish(abandoned: true);
        Assert.Equal((TileStarts.Outcome)outcome, mine.Done.Result);
    }

    /// <summary>An older window starts a tile without naming it; what it recorded on the tile's row is as good.</summary>
    [Fact]
    public void ATileAnOlderWindowStarted_IsKnownByItsRow()
    {
        _row = ("p0", "before");
        _live.Add("p0");
        Assert.Equal("p0", _starts.Take(Keys(), "a").Current!.ProcessId);
    }

    [Fact]
    public void ARowThatIsBehindTheStartMadeHere_DoesNotStartItAgain()
    {
        _row = ("p0", "before");
        Run("p1", Keys(replaces: "p0"));
        End("p1");
        Assert.Equal("p1", _starts.Take(Keys(replaces: "p0"), "a").Current!.ProcessId);
    }

    [Fact]
    public void ATileGivenAnotherProcessSince_IsRestartedFromThatOne()
    {
        Run("p1", Keys());
        End("p1");
        _row = ("pane", "before");
        Assert.NotNull(_starts.Take(Keys(replaces: "pane"), "a").Mine);
    }

    /// <summary>Every open window restarts what a server update cut off; an inline terminal names no tile.</summary>
    [Fact]
    public void AContinuedTerminal_IsRestartedOnce_AndItsFollowUpWithAnotherCommandStillRuns()
    {
        Run("p1", Keys(tile: null, continueOf: "lost"));
        Assert.Equal("p1", _starts.Take(Keys(tile: null, continueOf: "lost"), "attach").Current!.ProcessId);
        End("p1");
        Assert.Equal("p1", _starts.Take(Keys(tile: null, continueOf: "lost"), "a").Current!.ProcessId);
        Assert.NotNull(_starts.Take(Keys(tile: null, continueOf: "lost"), "attach").Mine);
    }

    /// <summary>An older window restarts a tile by what it continues only; a newer one names the tile as well.</summary>
    [Fact]
    public void AnOlderAndANewerWindow_RestartOneTileOnce()
    {
        _row = ("lost", "before");
        Run("p1", Keys(tile: null, continueOf: "lost"));
        Assert.Equal("p1", _starts.Take(Keys(replaces: "lost", continueOf: "lost"), "a").Current!.ProcessId);
    }

    [Fact]
    public void ARequestThatNamesNothing_AndAChatsRestart_AlwaysStart()
    {
        Assert.Empty(Keys(tile: null));
        Assert.Empty(Keys(continueOf: "lost", usePty: false));
    }

    [Fact]
    public void WhatWasStarted_GoesWithALiveUpgrade()
    {
        Run("p1", Keys());
        Run("p2", Keys("t2"));
        End("p2", 5);
        var sent = JsonSerializer.Serialize(new HandoverManifest { Starts = _starts.Export() }, HandoverManifest.Json);
        var next = On(new TileStarts());
        next.Import(JsonSerializer.Deserialize<HandoverManifest>(sent, HandoverManifest.Json)!.Starts);
        Assert.Equal("p1", next.Take(Keys(), "a").Current!.ProcessId);
        Assert.Equal(5, next.Take(Keys("t2"), "a").Current!.ExitCode);
        next.Import(null); // from a daemon that does not hand them over
    }

    [Fact]
    public void OnlyTheOldestThatEnded_AreForgotten()
    {
        Run("runs", Keys("first"));
        for (var i = 0; i <= TileStarts.MaxEnded; i++)
        {
            Run("p" + i, Keys("t" + i));
            End("p" + i);
        }
        Assert.Equal("runs", _starts.Take(Keys("first"), "a").Current!.ProcessId);
        Assert.NotNull(_starts.Take(Keys("t0"), "a").Mine);
        Assert.NotNull(_starts.Take(Keys("t1"), "a").Current);
    }

    /// <summary>A restarted daemon forgot what it ran; a tile whose window never recorded it looked as if it never had.</summary>
    [Fact]
    public void AfterARestart_ACommandThatRan_IsNotTakenForOneThatDidNot()
    {
        var first = Daemon("A");
        Run("cut", Keys("cut"), on: first);
        Run("over", Keys("over"), on: first);
        _live.Remove("over");
        first.Ended("over", 7);
        _live.Clear();

        var next = Daemon("B");
        next.Load();
        var cut = next.Take(Keys("cut"), "a").Current!;
        Assert.Equal(("cut", true, "A"), (cut.ProcessId, cut.Lost, cut.Instance));
        var over = next.Take(Keys("over"), "a").Current!;
        Assert.Equal((false, (int?)7), (over.Lost, over.ExitCode));
        Assert.NotNull(next.Take(Keys("never"), "a").Mine);
        // The user's restart of what was cut off.
        Assert.NotNull(next.Take(Keys("cut", replaces: "cut"), "a").Mine);
    }

    /// <summary>Killed between the start's record and its process: it may have run, so no window starts it by itself.</summary>
    [Fact]
    public void ADaemonKilledWhileItStarted_LeavesWordThatTheCommandMayHaveRun()
    {
        var first = Daemon("A");
        Assert.True(first.Take(Keys(), "a").Mine!.Begin("p1"));

        var next = Daemon("B");
        next.Load();
        var told = next.Take(Keys(), "a");
        Assert.Null(told.Mine);
        Assert.Equal(("p1", true, "A"), (told.Current!.ProcessId, told.Current.Lost, told.Current.Instance));
        Assert.NotNull(next.Take(Keys(replaces: "p1"), "a").Mine);
    }

    [Fact]
    public void AStartThatCannotBeWritten_IsRefused_AndTheTileKeepsWhatItHad()
    {
        var daemon = Daemon("A");
        Run("p1", Keys(), on: daemon);
        _live.Clear();
        daemon.Ended("p1", 4);
        var open = daemon.OpenFile;
        daemon.OpenFile = () => throw new SqliteException("disk full", 13);
        var refused = daemon.Take(Keys(replaces: "p1"), "a").Mine!;
        Assert.False(refused.Begin("p2"));
        refused.Finish(abandoned: false);
        Assert.Equal(4, daemon.Take(Keys(), "a").Current!.ExitCode);

        daemon.OpenFile = open;
        Run("p3", Keys(replaces: "p1"), on: daemon);
    }

    /// <summary>A start that failed must not read as "may have run" after a restart.</summary>
    [Fact]
    public void AFailedStart_IsTakenBackOnDisk()
    {
        var first = Daemon("A");
        var failed = first.Take(Keys(), "a").Mine!;
        Assert.True(failed.Begin("p1"));
        failed.Finish(abandoned: false);
        var next = Daemon("B");
        next.Load();
        Assert.NotNull(next.Take(Keys(), "a").Mine);
    }

    /// <summary>An older window names no tile, and an older daemon hands over no record: the tile's own session says it.</summary>
    [Fact]
    public void AProcessWhoseStartNamedNoTile_IsTheStartOfTheTileWhoseSessionItOpened()
    {
        _starts.Unnamed("t1", "p1", "a");
        _starts.Unnamed("t1", "split", "b");
        _starts.Unnamed(null, "elsewhere", "a");
        _live.UnionWith(["p1", "split"]);
        Assert.Equal("p1", _starts.Take(Keys(), "a").Current!.ProcessId);
    }

    /// <summary>What a desktop's shutdown ends of a tab's inline terminals: those no window has recorded yet.</summary>
    [Fact]
    public void AnInlineTerminal_IsItsConsoles_FromBeforeItRunsUntilItIsRecordedOrOver()
    {
        Assert.Null(_starts.StartingInline(null));
        Assert.Null(_starts.StartingInline(new string('x', 129)));
        foreach (var id in new[] { "p1", "p2" })
        {
            using var start = _starts.StartingInline("tab")!;
            Assert.True(_starts.InlineOf("tab").UnderWay);
            start.Begin(id);
            Assert.Contains(id, _starts.InlineOf("tab").ProcessIds);
            start.Keep();
        }
        Assert.Equal(["p1", "p2"], _starts.InlineOf("tab").ProcessIds);
        Assert.False(_starts.InlineOf("tab").UnderWay);
        Assert.Empty(_starts.InlineOf("other").ProcessIds);
        Assert.Null(_starts.TileOf("p1"));

        _starts.Recorded("p1");
        Assert.Equal(["p2"], _starts.InlineOf("tab").ProcessIds);
        _starts.Ended("p2", 0);
        Assert.Empty(_starts.InlineOf("tab").ProcessIds);
    }

    /// <summary>The user may have taken a recorded terminal off its desktop since: the next daemon must not find its old note.</summary>
    [Fact]
    public void AnInlineTerminalThatWasRecorded_HasNoNoteOnTheNextDaemon()
    {
        var first = Daemon("A");
        using (var start = first.StartingInline("tab")!)
        {
            start.Begin("p1");
            start.Keep();
        }
        first.Recorded("p1");
        var next = Daemon("B");
        next.Load();
        Assert.Empty(next.InlineOf("tab").ProcessIds);
    }

    /// <summary>A console on another daemon's desktop: its terminals are recorded there, so a note here would never end.</summary>
    [Fact]
    public void AConsoleOnNoDesktopHere_GetsNoNote()
    {
        _starts.HasConsole = id => id == "tab";
        Assert.Null(_starts.StartingInline("elsewhere"));
        using var here = _starts.StartingInline("tab");
        Assert.NotNull(here);
    }

    [Fact]
    public void AnInlineTerminalThatDidNotStart_LeavesNoNote()
    {
        var daemon = Daemon("A");
        using (var beside = daemon.StartingInline("tab"))
        {
            using (var failed = daemon.StartingInline("tab")!) failed.Begin("p1");
            Assert.Empty(daemon.InlineOf("tab").ProcessIds);
            Assert.True(daemon.InlineOf("tab").UnderWay);
        }
        Assert.False(daemon.InlineOf("tab").UnderWay);
        var next = Daemon("B");
        next.Load();
        Assert.Empty(next.InlineOf("tab").ProcessIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnInlineTerminalsNote_IsKnownToTheNextDaemon(bool liveUpgrade)
    {
        var first = Daemon("A");
        using (var start = first.StartingInline("tab")!)
        {
            start.Begin("p1");
            start.Keep();
        }
        var next = liveUpgrade ? On(new TileStarts()) : Daemon("B");
        if (liveUpgrade)
            next.Import(JsonSerializer.Deserialize<HandoverManifest>(
                JsonSerializer.Serialize(new HandoverManifest { Starts = first.Export() }, HandoverManifest.Json), HandoverManifest.Json)!.Starts);
        else next.Load();
        Assert.Equal(["p1"], next.InlineOf("tab").ProcessIds);
    }

    [Fact]
    public void ATileRunOnADaemonThatWent_IsKnownByItsRowAlone()
    {
        _row = ("p0", "before");
        var current = _starts.Take(Keys(), "a").Current!;
        Assert.Equal(("p0", true, "before"), (current.ProcessId, current.Lost, current.Instance));
    }

    /// <summary><c>pane.respawn</c>: a desktop that is shut down before the window has written the new process ends that one.</summary>
    [Fact]
    public void AProcessStartedInThePlaceOfAnother_IsItsTiles_BeforeTheRowSaysSo()
    {
        Run("p1", Keys());
        _row = ("p1", "A");
        _starts.Replaced("p1", "p2", "b");
        Assert.Equal("p2", _starts.Of("t1").ProcessId);
        Assert.Equal("t1", _starts.TileOf("p2"));
        Assert.Null(_starts.TileOf("p1"));
        _starts.Replaced("unknown", "p3", "b");
        Assert.Null(_starts.TileOf("p3"));
    }

    /// <summary>With no window open nobody writes the row: it names the first process however often the pane was respawned.</summary>
    [Fact]
    public void APaneRespawnedAgainAndAgain_IsItsTiles_WhicheverOfThemTheRowNames()
    {
        Run("p1", Keys());
        _row = ("p1", "A");
        const int last = TileStarts.MaxBefore + 5;
        for (var i = 1; i < last; i++) _starts.Replaced($"p{i}", $"p{i + 1}", "b");
        Assert.Equal($"p{last}", _starts.Of("t1").ProcessId);
        _row = ($"p{last - 2}", "A");
        Assert.Equal($"p{last}", _starts.Of("t1").ProcessId);
        _row = ("another", "A");
        Assert.Equal("another", _starts.Of("t1").ProcessId);
    }

    /// <summary>A crashed daemon's terminals run on, and no window was open to write the row for the pane's last respawns.</summary>
    [Fact]
    public void ARespawnedPane_IsStillItsTiles_ToTheDaemonAfterACrash()
    {
        var crashed = Daemon("A");
        Run("p1", Keys(), on: crashed);
        _row = ("p1", "A");
        crashed.Replaced("p1", "p2", "b");
        crashed.Replaced("p2", "p3", "b");

        var next = Daemon("B");
        next.Load();
        Assert.Equal("p3", next.Of("t1").ProcessId);
    }

    /// <summary>A split pane's tile is made by the window, so only its row says which one it is.</summary>
    [Fact]
    public void ARespawnedPane_IsItsRowsTile_AndIsUnderWayUntilItRuns()
    {
        _row = ("p1", "A");
        _starts.RowTile = id => id == "p1" ? "t1" : null;
        var start = _starts.Replacing("p1", "b")!;
        Assert.True(_starts.Of("t1").UnderWay);
        _starts.Replaced("p1", "p2", "b");
        start.StartedAs("p2");
        start.Finish(abandoned: false);
        Assert.Equal(("p2", false), _starts.Of("t1"));

        _starts.Replacing("p2", "b")!.Finish(abandoned: false);
        Assert.Equal(("p2", false), _starts.Of("t1"));
        Assert.Null(_starts.Replacing("nobodys", "b"));
    }

    /// <summary>
    /// Two respawns of one pane: when the first comes to nothing, the tile is still being started, for a desktop's shutdown and
    /// for a window that asks.
    /// </summary>
    [Fact]
    public async Task APaneRespawnedTwiceAtOnce_IsUnderWayUntilBothAreDone()
    {
        Run("p1", Keys());
        var first = _starts.Replacing("p1", "b")!;
        var second = _starts.Replacing("p1", "c")!;
        first.Finish(abandoned: true);
        Assert.True(_starts.Of("t1").UnderWay);

        End("p1");
        var asks = _starts.Take(Keys(replaces: "p1"), "a");
        Assert.Null(asks.Mine);
        var waits = _starts.WaitAsync(asks.Other!, CancellationToken.None);
        Assert.False(waits.IsCompleted);
        second.Finish(abandoned: true);
        Assert.Equal(TileStarts.Outcome.Abandoned, await waits.WaitAsync(TestTimeouts.Hang));
        Assert.False(_starts.Of("t1").UnderWay);
        Assert.NotNull(_starts.Take(Keys(replaces: "p1"), "a").Mine);
    }

    /// <summary>An inline terminal has no tile: its restart is known by the terminal it continues, and that one's by it.</summary>
    [Fact]
    public void WhatContinuesATerminal_IsFoundThroughEveryRestart()
    {
        static IReadOnlyList<TileStarts.Key> Continues(string id) => [new TileStarts.Key("continues:" + id, null)];
        Assert.Equal((null, false), _starts.ContinuedBy("p1"));
        Run("p2", Continues("p1"));
        Assert.Equal(("p2", false), _starts.ContinuedBy("p1"));
        Run("p3", Continues("p2"));
        var next = _starts.Take(Continues("p3"), "a").Mine!;
        Assert.Equal(("p3", true), _starts.ContinuedBy("p1"));
        next.Finish(abandoned: false);
    }
}
