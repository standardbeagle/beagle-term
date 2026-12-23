using BeagleTerm.SessionServer.SmartCd;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>The built-in frecency record follows zoxide's scoring, matching and aging, and stays bounded.</summary>
public class FrecencyStoreTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\w" : "/w";
    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    private static (FrecencyStore Store, FakeTimeProvider Time) NewStore(string? path = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        return (new FrecencyStore(path, time, _ => true), time);
    }

    [Fact]
    public void Score_IsRankAgedByRecency_AsZoxide()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        FrecencyStore.Entry At(TimeSpan ago) => new(P("a"), 10, now - ago);
        Assert.Equal(40, FrecencyStore.ScoreOf(At(TimeSpan.FromMinutes(30)), now));
        Assert.Equal(20, FrecencyStore.ScoreOf(At(TimeSpan.FromHours(5)), now));
        Assert.Equal(5, FrecencyStore.ScoreOf(At(TimeSpan.FromDays(3)), now));
        Assert.Equal(2.5, FrecencyStore.ScoreOf(At(TimeSpan.FromDays(30)), now));
    }

    [Fact]
    public void Add_AddsOneToTheRank_AndTheMostVisitedRanksFirst()
    {
        var (store, _) = NewStore();
        store.Add(P("code", "agnt"));
        store.Add(P("code", "agnt"));
        store.Add(P("old", "agnt"));
        var matches = store.Query(["agnt"]);
        Assert.Equal([P("code", "agnt"), P("old", "agnt")], matches.Select(m => m.Path));
        Assert.Equal(8, matches[0].Score); // rank 2, visited this hour
    }

    [Fact]
    public void Recency_BeatsAnOlderHigherRank()
    {
        var (store, time) = NewStore();
        for (var i = 0; i < 3; i++) store.Add(P("old", "proj"));
        time.Advance(TimeSpan.FromDays(10));
        store.Add(P("new", "proj"));
        // old: rank 3 / 4 = 0.75; new: rank 1 * 4 = 4.
        Assert.Equal(P("new", "proj"), store.Query(["proj"])[0].Path);
    }

    [Theory]
    [InlineData("agnt", true)]
    [InlineData("AGNT", true)]
    [InlineData("core agnt", true)]
    [InlineData("agnt core", false)]   // order matters
    [InlineData("work", false)]        // the last keyword must be in the last component
    [InlineData("ag", true)]
    [InlineData("w ag", true)]
    public void Matches_FollowsZoxide(string keywords, bool expected)
    {
        var path = P("work", "core", "agnt");
        var lowered = keywords.Split(' ').Select(k => k.ToLowerInvariant()).ToArray();
        Assert.Equal(expected, FrecencyStore.Matches(path, lowered));
    }

    [Fact]
    public void Query_NeverOffersTheCurrentDirectory_NorOneThatIsGone()
    {
        var time = new FakeTimeProvider();
        var gone = P("gone", "proj");
        var store = new FrecencyStore(null, time, p => p != gone);
        store.Add(P("here", "proj"));
        store.Add(P("there", "proj"));
        store.Add(gone);
        var matches = store.Query(["proj"], exclude: P("here", "proj"));
        Assert.Equal([P("there", "proj")], matches.Select(m => m.Path));
        Assert.Equal(2, store.Count); // the vanished directory is forgotten, as zoxide does
    }

    [Fact]
    public void Aging_ScalesTheTotalBelowMaxAge_AndForgetsWhatFallsUnderOne()
    {
        var (store, _) = NewStore();
        store.Add(P("once"));
        for (var i = 0; i < FrecencyStore.MaxAge; i++) store.Add(P("often"));
        Assert.True(store.TotalRank <= FrecencyStore.MaxAge, $"total {store.TotalRank}");
        Assert.Equal(0, store.ScoreOfPath(P("once")));
        Assert.True(store.ScoreOfPath(P("often")) > 0);
    }

    [Fact]
    public void Count_IsBounded_TheLowestScoredGoFirst()
    {
        var (store, time) = NewStore();
        store.Add(P("keeper"));
        store.Add(P("keeper"));
        for (var i = 0; i < FrecencyStore.MaxEntries + 50; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            store.Add(P($"d{i}"));
        }
        Assert.Equal(FrecencyStore.MaxEntries, store.Count);
        Assert.True(store.ScoreOfPath(P("keeper")) > 0);
    }

    [Theory]
    [InlineData("relative/dir")]
    [InlineData("")]
    [InlineData("   ")]
    public void Add_IgnoresWhatIsNotAFullPath(string path)
    {
        var (store, _) = NewStore();
        store.Add(path);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Persists_AcrossARestart()
    {
        using var dir = TestTempDir.Create("smartcd-store");
        var file = Path.Combine(dir.Path, "smart-cd.json");
        var (store, _) = NewStore(file);
        store.Add(P("kept"));
        store.Add(P("kept"));
        Assert.True(store.Flush(TestTimeouts.Hang));
        var (reloaded, _) = NewStore(file);
        Assert.Equal(1, reloaded.Count);
        Assert.Equal(8, reloaded.ScoreOfPath(P("kept")));
    }

    [Fact]
    public void OnceAnotherDaemonKeepsTheFile_ItIsNotWrittenAgain()
    {
        using var dir = TestTempDir.Create("smartcd-store");
        var file = Path.Combine(dir.Path, "smart-cd.json");
        var (donor, _) = NewStore(file);
        donor.Add(P("before"));
        Assert.True(donor.Flush(TestTimeouts.Hang));
        var (successor, _) = NewStore(file);
        Assert.True(donor.Freeze(TestTimeouts.Hang));
        successor.Add(P("after"));
        Assert.True(successor.Flush(TestTimeouts.Hang));
        donor.Add(P("late"));
        donor.Setting = SmartCdEngine.ModeOff;
        Assert.True(donor.Flush(TestTimeouts.Hang));

        var (reloaded, _) = NewStore(file);
        Assert.Equal(2, reloaded.Count);
        Assert.True(reloaded.ScoreOfPath(P("after")) > 0);
        Assert.Null(reloaded.Setting);
    }

    /// <summary>The cases of tests/Statewalk/models/checked/smart-cd-record-handover.kdl on the store itself.</summary>
    [Fact]
    public void ASaveUnderWayAtTheHandover_IsGivenUp_AndMadeAgainWhenTheHandoverFails()
    {
        using var dir = TestTempDir.Create("smartcd-store");
        var file = Path.Combine(dir.Path, "smart-cd.json");
        using var staged = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var (donor, _) = NewStore(file);
        donor.StagedForTests = () => { staged.Set(); goOn.Wait(TestTimeouts.Hang); };
        donor.Add(P("late"));
        Assert.True(staged.Wait(TestTimeouts.Hang));
        Assert.False(donor.Freeze(TimeSpan.FromMilliseconds(10))); // the disk holds the save
        var successor = """{"version":1,"entries":[{"path":"/successor","rank":3,"lastAccessed":"2026-12-01T12:00:00Z"}]}""";
        File.WriteAllText(file, successor);
        goOn.Set();
        Assert.True(donor.Flush(TestTimeouts.Hang));
        Assert.Equal(successor, File.ReadAllText(file));
        Assert.Equal([file], Directory.GetFiles(dir.Path)); // no stage is left behind

        donor.Add(P("meanwhile"));
        donor.Thaw();
        Assert.True(donor.Flush(TestTimeouts.Hang));
        var (reloaded, _) = NewStore(file);
        Assert.True(reloaded.ScoreOfPath(P("late")) > 0);
        Assert.True(reloaded.ScoreOfPath(P("meanwhile")) > 0);
    }

    [Fact]
    public void AnOversizedOrUnreadableFile_IsReadAsEmpty()
    {
        using var dir = TestTempDir.Create("smartcd-store");
        var big = Path.Combine(dir.Path, "big.json");
        File.WriteAllText(big, new string(' ', (int)FrecencyStore.MaxBytes + 1));
        Assert.Equal(0, NewStore(big).Store.Count);
        var junk = Path.Combine(dir.Path, "junk.json");
        File.WriteAllText(junk, "{not json");
        Assert.Equal(0, NewStore(junk).Store.Count);
    }
}
