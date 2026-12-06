using System.Text;
using BeagleTerm.SessionServer;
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
    private readonly NoticeStore _store;
    private readonly InboxFollow _follow;
    private readonly Dictionary<string, ActivityPublisher.TurnOutcome> _outcomes = new();

    public InboxFollowTests()
    {
        _store = new NoticeStore(null, _time);
        _follow = new InboxFollow(_store, _time, startTimer: false)
        {
            OutcomeOf = pid => _outcomes.TryGetValue(pid, out var o) ? o : null,
            SettleOutcome = pid => _outcomes.Remove(pid),
        };
    }

    public void Dispose() => _follow.Dispose();

    private Notice Post(string kind, string from = Agent, string? key = null, params NoticeAction[] actions) =>
        _store.Post(new Notice("", "folder:/w/app", "app", kind, "info", null, key, $"{kind} notice", null, null, actions,
            new NoticeFrom(from, "claude · app", "claude"), default, default, null, null)).Notice;

    private Notice Get(Notice n) => _store.Get(n.Id)!;

    private void Advance(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    // ── Acted: the user typed into the terminal ──────────────────────────────────────────────────

    [Fact]
    public void Typing_into_the_poster_resolves_its_action_notice_and_reads_its_update()
    {
        var action = Post("action");
        var update = Post("update");
        var answer = Post("answer");
        var elsewhere = Post("action", from: Other);
        Advance(1);

        _follow.Acted(Agent);

        Assert.Equal(new NoticeResolved(InboxRule.Answered, _time.GetUtcNow().UtcDateTime), Get(action).Resolved);
        Assert.NotNull(Get(action).ReadAt);
        Assert.NotNull(Get(update).ReadAt);
        Assert.Null(Get(update).Resolved);
        Assert.NotNull(Get(answer).ReadAt);
        // Another terminal's notice is not this terminal's answer.
        Assert.Null(Get(elsewhere).ReadAt);
        Assert.Null(Get(elsewhere).Resolved);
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
        var heard = new List<Notice>();
        _store.Changed = heard.Add;
        Post("action");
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
        var first = Post("action", key: "deploy");
        Advance(1);
        _follow.Acted(Agent);
        Assert.NotNull(Get(first).Resolved);

        Advance(1);
        var again = Post("action", key: "deploy");
        Assert.Equal(first.Id, again.Id);
        Assert.Null(again.Resolved);
        Assert.Null(again.ReadAt);
    }

    [Fact]
    public void The_poster_ending_resolves_an_action_whose_buttons_only_it_could_hear()
    {
        var buttons = Post("action", actions: [new NoticeAction("yes", "Approve", "event"), new NoticeAction("run", "Run", "command:make")]);
        var noButtons = Post("action");
        var opensFile = Post("action", actions: [new NoticeAction("log", "Open log", "open-file:/w/app/build.log")]);
        var update = Post("update");

        _follow.ProcessGone(Agent);

        Assert.Equal(InboxRule.PosterGoneReason, Get(buttons).Resolved?.Reason);
        Assert.True(InboxRule.IsOpen(Get(noButtons)));
        Assert.True(InboxRule.IsOpen(Get(opensFile)));
        Assert.Null(Get(update).ReadAt);
    }

    [Fact]
    public void Pressing_an_action_resolves_it_as_pressed()
    {
        var n = Post("action", actions: [new NoticeAction("yes", "Approve", "event")]);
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
        var own = _store.Post(new Notice("", "folder:/w/app", "app", "action", "warning", "beagleterm.config", "beagleterm.trust",
            "Trust this config?", null, null, [new NoticeAction("trust", "Trust", "event")], new NoticeFrom(Agent, null, null),
            default, default, null, null)).Notice;
        Advance(1);
        _follow.Acted(Agent);
        _follow.ProcessGone(Agent);
        Assert.True(InboxRule.IsOpen(Get(own)));
    }

    [Fact]
    public void A_resolution_survives_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-inbox-follow-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var path = Path.Combine(dir, "notices.db");
            var store = new NoticeStore(path, _time);
            var n = store.Post(new Notice("", "folder:/w/app", "app", "action", "info", null, null, "t", null, null, [],
                new NoticeFrom(Agent, null, null), default, default, null, null)).Notice;
            store.Resolve([n.Id], InboxRule.Answered);
            var reopened = new NoticeStore(path, _time);
            Assert.Equal(InboxRule.Answered, reopened.Get(n.Id)?.Resolved?.Reason);
            Assert.NotNull(reopened.Get(n.Id)?.ReadAt);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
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
}
