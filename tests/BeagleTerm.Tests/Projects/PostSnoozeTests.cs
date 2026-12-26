using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// Putting a post off: the rules the daemon holds alone. How it comes back over time, a restart and an update by its sender is
/// driven by <c>tests/Statewalk/models/snoozed-comes-back.kdl</c>.
/// </summary>
public sealed partial class PostTests
{
    private static readonly PostAsk OneChoice = new([new PostOption("a", "A", null)], [], false, false);

    private static Post Put(PostStore store, string kind = "action", PostAsk? ask = null, string? demand = null) =>
        store.Add(new Post("", "folder:/w/app", "app", kind, "info", null, null, "One", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Ask: ask) { Demand = demand }).Item1;

    private DateTime In(double hours) => _time.GetUtcNow().UtcDateTime.AddHours(hours);

    [Fact]
    public void A_snoozed_post_is_on_no_list_and_comes_back_unread_when_its_time_is_up()
    {
        var store = new PostStore(null, _time) { IsLive = _ => true };
        var question = Put(store, ask: OneChoice);
        var news = Put(store, "update");
        Post Now(Post p) => store.Get(p.Id)!;

        Assert.Equal(2, store.Snooze([question.Id, news.Id], In(1)).Count);
        foreach (var p in new[] { question, news })
            Assert.True(store.Cleared(Now(p)) && !store.NeedsYou(Now(p)) && Now(p).ReadAt is not null && store.SnoozedUntil(Now(p)) == In(1));
        Assert.Equal("seen", store.Waits(Now(question)));

        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.True(store.Cleared(Now(question)));
        _time.Advance(TimeSpan.FromMinutes(1));
        foreach (var p in new[] { question, news })
            Assert.True(!store.Cleared(Now(p)) && Now(p).ReadAt is null && store.SnoozedUntil(Now(p)) is null);
        Assert.True(store.NeedsYou(Now(question)));
        Assert.Equal("new", store.Waits(Now(question)));
    }

    /// <summary>Woken by the user it has been seen; what only informs is listed while it is unread.</summary>
    [Fact]
    public void Waking_one_lists_it_again_at_once()
    {
        var store = new PostStore(null, _time) { IsLive = _ => true };
        var question = Put(store, ask: OneChoice);
        var news = Put(store, "update");
        store.Snooze([question.Id, news.Id], In(1));

        Assert.Equal(2, store.Snooze([question.Id, news.Id], null).Count);
        Assert.True(store.NeedsYou(store.Get(question.Id)!));
        Assert.Equal("seen", store.Waits(store.Get(question.Id)!));
        Assert.False(store.Cleared(store.Get(news.Id)!));
        Assert.Empty(store.Snooze([question.Id, news.Id], null));

        // Nothing is left of the time it had.
        store.MarkRead([question.Id], null, clear: true);
        _time.Advance(TimeSpan.FromHours(2));
        Assert.True(store.Cleared(store.Get(question.Id)!));
    }

    /// <summary>News that asks in words, and an add-on that does not work, stay listed when read: woken by the user, neither is new.</summary>
    [Fact]
    public void What_stays_listed_when_read_is_put_off_and_woken_like_a_question()
    {
        var store = new PostStore(null, _time) { IsLive = _ => true };
        var words = Put(store, "update", demand: "decide");
        store.MarkRead([words.Id], null);
        Assert.False(store.Cleared(store.Get(words.Id)!));

        store.Snooze([words.Id], In(1));
        Assert.True(store.Cleared(store.Get(words.Id)!) && !store.NeedsYou(store.Get(words.Id)!));
        store.Snooze([words.Id], null);
        Assert.True(store.NeedsYou(store.Get(words.Id)!) && store.Get(words.Id)!.ReadAt is not null);

        store.Snooze([words.Id], In(1));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.True(store.NeedsYou(store.Get(words.Id)!) && store.Get(words.Id)!.ReadAt is null);
    }

    [Fact]
    public void Mark_read_a_dismissal_and_an_answer_end_a_snooze()
    {
        var store = new PostStore(null, _time) { IsLive = _ => true };
        var (read, gone) = (Put(store, ask: OneChoice), Put(store, ask: OneChoice));
        store.Snooze([read.Id, gone.Id], In(1));
        store.MarkRead([read.Id], null, clear: true);
        store.Dismiss([gone.Id], null);

        Assert.Null(store.SnoozedUntil(store.Get(read.Id)!));
        _time.Advance(TimeSpan.FromHours(2));
        Assert.True(store.Cleared(store.Get(read.Id)!));
        Assert.Equal(Post.Dismissed, store.Get(gone.Id)!.State);
        Assert.False(store.Snoozable(store.Get(gone.Id)!));
        // Put away is not dealt with: the user may still ask to be reminded of it.
        Assert.Single(store.Snooze([read.Id], In(1)));
    }

    [Fact]
    public async Task Only_the_window_snoozes_and_the_time_is_judged_here()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        string Iso(double hours) => _time.GetUtcNow().AddHours(hours).ToString("o");

        Assert.True((await CallAsync(rig, rig.Agent, "post.snooze", new { ids = new[] { id }, until = Iso(1) })).TryGetProperty("error", out _));
        Assert.Equal("past", Reason(await CallAsync(rig, rig.Window, "post.snooze", new { ids = new[] { id }, until = Iso(-1) })));
        Assert.Equal("too-far", Reason(await CallAsync(rig, rig.Window, "post.snooze", new { ids = new[] { id }, until = Iso(24 * 400) })));
        Assert.True((await CallAsync(rig, rig.Window, "post.snooze", new { ids = new[] { id }, until = "tonight" })).TryGetProperty("error", out _));
        Assert.False(rig.Handler.Store.Snoozed(rig.Handler.Store.Get(id)!));

        Assert.Equal(1, Result(await CallAsync(rig, rig.Window, "post.snooze", new { ids = new[] { id }, until = Iso(1) })).GetProperty("snoozed").GetInt32());
        var wire = Result(await CallAsync(rig, rig.Window, "post.get", new { id })).GetProperty("post");
        Assert.Equal(In(1), wire.GetProperty("snoozedUntil").GetDateTime());
        Assert.True(wire.GetProperty("snoozable").GetBoolean() && wire.GetProperty("cleared").GetBoolean());

        // It takes an answer all the while, and that ends it.
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" } }));
        wire = Result(await CallAsync(rig, rig.Window, "post.get", new { id })).GetProperty("post");
        Assert.False(wire.GetProperty("snoozable").GetBoolean());
        Assert.False(wire.TryGetProperty("snoozedUntil", out var until) && until.ValueKind != JsonValueKind.Null);
    }

    /// <summary>The asker goes on waiting, and hears when the user will look at it.</summary>
    [Fact]
    public async Task A_wait_on_a_snoozed_question_says_until_when()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        rig.Handler.Store.Snooze([id], In(1));

        var waited = Result(await CallAsync(rig, rig.Agent, "post.wait", new { id, timeoutMs = 50 }));
        Assert.Equal(In(1), waited.GetProperty("snoozedUntil").GetDateTime());
        Assert.True(rig.Handler.Store.Snoozed(rig.Handler.Store.Get(id)!));
    }
}
