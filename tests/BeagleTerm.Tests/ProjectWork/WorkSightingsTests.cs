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
    public void ASighting_OutlivesTheDaemon()
    {
        var before = new WorkSightings(Db, _time);
        Assert.True(before.IsPersistent);
        before.Record(Agent("%1"), "p", "topic");
        _time.Advance(TimeSpan.FromMinutes(5));
        before.Record(Agent("%1", name: "renamed"), "p", "topic");
        before.Record(Agent("%1"), "other", "topic");

        var seen = Assert.Single(new WorkSightings(Db, _time).Of("p"));
        Assert.Equal(new WorkSighting("%1", "p", "topic", "claude", "renamed", Now.AddMinutes(-5), Now), seen);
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
    public void OverTheCap_TheLongestUnseenGoes_OnDiskToo()
    {
        var sightings = new WorkSightings(Db, _time, max: 2);
        foreach (var id in new[] { "%1", "%2", "%3" })
        {
            sightings.Record(Agent(id), "p", "topic");
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(["%3", "%2"], sightings.Of("p").Select(s => s.ProcessId));
        Assert.Equal(["%3", "%2"], new WorkSightings(Db, _time).Of("p").Select(s => s.ProcessId));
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
