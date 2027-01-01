using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;
using static BeagleTerm.Tests.Surfaces.SurfaceRpcTests;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>A surface's large page is in <c>posts.db</c> and not in memory (<see cref="PageShelf"/>, docs/states/surface-page.md).</summary>
[Collection(HeapMeasurementCollection.Name)]
public sealed class SurfacePagesOnDiskTests(ITestOutputHelper output) : IDisposable
{
    private const string Owner = "p-agent";
    private readonly TestTempDir _temp = TestTempDir.Create("surface-pages");
    private string Db => Path.Combine(_temp.Path, "posts.db");
    public void Dispose() => _temp.Dispose();

    private Rig OverFile() => NewRig(posts: new PostStore(Db));

    private static readonly object[] Choices = [new { id = "a", label = "A" }, new { id = "b", label = "B" }];

    private static async Task<JsonElement> ShowAsync(Rig rig, string html, string id = "design") =>
        Result(await CallAsync(rig, rig.Cli, "surface.post", new
        {
            id, kind = "frame", title = "Which layout?", page = await UploadAsync(rig, rig.Cli, html), data = new { step = 1 }, actions = Choices,
        }));

    /// <summary>The emitter waits, which makes the surface a question.</summary>
    private static Task AskAsync(Rig rig) =>
        CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "design", waitMs = 1 }).WaitAsync(TestTimeouts.Hang);

    private static async Task AnswerAsync(Rig rig) =>
        Result(await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = Owner, id = "design", actionId = "a" }));

    private static Task<JsonElement> CloseAsync(Rig rig) => CallAsync(rig, rig.Cli, "surface.close", new { id = "design" });

    private static SurfaceRecord Up(Rig rig) => rig.Handler.Store.Get(Owner, "design")!;

    private static async Task<string> GoneAsync(Rig rig, string hash) =>
        Reason(await CallAsync(rig, rig.Gui, "page.read", new { hash, offset = 0 }));

    private void Run(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Count(string table)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task ALargePage_IsReadFromTheFile_ByAWindowInParts_AndByAnOlderOneWhole()
    {
        var rig = OverFile();
        await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true, pages = true });
        await CallAsync(rig, rig.Stranger, "surface.list", new { subscribe = true });
        rig.Gui.Sink.SetLength(0);
        rig.Stranger.Sink.SetLength(0);
        var html = BigPage(200_000);
        await ShowAsync(rig, html);

        Assert.True(Up(rig).PageOnShelf);
        Assert.Equal(200_000, Up(rig).PageBytes);
        var light = (await NotificationAsync(rig.Gui, "surface.changed")).GetProperty("surface").GetProperty("data");
        Assert.Equal(Sha(html), light.GetProperty("page").GetProperty("hash").GetString());
        var whole = (await NotificationAsync(rig.Stranger, "surface.changed")).GetProperty("surface").GetProperty("data");
        Assert.Equal((html, 1), (whole.GetProperty("html").GetString(), whole.GetProperty("step").GetInt32()));
        var listed = Result(await CallAsync(rig, rig.Stranger, "surface.list", new { })).GetProperty("surfaces")[0].GetProperty("data");
        Assert.Equal(html, listed.GetProperty("html").GetString());
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
    }

    [Fact]
    public async Task ASmallPage_StaysInMemory_AndWritesNothing()
    {
        var rig = OverFile();
        var html = BigPage(PageShelf.MaxInMemory);
        await ShowAsync(rig, html);
        Assert.Equal(html, Up(rig).Data.GetProperty("html").GetString());
        Assert.Equal((0L, 0L), (Count("pages"), Count("page_holds")));
    }

    [Fact]
    public async Task AnUpdate_KeepsThePageOrBringsAnother_AndTheOldOneGoes()
    {
        var rig = OverFile();
        var (first, second) = (BigPage(200_000), BigPage(300_000));
        await ShowAsync(rig, first);

        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "design", data = new { step = 2 } }));
        Assert.Equal((Sha(first), 200_000, 2), (Up(rig).PageHash, Up(rig).PageBytes, Up(rig).Data.GetProperty("step").GetInt32()));
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "design", title = "Which one?" }));
        Assert.Equal(first, await ReadPageAsync(rig, rig.Gui, Sha(first)));

        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "design", page = await UploadAsync(rig, rig.Cli, second) }));
        Assert.Equal(second, await ReadPageAsync(rig, rig.Gui, Sha(second)));
        Assert.Equal("no-page", await GoneAsync(rig, Sha(first)));
        Assert.Equal((1L, 1L), (Count("pages"), Count("page_holds")));

        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "design", data = new { html = "<p>small</p>" } }));
        Assert.Equal("<p>small</p>", Up(rig).Data.GetProperty("html").GetString());
        Assert.Equal((0L, 0L), (Count("pages"), Count("page_holds")));
    }

    [Fact]
    public async Task APageStaysWithItsQuestion_AfterTheAnswerAndTheEndOfItsSurface()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        await ShowAsync(rig, html);
        await AskAsync(rig);
        var post = Assert.Single(rig.Handler.Delivery.Posts.List());
        Assert.Equal((Sha(html), 200_000), (post.Surface!.PageHash, post.Surface.PageBytes));
        Assert.Null(post.Surface.UnsavedPage);
        await AnswerAsync(rig);
        Result(await CloseAsync(rig));

        Assert.Equal("answered", rig.Handler.Delivery.Posts.Get(post.Id)!.State);
        Assert.Equal(0, Count("page_holds"));
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
        var next = OverFile();
        Assert.Equal(html, await ReadPageAsync(next, next.Gui, Sha(html)));
    }

    [Fact]
    public async Task AWithdrawnSurface_TakesItsPageAlong()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        await ShowAsync(rig, html);
        await ShowAsync(rig, html, "other");
        Result(await CloseAsync(rig));
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
        Result(await CallAsync(rig, rig.Cli, "surface.close", new { id = "other" }));
        Assert.Equal("no-page", await GoneAsync(rig, Sha(html)));
        Assert.Equal((0L, 0L), (Count("pages"), Count("page_holds")));
    }

    [Fact]
    public async Task APageThatIsGoneFromTheFile_SaysSo_AndItsQuestionIsAnswered()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        await ShowAsync(rig, html);
        await AskAsync(rig);
        Run("DELETE FROM page_holds; DELETE FROM pages");

        Assert.Equal("no-page", await GoneAsync(rig, Sha(html)));
        var listed = Result(await CallAsync(rig, rig.Stranger, "surface.list", new { })).GetProperty("surfaces")[0].GetProperty("data");
        Assert.Equal(1, listed.GetProperty("step").GetInt32());
        Assert.Single(rig.Handler.Store.ExportOwner(Owner)!.Records);
        await AnswerAsync(rig);
        Assert.Equal("answered", Assert.Single(rig.Handler.Delivery.Posts.List()).State);
    }

    [Fact]
    public async Task APageThatCannotBeSaved_StaysInMemory_UntilItIsShownAgain()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        Run("CREATE TRIGGER refuse BEFORE INSERT ON pages BEGIN SELECT RAISE(ABORT, 'no'); END");
        await ShowAsync(rig, html);
        Assert.False(Up(rig).PageOnShelf);
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
        Assert.Equal(0, Count("page_holds"));

        Run("DROP TRIGGER refuse");
        await ShowAsync(rig, html);
        Assert.True(Up(rig).PageOnShelf);
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
    }

    /// <summary>What is written is read back before the text leaves memory.</summary>
    [Fact]
    public async Task APageThatDoesNotReadBackAsWritten_StaysInMemory()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        Run("CREATE TRIGGER spoil AFTER INSERT ON pages BEGIN UPDATE pages SET body = 'x' WHERE hash = NEW.hash; END");
        await ShowAsync(rig, html);
        Assert.False(Up(rig).PageOnShelf);
        Assert.Equal((0L, 0L), (Count("pages"), Count("page_holds")));
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
    }

    [Fact]
    public async Task APageOfAQuestionThatCouldNotBeSaved_StaysOnItsPost()
    {
        var rig = OverFile();
        var html = BigPage(200_000);
        await ShowAsync(rig, html);
        Run("CREATE TRIGGER refuse BEFORE INSERT ON posts BEGIN SELECT RAISE(ABORT, 'no'); END");
        await AskAsync(rig);
        Result(await CloseAsync(rig));
        Assert.Equal(0, Count("page_holds"));
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
    }

    /// <summary>The user closes it while its terminal's update, which leaves the page as it is, is on the way.</summary>
    [Fact]
    public async Task AnUpdateOfASurfaceThatClosedMeanwhile_DoesNotBringItBackWithoutItsPage()
    {
        var rig = OverFile();
        await ShowAsync(rig, BigPage(200_000));
        var (read, store) = (Up(rig), rig.Handler.Store);
        store.Remove(Owner, "design", "dismissed");
        Assert.Equal(SurfaceStore.PutResult.PageGone, store.PutAndGet(read with { Title = "late" }, update: true).Result);
        Assert.Empty(store.List());

        await ShowAsync(rig, BigPage(300_000));
        Assert.Equal(SurfaceStore.PutResult.PageGone, store.PutAndGet(read with { Title = "late" }, update: true).Result);
        Assert.Equal((Sha(BigPage(300_000)), "Which layout?"), (Up(rig).PageHash, Up(rig).Title));
        Assert.Equal((1L, 1L), (Count("pages"), Count("page_holds")));
    }

    [Fact]
    public async Task AQuestionOpenedOverAPageReplacedMeanwhile_ShowsThePageThatStandsThere()
    {
        var rig = OverFile();
        var (first, second) = (BigPage(200_000), BigPage(300_000));
        await ShowAsync(rig, first);
        var read = Up(rig);
        await ShowAsync(rig, second);
        rig.Handler.Delivery.Opened(read, null, null, null);
        Assert.Equal(Sha(second), Assert.Single(rig.Handler.Delivery.Posts.List()).Surface!.PageHash);
        rig.Handler.Delivery.Refreshed(read);
        Assert.Equal(Sha(second), Assert.Single(rig.Handler.Delivery.Posts.List()).Surface!.PageHash);
    }

    [Fact]
    public async Task AnAnswerStays_WhenThePageMovesToTheFileLater()
    {
        var rig = OverFile();
        Run("CREATE TRIGGER refuse BEFORE INSERT ON pages BEGIN SELECT RAISE(ABORT, 'no'); END");
        await ShowAsync(rig, BigPage(200_000));
        await AnswerAsync(rig);
        Assert.Equal("a", Up(rig).Chosen?.ActionId);
        Run("DROP TRIGGER refuse");
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "design", state = "stale" }));
        Assert.True(Up(rig).PageOnShelf);
        Assert.Equal("a", Up(rig).Chosen?.ActionId);
    }

    /// <summary>It was missing when it was first held, and came with a post since: the next hold is in the file too.</summary>
    [Fact]
    public void APageHeldBeforeItWasThere_IsHeldInTheFileOnceItIs()
    {
        var shelf = new PostStore(Db).Pages;
        var html = BigPage(200_000);
        shelf.Hold(Sha(html));
        Run($"INSERT INTO pages(hash, body) VALUES('{Sha(html)}', '{html}')");
        Assert.True(shelf.Hold(Sha(html), html));
        Run("DELETE FROM pages");
        Assert.Equal(html, shelf.Read(Sha(html)));
        shelf.LetGo(Sha(html));
        Assert.Equal(1, Count("pages"));
        shelf.LetGo(Sha(html));
        Assert.Equal(0, Count("pages"));
    }

    /// <summary>During a live upgrade two daemons have the file open, and the older may be of a build that knows no holds.</summary>
    [Fact]
    public async Task ALiveUpgrade_NeitherDaemonTakesThePageFromTheOther()
    {
        const string olderCleanUp = "DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM posts WHERE page_hash IS NOT NULL)";
        var html = BigPage(200_000);
        var donor = OverFile();
        await ShowAsync(donor, html);
        var handed = donor.Handler.Store.ExportOwner(Owner)!;
        // Whole, as a successor of an older build takes it.
        Assert.Equal(html, Assert.Single(handed.Records).Data.GetProperty("html").GetString());

        // One that falls back: what it let go is still the donor's.
        var failed = OverFile();
        Assert.Equal(1, failed.Handler.Store.ImportOwner(handed));
        Assert.True(failed.Handler.Store.Remove(Owner, "design", "fell back"));
        Run(olderCleanUp);
        Assert.Equal(html, await ReadPageAsync(donor, donor.Gui, Sha(html)));

        var posts = new PostStore(Db);
        var successor = NewRig(posts: posts);
        Assert.Equal(1, successor.Handler.Store.ImportOwner(handed));
        Assert.True(Up(successor).PageOnShelf);
        donor.Handler.Store.Remove(Owner, "design", "ended");
        Run(olderCleanUp);
        Assert.Equal(html, await ReadPageAsync(successor, successor.Gui, Sha(html)));
        posts.SettlePages();
        Assert.Equal(html, await ReadPageAsync(successor, successor.Gui, Sha(html)));
        Result(await CloseAsync(successor));
        Assert.Equal(0, Count("pages"));
    }

    [Fact]
    public async Task WhatADaemonThatDiedHeld_GoesOnceTheNextHasTheFileToItself()
    {
        await ShowAsync(OverFile(), BigPage(200_000));
        var next = new PostStore(Db);
        Assert.Equal(1, Count("pages"));
        next.SettlePages();
        Assert.Equal((0L, 0L), (Count("pages"), Count("page_holds")));
    }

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
        Assert.True(Count("pages") == 3 && rig.Handler.Store.List().All(r => r.PageOnShelf));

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
