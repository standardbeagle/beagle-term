using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Sessions;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.InboxFollowing;

/// <summary>
/// <see cref="InboxRule"/> through <see cref="InboxFollow"/>: what the user does at a terminal, and what its
/// agent does, read or resolve the Inbox's items about it — not only a click on the row. Every store is in
/// memory on a fake clock; nothing touches the developer's notices.db.
/// </summary>
public sealed class InboxFollowTests : IDisposable
{
    private const string Agent = "p-agent";
    private const string Other = "p-other";
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly PostStore _store;
    private readonly InboxFollow _follow;
    private readonly Dictionary<string, ActivityPublisher.TurnOutcome> _outcomes = new();

    public InboxFollowTests()
    {
        _store = new PostStore(null, _time);
        _follow = new InboxFollow(_store, _time, startTimer: false)
        {
            OutcomeOf = pid => _outcomes.TryGetValue(pid, out var o) ? o : null,
            SettleOutcome = (pid, _) => _outcomes.Remove(pid),
        };
    }

    public void Dispose() => _follow.Dispose();

    private Post Post(string kind, string from = Agent, string? key = null, params PostAction[] actions) =>
        _store.Add(new Post("", "folder:/w/app", "app", kind, "info", null, key, $"{kind} notice", null, null, actions,
            new PostFrom(from, "claude · app", "claude"), default, default, null, null)).Post;

    private Post Get(Post n) => _store.Get(n.Id)!;

    private static readonly PostAction[] Approve = [new PostAction("yes", "Approve", "event")];

    private void Advance(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    // ── Acted: the user typed into the terminal ──────────────────────────────────────────────────

    [Fact]
    public void Typing_into_the_poster_resolves_its_action_notice_and_reads_its_update()
    {
        var action = Post("action", actions: Approve);
        var update = Post("update");
        var answer = Post("answer");
        var elsewhere = Post("action", from: Other);
        Advance(1);

        _follow.Acted(Agent);

        Assert.Equal(new PostResolved(InboxRule.Answered, _time.GetUtcNow().UtcDateTime), Get(action).Resolved);
        Assert.NotNull(Get(action).ReadAt);
        Assert.NotNull(Get(update).ReadAt);
        Assert.Null(Get(update).Resolved);
        Assert.NotNull(Get(answer).ReadAt);
        // Another terminal's notice is not this terminal's answer.
        Assert.Null(Get(elsewhere).ReadAt);
        Assert.Null(Get(elsewhere).Resolved);
    }

    [Fact]
    public void Typing_into_the_poster_only_reads_an_action_notice_that_asked_with_nothing_to_press()
    {
        // n-ee7229dc304f43af: an agent posted three decisions as a body ending "Decide", with no options and no
        // buttons. The user typed into its terminal and the notice closed as "answered" — nothing was answered.
        var decide = Post("action");
        Assert.True(InboxRule.IsQuestion(decide));
        Advance(1);

        _follow.Acted(Agent);

        var after = Get(decide);
        Assert.NotNull(after.ReadAt);
        Assert.Null(after.Resolved);
        Assert.True(InboxRule.IsOpen(after));
        Assert.True(PostAsks.TakesAnswer(after));
        // A second act changes nothing more: only its answer resolves it.
        Advance(1);
        _follow.Acted(Agent);
        Assert.Null(Get(decide).Resolved);
    }

    private Post Asking(string kind = "update", string title = "Shall I merge it?", string? demand = null, string? html = null, string from = Agent) =>
        _store.Add(new Post("", "folder:/w/app", "app", kind, "info", null, null, title, null, html, [],
            new PostFrom(from, "claude", "claude"), default, default, null, null, Demand: demand)).Post;

    [Theory]
    [InlineData("update", "Shall I merge it?", null)]
    [InlineData("answer", "Shall I merge it?", null)]
    [InlineData("update", "The plan", "decide")]
    public void An_update_that_asks_in_words_stays_when_it_is_seen_and_typing_closes_it(string kind, string title, string? demand)
    {
        var asked = Asking(kind, title, demand);
        _follow.Look("window-1", "page", 1, [Agent]);
        Advance(InboxFollow.LookDwell.TotalSeconds + 1);
        _follow.Evaluate();
        Assert.Null(Get(asked).ReadAt);
        _store.MarkRead([asked.Id], null);
        Assert.True(InboxRule.IsOpen(Get(asked)));
        Assert.True(_store.NeedsYou(Get(asked)));

        Assert.True(_follow.HasOpenItems(Agent));
        _follow.Acted(Agent);
        Assert.Equal(InboxRule.Answered, Get(asked).Resolved?.Reason);
        Assert.False(_store.NeedsYou(Get(asked)));
    }

    [Fact]
    public void An_update_that_asks_in_words_is_put_away_only_by_the_user()
    {
        var asked = Asking();
        var script = Asking(from: null!);
        _store.MarkRead([asked.Id, script.Id], null);
        Assert.All([asked, script], n => Assert.True(_store.NeedsYou(Get(n))));
        _store.MarkRead([asked.Id, script.Id], null, clear: true);
        Assert.All([asked, script], n => Assert.False(_store.NeedsYou(Get(n))));
    }

    [Fact]
    public void Answering_another_question_of_the_terminal_leaves_a_question_in_words()
    {
        var asked = Asking();
        var update = Post("update");
        var action = Post("action", actions: Approve);
        var decision = _store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "Ship it now?", null, null, Approve,
            new PostFrom(Agent, "claude", "claude"), default, default, null, null)).Post;
        Advance(1);
        _follow.Answered(Agent);
        Assert.True(_store.NeedsYou(Get(decision)));
        Assert.Null(Get(asked).ReadAt);
        Assert.True(_store.NeedsYou(Get(asked)));
        Assert.NotNull(Get(update).ReadAt);
        Assert.Equal(InboxRule.Answered, Get(action).Resolved?.Reason);
    }

    [Fact]
    public void Whoever_resumes_the_agent_is_told_of_a_question_in_words_until_it_is_put_away()
    {
        var asked = Asking();
        _store.MarkRead([asked.Id], null);
        Assert.Equal([asked.Id], _store.WaitingOf(Agent)!.Open.Select(p => p.Id));
        _store.MarkRead([asked.Id], null, clear: true);
        Assert.Empty(_store.WaitingOf(Agent)!.Open);
    }

    [Fact]
    public void A_question_in_words_with_a_page_is_answered_by_typing_only_once_it_was_opened()
    {
        var asked = Asking(html: "<p>The plan</p>");
        Advance(1);
        _follow.Acted(Agent);
        Assert.Null(Get(asked).Resolved);
        _store.MarkRead([asked.Id], null);
        _follow.Acted(Agent);
        Assert.Equal(InboxRule.Answered, Get(asked).Resolved?.Reason);
    }

    [Fact]
    public void A_question_in_words_whose_terminal_ended_stays_until_it_was_read()
    {
        var asked = Asking();
        _store.IsLive = _ => false;
        _follow.ProcessGone(Agent);
        Assert.True(_store.NeedsYou(Get(asked)));
        _store.MarkRead([asked.Id], null);
        Assert.Equal(InboxRule.PosterGoneReason, Get(asked).Resolved?.Reason);
    }

    [Fact]
    public void Questions_in_words_read_by_an_older_daemon_do_not_come_back_and_later_ones_stay()
    {
        using var temp = TestTempDir.Create("inbox-words");
        var path = Path.Combine(temp.File("d"), "posts.db");
        Post Ask(PostStore store) => store.Add(new Post("", "folder:/w/app", "app", "update", "info", null, null, "Shall I merge it?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null)).Post;
        var first = new PostStore(path, _time);
        var old = Ask(first);
        var unread = Ask(first);
        first.MarkRead([old.Id], null);
        Advance(1);

        // The file is as an older daemon leaves it: no mark in it yet.
        var next = new PostStore(path, _time);
        // Opened before this daemon had every terminal: read under the new rule.
        var early = Ask(next);
        next.MarkRead([early.Id], null);
        next.PutAwayReadQuestions();
        Assert.True(next.NeedsYou(next.Get(early.Id)!));
        Assert.False(next.NeedsYou(next.Get(old.Id)!));
        Assert.True(next.NeedsYou(next.Get(unread.Id)!));
        next.MarkRead([unread.Id], null);

        var last = new PostStore(path, _time);
        last.PutAwayReadQuestions();
        Assert.False(last.NeedsYou(last.Get(old.Id)!));
        Assert.True(last.NeedsYou(last.Get(unread.Id)!));
    }

    [Fact]
    public void A_page_is_not_read_by_its_terminal()
    {
        var page = _store.Add(new Post("", "folder:/w/app", "app", "update", "info", null, null, "The report", null, "<p>All of it</p>", [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null)).Post;
        var update = Post("update");
        Advance(1);

        _follow.Acted(Agent);
        Assert.NotNull(Get(update).ReadAt);
        Assert.Null(Get(page).ReadAt);
        Assert.Equal(InboxRule.Verdict.None, InboxRule.ForPost(Get(page), InboxRule.Fact.Looked));

        // Opening it does.
        _store.MarkRead([page.Id], null);
        Assert.NotNull(Get(page).ReadAt);
    }

    [Fact]
    public void A_notice_posted_after_the_key_is_untouched()
    {
        _follow.Acted(Agent);
        Advance(1);
        var action = Post("action");
        Assert.True(InboxRule.IsOpen(Get(action)));
    }

    [Fact]
    public void Typing_settles_both_a_finished_turn_and_one_that_ended_on_a_question()
    {
        _outcomes[Agent] = new(_time.GetUtcNow().UtcDateTime, "Want me to commit it?");
        _outcomes[Other] = new(_time.GetUtcNow().UtcDateTime, "Done: tests pass.");
        Advance(1);
        Assert.True(_follow.HasOpenItems(Agent));

        _follow.Acted(Agent);
        _follow.Acted(Other);

        Assert.Empty(_outcomes);
        Assert.False(_follow.HasOpenItems(Agent));
    }

    [Fact]
    public void Each_change_is_announced_so_every_window_hears_it()
    {
        var heard = new List<Post>();
        _store.Changed = heard.Add;
        Post("action", actions: Approve);
        heard.Clear();
        Advance(1);

        _follow.Acted(Agent);

        Assert.Single(heard);
        Assert.Equal(InboxRule.Answered, heard[0].Resolved?.Reason);
    }

    // ── Looked: a window showed the terminal ─────────────────────────────────────────────────────

    [Fact]
    public void A_look_for_the_dwell_reads_an_update_but_never_clears_an_action()
    {
        var action = Post("action");
        var update = Post("update");
        Advance(5);

        Assert.True(_follow.Look("window-1", "page", 1, [Agent]));
        Advance(InboxFollow.LookDwell.TotalSeconds - 0.5);
        _follow.Evaluate();
        Assert.Null(Get(update).ReadAt);

        Advance(1);
        _follow.Evaluate();
        Assert.NotNull(Get(update).ReadAt);
        Assert.Null(Get(update).Resolved);
        // A glance is not an answer.
        Assert.Null(Get(action).ReadAt);
        Assert.Null(Get(action).Resolved);
    }

    [Fact]
    public void A_glance_shorter_than_the_dwell_reads_nothing()
    {
        var update = Post("update");
        _follow.Look("window-1", "page", 1, [Agent]);
        Advance(1);
        _follow.Look("window-1", "page", 2, []);
        Advance(5);
        _follow.Evaluate();
        Assert.Null(Get(update).ReadAt);
        Assert.Equal(0, _follow.LookCount);
    }

    [Fact]
    public void A_notice_posted_mid_look_must_be_up_for_a_whole_dwell()
    {
        _follow.Look("window-1", "page", 1, [Agent]);
        Advance(10);
        var update = Post("update");
        Advance(1);
        _follow.Evaluate();
        Assert.Null(Get(update).ReadAt);
        Advance(InboxFollow.LookDwell.TotalSeconds);
        _follow.Look("window-1", "page", 2, [Agent]);
        _follow.Evaluate();
        Assert.NotNull(Get(update).ReadAt);
    }

    [Fact]
    public void A_look_settles_a_finished_turn_but_not_a_question()
    {
        _outcomes[Agent] = new(_time.GetUtcNow().UtcDateTime, "Done: tests pass.");
        _outcomes[Other] = new(_time.GetUtcNow().UtcDateTime, "Shall I push it?");
        _follow.Look("window-1", "page", 1, [Agent, Other]);
        Advance(InboxFollow.LookDwell.TotalSeconds);
        _follow.Evaluate();
        Assert.False(_outcomes.ContainsKey(Agent));
        Assert.True(_outcomes.ContainsKey(Other));
    }

    [Fact]
    public void A_turn_that_ends_in_front_of_a_counted_look_is_read_as_it_appears()
    {
        var done = new ActivityPublisher.TurnOutcome(_time.GetUtcNow().UtcDateTime, "Done.");
        var asked = new ActivityPublisher.TurnOutcome(_time.GetUtcNow().UtcDateTime, "Push it?");
        Assert.False(_follow.ReadsAsItAppears(Agent, done));
        _follow.Look("window-1", "page", 1, [Agent]);
        Assert.False(_follow.ReadsAsItAppears(Agent, done));
        Advance(InboxFollow.LookDwell.TotalSeconds);
        Assert.True(_follow.ReadsAsItAppears(Agent, done));
        Assert.False(_follow.ReadsAsItAppears(Agent, asked));
        Assert.False(_follow.ReadsAsItAppears(Other, done));
    }

    [Fact]
    public void A_look_is_a_lease_that_lapses_when_the_window_stops_repeating_it()
    {
        var update = Post("update");
        _follow.Look("window-1", "page", 1, [Agent]);
        Advance(InboxFollow.LookLease.TotalSeconds + 1);
        _follow.Evaluate();
        Assert.Null(Get(update).ReadAt);
        Assert.Equal(0, _follow.LookCount);
    }

    [Fact]
    public void A_stale_report_is_ignored_and_a_gone_client_takes_its_looks()
    {
        Assert.True(_follow.Look("window-1", "page", 5, [Agent]));
        Assert.False(_follow.Look("window-1", "page", 4, []));
        Assert.Equal(1, _follow.LookCount);
        _follow.CleanupClient("window-1");
        Assert.Equal(0, _follow.LookCount);
    }

    [Fact]
    public void Any_window_looking_counts_and_the_others_agree()
    {
        var update = Post("update");
        _follow.Look("window-1", "page", 1, [Other]);
        _follow.Look("window-2", "page", 1, [Agent]);
        Advance(InboxFollow.LookDwell.TotalSeconds);
        _follow.Evaluate();
        // The read is the store's, broadcast to every window: one record, not a per-window flag.
        Assert.NotNull(Get(update).ReadAt);
    }

    [Fact]
    public void Looks_are_bounded_per_client_and_per_look()
    {
        for (var i = 0; i < InboxFollow.MaxViewersPerClient + 5; i++)
        {
            _follow.Look("window-1", $"page-{i}", 1, [Agent]);
            Advance(0.01);
        }
        Assert.Equal(InboxFollow.MaxViewersPerClient, _follow.LookCount);
    }

    // ── The agent's own updates ──────────────────────────────────────────────────────────────────

    [Fact]
    public void A_re_post_by_key_is_unread_and_unresolved_again()
    {
        var first = Post("action", key: "deploy", actions: Approve);
        Advance(1);
        _follow.Acted(Agent);
        Assert.NotNull(Get(first).Resolved);

        Advance(1);
        var again = Post("action", key: "deploy", actions: Approve);
        Assert.Equal(first.Id, again.Id);
        Assert.Null(again.Resolved);
        Assert.Null(again.ReadAt);
    }

    [Fact]
    public void The_poster_ending_resolves_an_action_only_it_could_hear()
    {
        var buttons = Post("action", actions: [new PostAction("yes", "Approve", "event"), new PostAction("run", "Run", "command:make")]);
        var noButtons = Post("action");
        var opensFile = Post("action", actions: [new PostAction("log", "Open log", "open-file:/w/app/build.log")]);
        var opensFileRead = Post("action", actions: [new PostAction("log", "Open log", "open-file:/w/app/test.log")]);
        _store.MarkRead([opensFileRead.Id], null);
        var update = Post("update");

        _follow.ProcessGone(Agent);

        Assert.Equal(InboxRule.PosterGoneReason, Get(buttons).Resolved?.Reason);
        // Its only answer was a reply to the poster, and nobody is left to hear one.
        Assert.Equal(InboxRule.PosterGoneReason, Get(noButtons).Resolved?.Reason);
        // The window opens the file itself, so an unread one still has something for the user; a read one has not.
        Assert.True(InboxRule.IsOpen(Get(opensFile)));
        Assert.Equal(InboxRule.PosterGoneReason, Get(opensFileRead).Resolved?.Reason);
        Assert.Null(Get(update).ReadAt);
    }

    [Fact]
    public void Pressing_an_action_resolves_it_as_pressed()
    {
        var n = Post("action", actions: [new PostAction("yes", "Approve", "event")]);
        var pressed = _store.Press(n.Id, "yes")!;
        Assert.Equal("pressed", pressed.Resolved?.Reason);
        Assert.False(InboxRule.IsOpen(pressed));
        // A later act keeps the first reason.
        Advance(1);
        _follow.Acted(Agent);
        Assert.Equal("pressed", Get(n).Resolved?.Reason);
    }

    [Fact]
    public void The_daemons_own_questions_are_answered_only_by_their_buttons()
    {
        var own = _store.Add(new Post("", "folder:/w/app", "app", "action", "warning", "beagleterm.config", "beagleterm.trust",
            "Trust this config?", null, null, [new PostAction("trust", "Trust", "event")], new PostFrom(Agent, null, null),
            default, default, null, null)).Post;
        Advance(1);
        _follow.Acted(Agent);
        _follow.ProcessGone(Agent);
        Assert.True(InboxRule.IsOpen(Get(own)));
    }

    [Fact]
    public void A_resolution_survives_a_restart()
    {
        using var temp = TestTempDir.Create("inbox-follow");
        var dir = temp.File("d");
        var path = Path.Combine(dir, "notices.db");
        var store = new PostStore(path, _time);
        var n = store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "t", null, null, [],
            new PostFrom(Agent, null, null), default, default, null, null)).Post;
        store.Resolve([n.Id], InboxRule.Answered);
        var reopened = new PostStore(path, _time);
        Assert.Equal(InboxRule.Answered, reopened.Get(n.Id)?.Resolved?.Reason);
        Assert.NotNull(reopened.Get(n.Id)?.ReadAt);
    }

    [Theory]
    [InlineData("Done: tests pass.", "finished")]
    [InlineData("Want me to commit it?  ", "asked")]
    [InlineData(null, "finished")]
    public void The_daemon_decides_whether_a_turn_ended_on_a_question(string? said, string kind) =>
        Assert.Equal(kind, new ActivityPublisher.TurnOutcome(DateTime.UtcNow, said).Kind);

    // ── What counts as the user typing ───────────────────────────────────────────────────────────

    [Fact]
    public void A_real_key_is_reported_and_a_terminal_reply_is_not()
    {
        var model = new ProcessModel
        {
            Id = "p-typed", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        using var proc = new ManagedProcess(model, new NullPty(), onExited: null);
        var typed = 0;
        proc.UserTyped = _ => typed++;

        proc.WriteInput(B64("\u001b[12;40R"), fromUser: true); // cursor-position reply
        proc.WriteInput(B64("\u001b[I"), fromUser: true);      // focus in
        proc.WriteInput(B64("y"), fromUser: false);            // an agent's send
        Assert.Equal(0, typed);

        proc.WriteInput(B64("y"), fromUser: true);
        Assert.Equal(1, typed);
    }

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private sealed class NullPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    [Fact]
    public void ALookEvaluation_ThatThrows_DoesNotEscapeTheTimer()
    {
        var reads = 0;
        using var follow = new InboxFollow(_store, _time) { OutcomeOf = _ => { reads++; throw new InvalidOperationException("activity"); } };
        follow.Look("window-1", "page", 1, [Agent]);

        for (var i = 0; i < 5; i++) Advance(InboxFollow.LookDwell.TotalSeconds);

        Assert.True(reads >= 2, $"read {reads} times");
    }
}
