using System.Text.Json;
using BeagleTerm.SessionServer;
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
    [InlineData("in_progress", null, 0, false, false, "waiting")] // The run has not come to its approval yet.
    [InlineData("waiting", null, 1, false, false, "waiting")]
    [InlineData("waiting", null, 0, true, true, "done")] // Approved, and now a wait timer runs.
    [InlineData("completed", "action_required", 0, false, false, "waiting")] // "Approve and run".
    [InlineData("in_progress", null, 1, false, false, "waiting")] // Another of its jobs still works.
    [InlineData("in_progress", null, 0, true, true, "done")]
    [InlineData("in_progress", null, 0, true, false, "unsure")] // Rejected or cancelled, while other jobs still run.
    [InlineData("completed", "success", 0, false, false, "done")]
    [InlineData("completed", "failure", 0, true, false, "failed")]
    [InlineData("completed", "failure", 0, true, true, "done")] // Approved, and then the run failed.
    [InlineData("completed", "cancelled", 0, false, false, "failed")]
    public void A_run_says_itself_how_its_approval_stands(string status, string? conclusion, int approvals, bool asked, bool approved, string expected)
    {
        var next = ErrandWatch.Judge(new PostErrand(RunUrl, Asked: asked), status, conclusion, approvals, approved);
        Assert.Equal(expected == "unsure" ? "waiting" : expected, next?.State ?? "done");
        Assert.Equal(expected != "unsure", next is null || next.Watched);
    }

    [Fact]
    public void Approve_and_run_leaves_no_review_and_is_done_once_the_run_goes_on()
    {
        var asked = ErrandWatch.Judge(new PostErrand(RunUrl), "completed", "action_required", 0, false)!;
        Assert.Null(ErrandWatch.Judge(asked, "in_progress", null, 0, false));
        Assert.Null(ErrandWatch.Judge(asked, "completed", "failure", 0, false));
        Assert.Equal("failed", ErrandWatch.Judge(asked, "completed", "cancelled", 0, false)!.State);
    }

    [Fact]
    public async Task It_waits_through_reading_clearing_and_dismissing_until_its_place_says_it_is_done()
    {
        var store = new PostStore(null, _time) { IsLive = _ => false };
        var status = "waiting";
        var attempt = 1;
        var reviews = "[]";
        var gh = new GitHubReposTests.Gh { Instead = args => new CliAnswer(args[^1].EndsWith("/approvals", StringComparison.Ordinal) ? reviews : !args[^1].EndsWith("/pending_deployments", StringComparison.Ordinal)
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
        Assert.True(Now().InQueue && Now().Errand is { Watched: false, State: "waiting" }); // Not approved: how it ended comes with the run's end.
        reviews = """[{"state":"rejected"}]""";
        await watch.LookAsync(default);
        Assert.True(Now().InQueue);
        reviews = """[{"state":"approved"}]""";
        await watch.LookAsync(default);
        Assert.False(Now().InQueue);
        Assert.True(PostStore.ErrandWasDone(Now()));
        // It only ever reads.
        Assert.Equal(["api", "--hostname", "github.com", "--method", "GET"], gh.Last.Take(5));
    }

    [Fact]
    public async Task An_approval_counts_after_the_run_failed_but_not_one_given_before_it_was_asked()
    {
        var store = new PostStore(null, _time);
        var reviews = """[{"state":"approved"}]""";
        var run = """{"status":"waiting","run_attempt":2}""";
        var gh = new GitHubReposTests.Gh { Instead = args => new CliAnswer(args[^1].EndsWith("/approvals", StringComparison.Ordinal) ? reviews
            : args[^1].EndsWith("/pending_deployments", StringComparison.Ordinal) ? """[{"reviewers":[{"type":"User"}]}]""" : run, "", 0) };
        using var watch = new ErrandWatch(store, gh, _time);
        var (cancelled, approved) = (Errand(store).Id, "");
        await watch.LookAsync(default);
        run = """{"status":"completed","conclusion":"cancelled","run_attempt":2}""";
        await watch.LookAsync(default);
        Assert.Equal(PostErrand.Failed, store.Get(cancelled)!.Errand!.State);

        run = """{"status":"waiting","run_attempt":2}""";
        approved = Errand(store).Id;
        await watch.LookAsync(default);
        (run, reviews) = ("""{"status":"completed","conclusion":"failure","run_attempt":2}""", """[{"state":"approved"},{"state":"approved"}]""");
        await watch.LookAsync(default);
        Assert.True(PostStore.ErrandWasDone(store.Get(approved)!));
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
        Assert.False(store.Get(unread)!.InQueue);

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
        Assert.False(rig.Handler.Store.Get(id)!.InQueue);
    }

    private async Task<string> PostErrandAsync(Rig rig, string url = "https://example.com/sign-in", string? key = null) =>
        Result(await CallAsync(rig, rig.Agent, "post.post", new { project = Repo("app"), title = "Sign in", errand = new { url }, key })).GetProperty("post").GetProperty("id").GetString()!;

    [Fact]
    public async Task Whoever_waits_hears_that_it_was_done_and_so_does_a_later_wait()
    {
        var rig = NewRig();
        var mail = new List<string>();
        rig.Handler.Delivery.Mail = (_, e, _) => mail.Add(e.Type);
        var id = await PostErrandAsync(rig);
        var wait = CallAsync(rig, NewPeer(token: rig.Agent.Token), "notice.waitAction", new { id, timeoutMs = 60_000 });
        await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id }, done = true });
        Assert.Equal("done", Result(await wait.WaitAsync(Bound)).GetProperty("actionId").GetString());
        Assert.Equal("done", Result(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id })).GetProperty("actionId").GetString());
        // The wait took it: it is not told a second time.
        Assert.Empty(mail);
        Assert.Equal(0, rig.Surfaces.EventCount(Agent));
    }

    [Fact]
    public async Task Without_a_wait_the_poster_is_told_how_it_ended_and_a_wait_on_one_that_ran_out_ends()
    {
        var rig = NewRig();
        var mail = new List<string>();
        rig.Handler.Delivery.Mail = (_, e, p) => mail.Add(AnswerMail.Text(p, e, _time.GetUtcNow().UtcDateTime));
        var done = await PostErrandAsync(rig);
        await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { done }, done = true });
        Assert.StartsWith("[beagleterm] Done: \"Sign in\"", Assert.Single(mail));

        var id = await PostErrandAsync(rig);
        var looked = rig.Handler.Store.Get(id)!.Errand!;
        Assert.True(rig.Handler.Store.ErrandSeen(id, looked, looked with { State = PostErrand.RanOut }));
        Assert.Contains("ran out", mail[1]);
        Assert.Equal("ran-out", Reason(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id })));
    }

    [Fact]
    public async Task Another_process_cannot_take_the_place_of_an_errand_whose_poster_still_hears()
    {
        var rig = NewRig();
        var described = rig.Handler.DescribeProcess!;
        rig.Handler.DescribeProcess = pid => pid == Other ? ("other", "claude", null) : described(pid);
        var other = NewPeer(token: ProcessTokens.Issue(Other));
        var id = await PostErrandAsync(rig, key: "release");
        Task<JsonElement> Take(string url) => CallAsync(rig, other, "post.post", new { project = Repo("app"), title = "Mine", key = "release", errand = new { url } });
        Assert.Equal("errand-waits", Reason(await Take("https://example.com/other")));
        Assert.Equal("errand-waits", Reason(await Take("https://example.com/sign-in")));
        Assert.Equal("Sign in", rig.Handler.Store.Get(id)!.Title);
        // Its poster has ended: whoever goes on with the same thing may ask for it, and for no other.
        rig.Handler.Store.IsLive = pid => pid != Agent;
        Assert.Equal("errand-waits", Reason(await Take("https://example.com/other")));
        Result(await Take("https://example.com/sign-in"));
    }

    [Fact]
    public void Put_off_it_stays_so_for_the_same_place_and_not_for_the_next_one()
    {
        var store = new PostStore(null, _time);
        Post Keyed(string url) => store.Add(Errand(new PostStore(null, _time), url) with { Id = "", Key = "release" }).Item1;
        var id = Keyed(RunUrl).Id;
        store.Snooze([id], In(1));
        Assert.True(store.Snoozed(Keyed(RunUrl)));
        var next = Keyed(RunUrl + "1");
        Assert.Equal(id, next.Id);
        Assert.True(!store.Snoozed(next) && next.ReadAt is null && store.NeedsYou(next));

        // Failed while it was put off, and asked again at the same place.
        store.Snooze([id], In(1));
        Assert.True(store.ErrandSeen(id, next.Errand!, next.Errand! with { State = PostErrand.Failed }));
        Assert.True(store.Snoozed(store.Get(id)!));
        Assert.False(store.Snoozed(Keyed(RunUrl + "1")));
    }

    [Fact]
    public void A_window_that_took_a_waiting_one_off_its_list_is_told_that_it_stands()
    {
        var store = new PostStore(null, _time);
        var id = Errand(store).Id;
        store.MarkRead([id], null);
        var told = 0;
        store.Changed = _ => told++;
        store.MarkRead([id], null, clear: true);
        store.Dismiss([id], null);
        Assert.Equal(2, told);
        Assert.True(store.NeedsYou(store.Get(id)!));
    }
}
