using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.ProjectWork;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>What only the user can do at a place outside BeagleTerm: what is taken as one, how a run is read, and what the window may do.</summary>
public sealed partial class PostTests
{
    private const string RunUrl = "https://github.com/acme/web/actions/runs/7";

    private static Post Errand(PostStore store, string url = RunUrl, DateTime? until = null) =>
        store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "Approve 1.4", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Demand: "blocked") { Errand = new PostErrand(url, until) }).Item1;

    [Theory]
    [InlineData("in_progress", null, 0, false, "waiting")] // The run has not come to its approval yet.
    [InlineData("waiting", null, 1, false, "waiting")]
    [InlineData("waiting", null, 0, true, "done")] // Approved, and now a wait timer runs.
    [InlineData("completed", "action_required", 0, false, "waiting")] // "Approve and run".
    [InlineData("in_progress", null, 1, false, "waiting")] // Another of its jobs still works.
    [InlineData("in_progress", null, 0, true, "done")]
    [InlineData("completed", "success", 0, false, "done")]
    [InlineData("completed", "failure", 0, true, "failed")]
    [InlineData("completed", "cancelled", 0, false, "failed")]
    public void A_run_says_itself_how_its_approval_stands(string status, string? conclusion, int approvals, bool asked, string expected)
    {
        var next = ErrandWatch.Judge(new PostErrand(RunUrl, Asked: asked), status, conclusion, approvals);
        Assert.Equal(expected, next?.State ?? "done");
        Assert.True(next is null || next.Watched);
    }

    [Fact]
    public async Task It_waits_through_reading_clearing_and_dismissing_until_its_place_says_it_is_done()
    {
        var store = new PostStore(null, _time) { IsLive = _ => false };
        var status = "waiting";
        var attempt = 1;
        var gh = new GitHubReposTests.Gh { Instead = args => new CliAnswer(!args[^1].EndsWith("/pending_deployments", StringComparison.Ordinal)
            ? $$"""{"status":"{{status}}","run_attempt":{{attempt}}}""" : status == "waiting" ? """[{"reviewers":[{"type":"User"}]}]""" : "[]", "", 0) };
        using var watch = new ErrandWatch(store, gh, _time);
        var id = Errand(store).Id;
        Post Now() => store.Get(id)!;

        await watch.LookAsync(default);
        Assert.True(Now().Errand is { Watched: true, Asked: true });
        store.MarkRead([id], null);
        store.MarkRead([id], null, clear: true);
        store.Dismiss([id], null);
        Assert.False(store.ErrandDone(id)); // The place says it, not the user.
        Assert.True(store.NeedsYou(Now()) && !store.Cleared(Now()));

        store.Snooze([id], In(1));
        Assert.False(store.NeedsYou(Now()));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.True(store.NeedsYou(Now()));

        // Run again, it has yet to come to its approval; until then the user may say that it is done.
        (status, attempt) = ("in_progress", 2);
        await watch.LookAsync(default);
        Assert.True(Now().Errand is { Watched: true, Asked: false, Tells: false });
        status = "waiting";
        await watch.LookAsync(default);
        status = "in_progress";
        await watch.LookAsync(default);
        Assert.Null(store.Get(id));
        // It only ever reads.
        Assert.Equal(["api", "--hostname", "github.com", "--method", "GET"], gh.Last.Take(5));
    }

    [Fact]
    public async Task One_that_runs_out_or_whose_place_cannot_be_read_is_the_users_to_end()
    {
        var store = new PostStore(null, _time);
        using var watch = new ErrandWatch(store, new GitHubReposTests.Gh { Installed = false }, _time);
        var late = Errand(store, "https://example.com/sign-in", In(1)).Id;
        var unread = Errand(store).Id;
        await watch.LookAsync(default);
        Assert.False(store.Get(unread)!.Errand!.Watched);
        Assert.True(store.ErrandDone(unread));
        Assert.Null(store.Get(unread));

        store.MarkRead([late], null);
        _time.Advance(TimeSpan.FromHours(1));
        await watch.LookAsync(default);
        var ended = store.Get(late)!;
        Assert.Equal((PostErrand.RanOut, null), (ended.Errand!.State, ended.ReadAt));
        Assert.True(store.NeedsYou(ended));
        Assert.False(store.ErrandDone(late));
        store.Dismiss([late], null);
        Assert.Null(store.Get(late));
    }

    [Fact]
    public void A_look_says_nothing_about_an_errand_posted_in_its_place_meanwhile()
    {
        var store = new PostStore(null, _time);
        var looked = Errand(store);
        Assert.True(store.ErrandSeen(looked.Id, looked.Errand!, looked.Errand! with { Until = In(2) }));
        Assert.False(store.ErrandSeen(looked.Id, looked.Errand!, null));
        Assert.True(store.NeedsYou(store.Get(looked.Id)!));
    }

    [Fact]
    public async Task Posting_one_takes_a_title_and_an_https_address_and_nothing_to_answer()
    {
        var rig = NewRig();
        var cwd = Repo("app");
        Task<JsonElement> Post(object errand, string? title = "Approve 1.4", object? actions = null, string? demand = null) =>
            CallAsync(rig, rig.Agent, "post.post", new { project = cwd, title, body = "b", errand, actions, demand });

        var post = Result(await Post(new { url = RunUrl })).GetProperty("post");
        Assert.Equal(("action", "blocked"), (post.GetProperty("kind").GetString(), post.GetProperty("demand").GetString()));
        Assert.Equal((RunUrl, "waiting"), (post.GetProperty("errand").GetProperty("url").GetString(), post.GetProperty("errand").GetProperty("state").GetString()));
        Assert.True(post.GetProperty("needsYou").GetBoolean());
        Assert.False(post.GetProperty("answerable").GetBoolean());

        foreach (var url in new[] { "http://example.com/", "https://github.com@example.com/", "javascript:alert(1)", "https://a b/", "" })
            Assert.True((await Post(new { url })).TryGetProperty("error", out _), url);
        Assert.True((await Post(new { url = RunUrl, until = "2020-01-01T00:00:00Z" })).TryGetProperty("error", out _));
        Assert.True((await Post(new { url = RunUrl }, title: null)).TryGetProperty("error", out _));
        Assert.True((await Post(new { url = RunUrl }, demand: "ambient")).TryGetProperty("error", out _));
        Assert.True((await Post(new { url = RunUrl }, actions: new[] { new { id = "ok", label = "OK", effect = "event" } })).TryGetProperty("error", out _));

        // "Mark all read" and a dismissal leave it; the user's word ends it, by name only.
        var id = post.GetProperty("id").GetString()!;
        Assert.Equal(0, Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id }, done = true, postedAt = "2020-01-01T00:00:00Z" })).GetProperty("dismissed").GetInt32());
        await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id } });
        await CallAsync(rig, rig.Window, "post.dismiss", new { project = cwd, done = true });
        Assert.NotNull(rig.Handler.Store.Get(id));
        Assert.Equal(1, Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id }, done = true, postedAt = post.GetProperty("postedAt").GetString() })).GetProperty("dismissed").GetInt32());
        Assert.Null(rig.Handler.Store.Get(id));
    }
}
