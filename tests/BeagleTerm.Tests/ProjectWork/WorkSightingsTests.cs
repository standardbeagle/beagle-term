using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="WorkSightings"/>: which agent was on which branch, kept over a restart and bounded.</summary>
public sealed class WorkSightingsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("sightings");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _temp.Dispose();

    private string Db => Path.Combine(_temp.Path, "data", "work.db");
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private static LiveTerminal Agent(string id, string? agent = "claude", string name = "n") => new(id, name, agent, "working", default, null, null);

    [Fact]
    public async Task ASighting_OutlivesTheDaemon()
    {
        var before = new WorkSightings(Db, _time);
        Assert.True(before.IsPersistent);
        before.Record(Agent("%1"), "p", "topic");
        _time.Advance(TimeSpan.FromMinutes(5));
        before.Record(Agent("%1", name: "renamed"), "p", "topic");
        before.Record(Agent("%1"), "other", "topic");
        await before.Saved.WaitAsync(TestTimeouts.Hang);

        var seen = Assert.Single(new WorkSightings(Db, _time).Of("p"));
        Assert.Equal(new WorkSighting("%1", "p", "topic", "claude", "renamed", Now.AddMinutes(-5), Now), seen);
    }

    [Fact]
    public async Task WhatWasSeen_GoesAlong_WhenItsProjectGetsAnotherKey()
    {
        var sightings = new WorkSightings(Db, _time);
        var start = Now;
        sightings.Record(Agent("%1"), "old", "topic");
        _time.Advance(TimeSpan.FromMinutes(5));
        sightings.Record(Agent("%1"), "new", "topic");
        sightings.Record(Agent("%2"), "old", "other");
        sightings.Merges("old", new Dictionary<string, long> { ["topic"] = 7, ["other"] = 3 });
        sightings.Merges("new", new Dictionary<string, long> { ["topic"] = 5 });

        sightings.MoveProject("old", "new");
        await sightings.Saved.WaitAsync(TestTimeouts.Hang);

        foreach (var s in new[] { sightings, new WorkSightings(Db, _time) })
        {
            Assert.Empty(s.Of("old"));
            Assert.Equal([("%1", start, Now), ("%2", Now, Now)], s.Of("new").Select(x => (x.ProcessId, x.FirstSeen, x.LastSeen)));
            Assert.Empty(s.Merges("old", new Dictionary<string, long>()));
            Assert.Equal([("other", 3L), ("topic", 7L)], s.Merges("new", new Dictionary<string, long>()).OrderBy(m => m.Key).Select(m => (m.Key, m.Value)));
        }
    }

    [Fact]
    public void AShellAndADetachedHead_AreNoSighting()
    {
        var sightings = new WorkSightings(null, _time);
        sightings.Record(Agent("%1", agent: null), "p", "topic");
        sightings.Record(Agent("%2"), "p", null);
        Assert.Empty(sightings.Of("p"));
    }

    [Fact]
    public void AnAgentThatStays_IsWrittenOnceAMinute_AndTheLastSeenComesFirst()
    {
        var sightings = new WorkSightings(null, _time);
        sightings.Record(Agent("%1"), "p", "topic");
        _time.Advance(WorkSightings.TouchInterval / 2);
        sightings.Record(Agent("%2"), "p", "topic");
        sightings.Record(Agent("%1"), "p", "topic");
        Assert.Equal(["%2", "%1"], sightings.Of("p").Select(s => s.ProcessId));
        _time.Advance(WorkSightings.TouchInterval);
        sightings.Record(Agent("%1"), "p", "topic");
        Assert.Equal(["%1", "%2"], sightings.Of("p").Select(s => s.ProcessId));
    }

    [Fact]
    public async Task OverTheCap_TheLongestUnseenGoes_OnDiskToo()
    {
        var sightings = new WorkSightings(Db, _time, max: 2);
        foreach (var id in new[] { "%1", "%2", "%3" })
        {
            sightings.Record(Agent(id), "p", "topic");
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        await sightings.Saved.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["%3", "%2"], sightings.Of("p").Select(s => s.ProcessId));
        Assert.Equal(["%3", "%2"], new WorkSightings(Db, _time).Of("p").Select(s => s.ProcessId));
    }

    [Fact]
    public async Task ARecordOverTheCap_IsTrimmedWhenItIsRead()
    {
        var full = new WorkSightings(Db, _time);
        foreach (var id in new[] { "%1", "%2" })
        {
            full.Record(Agent(id), "p", "topic");
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        await full.Saved.WaitAsync(TestTimeouts.Hang);

        var smaller = new WorkSightings(Db, _time, max: 1);
        Assert.Equal("%2", Assert.Single(smaller.Of("p")).ProcessId);
        await smaller.Saved.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("%2", Assert.Single(new WorkSightings(Db, _time).Of("p")).ProcessId);
    }

    [Fact]
    public async Task TheLastMergeOfEachBranch_IsKept_OverARestart_TheLatestOnly_UpToTheCap()
    {
        static Dictionary<string, long> At(params (string Branch, long At)[] merges) => merges.ToDictionary(m => m.Branch, m => m.At);
        var before = new WorkSightings(Db, _time, maxMerges: 2);
        before.Merges("p", At(("a", 1), ("b", 5)));
        // An older read that comes later takes nothing back.
        Assert.Equal(At(("a", 7), ("b", 5)), before.Merges("p", At(("a", 7))));
        Assert.Equal(At(("a", 7), ("b", 5)), before.Merges("p", At(("a", 1))));
        Assert.Empty(before.Merges("q", At()));
        await before.Saved.WaitAsync(TestTimeouts.Hang);

        var after = new WorkSightings(Db, _time, maxMerges: 2);
        Assert.Equal(At(("a", 7), ("b", 5)), after.Merges("p", At()));
        // The earliest goes, and does not come back to push out another; what was just read is said all the same.
        Assert.Equal(At(("a", 7), ("c", 9)), after.Merges("p", At(("c", 9))));
        Assert.Equal(At(("a", 7), ("b", 5), ("c", 9)), after.Merges("p", At(("b", 5))));
        await after.Saved.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(At(("a", 7), ("c", 9)), new WorkSightings(Db, _time).Merges("p", At()));
    }

    [Fact]
    public void OneTerminal_KeepsEveryAgentItHeld()
    {
        var sightings = new WorkSightings(null, _time);
        sightings.Record(Agent("%1"), "p", "topic");
        _time.Advance(TimeSpan.FromHours(1));
        sightings.Record(Agent("%1", "codex"), "p", "topic");
        Assert.Equal([("codex", Now), ("claude", Now.AddHours(-1))], sightings.Of("p").Select(s => (s.Agent, s.FirstSeen)));
    }

    [Fact]
    public async Task WhatTheReplacedDaemonStillWrote_IsTakenIn()
    {
        var donor = new WorkSightings(Db, _time);
        donor.Record(Agent("%1"), "p", "topic");
        await donor.Saved.WaitAsync(TestTimeouts.Hang);
        var start = Now;
        var successor = new WorkSightings(Db, _time);
        _time.Advance(TimeSpan.FromMinutes(2));
        donor.Record(Agent("%1"), "p", "topic");
        donor.Record(Agent("%2"), "p", "topic");
        await donor.Saved.WaitAsync(TestTimeouts.Hang);

        successor.Reload();
        Assert.Equal([("%1", start, Now), ("%2", Now, Now)], successor.Of("p").Select(s => (s.ProcessId, s.FirstSeen, s.LastSeen)));
    }

    [Fact]
    public async Task WhatCouldNotBeSaved_IsSavedWithTheNext()
    {
        var sightings = new WorkSightings(Db, _time);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "ALTER TABLE sightings RENAME TO away";
            cmd.ExecuteNonQuery();
            sightings.Record(Agent("%1"), "p", "topic");
            await sightings.Saved.WaitAsync(TestTimeouts.Hang);
            cmd.CommandText = "ALTER TABLE away RENAME TO sightings";
            cmd.ExecuteNonQuery();
        }
        sightings.Record(Agent("%2"), "p", "topic");
        await sightings.Saved.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["%1", "%2"], new WorkSightings(Db, _time).Of("p").Select(s => s.ProcessId));
    }

    [Fact]
    public void ADatabaseThatCannotBeRead_IsLeftAlone_AndTheRecordWorksInMemory()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        File.WriteAllText(Db, new string('x', 4096));
        var sightings = new WorkSightings(Db, _time);
        Assert.False(sightings.IsPersistent);
        sightings.Record(Agent("%1"), "p", "topic");
        Assert.Single(sightings.Of("p"));
        Assert.Equal(new string('x', 4096), File.ReadAllText(Db));
    }
}
