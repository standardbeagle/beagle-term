using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// The pages of posts (<see cref="PostStore"/>): the text of one that is in posts.db is read when somebody asks for it and is not
/// kept in memory; one that is not in the file stays on its post.
/// </summary>
public sealed class PostPageTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("post-pages");
    private string Db => Path.Combine(_temp.Path, "posts.db");
    public void Dispose() => _temp.Dispose();

    private static string Page(char fill, int length = PostStore.MaxPageInRow + 10) => "<p>é" + new string(fill, length) + "</p>";
    private static string HashOf(string html) => PageUploads.HashOf(Encoding.UTF8.GetBytes(html));
    private static int Bytes(string html) => Encoding.UTF8.GetByteCount(html);
    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    private static Post Notice(string key, string? html) =>
        new("", "p", "p", "update", "info", null, key, key, null, html, [], new PostFrom("t-1", "agent", null), default, default, null, null);

    private static Post Asked(PostStore store, string key, string html) => Notice(key, null) with
    {
        Kind = "action", Surface = store.InternSurface(key, "frame", "panel", Json(new { html, height = 3 }), Json(Array.Empty<object>())),
    };

    /// <summary>No post in memory holds the text of a page.</summary>
    private static void NoTextHeld(PostStore store) =>
        Assert.All(store.List(), p => Assert.True(p.Html is null && p.Surface?.UnsavedPage is null, p.Key));

    private long PagesInFile()
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pages";
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void Pages_are_opened_from_the_file_also_after_a_restart_and_their_sizes_are_known_without_them()
    {
        var (large, framed) = (Page('a'), Page('b', 100));
        var store = new PostStore(Db);
        var notice = store.Add(Notice("n", large)).Post;
        var surface = store.Add(Asked(store, "s", framed)).Post;
        store.Add(Asked(store, "s2", framed));
        var total = store.TotalBytes;

        foreach (var s in new[] { store, new PostStore(Db) })
        {
            NoTextHeld(s);
            Assert.Equal(total, s.TotalBytes);
            Assert.True(total > Bytes(large) + Bytes(framed) && total < Bytes(large) + 2 * Bytes(framed) + 3000);
            var n = s.Get(notice.Id)!;
            Assert.Equal((HashOf(large), Bytes(large), true), (n.HtmlHash, n.HtmlBytes, n.HasHtml));
            Assert.Equal(large, s.HtmlOf(n));
            Assert.Equal(large, s.PageOf(HashOf(large)));
            Assert.Equal(framed, s.PageOf(HashOf(framed)));
            Assert.Equal(framed, s.DataWithPage(s.Get(surface.Id)!.Surface!).GetProperty("html").GetString());

            var wire = Json(s.Wire(n));
            Assert.Equal(large, wire.GetProperty("html").GetString());
            Assert.Equal(large, File.ReadAllText(wire.GetProperty("htmlPath").GetString()!));
            var light = Json(s.Wire(s.Get(surface.Id)!, withHtml: false)).GetProperty("surface");
            Assert.False(light.GetProperty("data").TryGetProperty("html", out _));
            Assert.Equal(Bytes(framed), light.GetProperty("page").GetProperty("bytes").GetInt32());
            NoTextHeld(s);
        }
        Assert.Equal(2, PagesInFile());
    }

    [Fact]
    public void A_replaced_page_goes_and_the_new_one_is_read()
    {
        var store = new PostStore(Db);
        var (first, second) = (Page('a'), Page('b'));
        var was = store.Add(Notice("n", first)).Post;
        var asked = store.Add(Asked(store, "s", Page('c', 50))).Post;
        store.Add(Notice("n", second));
        store.Refresh(asked.Id, "s", store.InternSurface("s", "frame", "panel", Json(new { html = Page('d', 50) }), Json(Array.Empty<object>())));

        foreach (var s in new[] { store, new PostStore(Db) })
        {
            Assert.Null(s.PageOf(HashOf(first)));
            Assert.Equal(second, s.PageOf(HashOf(second)));
            Assert.Null(s.PageOf(HashOf(Page('c', 50))));
            Assert.Equal(Page('d', 50), s.PageOf(HashOf(Page('d', 50))));
            NoTextHeld(s);
        }
        Assert.Equal(2, PagesInFile());
        // What the user saw asked something else; the page that stands there is the same as itself, in the file or not.
        var now = store.Get(was.Id)!;
        Assert.False(now.StillAsks(was));
        Assert.True(now.StillAsks(now with { Html = second, SavedPage = null }));
    }

    [Fact]
    public void Reading_and_answering_a_post_keeps_its_page_and_removing_the_last_that_shows_it_removes_it()
    {
        var store = new PostStore(Db);
        var html = Page('a', 200);
        var (one, two, notice) = (store.Add(Asked(store, "1", html)).Post, store.Add(Asked(store, "2", html)).Post, store.Add(Notice("n", Page('b'))).Post);
        store.MarkRead([one.Id, notice.Id], null);
        store.RecordAnswer(one.Id, new PostAnswer("ok", [], null, null, "event", default));
        Assert.Equal(Page('b'), new PostStore(Db).PageOf(HashOf(Page('b'))));

        store.Forget([one.Id]);
        Assert.Equal(html, store.PageOf(HashOf(html)));
        store.Forget([two.Id]);
        store.Dismiss([notice.Id], null);
        Assert.Null(store.PageOf(HashOf(html)));
        Assert.Null(store.HtmlOf(notice with { Html = null, SavedPage = new SavedPage(HashOf(Page('b')), 1) }));
        Assert.Equal(0, PagesInFile());
    }

    /// <summary>A surface is made before its post: what becomes of the other posts with that page meanwhile does not matter.</summary>
    [Fact]
    public void A_page_whose_last_post_goes_before_the_next_with_it_is_added_is_kept()
    {
        var store = new PostStore(Db);
        var html = Page('a', 200);
        var old = store.Add(Asked(store, "old", html)).Post;
        var next = Asked(store, "next", html);
        store.Forget([old.Id]);
        Assert.Equal(0, PagesInFile());
        store.Add(next);
        Assert.Equal(html, new PostStore(Db).PageOf(HashOf(html)));
    }

    /// <summary>Asked for while posts with it come and go, a page comes whole or not at all.</summary>
    [Fact]
    public async Task A_page_asked_for_while_it_is_cleaned_up_comes_whole_or_not_at_all()
    {
        var store = new PostStore(Db);
        var html = Page('a');
        var hash = HashOf(html);
        using var over = new CancellationTokenSource();
        var (whole, none) = (0, 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(() =>
        {
            while (!over.IsCancellationRequested)
            {
                if (store.PageOf(hash) is { } got) { Assert.Equal(html, got); whole++; } else none++;
                started.TrySetResult();
            }
        });
        await started.Task.WaitAsync(TestTimeouts.Hang);
        for (var i = 0; i < 40; i++)
        {
            var post = store.Add(i % 2 == 0 ? Notice("n", html) : Asked(store, "s", html)).Post;
            Assert.Equal(html, store.PageOf(hash));
            store.Forget([post.Id]);
        }
        over.Cancel();
        await reader.WaitAsync(TestTimeouts.Hang);
        Assert.True(whole + none > 0);
        Assert.Null(store.PageOf(hash));
        Assert.Equal(0, PagesInFile());
    }

    [Fact]
    public void A_page_that_is_not_in_the_file_stays_in_memory_until_it_is()
    {
        var memory = new PostStore(null);
        var (large, framed) = (Page('a'), Page('b', 100));
        memory.Add(Notice("n", large));
        memory.Add(Asked(memory, "s", framed));
        var again = memory.Add(Asked(memory, "s2", new string(framed.AsSpan()))).Post;
        Assert.Equal(large, memory.PageOf(HashOf(large)));
        Assert.Equal(framed, memory.PageOf(HashOf(framed)));
        // One text for every post that shows it.
        Assert.Same(memory.List().Single(p => p.Key == "s").Surface!.UnsavedPage, again.Surface!.UnsavedPage);

        var store = new PostStore(Db);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            void Run(string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            Run("CREATE TRIGGER refuse BEFORE INSERT ON pages BEGIN SELECT RAISE(ABORT, 'no'); END");
            var post = store.Add(Notice("n", large)).Post;
            Assert.Equal(large, store.Get(post.Id)!.Html);
            Assert.Equal(large, store.PageOf(HashOf(large)));
            Run("DROP TRIGGER refuse");
            store.MarkRead([post.Id], null);
        }
        NoTextHeld(store);
        Assert.Equal(large, new PostStore(Db).PageOf(HashOf(large)));
    }

    [Fact]
    public void A_page_leaves_memory_only_once_the_file_has_it_as_it_is()
    {
        var (spoiled, html) = (Page('a'), Page('b'));
        var store = new PostStore(Db);
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        void Run(string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        // Something else under its name already: put right.
        Run($"INSERT INTO pages(hash, body) VALUES('{HashOf(html)}', 'x')");
        Assert.Equal(html, store.HtmlOf(store.Add(Notice("n", html)).Post));
        NoTextHeld(store);
        // What the file gives back is not what was written: the text stays.
        Run("CREATE TRIGGER spoil AFTER INSERT ON pages BEGIN UPDATE pages SET body = 'x' WHERE hash = NEW.hash; END");
        Assert.Equal(spoiled, store.Get(store.Add(Notice("s", spoiled)).Post.Id)!.Html);
    }

    /// <summary>A build that kept pages up to 1 MB in the row left them there; the rows are rewritten once no other daemon writes them.</summary>
    [Fact]
    public void A_page_an_older_build_left_in_its_row_moves_out_once_the_file_is_this_daemons()
    {
        var html = Page('a');
        var post = new PostStore(Db).Add(Notice("n", "<p>x</p>")).Post;
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE posts SET post_json = replace(post_json, $was, $html)";
            cmd.Parameters.AddWithValue("$was", JsonSerializer.Serialize("<p>x</p>").Trim('"'));
            cmd.Parameters.AddWithValue("$html", JsonSerializer.Serialize(html).Trim('"'));
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var store = new PostStore(Db);
        Assert.Equal(html, store.Get(post.Id)!.Html);
        Assert.Equal(0, PagesInFile());

        store.SettlePages();
        foreach (var s in new[] { store, new PostStore(Db) })
        {
            NoTextHeld(s);
            Assert.Equal(html, s.HtmlOf(s.Get(post.Id)!));
        }
        Assert.Equal(1, PagesInFile());
    }
}
