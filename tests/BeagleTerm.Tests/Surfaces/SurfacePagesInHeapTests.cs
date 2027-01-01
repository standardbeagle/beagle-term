using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Xunit;
using Xunit.Abstractions;
using static BeagleTerm.Tests.Surfaces.SurfacePagesOnDiskTests;
using static BeagleTerm.Tests.Surfaces.SurfaceRpcTests;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>What large pages take in memory. Alone in its class, because it runs while nothing else does; the rest is in <see cref="SurfacePagesOnDiskTests"/>.</summary>
[Collection(HeapMeasurementCollection.Name)]
public sealed class SurfacePagesInHeapTests(ITestOutputHelper output) : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("surface-heap");
    private string Db => Path.Combine(_temp.Path, "posts.db");
    public void Dispose() => _temp.Dispose();

    private Rig OverFile() => NewRig(posts: new PostStore(Db));

    /// <summary>Three open question pages of 15 MB take no room in the heap, before and after a live upgrade.</summary>
    [Fact]
    public async Task LargePages_AreNotInTheHeap_AlsoAfterALiveUpgrade()
    {
        const long few = 5_000_000;
        // One such page beforehand, shown, read and closed: .NET's shared array pool keeps one buffer of 16 MB from it for reuse,
        // however many pages follow, and gives it back after a while without use.
        var rig = OverFile();
        await ShowAndReadAsync(rig, 15_000_000, 1);
        Assert.True(rig.Handler.Store.Remove(Owner, "q0", "done"));
        var without = Heap();

        await ShowAndReadAsync(rig, 15_000_000, 3);
        var with = Heap();
        Assert.True(Count(Db, "pages") == 3 && rig.Handler.Store.List().All(r => r.PageOnShelf));

        rig = HandOver(rig);
        var after = Heap();
        output.WriteLine($"without {without:N0}, with three {with:N0} (+{with - without:N0}), after the upgrade {after:N0} (+{after - without:N0})");
        Assert.InRange(with - without, long.MinValue, few);
        Assert.InRange(after - without, long.MinValue, few);
        foreach (var r in rig.Handler.Store.List()) Assert.Equal(r.PageHash, Sha(await ReadPageAsync(rig, rig.Gui, r.PageHash!)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ShowAndReadAsync(Rig rig, int bytes, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var html = $"<h1>{i}</h1><img src=\"data:image/png;base64," + Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes / 4 * 3)) + "\">";
            await ShowAsync(rig, html, "q" + i);
            Assert.Equal(Sha(html), Sha(await ReadPageAsync(rig, rig.Gui, Sha(html))));
        }
        foreach (var p in new[] { rig.Cli, rig.Gui }) { p.Sink.SetLength(0); p.Sink.Capacity = 0; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Rig HandOver(Rig donor)
    {
        var next = OverFile();
        Assert.Equal(3, next.Handler.Store.ImportOwner(donor.Handler.Store.ExportOwner(Owner)!));
        return next;
    }

    private static long Heap()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
