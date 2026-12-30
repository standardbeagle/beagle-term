using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// An agent that ended its turn without a closing word (docs/design/backlog/DESIGN.md §5.4). When it is reminded beside what else keeps its session
/// open is the models' (tests/Statewalk/models/backlog-close.kdl, backlog-slot-agy.kdl); here are the reasons those leave out, what is typed, and
/// what a daemon that takes over goes on from.
/// </summary>
public sealed class BacklogReminderTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("reminders");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _sent = [];
    private readonly HashSet<string> _live = [];
    private BacklogAgentFacts _facts = Rests;
    private BacklogTerminalFacts _terminal = new(0, false, false, "m1", "It works now.");
    private bool _delivered = true, _atLimit;

    private static BacklogAgentFacts Rests => new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false);

    public void Dispose() => _temp.Dispose();

    private BacklogService NewService(string? db = null, string instance = "d1") => new(new BacklogStore(db), _time, maxRunning: 2)
    {
        NudgeOnChange = false, InstanceId = instance, ProjectRoot = _ => _temp.Path, IsLive = _live.Contains, Main = new BacklogMain(_time),
        Branches = new BranchLedger(new BacklogMain(_time), new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time),
        FactsOf = pid => _live.Contains(pid) ? _facts : null,
        CloseFactsOf = pid => _live.Contains(pid) ? _terminal : null,
        CloseTerminal = (_, _) => Task.FromResult(false),
        AtLimit = _ => _atLimit,
        AskAgent = (_, text, _) =>
        {
            if (_delivered) _sent.Add(text);
            return Task.FromResult(_delivered);
        },
        Start = (item, _, _, _) =>
        {
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        },
    };

    private async Task<string> Started(BacklogService s, string agent = BacklogAgents.Claude)
    {
        var id = s.Add(new BacklogService.AddRequest("folder:/app", "app", agent, "do it", "work", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await s.TickAsync(CancellationToken.None);
        s.Runs("p-" + id, "c-1");
        return id;
    }

    private async Task Pass(BacklogService s, int minutes)
    {
        for (var i = 0; i < 2 * minutes; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await s.TickAsync(CancellationToken.None);
            await s.CloseFinishedAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task It_is_reminded_twice_with_the_ways_to_say_it_and_then_shown_as_ended_without_closing()
    {
        using var s = NewService();
        var id = await Started(s);
        await Pass(s, 3);
        var text = Assert.Single(_sent);
        Assert.All([id, $"`bctl backlog done {id}`", $"`bctl backlog done {id} --given-up`", "question card"], part => Assert.Contains(part, text));
        Assert.Null(s.UnclosedText(s.Store.Get(id)!));
        await Pass(s, 60);
        Assert.Equal(2, _sent.Count);
        Assert.Contains("ended without closing", s.UnclosedText(s.Store.Get(id)!));

        // Late is not too late, from its agent or the user.
        Assert.Equal(BacklogService.Outcome.Done, s.SetLanding(id, BacklogLanding.Landed));
        Assert.Null(s.UnclosedText(s.Store.Get(id)!));
        s.OnExited("p-" + id, 0);
        Assert.True(s.Store.Get(id)!.Succeeded);
    }

    [Theory]
    [InlineData("question")]
    [InlineData("background")]
    [InlineData("wake-up")]
    [InlineData("child")]
    [InlineData("needs-input")]
    [InlineData("mail")]
    [InlineData("typing")]
    [InlineData("stay")]
    [InlineData("paused")]
    [InlineData("limit")]
    [InlineData("solved")]
    [InlineData("given up")]
    public async Task It_is_not_reminded_while_something_goes_on_or_it_has_said_so(string why)
    {
        using var s = NewService();
        var id = await Started(s);
        _facts = why switch
        {
            "question" => Rests with { OpenQuestion = true },
            "background" => Rests with { Activity = "working", InBackground = true },
            "wake-up" => Rests with { WakeUps = 1 },
            "child" => Rests with { Children = 1 },
            _ => Rests,
        };
        _terminal = why switch
        {
            "needs-input" => _terminal with { Needs = new BacklogNeed("log in") },
            "mail" => _terminal with { Unread = 1 },
            "typing" => _terminal with { Typing = true },
            _ => _terminal,
        };
        _atLimit = why == "limit";
        if (why == "paused") s.SetPaused(null, true);
        if (why == "stay") s.StayOpen(id, TimeSpan.FromHours(2));
        if (why is "solved" or "given up") s.SetLanding(id, why == "solved" ? BacklogLanding.Landed : BacklogLanding.GivenUp, "p-" + id);
        await Pass(s, 30);
        Assert.Empty(_sent);
        Assert.Null(s.Store.Get(id)!.Silence);
    }

    [Fact]
    public async Task One_that_could_not_be_typed_does_not_count()
    {
        using var s = NewService();
        var id = await Started(s);
        _delivered = false;
        await Pass(s, 10);
        Assert.Null(s.Store.Get(id)!.Silence);
        _delivered = true;
        await Pass(s, 1);
        Assert.Single(_sent);
    }

    [Fact]
    public async Task A_turn_of_its_own_does_not_begin_the_count_anew_and_one_of_the_user_does()
    {
        using var s = NewService();
        var id = await Started(s);
        await Pass(s, 3);
        foreach (var _ in Enumerable.Range(0, 3))
        {
            // It answers the reminder with a turn, and says nothing again.
            _facts = new("working", OwnWord: true);
            await Pass(s, 1);
            _facts = Rests;
            await Pass(s, 6);
        }
        Assert.Equal((2, BacklogSilenceStep.Unclosed), (_sent.Count, s.Store.Get(id)!.Silence!.Step));

        _facts = new("working", OwnWord: true, UserPromptAt: _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        await Pass(s, 1);
        Assert.Null(s.Store.Get(id)!.Silence);
        _facts = Rests with { UserPromptAt = _facts.UserPromptAt };
        await Pass(s, 3);
        Assert.Equal(3, _sent.Count);
    }

    [Theory]
    [InlineData(BacklogAgents.Claude, 3)]
    [InlineData(BacklogAgents.Agy, 5)] // it can't say whether it asked something, and gets longer
    public async Task A_server_that_takes_over_does_not_repeat_a_reminder(string agent, int firstAfter)
    {
        var db = Path.Combine(_temp.Path, "backlog.db");
        if (agent == BacklogAgents.Agy) _facts = Rests with { Asked = null, NeverSaysAsked = true };
        string id;
        using (var s = NewService(db))
        {
            id = await Started(s, agent);
            await Pass(s, firstAfter - 1);
            Assert.Equal(agent == BacklogAgents.Agy ? 0 : 1, _sent.Count);
            await Pass(s, 1);
            Assert.Single(_sent);
        }
        using var next = NewService(db, "d2");
        await Pass(next, 2);
        Assert.Single(_sent);
        await Pass(next, 30);
        Assert.Equal((2, BacklogSilenceStep.Unclosed), (_sent.Count, next.Store.Get(id)!.Silence!.Step));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)] // its merged work says it
    [InlineData(true, true, false)] // unless a question of its was open
    public async Task An_exit_with_0_counts_as_solved_only_with_a_word_or_merged_work(bool asks, bool merged, bool solved)
    {
        using var s = NewService();
        var told = new List<bool>();
        s.LeaseEnded = (_, done, _) => told.Add(done);
        s.Claim = (_, _) => Task.FromResult(new BacklogClaim(new BacklogLease("me", null, null, 60, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held)));
        var id = await Started(s);
        if (asks) _facts = Rests with { OpenQuestion = true };
        await s.TickAsync(CancellationToken.None);
        if (merged) s.Store.Put(s.Store.Get(id)! with { Worked = true, Landing = BacklogLanding.Landed });
        s.OnExited("p-" + id, 0);
        var item = s.Store.Get(id)!;
        Assert.Equal((solved, !solved), (item.Succeeded, item.IsUnclosed));
        Assert.Equal(solved ? [true] : [], told);
        Assert.Equal(solved, s.UnclosedText(item) is null);
    }

    [Theory]
    [InlineData(false, false, false)] // it changed nothing, so nothing shows how it ended
    [InlineData(true, false, true)]
    [InlineData(false, true, true)] // old branches that are settled are what it was to do
    public void Nothing_left_off_main_shows_the_end_only_of_work_there_was(bool worked, bool settlesBranches, bool shown)
    {
        using var s = NewService();
        var item = s.Add(new BacklogService.AddRequest("folder:/app", "app", BacklogAgents.Claude, "do it", "work", null, BacklogPriority.Normal, null, null, null)).Item!;
        item = item with { Worked = worked, SettlesBranches = settlesBranches };
        Assert.Equal(shown, BacklogClosingWord.IsShownByWork(item, nothingLeft: true));
        Assert.False(BacklogClosingWord.IsShownByWork(item));
    }
}
