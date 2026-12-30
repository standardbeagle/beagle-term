using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// The daemon's own notices about its host (<see cref="HostNotices"/>) are host-scoped posts the daemon writes and
/// takes back: a shutdown plan's (driven by the real <see cref="ShutdownPlanner"/>), a live upgrade's, and a dropped
/// notification's. The window renders them from the post feed; what each is and when it ends is decided here.
/// </summary>
public sealed class HostNoticesTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    private sealed class Host(HostNotices notices) : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public IReadOnlyList<ShutdownTerminal> Terminals() => Live.ToList();
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
        public void PlanNotice(ShutdownNotice notice) => notices.Shutdown(notice);
    }

    private (PostStore Store, HostNotices Notices, ShutdownPlanner Planner, Host Host) Make()
    {
        var store = new PostStore(null, _time);
        var notices = new HostNotices(store, _time, "box");
        var host = new Host(notices);
        host.Live.Add(new ShutdownTerminal("a", "%1", "claude", "working"));
        return (store, notices, new ShutdownPlanner(host, _time, startTimer: false), host);
    }

    private static List<Post> Open(PostStore store, string? key = null)
        => store.List(Post.HostProjectKey).Where(p => p.InQueue && (key is null || p.Key == key)).ToList();

    private static ShutdownRequest Req(string action, bool untilIdle = false)
        => new(action, "a newer build", TimeSpan.FromSeconds(30), false, false, null, "window", untilIdle);

    [Fact]
    public void TerminalsThatWontSurvive_AreSaidOnce_AndTakenBackWhenTheyDoAgain()
    {
        var (store, notices, _, _) = Make();
        notices.TerminalHost("why");
        var post = Assert.Single(Open(store, HostNotices.TerminalHostKey));
        store.Dismiss([post.Id], null);
        notices.TerminalHost("why"); // the next terminal
        Assert.Empty(Open(store, HostNotices.TerminalHostKey));

        notices.TerminalHost(null);
        notices.TerminalHost("again");
        Assert.Single(Open(store, HostNotices.TerminalHostKey));
        // The next server starts with this one's notice still there.
        new HostNotices(store, _time, "box").TerminalHost(null);
        Assert.Empty(Open(store, HostNotices.TerminalHostKey));
    }

    /// <summary>
    /// Dismissed, the same cause is not brought up by the next server, which first says that it has not looked. Another cause is,
    /// and so is the same one after terminals did outlive the server again.
    /// </summary>
    [Fact]
    public void TerminalsThatWontSurvive_Dismissed_AreNotSaidAgainByTheNextServer()
    {
        using var dir = TestTempDir.Create("posts");
        (PostStore, HostNotices) Start()
        {
            var store = new PostStore(dir.File("posts.db"), _time);
            return (store, new HostNotices(store, _time, "box"));
        }
        void Dismiss(PostStore store) => store.Dismiss([Assert.Single(Open(store, HostNotices.TerminalHostKey)).Id], null);

        var (before, first) = Start();
        first.TerminalHost("blocked");
        Dismiss(before);

        var (after, next) = Start();
        next.TerminalHostNotLooked();
        next.TerminalHost("blocked");
        Assert.Empty(Open(after, HostNotices.TerminalHostKey));

        next.TerminalHost("does not start");
        Assert.Equal("does not start", Assert.Single(Open(after, HostNotices.TerminalHostKey)).Body);
        Dismiss(after);
        next.TerminalHost(null);
        next.TerminalHost("does not start");
        Assert.Single(Open(after, HostNotices.TerminalHostKey));

        // Not dismissed: a server that has not looked takes it back.
        var (last, third) = Start();
        third.TerminalHostNotLooked();
        Assert.Empty(Open(last, HostNotices.TerminalHostKey));
    }

    /// <summary>A branch is news once for the commit it is at: not after a restart, and not when the user closed the notice.</summary>
    [Fact]
    public void ALeftBranch_IsSaidOnce_AndTakenBackWhenItIsSettled()
    {
        using var dir = TestTempDir.Create("posts");
        var store = new PostStore(dir.File("posts.db"), _time);
        var notices = new HostNotices(store, _time, "box");
        var told = new BranchesTold(dir.File("told.json"));
        const string key = HostNotices.BranchesKeyPrefix + "p";
        void See(params (string Name, string Tip)[] left)
        {
            var now = new ProjectBranches("p", _time.GetUtcNow().UtcDateTime, [.. left.Select(l => new BranchWork(
                new BranchFacts(l.Name, l.Tip, true, null, null, 1, 0, _time.GetUtcNow().UtcDateTime, "Ada"), null, true, null, BranchStanding.Leftover))], null, []);
            notices.BranchesLeft("p", "app", [.. left.Select(l => l.Name)], "not on main", told.News(now));
        }

        See(("bl/a", "1"));
        store.Dismiss([Assert.Single(Open(store, key)).Id], null);
        See(("bl/a", "1"));
        told = new BranchesTold(dir.File("told.json"));
        See(("bl/a", "1"));
        Assert.Empty(Open(store, key));

        See(("bl/a", "1"), ("bl/b", "2"));
        Assert.Contains("bl/b", Assert.Single(Open(store, key)).Body);
        See();
        Assert.Empty(Open(store, key));
    }

    /// <summary>Another cause needs another step, so its words replace the first ones.</summary>
    [Fact]
    public void TerminalsThatWontSurvive_ForAnotherReason_AreSaidWithThatOne()
    {
        var (store, notices, _, _) = Make();
        notices.TerminalHost("does not start");
        notices.TerminalHost("blocked");
        Assert.Equal("blocked", Assert.Single(Open(store, HostNotices.TerminalHostKey)).Body);
    }

    [Fact]
    public void ANoticeThatCouldNotBeWritten_IsWrittenWithTheNextReport()
    {
        var (store, notices, _, _) = Make();
        var (full, written) = (true, 0);
        store.Changed += _ => { if (full) throw new IOException("disk full"); written++; };
        notices.TerminalHost("why");
        full = false;
        notices.TerminalHost("why");
        notices.TerminalHost("why");
        Assert.Equal(1, written);
    }

    [Fact]
    public void DataOnAShare_IsSaidOncePerFolder_AndTakenBackWhenItMoves()
    {
        var (store, notices, _, _) = Make();
        void Say(string? share, string folder) => notices.DataOnShare(share, folder, @"C:\local\data", "set it so");

        Say(@"\\files\home", @"H:\bt");
        var post = Assert.Single(Open(store, HostNotices.DataOnShareKey));
        Assert.Contains(@"H:\bt, on the network share \\files\home", post.Body);
        Assert.Contains(@"copy the folder to C:\local\data. Then set it so", post.Body);

        // Dismissed: the same folder is not brought up again, another one is.
        store.Dismiss([post.Id], null, reason: "user");
        Say(@"\\files\home", @"H:\bt");
        Assert.Empty(Open(store, HostNotices.DataOnShareKey));
        Say(@"\\files\other", @"O:\bt");
        Assert.Single(Open(store, HostNotices.DataOnShareKey));

        Say(null, @"C:\local\data");
        Assert.Empty(Open(store, HostNotices.DataOnShareKey));

        // Taken back by the server, not by the user: back on the share it is said again.
        Say(@"\\files\other", @"O:\bt");
        Assert.Single(Open(store, HostNotices.DataOnShareKey));
    }

    [Fact]
    public void DataOnAShare_Dismissed_IsNotSaidAgainByTheNextServer()
    {
        using var dir = TestTempDir.Create("posts");
        void Say(PostStore store) => new HostNotices(store, _time, "box").DataOnShare(@"\\files\home", @"H:\bt", @"C:\local\data", "set it so");

        var before = new PostStore(dir.File("posts.db"), _time);
        Say(before);
        before.Dismiss([Assert.Single(Open(before, HostNotices.DataOnShareKey)).Id], null);

        var after = new PostStore(dir.File("posts.db"), _time);
        Say(after);
        Assert.Empty(Open(after, HostNotices.DataOnShareKey));

        // It was moved to this computer and back: that is news.
        new HostNotices(after, _time, "box").DataOnShare(null, @"C:\local\data", @"C:\local\data", "set it so");
        Say(after);
        Assert.Single(Open(after, HostNotices.DataOnShareKey));
    }

    [Fact]
    public async Task APendingStop_IsAHostPostAskingTheUserToDecide_AndCancellingTakesItBack()
    {
        var (store, _, planner, _) = Make();

        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionStop));

        var post = Assert.Single(Open(store));
        Assert.Equal(HostNotices.ShutdownKey, post.Key);
        Assert.Equal(Post.HostScope, post.Scope);
        Assert.Equal("box", post.ProjectName);
        Assert.Equal("decide", post.Demand);
        Assert.Null(post.From.ProcessId);
        Assert.Equal([HostNotices.ActNow, HostNotices.ActCancel], post.Actions.Select(a => a.Id));
        Assert.Contains("a newer build", post.Body);

        Assert.True(planner.Cancel(null, "window", null).Cancelled);
        Assert.Empty(Open(store));
    }

    [Fact]
    public async Task AReplaceSwitchedToUntilIdle_IsLeftNothingToDecide_AndProceedingTakesItBack()
    {
        var (store, _, planner, _) = Make();
        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace));
        Assert.Equal([HostNotices.ActNow, HostNotices.ActIdle, HostNotices.ActCancel], Assert.Single(Open(store)).Actions.Select(a => a.Id));

        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace, untilIdle: true));

        var waiting = Assert.Single(Open(store));
        Assert.Equal("ambient", waiting.Demand);
        Assert.Empty(waiting.Actions);

        await planner.AnnounceAsync(Req(ShutdownPlanner.ActionReplace) with { Immediately = true });
        Assert.Empty(Open(store));
    }

    /// <summary>A phone sees the question too. A press on an earlier one names an action that is gone.</summary>
    [Fact]
    public void APlanThatAsksAboutUnsavedText_NamesTheShells_AndAsks()
    {
        var store = new PostStore(null, _time);
        var notices = new HostNotices(store, _time, "box");
        UnsavedQuestion Question(long number) => new(number, [new ShutdownTerminal("p1", null, "bash", "idle", "~/work"), new ShutdownTerminal("p2", null, "pwsh", "idle")]);
        ShutdownNotice Asks(long number) => new("sd-1", ShutdownPlanner.StatePending, ShutdownPlanner.ActionReplace, "newer build", Live: false, UntilIdle: true)
            { Question = Question(number) };

        notices.Shutdown(Asks(1));
        notices.Shutdown(Asks(2));

        var post = Assert.Single(Open(store));
        Assert.Contains("bash in ~/work, pwsh", post.Body);
        Assert.Equal([HostNotices.ActGoOn(Question(2)), HostNotices.ActCancel], post.Actions.Select(a => a.Id));
    }

    [Fact]
    public void AShutdownNoticeAnEarlierDaemonLeft_IsTakenBackAtStart()
    {
        var store = new PostStore(null, _time);
        new HostNotices(store, _time, "box").Shutdown(new ShutdownNotice("sd-1", ShutdownPlanner.StatePending,
            ShutdownPlanner.ActionReplace, "upgrade", Live: true, UntilIdle: false));
        Assert.Single(Open(store));

        new HostNotices(store, _time, "box").ClearStale();

        Assert.Empty(Open(store));
    }

    [Fact]
    public void APromptNoticeAnEarlierDaemonLeft_IsTakenBackAtStart()
    {
        var store = new PostStore(null, _time);
        new HostNotices(store, _time, "box").PromptWaiting(new string('a', 32), "name");
        Assert.Single(Open(store));

        new HostNotices(store, _time, "box").ClearStale();

        Assert.Empty(Open(store));
    }

    [Fact]
    public void ALiveUpgradeThatCutSomethingOff_IsAnOutcomeNamingWhat_OnePerHost()
    {
        var store = new PostStore(null, _time);
        var notices = new HostNotices(store, _time, "box");

        notices.UpgradedWithCuts(["1 terminal was ended"]);
        notices.UpgradedWithCuts(["2 /claude chats were ended (Restart resumes with --resume)"]);

        var post = Assert.Single(Open(store));
        Assert.Equal(HostNotices.UpgradedKey, post.Key);
        Assert.Equal("outcome", post.Demand);
        Assert.Equal("warning", post.Severity);
        Assert.Contains("2 /claude chats were ended", post.Body);
        Assert.Empty(post.Actions);
    }

    [Fact]
    public void ALiveUpgradeThatCutNothingOff_PostsNothing()
    {
        var store = new PostStore(null, _time);
        new HostNotices(store, _time, "box").UpgradedWithCuts([]);
        Assert.Empty(Open(store));
    }

    private sealed class UpgradeHost : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<LedgerTerminal> Other = [];
        public LiveUpgradeReadiness Readiness = LiveUpgradeReadiness.Unavailable("not asked");
        public IReadOnlyList<ShutdownTerminal> Terminals() => Live.ToList();
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LedgerTerminal> OtherWork() => Other.ToList();
        public LiveUpgradeReadiness LiveUpgrade() => Readiness;
    }

    /// <summary>
    /// The donor reads what the upgrade cuts off from its own live preview, before it hands over (the successor sees only
    /// what moved): nothing when every terminal moves and nothing runs, else one past-tense line per kind.
    /// </summary>
    [Fact]
    public void TheDonor_NamesWhatTheUpgradeCutOff_FromItsOwnPreview_AndNothingWhenItImpactsNothing()
    {
        var host = new UpgradeHost();
        host.Live.Add(new ShutdownTerminal("pty", null, "shell", ActivityClassifier.Idle));
        host.Live.Add(new ShutdownTerminal("pipes", null, "claude", ActivityClassifier.Idle, Agent: "claude"));
        host.Readiness = new LiveUpgradeReadiness(true, null, new HashSet<string>(["pty", "pipes"], StringComparer.Ordinal), Shells: 1);
        var planner = new ShutdownPlanner(host, _time, startTimer: false);

        Assert.Empty(BeagleTerm.SessionServer.SessionServer.UpgradeCutLines(planner));

        host.Readiness = new LiveUpgradeReadiness(true, null, new HashSet<string>(["pty"], StringComparer.Ordinal), Shells: 1);
        host.Other.Add(new LedgerTerminal(LedgerKinds.ExecId("e1"), ActivityClassifier.Working, null, "make") { Kind = LedgerKinds.Exec });
        Assert.Equal(
            ["1 /claude chat was ended (Restart resumes with --resume)", "1 running PowerShell command was stopped"],
            BeagleTerm.SessionServer.SessionServer.UpgradeCutLines(planner));
    }

    [Fact]
    public void ADroppedNotification_AsksTheUserToRepeatIt_WrittenOncePerMethodPerWindow()
    {
        var store = new PostStore(null, _time);
        var notices = new HostNotices(store, _time, "box");

        Assert.True(notices.Busy("acp.permission_response"));
        Assert.False(notices.Busy("acp.permission_response"));
        Assert.True(notices.Busy("process.input"));
        _time.Advance(HostNotices.BusyEvery);
        Assert.True(notices.Busy("acp.permission_response"));

        var posts = Open(store);
        Assert.Equal(2, posts.Count);
        var busy = Assert.Single(posts, p => p.Key == HostNotices.BusyKeyPrefix + "acp.permission_response");
        Assert.Equal("blocked", busy.Demand);
        Assert.Equal("warning", busy.Severity);
        Assert.Contains("acp.permission_response", busy.Body);
    }

    [Fact]
    public async Task PressingTheShutdownNotice_ChoosesForItsOwnPlan_AndAPostNotOursIsLeftAlone()
    {
        var (store, notices, planner, _) = Make();
        var chosen = new TaskCompletionSource<(string Action, string Plan)>(TaskCreationOptions.RunContinuationsAsynchronously);
        notices.ShutdownChoice = (action, plan) => { chosen.TrySetResult((action, plan.Id)); return Task.CompletedTask; };
        var announced = await planner.AnnounceAsync(Req(ShutdownPlanner.ActionStop));
        var post = Assert.Single(Open(store));

        var pressed = store.Press(post.Id, HostNotices.ActCancel)!;
        Assert.True(notices.OnPressed(pressed));
        Assert.Equal((HostNotices.ActCancel, announced.Plan.Id), await chosen.Task.WaitAsync(TestTimeouts.Hang));

        // A terminal's post under the same key (it could not post one: the prefix is reserved) is not the daemon's.
        var theirs = pressed with { From = new PostFrom("p-1", "agent", null) };
        Assert.False(notices.OnPressed(theirs));
    }

    /// <summary>
    /// A console prompt's notice is its record in the shared model: it names the prompt (the phone reads and answers it
    /// by that id), says what is asked and never an answer, and when the user answers on any client it is resolved as
    /// answered ON that client before it leaves every queue.
    /// </summary>
    [Fact]
    public void AConsolePromptNotice_NamesThePrompt_AndAnAnswerResolvesItOnTheClientThatGaveIt()
    {
        var (store, notices, _, _) = Make();
        var promptId = Guid.NewGuid().ToString("N");
        var removed = new List<(IReadOnlyList<Post> Posts, string Reason)>();
        Post? resolved = null;
        store.Changed += p => { if (p.Resolved is not null) resolved = p; };
        store.Removed += (ids, reason) => removed.Add((ids, reason));

        notices.PromptWaiting(promptId, "Your name");
        var post = Assert.Single(Open(store));
        Assert.Equal(promptId, HostNotices.PromptIdOf(post));
        Assert.Equal("blocked", post.Demand);
        Assert.Contains("“Your name”", post.Body);
        Assert.Contains("Answer it here", post.Body);

        notices.PromptClosed(promptId, ConsolePromptBroker.Outcome.Answered, ClientKinds.Web);

        Assert.Empty(Open(store));
        Assert.Contains(removed, r => r.Posts.Any(p => p.Id == post.Id));
        Assert.NotNull(resolved);
        Assert.Equal("answered", resolved!.Resolved!.Reason);
        Assert.Equal(ClientKinds.Web, resolved.Resolved.On);
    }

    [Fact]
    public void AConsolePromptNotice_ThatTimedOut_IsWithdrawnWithNoClientNamed()
    {
        var (store, notices, _, _) = Make();
        var promptId = Guid.NewGuid().ToString("N");
        notices.PromptWaiting(promptId, "");
        Assert.Contains("for input", Assert.Single(Open(store)).Body);
        notices.PromptClosed(promptId, ConsolePromptBroker.Outcome.TimedOut, null);
        Assert.Empty(Open(store));
        Assert.Null(HostNotices.PromptIdOf(new Post("x", Post.HostProjectKey, "box", "update", "info", "other", HostNotices.PromptKeyPrefix + promptId,
            null, null, null, [], new PostFrom("p1", null, null), default, default, null, null)));
    }

    [Fact]
    public void MessagesGivenUp_AreOneNotice_WithHowManyAndTheLatest()
    {
        var (store, notices, _, _) = Make();
        MessageRpcHandler.GivenUp Mail(int n) => new("m" + n, "lead", "far/reviewer", _time.GetUtcNow().UtcDateTime, "text " + n);

        notices.MailGivenUp([]);
        Assert.Empty(Open(store));
        notices.MailGivenUp([Mail(1)]);
        var one = Assert.Single(Open(store));
        Assert.Equal(("outcome", "A message was never delivered"), (one.Demand, one.Title));
        Assert.Matches(@"- \[2026-12-01 (\d\d:\d\d) UTC\]\(time:2026-12-01T\1:\d\dZ\), lead to far/reviewer: text 1", one.Body);

        notices.MailGivenUp([.. Enumerable.Range(1, 12).Select(Mail)]);
        var all = Assert.Single(Open(store));
        Assert.Equal("12 messages were never delivered", all.Title);
        Assert.Contains("text 12", all.Body);
        Assert.DoesNotContain("text 4\n", all.Body);
    }

    [Fact]
    public void ASharedId_IsAskedOnce_TakenBackWhenItEnds_AndAFailedNewIdIsAskedAgain()
    {
        var (store, notices, _, _) = Make();
        var saved = false;
        var asked = 0;
        notices.NewId = () => { asked++; return saved; };

        notices.SameId(null);
        Assert.Empty(Open(store));
        notices.SameId("far");
        notices.SameId("far");
        var post = Assert.Single(Open(store));
        Assert.Equal("decide", post.Demand);
        Assert.Equal([HostNotices.ActNewId, HostNotices.ActKeepId], post.Actions.Select(a => a.Id));

        Assert.True(notices.OnPressed(Pressed(post, HostNotices.ActKeepId)));
        Assert.Equal(0, asked);
        Assert.True(notices.OnPressed(Pressed(post, HostNotices.ActNewId)));
        Assert.Equal(1, asked);
        Assert.Equal("The new BeagleTerm id could not be saved", Assert.Single(Open(store)).Title);

        notices.SameId(null);
        Assert.Empty(Open(store));
    }

    private Post Pressed(Post post, string action) => post with { Pressed = new(action, _time.GetUtcNow().UtcDateTime) };
}
