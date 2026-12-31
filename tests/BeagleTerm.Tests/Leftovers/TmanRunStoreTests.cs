using BeagleTerm.SessionServer.Leftovers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>Whether a tman run is over, from the records in tman's store: a live run has one in <c>runs</c>, an ended one has not.</summary>
public sealed class TmanRunStoreTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("tman-store");

    private string Store => _dir.Path;

    public void Dispose() => _dir.Dispose();

    private void Record(string path)
    {
        var file = Path.Combine(Store, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}");
    }

    [Fact]
    public void ARunIsOver_OnceItsRecordIsNotAmongTheLiveOnes()
    {
        Record("runs/a1.json");
        Record("runs/done/b2.json");
        Assert.False(TmanRunStore.IsOver("a1", Store));
        Assert.True(TmanRunStore.IsOver("b2", Store));
        Assert.True(TmanRunStore.IsOver("c3", Store)); // tman forgets an ended run after an hour or a day
    }

    [Fact]
    public void WithoutAStoreOrAnId_NothingShowsThatItIsOver()
    {
        Assert.False(TmanRunStore.IsOver("a1", Store)); // no runs folder: not where tman keeps them
        Record("runs/a1.json");
        Assert.False(TmanRunStore.IsOver("", Store));
        Assert.False(TmanRunStore.IsOver("../runs/zz", Store));
        Assert.False(TmanRunStore.IsOver("b2", "relative/store"));
    }
}
