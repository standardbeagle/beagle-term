using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using Xunit;

namespace BeagleTerm.Tests.Following;

/// <summary>
/// An answer whose asker is gone goes on to the backlog (<see cref="AnswerHandoff"/>). tests/Statewalk/models/answer-handoff.kdl walks one
/// question on one item through every ending; these are what it leaves out: which item, the words, and what may not go.
/// </summary>
public sealed partial class ConversationFollowTests
{
    private const string App = "folder:/app";
    private readonly List<BacklogItem> _launched = [];

    /// <summary>A daemon with a backlog, wired as SessionServer wires them; again over the same files is the next one.</summary>
    private (Rig Rig, BacklogService Backlog) HandoffDaemon()
    {
        var rig = new Rig(Path.Combine(_dir, "posts.db"), _time, timed: true);
        _rigs.Add(rig);
        rig.Run(P("peer"), "peer", "bash");
        Directory.CreateDirectory(Path.Combine(_dir, "app"));
        var backlog = new BacklogService(new BacklogStore(Path.Combine(_dir, "backlog.db")), _time, maxRunning: 5)
        {
            NudgeOnChange = false, InstanceId = "daemon-" + _rigs.Count, ProjectRoot = _ => Path.Combine(_dir, "app"),
            IsLive = pid => rig.Processes.TryGetLiveProcess(pid, out _),
        };
        backlog.Start = (item, _, _, _) =>
        {
            _launched.Add(item);
            return Task.FromResult(BacklogStartResult.Started(P(item.Title)));
        };
        rig.Posts.Store.WorkOf = backlog.WorkOf;
        backlog.ConversationOf = rig.Follow.ConversationRunBy;
        rig.Follow.RunsConversation = backlog.Runs;
        rig.Posts.Delivery.ProjectOf = (_, _) => (App, "app");
        rig.Messages.WireAnswers(rig.Posts.Delivery, id => rig.Processes.TryGetLiveProcess(id, out _));
        rig.Posts.HandOn(rig.Follow, rig.Messages, backlog.CarriersOf, given => backlog.Carry(given, _ => BacklogAgents.Claude));
        return (rig, backlog);
    }

    /// <summary>An item whose agent, a claude terminal of the item's name, runs.</summary>
    private async Task<string> WorkAsync(Rig rig, BacklogService backlog, string name, BacklogSource? source = null)
    {
        await StartAsync(rig, name, "--session-id", Uuid);
        var id = backlog.Add(new BacklogService.AddRequest(App, "app", BacklogAgents.Claude, "do " + name, name, null, BacklogPriority.Normal, null, null, source)).Item!.Id;
        await backlog.TickAsync(CancellationToken.None);
        Assert.Equal(id, backlog.WorkOf(P(name))!.ItemId);
        return id;
    }

    private async Task EndWorkAsync(Rig rig, BacklogService backlog, string name)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        await rig.EndAsync(P(name));
        backlog.OnExited(P(name), 0);
    }

    private static async Task<JsonElement> ShownAsync(Rig rig, string post) =>
        Result(await rig.CallAsync(rig.Posts, null, "post.get", new { id = post })).GetProperty("post");

    [Fact]
    public async Task Handoff_TheItemStartsAgain_WithTheQuestionAndTheAnswerWordForWord_AndItsTaskAsItWas()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one", new BacklogSource("test", "task-7", null));
        var post = await AskAsync(rig, "one", "Drop the old table?");
        Assert.Equal(new PostWork(item, "task-7"), rig.Posts.Store.Get(post)!.Work);
        await EndWorkAsync(rig, backlog, "one");
        Assert.True((await ShownAsync(rig, post)).GetProperty("handsOn").GetBoolean());

        Result(await AnswerAsync(rig, post, "no"));
        await rig.PassAsync();

        var carrying = Assert.Single(backlog.List());
        Assert.Equal((item, BacklogStates.Queued, "do one"), (carrying.Id, carrying.State, carrying.Prompt));
        var shown = await ShownAsync(rig, post);
        Assert.Equal(item, shown.GetProperty("handed").GetProperty("itemId").GetString());
        Assert.False(shown.TryGetProperty("untaken", out var untaken) && untaken.ValueKind == JsonValueKind.True);
        Assert.Null(Notice(rig));

        await backlog.TickAsync(CancellationToken.None);
        var prompt = _launched[^1].Prompt;
        Assert.StartsWith("do one\n", prompt);
        Assert.Contains("Drop the old table?\n- \"Yes\" (yes)\n- \"No\" (no)", prompt);
        Assert.Contains("chose \"No\" (no)", prompt);
        Assert.Contains("approves only what its question asked", prompt);

        // A later resume of the conversation hears none of it, by a wait or by mail.
        await StartAsync(rig, "late", "--resume", Uuid);
        Assert.Empty(await HearAsync(rig, "late"));
        Assert.DoesNotContain(await ReadAllAsync(rig, "late"), t => t.Contains("Drop the old table?"));
    }

    [Fact]
    public async Task Handoff_WithNoItem_OrADroppedOne_MakesOneItemInTheProject_AlsoForASecondAnswer()
    {
        var (rig, backlog) = HandoffDaemon();
        var dropped = await WorkAsync(rig, backlog, "one");
        var first = await AskAsync(rig, "one", "First?");
        var second = await AskAsync(rig, "one", "Second?");
        await EndWorkAsync(rig, backlog, "one");
        Assert.Equal(BacklogService.Outcome.Done, backlog.Remove(dropped));

        Result(await AnswerAsync(rig, first));
        await rig.PassAsync();
        Result(await AnswerAsync(rig, second, "no"));
        await rig.PassAsync();

        var made = Assert.Single(backlog.List());
        Assert.Equal((App, "Answered: First?", BacklogStates.Queued), (made.Project, made.Title, made.State));
        Assert.Equal([first, second], made.UserAnswers!.Select(a => a.PostId));
        Assert.Contains("chose \"Yes\" (yes)", made.UserAnswers![0].Text);
        Assert.Contains("chose \"No\" (no)", made.UserAnswers![1].Text);
    }

    [Fact]
    public async Task Handoff_AReplyInWords_GoesOnWhole()
    {
        var (rig, backlog) = HandoffDaemon();
        await WorkAsync(rig, backlog, "one");
        var post = Result(await rig.CallAsync(rig.Posts, P("one"), "notice.post", new { kind = "update", title = "Shall I go on?", scope = "host" }))
            .GetProperty("post").GetProperty("id").GetString()!;
        await EndWorkAsync(rig, backlog, "one");

        var words = "Yes, but\nkeep \"v1\" alive " + new string('x', 3000);
        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, text = words }));
        await rig.PassAsync();

        Assert.Contains(words, Assert.Single(Assert.Single(backlog.List()).UserAnswers!).Text);
        await StartAsync(rig, "late", "--resume", Uuid);
        Assert.Empty(await ReadAllAsync(rig, "late"));
    }

    /// <summary>What was answered while it ran waits for a resume; the one that resumes in time has it, and the item does not.</summary>
    [Fact]
    public async Task Handoff_AnAnswerItHadNotHeard_WaitsTenMinutesForAResume()
    {
        var (rig, backlog) = HandoffDaemon();
        await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one");
        Result(await AnswerAsync(rig, post));
        Assert.True((await ShownAsync(rig, post)).GetProperty("untaken").GetBoolean());
        await EndWorkAsync(rig, backlog, "one");
        Assert.Null(Assert.Single(backlog.List()).UserAnswers);

        _time.Advance(AnswerHandoff.ResumeWithin - TimeSpan.FromSeconds(1));
        await StartAsync(rig, "two", "--resume", Uuid);
        _time.Advance(AnswerHandoff.ResumeWithin);
        await rig.PassAsync();
        Assert.Null(Assert.Single(backlog.List()).UserAnswers);
        Assert.Single(await HearAsync(rig, "two"));
    }

    /// <summary>Another agent is at work on the item, and began without the answer: it is told, and the item is not started twice.</summary>
    [Fact]
    public async Task Handoff_WhenAnotherAgentIsAtWorkOnTheItem_ThatOneIsTold()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one", "Which way?");
        await EndWorkAsync(rig, backlog, "one");
        // The user starts it again before answering; its terminal takes the same name, so a process of its own.
        backlog.Start = (i, _, _, _) => Task.FromResult(BacklogStartResult.Started(P("again")));
        rig.Run(P("again"), "again", "claude");
        Assert.Equal(BacklogService.Outcome.Done, backlog.Retry(item).Outcome);
        await backlog.TickAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromSeconds(1));
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();

        Assert.Equal(BacklogStates.Running, Assert.Single(backlog.List()).State);
        var told = Assert.Single(await ReadAllAsync(rig, "again"));
        Assert.Contains("Which way?", told);
        Assert.Contains("chose \"Yes\" (yes)", told);
        await rig.PassAsync();
        Assert.Equal(item, rig.Posts.Store.Get(post)!.Handed!.ItemId);

        // It read it: its end does not start the item once more.
        await rig.EndAsync(P("again"));
        backlog.OnExited(P("again"), 0);
        await rig.PassAsync();
        Assert.Equal(BacklogStates.Finished, Assert.Single(backlog.List()).State);
    }

    /// <summary>Told is not read: when that agent ends without, the item takes the answer once more, and its mail is taken back.</summary>
    [Fact]
    public async Task Handoff_WhenTheAgentAtWorkEndsWithoutReadingIt_TheItemStartsWithIt()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one", "Which way?");
        await EndWorkAsync(rig, backlog, "one");
        backlog.Start = (i, _, _, _) => { _launched.Add(i); return Task.FromResult(BacklogStartResult.Started(P("again" + _launched.Count))); };
        var its = Guid.NewGuid().ToString();
        await StartAsync(rig, "again2", "--session-id", its);
        backlog.Retry(item);
        await backlog.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(1));
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();
        Assert.Null(rig.Posts.Store.Get(post)!.Handed);
        Assert.True((await ShownAsync(rig, post)).GetProperty("untaken").GetBoolean());

        _time.Advance(TimeSpan.FromSeconds(1));
        await rig.EndAsync(P("again2")); // a pass before the item knows that its agent ended
        backlog.OnExited(P("again2"), 0);
        await rig.PassAsync();
        var again = Assert.Single(backlog.List());
        Assert.Equal(BacklogStates.Queued, again.State);
        Assert.Single(again.UserAnswers!);
        Assert.NotNull(rig.Posts.Store.Get(post)!.Handed);
        await backlog.TickAsync(CancellationToken.None);
        Assert.Contains("Which way?", _launched[^1].Prompt);

        // Whoever resumes that agent is not told as well.
        await StartAsync(rig, "late", "--resume", its);
        Assert.DoesNotContain(await ReadAllAsync(rig, "late"), t => t.Contains("Which way?"));
    }

    /// <summary>No conversation is known (Codex, a claude typed into a shell): nobody can resume it, and what it was answered goes on too.</summary>
    [Fact]
    public async Task Handoff_AnAgentWithNoKnownConversation_AnsweredBeforeItEnded()
    {
        var (rig, backlog) = HandoffDaemon();
        rig.Run(P("codex"), "codex", "codex");
        var post = await AskAsync(rig, "codex");
        Result(await AnswerAsync(rig, post));
        _time.Advance(TimeSpan.FromSeconds(1));
        await rig.EndAsync(P("codex"));
        Assert.Empty(backlog.List());
        _time.Advance(AnswerHandoff.ResumeWithin);
        await rig.PassAsync();
        Assert.Equal(post, Assert.Single(Assert.Single(backlog.List()).UserAnswers!).PostId);
    }

    /// <summary>Its last start is unsure: a second agent beside one that may be at work is the user's to allow.</summary>
    [Fact]
    public async Task Handoff_AnItemWhoseAgentMayStillBeAtWork_IsNotStartedByAnAnswer()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one");
        await EndWorkAsync(rig, backlog, "one");
        backlog.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Unsure("no answer from the host"));
        backlog.Retry(item);
        await backlog.TickAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(1));
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();
        Assert.Equal((BacklogStates.Failed, true), (backlog.List()[0].State, backlog.List()[0].MayBeRunning));
        Assert.True((await ShownAsync(rig, post)).GetProperty("untaken").GetBoolean());

        Assert.Equal(BacklogService.Outcome.Done, backlog.Retry(item).Outcome);
        await rig.PassAsync();
        Assert.Single(Assert.Single(backlog.List()).UserAnswers!);
    }

    /// <summary>A sketch comes in pieces only the asking program can put together: that answer waits for a resume, whole.</summary>
    [Fact]
    public async Task Handoff_AnAnswerThatCameInPieces_StaysForAResume()
    {
        var (rig, backlog) = HandoffDaemon();
        await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one");
        await EndWorkAsync(rig, backlog, "one");
        var thread = rig.Posts.Store.Get(post)!.AnswerThread;
        Assert.Equal(AnswerDelivery.Result.Delivered, rig.Posts.Delivery.Deliver(P("one"), thread, "part", JsonSerializer.SerializeToElement(new { data = "aGk=" }), partial: true).Result);
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();
        Assert.Null(Assert.Single(backlog.List()).UserAnswers);
        Assert.True((await ShownAsync(rig, post)).GetProperty("untaken").GetBoolean());
    }

    /// <summary>What a daemon kept that handed nothing on may be long settled: no agent starts on it by itself.</summary>
    [Fact]
    public void Handoff_OnlyWhatWasSavedForIt()
    {
        var answers = new PostStore(Path.Combine(_dir, "older.db")).Answers;
        Assert.Equal(UnheardAnswers.AddResult.Added, answers.Add("p", new("e-1", "s", "action", "yes", null, DateTime.UtcNow), _ => true));
        Assert.True(Assert.Single(answers.Read("p")!).HandsOn);
        Assert.False(JsonSerializer.Deserialize<BeagleTerm.SessionServer.Surfaces.SurfaceEvent>("""{"eventId":"e-0","surfaceId":"s","type":"action","at":"2026-12-01T00:00:00Z"}""", PostStore.Json)!.HandsOn);
    }

    [Fact]
    public async Task Handoff_AMaskedValueThatWasNotSaved_IsNamed()
    {
        var (rig, _) = HandoffDaemon();
        rig.Run(P("codex"), "codex", "codex");
        var post = rig.Posts.Store.Get(await AskAsync(rig, "codex"))!;
        var act = new BeagleTerm.SessionServer.Surfaces.SurfaceEvent("e-1", "s", "action", "submit", JsonSerializer.SerializeToElement(new { password = (string?)null }), DateTime.UtcNow, Withheld: ["password"]);
        Assert.Contains("The user also filled in password. Such a value is never saved", AnswerHandoff.Quote(post, act));
    }

    /// <summary>The next daemon finds the act on the item and the post not marked: it finishes that, and nothing is there twice.</summary>
    [Fact]
    public async Task Handoff_CutOffBetweenTheTwoFiles_IsFinishedByTheNextDaemon_Once()
    {
        var (rig, backlog) = HandoffDaemon();
        await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one");
        await EndWorkAsync(rig, backlog, "one");
        rig.Posts.Store.Answers.Fault = write => { if (write == "hand") throw new IOException("no space left"); };
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();
        Assert.Single(Assert.Single(backlog.List()).UserAnswers!);
        Assert.Null(rig.Posts.Store.Get(post)!.Handed);
        rig.Follow.Freeze();
        backlog.Dispose();

        var (next, after) = HandoffDaemon();
        await StartAsync(next, "late", "--resume", Uuid);
        Assert.Empty(await HearAsync(next, "late"));
        Assert.NotNull(next.Posts.Store.Get(post)!.Handed);
        Assert.Single(Assert.Single(after.List()).UserAnswers!);
    }

    /// <summary>The answer is what makes the next daemon look at the conversation for the first time.</summary>
    [Fact]
    public async Task Handoff_AfterARestart_AnAnswerBeforeTheFirstLook_GoesOnAtOnce()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one");
        var post = await AskAsync(rig, "one");
        await EndWorkAsync(rig, backlog, "one");

        _time.Advance(TimeSpan.FromSeconds(1));
        var (next, after) = HandoffDaemon();
        // Time passes between the answer and the look it brings about.
        var answered = next.Posts.Delivery.Answered;
        next.Posts.Delivery.Answered = pid => { _time.Advance(TimeSpan.FromSeconds(1)); answered?.Invoke(pid); };
        Result(await AnswerAsync(next, post));
        await next.PassAsync();

        Assert.Equal(item, (await ShownAsync(next, post)).GetProperty("handed").GetProperty("itemId").GetString());
        Assert.Equal(BacklogStates.Queued, Assert.Single(after.List()).State);
    }

    /// <summary>One item settles all old branches of a project: the answer goes to the one there is, and brings no second one back.</summary>
    [Fact]
    public async Task Handoff_AnEndedItemForAllBranches_GivesItsAnswerToTheOneThereIsNow()
    {
        var (rig, backlog) = HandoffDaemon();
        BacklogService.AddRequest All(string name) => new(App, "app", BacklogAgents.Claude, "settle", name, null, BacklogPriority.Normal, null, null, null, SettlesBranches: true);
        await StartAsync(rig, "one", "--session-id", Uuid);
        var ended = backlog.Add(All("one")).Item!.Id;
        await backlog.TickAsync(CancellationToken.None);
        var post = await AskAsync(rig, "one");
        Assert.Equal(ended, rig.Posts.Store.Get(post)!.Work!.ItemId);
        await EndWorkAsync(rig, backlog, "one");
        var now = backlog.Add(All("two")).Item!.Id;

        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();

        Assert.Equal(now, (await ShownAsync(rig, post)).GetProperty("handed").GetProperty("itemId").GetString());
        Assert.Equal(now, Assert.Single(backlog.List(), i => i.IsWaiting).Id);
        Assert.Single(Assert.Single(backlog.List(), i => i.Id == now).UserAnswers!);
    }

    /// <summary>The source gave the task to somebody else: the item is all that has the answer, so it stays and says so.</summary>
    [Fact]
    public async Task Handoff_AnItemWithAnAnswer_IsNotDroppedWithItsSource()
    {
        var (rig, backlog) = HandoffDaemon();
        var item = await WorkAsync(rig, backlog, "one", new BacklogSource("test", "task-7", null));
        var post = await AskAsync(rig, "one");
        await EndWorkAsync(rig, backlog, "one");
        Result(await AnswerAsync(rig, post));
        await rig.PassAsync();

        Assert.False(backlog.RemoveQueued(item, "not ready there"));
        backlog.Start = (_, _, _, _) => Task.FromResult(new BacklogStartResult(null, "claimed by another", Skipped: true));
        await backlog.TickAsync(CancellationToken.None);
        var kept = Assert.Single(backlog.List());
        Assert.Equal(BacklogStates.Failed, kept.State);
        Assert.Contains("claimed by another", kept.Reason);
        Assert.Single(kept.UserAnswers!);
    }

    [Fact]
    public void Handoff_AnAnswerTooLongForACommand_IsNamedAndNotCut()
    {
        var note = AnswerHandoff.NoteOf([new("e-1", "n-1", "p", "short"), new("e-2", "n-2", "p", new string('y', AnswerHandoff.MaxNoteChars))], "bl_9");
        Assert.Contains("short", note);
        Assert.DoesNotContain("yyy", note);
        Assert.Contains("The answer to n-2 is too long to stand here", note);
        Assert.Contains("bctl backlog show bl_9 --json", note);
    }
}
