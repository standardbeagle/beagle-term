using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>What the engine promises around the decision: an answer in bounded time, and visits and setting kept.</summary>
public sealed class SmartCdEngineTests : IDisposable
{
    private readonly TestTempDir _root = TestTempDir.Create("smartcd-engine");
    private string Record => Path.Combine(_root.Path, "smart-cd.json");

    public void Dispose() => _root.Dispose();

    private string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root.Path, .. parts])).FullName;

    private static SmartCdFoldersAbove NothingAbove => new(_ => false) { Levels = 0 };

    [Fact]
    public async Task ADeadDisk_HoldsACdOnlyForTheLimit_AndOnlySoManyLookupsWaitForIt()
    {
        using var answers = new ManualResetEventSlim();
        using var asked = new SemaphoreSlim(0);
        var time = new FakeTimeProvider();
        // The visited folder is on the dead mount: asking whether it still exists does not come back.
        bool Hangs(string _)
        {
            asked.Release();
            answers.Wait(TestTimeouts.Hang);
            return true;
        }
        var store = new FrecencyStore(null, time, Hangs);
        store.Add(Path.Combine(_root.Path, "mount", "notes"));
        using var engine = new SmartCdEngine(store, () => null, home: "/nohome", time, _ => true, NothingAbove);
        try
        {
            for (var i = 0; i < SmartCdEngine.MaxLookups; i++)
            {
                // The runspace's thread only waits; the look at the disk is another's.
                var resolving = engine.ResolveAsync(["notes"], _root.Path, interactive: false, CancellationToken.None);
                Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
                Assert.False(resolving.IsCompleted);
                time.Advance(engine.ResolveLimit);
                Assert.Equal(SmartCdVerdict.None, (await resolving.WaitAsync(TestTimeouts.Hang)).Verdict);
            }
            // Every place is taken: the next cd is answered at once.
            Assert.True(engine.ResolveAsync(["notes"], _root.Path, false, CancellationToken.None).IsCompleted);
        }
        finally { answers.Set(); }
    }

    [Fact]
    public async Task TabHeldByADeadDisk_LeavesTheCdsTheirPlaces()
    {
        var cwd = Dir("work", "core", "dev-setup");
        var personal = Dir("work", "personal");
        using var answers = new ManualResetEventSlim();
        using var asked = new SemaphoreSlim(0);
        var time = new FakeTimeProvider();
        var store = new FrecencyStore(null, time, _ =>
        {
            asked.Release();
            return answers.Wait(TestTimeouts.Hang);
        });
        store.Add(Path.Combine(_root.Path, "mount", "notes"));
        using var engine = new SmartCdEngine(store, () => null, home: "/nohome", time, _ => true,
            new SmartCdFoldersAbove { Limit = TestTimeouts.Hang, Levels = 3 });
        try
        {
            for (var i = 0; i < SmartCdEngine.MaxLookups; i++)
            {
                var listing = engine.CandidatesAsync(["notes"], null, 9, CancellationToken.None);
                Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
                time.Advance(engine.LookupLimit);
                Assert.Empty(await listing.WaitAsync(TestTimeouts.Hang));
            }
            Assert.True(engine.CandidatesAsync(["notes"], null, 9, CancellationToken.None).IsCompleted);
            Assert.True(engine.LookupForOtherHostAsync(["notes"], CancellationToken.None).IsCompleted);
            var r = await engine.ResolveAsync(["personal"], cwd, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.Equal((SmartCdVerdict.Go, personal), (r.Verdict, r.Target?.Path));
        }
        finally { answers.Set(); }
    }

    [Fact]
    public async Task AFolderAbove_IsGoneTo_WithoutWaitingForOtherHosts()
    {
        var cwd = Dir("work", "core", "dev-setup");
        var personal = Dir("work", "personal");
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => null, home: "/nohome",
            foldersAbove: new SmartCdFoldersAbove { Limit = TestTimeouts.Hang, Levels = 3 })
        { ResolveLimit = TestTimeouts.Hang, LookupLimit = TestTimeouts.Hang };
        var never = new TaskCompletionSource<IReadOnlyList<SmartCdRemoteHost>>();
        engine.OtherHosts = (_, _) => never.Task;
        var r = await engine.ResolveAsync(["personal"], cwd, interactive: false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal((SmartCdVerdict.Go, personal), (r.Verdict, r.Target?.Path));
    }

    /// <summary>A live upgrade's successor reads the file next: every visit noted by then has to be in it.</summary>
    [Fact]
    public void SaveVisits_WaitsForTheQueue_NotOnlyForTheFile()
    {
        using var mayRecord = new ManualResetEventSlim();
        using var engine = new SmartCdEngine(new FrecencyStore(Record), () => null, home: "/nohome",
            directoryExists: _ => mayRecord.Wait(TestTimeouts.Hang));
        var visits = Enumerable.Range(0, 5).Select(i => Path.Combine(_root.Path, $"v{i}")).ToList();
        foreach (var v in visits) engine.NoteVisit(v);
        Assert.False(engine.SaveVisits(TimeSpan.FromMilliseconds(50)));
        mayRecord.Set();
        Assert.True(engine.SaveVisits(TestTimeouts.Hang));
        var successor = new FrecencyStore(Record);
        Assert.All(visits, v => Assert.True(successor.ScoreOfPath(v) > 0, v));
    }

    [Fact]
    public void AZoxideThatHangs_KeepsNoVisitOutOfTheSavedRecord()
    {
        using var zoxideAnswers = new ManualResetEventSlim();
        using var engine = new SmartCdEngine(new FrecencyStore(Record), () =>
        {
            zoxideAnswers.Wait(TestTimeouts.Hang);
            return null;
        }, home: "/nohome");
        try
        {
            var visits = Enumerable.Range(0, 5).Select(i => Dir($"v{i}")).ToList();
            foreach (var v in visits) engine.NoteVisit(v);
            Assert.True(engine.WaitForVisits(TestTimeouts.Hang));
            Assert.True(engine.Store.Flush(TestTimeouts.Hang));
            Assert.True(engine.SaveVisits(TimeSpan.FromMilliseconds(50)));
            Assert.True(engine.SaveVisits(TestTimeouts.Hang, waitForZoxide: false)); // a handover: returns while zoxide hangs
            var successor = new FrecencyStore(Record);
            Assert.All(visits, v => Assert.True(successor.ScoreOfPath(v) > 0, v));
        }
        finally { zoxideAnswers.Set(); }
    }

    [Fact]
    public async Task TurnedOff_ZoxideIsNotToldOfTheVisitsStillQueued()
    {
        using var asked = new SemaphoreSlim(0);
        using var answers = new ManualResetEventSlim();
        var time = new FakeTimeProvider();
        var looks = 0;
        using var engine = new SmartCdEngine(new FrecencyStore(null), () =>
        {
            Interlocked.Increment(ref looks);
            asked.Release();
            answers.Wait(TestTimeouts.Hang);
            return null;
        }, home: "/nohome", time: time);
        try
        {
            engine.NoteVisit(Dir("first"));
            Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
            engine.NoteVisit(Dir("second"));
            Assert.True(engine.WaitForVisits(TestTimeouts.Hang));
            engine.Mode = SmartCdMode.Off;
            time.Advance(TimeSpan.FromMinutes(1)); // the next visit told would look for zoxide again
        }
        finally { answers.Set(); }
        Assert.True(engine.SaveVisits(TestTimeouts.Hang));
        Assert.Equal(1, Volatile.Read(ref looks));
    }

    [Fact]
    public void AVisitDroppedFromAFullQueue_IsNotWaitedFor()
    {
        using var mayRecord = new ManualResetEventSlim();
        using var engine = new SmartCdEngine(new FrecencyStore(null), () => null, home: "/nohome",
            directoryExists: _ => mayRecord.Wait(TestTimeouts.Hang));
        for (var i = 0; i < 300; i++) engine.NoteVisit(Path.Combine(_root.Path, $"v{i}"));
        mayRecord.Set();
        Assert.True(engine.WaitForVisits(TestTimeouts.Hang));
        Assert.True(engine.Store.ScoreOfPath(Path.Combine(_root.Path, "v299")) > 0);
    }

    /// <summary>A daemon that starts again sees visits before a window connects and sends the setting.</summary>
    [Fact]
    public void Off_IsKeptForTheNextDaemon()
    {
        var visited = Dir("visited");
        using (var engine = new SmartCdEngine(new FrecencyStore(Record), () => null, home: "/nohome"))
        {
            Assert.Equal(SmartCdMode.On, engine.Mode);
            engine.ApplySetting(SmartCdEngine.ModeOff);
            Assert.True(engine.SaveVisits(TestTimeouts.Hang));
        }
        using (var next = new SmartCdEngine(new FrecencyStore(Record), () => null, home: "/nohome"))
        {
            Assert.Equal(SmartCdMode.Off, next.Mode);
            next.NoteVisit(visited);
            Assert.True(next.WaitForVisits(TestTimeouts.Hang));
            Assert.Equal(0, next.Store.Count);
            next.ApplySetting("nonsense");
            Assert.Equal(SmartCdMode.Off, next.Mode);
            next.ApplySetting(SmartCdEngine.ModeOn);
            Assert.True(next.SaveVisits(TestTimeouts.Hang));
        }
        using var last = new SmartCdEngine(new FrecencyStore(Record), () => null, home: "/nohome");
        Assert.Equal(SmartCdMode.On, last.Mode);
    }
}
