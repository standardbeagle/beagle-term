using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>The goals' methods: who may change one, what a terminal may suggest, and when a goal's day is over.</summary>
public sealed class ProjectGoalsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("goal-rpc");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 11, 30, 0, TimeSpan.Zero));
    private readonly string _terminal = "goal-test-" + Guid.NewGuid().ToString("N");
    private readonly ProjectEntry _web = new(Key, "git", "web", "github.com/acme/web", "/w/web", null, [], default, default, false);
    private readonly HostWork _host;
    private readonly ProjectGoalRpcHandler _handler;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private bool _unplaced;
    private IReadOnlyList<BacklogItem> _items = [];
    /// <summary>What git takes to answer.</summary>
    private Func<Task> _git = () => Task.CompletedTask;
    private const string Key = "origin:github.com/acme/web";

    public ProjectGoalsTests()
    {
        _host = Host(new GitHubReposTests.Gh(), new GoalStore(Path.Combine(_temp.Path, "goals.db"), _time));
        _handler = Handler(_host);
    }

    private HostWork Host(GitHubReposTests.Gh gh, GoalStore goals) => new(gh, _time, new WorktrackTasksTests.Worktrack { Installed = false })
    {
        Projects = () => [_web],
        Everywhere = async _ =>
        {
            await _git();
            return [
            (new LiveTerminal(_terminal, "helper", "claude", "working", default, null, "/w/web"), new ProjectRef(_web.Key, "web", "git"),
                new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "topic")),
            .. _unplaced ? [(new LiveTerminal("elsewhere", "elsewhere", "claude", "working", default, null, "/w/slow"), (ProjectRef?)null, new RepoIdentity(RepoIdentityStates.Error))]
                : Array.Empty<(LiveTerminal, ProjectRef?, RepoIdentity)>(),
            ];
        },
        Goals = goals,
        Items = () => _items,
        Zone = () => _zone,
    };

    private ProjectGoalRpcHandler Handler(HostWork host) => new(host) { Find = r => r is "web" or Key ? (_web, []) : (null, []) };

    public void Dispose()
    {
        ProcessTokens.Revoke(_terminal);
        _temp.Dispose();
    }

    private sealed class Connection : IAsyncDisposable
    {
        private readonly MemoryStream _output = new();
        private readonly ServerClient _client;
        private readonly ProjectGoalRpcHandler _handler;
        private readonly Dictionary<string, object?> _with;

        public Connection(ProjectGoalRpcHandler handler, Dictionary<string, object?> with)
        {
            (_handler, _with) = (handler, with);
            _client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        }

        private async Task<JsonElement> Ask(string method, object args)
        {
            var all = JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            foreach (var (name, value) in _with) all[name] = value;
            return await Send(method, JsonSerializer.SerializeToElement(all));
        }

        /// <summary>As another program may write it, and with nothing of its own.</summary>
        public async Task<JsonElement> Send(string method, JsonElement parameters)
        {
            var start = (int)_output.Length;
            await _handler.HandleAsync(method, _client, new JsonRpcRequest(1, method, parameters), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            using var answer = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray(), start, (int)_output.Length - start));
            return answer.RootElement.Clone();
        }

        /// <summary>From now on every request says so, or no longer does.</summary>
        public void Say(string name, object? value)
        {
            if (value is null) _with.Remove(name);
            else _with[name] = value;
        }

        public async Task<T> Call<T>(string method, object args)
        {
            var answer = await Ask(method, args);
            Assert.True(answer.TryGetProperty("result", out var result), answer.ToString());
            return result.Deserialize<T>()!;
        }

        public async Task<JsonElement> Refused(string method, object args)
        {
            var answer = await Ask(method, args);
            Assert.True(answer.TryGetProperty("error", out var error), answer.ToString());
            Assert.NotEqual("", error.GetProperty("message").GetString());
            return error.GetProperty("data");
        }

        public async Task<string> Message(string method, object args) => (await Ask(method, args)).GetProperty("error").GetProperty("message").GetString()!;

        public async Task<string?> Reason(string method, object args) => (await Refused(method, args)).GetProperty("reason").GetString();

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }

    /// <summary>The window lost its connection while git was asked, and asks on the next one whether all is done.</summary>
    [Fact]
    public async Task AnEmptyMerge_WaitsForAChangeOfAnotherConnection()
    {
        await using var before = Window();
        await using var after = Window();
        var goal = (await before.Call<GoalChange>("goal.create", new { title = "Autumn harvest" })).Goals[0];
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _git = () => { asked.TrySetResult(); return answer.Task; };
        var link = before.Call<GoalChange>("goal.link", new { id = goal.Id, project = "web", piece = "branch:topic", seen = (string?)null });
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        var settled = after.Call<GoalMergeResponse>("goal.merge", new { goals = Array.Empty<Goal>(), links = Array.Empty<GoalLink>() });
        // One that brings something waits for nobody.
        await using var third = Window();
        await third.Call<GoalMergeResponse>("goal.merge", new { goals = new[] { goal }, links = Array.Empty<GoalLink>() });
        Assert.False(settled.IsCompleted);

        answer.SetResult();
        await settled;
        Assert.Single(_host.Goals.Read().Links);
        await link;
    }

    private Connection Window() => new(_handler, new() { ["window"] = true });
    /// <summary>A program in the terminal, which also claims to be a window.</summary>
    private Connection Terminal() => new(_handler, new() { ["window"] = true, ["callerToken"] = ProcessTokens.Issue(_terminal) });
    /// <summary>The web host, which carries what the user does on a phone.</summary>
    private Connection Phone() => new(_handler, new() { ["window"] = true, ["remote"] = true });
    private Connection Nobody() => new(_handler, []);

    public static TheoryData<string, string> Changes()
    {
        var all = new TheoryData<string, string>();
        foreach (var (method, args) in new[]
                 {
                     ("goal.create", """{"title":"Other"}"""), ("goal.edit", """{"id":"ID","revision":1,"title":"Other","dueOn":null}"""), ("goal.delete", """{"id":"ID","revision":1}"""),
                     ("goal.restore", """{"id":"ID","revision":1}"""), ("goal.link", """{"id":"ID","project":"web","piece":"branch:topic","seen":null}"""),
                     ("goal.unlink", """{"project":"web","piece":"branch:topic","seen":null}"""), ("goal.take", """{"suggestion":"ID","seen":null}"""), ("goal.refuse", """{"suggestion":"ID"}"""),
                     ("piece.correct", """{"project":"web","piece":"branch:topic","part":"task:t1","belongs":true,"seen":null}"""),
                     ("goal.merge", """{"goals":[{"id":"ID","title":"Other","state":"open","revision":9,"changedAt":1,"createdAt":1}]}"""),
                 })
            all.Add(method, args);
        return all;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task OnlyTheWindowChangesGoals_WhateverATerminalClaims(string method, string args)
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = "Ship it" })).Goals[0];
        var asked = JsonSerializer.Deserialize<JsonElement>(args.Replace("ID", goal.Id));
        await using var terminal = Terminal();
        await using var nobody = Nobody();
        await using var phone = Phone();
        Assert.Equal("window-only", await phone.Reason(method, asked));
        Assert.Equal("window-only", await terminal.Reason(method, asked));
        Assert.Equal("window-only", await nobody.Reason(method, asked));
        Assert.Equal([goal], _host.Goals.Read().Goals.Values);
        Assert.Empty(_host.Goals.Read().Links);
    }

    [Fact]
    public async Task AConnectionThatShowsATerminalsToken_IsNoWindowFromThenOn()
    {
        await using var connection = Window();
        var goal = (await connection.Call<GoalChange>("goal.create", new { title = "Ship it" })).Goals[0];
        // Without claiming anything this time: it is the window from before.
        connection.Say("window", null);
        connection.Say("callerToken", ProcessTokens.Issue(_terminal));
        Assert.Equal("window-only", await connection.Reason("goal.delete", new { id = goal.Id, revision = 1 }));
        connection.Say("callerToken", null);
        connection.Say("window", true);
        Assert.Equal("window-only", await connection.Reason("goal.delete", new { id = goal.Id, revision = 1 }));
        Assert.Equal([goal], _host.Goals.Read().Goals.Values);
    }

    [Fact]
    public async Task TheUserCorrectsWhatBelongsToAPiece_AndTakesItBack()
    {
        await using var window = Window();
        string terminal = "terminal:" + _terminal;
        Task<WorkCorrectionChange> Say(string part, string piece, bool? belongs, string? seen) => window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part, piece, belongs, seen });

        // Until GitHub is read, any branch may be the shared one.
        await Pieces();
        var taken = (await Say(terminal, "branch:topic", false, null)).Set!;
        // The answer was lost, and the window asks again.
        Assert.Equal(taken, (await Say(terminal, "branch:topic", false, null)).Set);
        var piece = Assert.Single(await Pieces());
        Assert.Equal("bad-request", await window.Reason("piece.correct", new { project = "web", part = terminal, piece = terminal, belongs = false, seen = taken.Version }));
        Assert.Equal((terminal, "user"), (piece.Id, piece.Terminals.Single().By));
        Assert.Equal([taken], piece.Corrections);

        // Another window had not seen that.
        Assert.Equal("changed", await window.Reason("piece.correct", new { project = "web", part = terminal, piece = "branch:next", belongs = true, seen = (string?)null }));
        var put = (await Say(terminal, "branch:next", true, taken.Version)).Set!;
        Assert.Equal("branch:next", Assert.Single(await Pieces()).Id);

        // Taking it out of there takes that word back; that it is not on its proven branch still holds.
        Assert.Equal([put], (await Say(terminal, "branch:next", false, put.Version)).Removed);
        Assert.Equal(terminal, Assert.Single(await Pieces()).Id);
        Assert.Equal([taken], (await Say(terminal, "branch:topic", null, taken.Version)).Removed);
        Assert.Equal("branch:topic", Assert.Single(await Pieces()).Id);
        Assert.Empty(_host.Goals.Read().Corrections);
    }

    [Fact]
    public async Task AChangeIsUndone_WithAllItReplaced_OrNotAtAll()
    {
        await using var window = Window();
        string terminal = "terminal:" + _terminal;
        Task<WorkCorrectionChange> Say(string piece, bool? belongs, string? seen) => window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part = terminal, piece, belongs, seen });
        object Undo(WorkCorrectionChange did) => new { project = "web", part = terminal, piece = (did.Set ?? did.Removed[0]).Piece, belongs = (bool?)null, seen = did.Set?.Version, again = did.Removed };
        IReadOnlyList<WorkCorrection> Kept() => [.. _host.Goals.Read().Corrections.OrderBy(c => c.At)];

        await Pieces();
        var taken = (await Say("branch:topic", false, null)).Set!;
        var put = (await Say("branch:next", true, taken.Version)).Set!;
        var back = await Say("branch:topic", true, put.Version);
        Assert.Equal([taken, put], back.Removed.OrderBy(c => c.At));
        Assert.Equal([back.Set!], Kept());

        await window.Call<WorkCorrectionChange>("piece.correct", Undo(back));
        Assert.Equal([taken, put], Kept());
        Assert.Equal("branch:next", Assert.Single(await Pieces()).Id);
        // The answer was lost, and the window asks again.
        await window.Call<WorkCorrectionChange>("piece.correct", Undo(back));
        Assert.Equal([taken, put], Kept());

        // A word that was taken back comes again, though the part is no longer in the piece it was taken out of.
        var without = await Say("branch:topic", null, taken.Version);
        await window.Call<WorkCorrectionChange>("piece.correct", Undo(without));
        Assert.Equal([taken, put], Kept());

        // Something else was said meanwhile: all stays as it is.
        var gone = await Say("branch:next", null, put.Version);
        var other = (await Say("branch:other", true, taken.Version)).Set!;
        Assert.Equal("changed", await window.Reason("piece.correct", Undo(gone)));
        Assert.Equal([taken, other], Kept());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeThatReplacedNothing_IsNotSaidToBeUndone_WhenThePartWasPutElsewhereSince(bool belongs)
    {
        await using var window = Window();
        string terminal = "terminal:" + _terminal;
        Task<WorkCorrectionChange> Say(string piece, bool? says, string? seen) => window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part = terminal, piece, belongs = says, seen });
        await Pieces();
        var piece = belongs ? "branch:next" : "branch:topic";
        var first = await Say(piece, belongs, null);
        Assert.Empty(first.Removed);
        var undo = new { project = "web", part = terminal, piece, belongs = (bool?)null, seen = first.Set!.Version, again = first.Removed };

        var since = (await Say("branch:other", true, first.Set.Version)).Set!;
        Assert.Equal("changed", await window.Reason("piece.correct", undo));
        Assert.Equal(since, _host.Goals.Read().Corrections.Single(c => c.Belongs));

        await Say("branch:other", null, since.Version);
        await window.Call<WorkCorrectionChange>("piece.correct", undo);
        Assert.Empty(_host.Goals.Read().Corrections);
        // The answer was lost, and the window asks again.
        await window.Call<WorkCorrectionChange>("piece.correct", undo);
        Assert.Empty(_host.Goals.Read().Corrections);
    }

    [Fact]
    public async Task WhatWasSaidOfAnItemsPiece_IsUndone_AfterTheItemGotATerminal()
    {
        await using var window = Window();
        var item = new BacklogItem { Id = "b", Project = Key, ProjectName = "web", Agent = "claude", Prompt = "do it", Title = "Next", State = BacklogStates.Queued, Checkout = "/w/web" };
        _items = [item];
        await Pieces();
        object Say(string piece, bool? belongs, string? seen) => new { project = "web", part = "task:t1", piece, belongs, seen };
        var added = (await window.Call<WorkCorrectionChange>("piece.correct", Say("item:b", true, null))).Set!;
        _items = [item with { State = BacklogStates.Running, ProcessId = _terminal }];
        var removed = await window.Call<WorkCorrectionChange>("piece.correct", Say((await Pieces()).Single(p => p.Backlog.Count > 0).Id, false, added.Version));
        Assert.Equal([added], removed.Removed);
        await window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part = "task:t1", piece = added.Piece, belongs = (bool?)null, seen = (string?)null, again = removed.Removed });
        Assert.Equal([added], _host.Goals.Read().Corrections);
    }

    [Theory]
    [InlineData("true", "[]", null)]
    [InlineData("true", "[OK]", "bad-request")]
    [InlineData("null", "{}", "bad-request")]
    [InlineData("null", "[7]", "bad-request")]
    [InlineData("null", "[OK,OK]", "bad-request")]
    [InlineData("null", "[{\"piece\":\"branch:x\",\"belongs\":true,\"at\":1,\"version\":\"no\"}]", "bad-request")]
    [InlineData("null", "[{\"piece\":\"x\",\"belongs\":true,\"at\":1,\"version\":\"VERSION\"}]", "bad-request")]
    [InlineData("null", "[{\"piece\":\"branch:x\",\"belongs\":true,\"at\":9000000000000000,\"version\":\"VERSION\"}]", "bad-request")]
    public async Task WhatIsPutBack_HasToBeWhatThisHostSaid(string belongs, string again, string? reason)
    {
        await using var window = Window();
        await Pieces();
        var version = GoalRules.NewVersion();
        again = again.Replace("OK", "{\"piece\":\"branch:x\",\"belongs\":true,\"at\":1,\"version\":\"VERSION\"}", StringComparison.Ordinal).Replace("VERSION", version, StringComparison.Ordinal);
        var asked = JsonDocument.Parse($$"""{"project":"web","part":"task:t1","piece":"branch:topic","belongs":{{belongs}},"seen":null,"again":{{again}}}""").RootElement;
        if (reason is null) Assert.NotNull((await window.Call<WorkCorrectionChange>("piece.correct", asked)).Set);
        else
        {
            Assert.Equal(reason, await window.Reason("piece.correct", asked));
            Assert.Empty(_host.Goals.Read().Corrections);
        }
    }

    [Fact]
    public async Task WhatWasPutWithAnItem_IsTakenOutOfTheBranchTheItemWentTo()
    {
        await using var window = Window();
        string terminal = "terminal:" + _terminal;
        var item = new BacklogItem { Id = "b", Project = Key, ProjectName = "web", Agent = "claude", Prompt = "do it", Title = "Next", State = BacklogStates.Queued, Checkout = "/w/web" };
        _items = [item];
        await Pieces();
        var put = (await window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part = terminal, piece = "item:b", belongs = true, seen = (string?)null })).Set!;
        Assert.Equal("item:b", Assert.Single(await Pieces()).Id);

        _items = [item with { State = BacklogStates.Running, Worktree = new BacklogWorktree("/w/b", "next", "abc", "/w/web") }];
        Assert.Equal(("branch:next", put), (Assert.Single(await Pieces()).Id, Assert.Single((await Pieces())[0].Corrections)));
        var change = await window.Call<WorkCorrectionChange>("piece.correct", new { project = "web", part = terminal, piece = "branch:next", belongs = false, seen = put.Version });
        Assert.Equal([put], change.Removed);
        Assert.Equal("branch:topic", Assert.Single(await Pieces()).Id);
    }

    [Theory]
    [InlineData("branch:topic", "branch:topic", true, "bad-request")]
    [InlineData("task:", "branch:topic", true, "bad-request")]
    [InlineData("pr:9", "branch:topic", true, "not-found")]
    [InlineData("task:t1", "pr:9", true, "not-found")]
    [InlineData("task:t1", "branch:topic", false, "not-found")]
    [InlineData("task:t1", "branch:nothing-here", true, "not-found")]
    public async Task ACorrectionOfWhatIsNotThere_IsRefused(string part, string piece, bool belongs, string reason)
    {
        await using var window = Window();
        Assert.Equal(reason, await window.Reason("piece.correct", new { project = "web", part, piece, belongs, seen = (string?)null }));
        Assert.Empty(_host.Goals.Read().Corrections);
    }

    [Fact]
    public void NoPhoneReachesAGoalsMethod()
    {
        var everything = DeviceGate.Scopes.Keys.ToArray();
        var methods = typeof(ProjectGoalCapabilityMethods).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.Contains("goal.merge", methods);
        // The one name the window's messages share with a method that only reads (AgentStartGateTests has the window's names).
        const string read = "goal:history";
        foreach (var type in methods.SelectMany(m => new[] { m, m.Replace('.', ':') }).Where(t => t != read))
        {
            Assert.NotNull(DeviceGate.Refuse(everything, type, JsonSerializer.SerializeToElement(new { })));
            Assert.False(DeviceGate.RouterGate.Allows(type), type);
        }
    }

    [Fact]
    public async Task ATerminal_SuggestsForThePieceItIsOn_AndTheUserTakesIt()
    {
        await Pieces();
        await using var terminal = Terminal();
        var suggested = await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        Assert.Equal((Key, "branch:topic", new GoalSuggester(_terminal, "helper", "claude")), (suggested.Project, suggested.Piece, suggested.From));
        var piece = Assert.Single(await Pieces());
        Assert.Null(piece.Goal);
        Assert.Equal([suggested], piece.Suggestions);

        await using var window = Window();
        await window.Call<GoalChange>("goal.take", new { suggestion = suggested.Id, seen = (string?)null });
        piece = Assert.Single(await Pieces());
        Assert.Equal("Ship it", piece.Goal?.Title);
        Assert.Empty(piece.Suggestions);
        Assert.Equal("already-linked", await terminal.Reason("goal.suggest", new { title = "Ship it" }));
    }

    [Fact]
    public async Task WorkIsGone_OnlyWhereAllOfItsProjectWasRead()
    {
        var gh = new GitHubReposTests.Gh();
        var host = Host(gh, new GoalStore(Path.Combine(_temp.Path, "small.db"), _time, new GoalStore.Limits(Suggestions: 2)));
        await using var terminal = new Connection(Handler(host), new() { ["callerToken"] = ProcessTokens.Issue(_terminal) });
        var from = new GoalSuggester("another");
        foreach (var branch in new[] { "branch:old", "branch:older" }) host.Goals.Suggest(Key, branch, new HashSet<string> { branch }, null, "Old", null, from);
        _time.Advance(TimeSpan.FromDays(31));

        // No pull request was read yet, then not all of them.
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Ship it" }));
        await host.GitHub.GetAsync(_web.OriginUrl, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Ship it" }));

        (gh.Body, gh.ETag) = (gh.Body.Replace("\"totalCount\":70", "\"totalCount\":1"), "W/\"two\"");
        _time.Advance(TimeSpan.FromHours(1));
        await host.GitHub.GetAsync(_web.OriginUrl, true, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        // A terminal that nobody can place may be the one on that work.
        _unplaced = true;
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Ship it" }));
        _unplaced = false;
        await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        Assert.Equal(["Old", "Ship it"], host.Goals.Read().Suggestions.Select(s => s.Suggestion.Title).Order());
    }

    [Fact]
    public async Task ASuggestionForWorkThatIsGone_StaysThirtyDays_AndWhileTheGoalsCannotBeRead()
    {
        var gh = new GitHubReposTests.Gh();
        gh.Body = gh.Body.Replace("\"totalCount\":70", "\"totalCount\":1");
        var unread = false;
        var goals = new GoalStore(Path.Combine(_temp.Path, "small.db"), _time, new GoalStore.Limits(Suggestions: 2))
        {
            BeforeBegin = () =>
            {
                if (!unread) return;
                unread = false;
                throw new IOException("not now");
            },
        };
        var host = Host(gh, goals);
        await using var terminal = new Connection(Handler(host), new() { ["callerToken"] = ProcessTokens.Issue(_terminal) });
        void Old(string title) => goals.Suggest(Key, "branch:old", new HashSet<string> { "branch:old" }, null, title, null, new GoalSuggester("another"));
        string[] Kept() => [.. goals.Read().Suggestions.Select(s => s.Suggestion.Title).Order(StringComparer.Ordinal)];
        Old("Of day 0");
        _time.Advance(TimeSpan.FromDays(2));
        Old("Of day 2");
        _time.Advance(TimeSpan.FromDays(29));
        await host.GitHub.GetAsync(_web.OriginUrl, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        // What the user is shown is read first; the change itself finds the file again.
        unread = true;
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Ship it" }));
        Assert.False(unread);
        Assert.Equal(["Of day 0", "Of day 2"], Kept());

        await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        Assert.Equal(["Of day 2", "Ship it"], Kept());
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Another" }));
        Assert.Equal(["Of day 2", "Ship it"], Kept());
    }

    [Fact]
    public async Task TheLimitOfATerminal_HoldsWhileTheGoalsCannotBeRead()
    {
        var unread = false;
        var goals = new GoalStore(Path.Combine(_temp.Path, "limit.db"), _time, new GoalStore.Limits(OpenOfTerminal: 1))
        {
            BeforeBegin = () =>
            {
                if (!unread) return;
                unread = false;
                throw new IOException("not now");
            },
        };
        await using var terminal = new Connection(Handler(Host(new GitHubReposTests.Gh(), goals)), new() { ["callerToken"] = ProcessTokens.Issue(_terminal) });
        await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        // What the user is shown is read first; the change itself finds the file again.
        unread = true;
        Assert.Equal("full", await terminal.Reason("goal.suggest", new { title = "Another" }));
        Assert.False(unread);
        Assert.Equal("Ship it", Assert.Single(goals.Read().Suggestions).Suggestion.Title);
    }

    [Fact]
    public async Task AGoalChosenBeforeGitHubWasRead_StaysWithTheWork()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = "Ship it" })).Goals[0];
        await window.Call<GoalChange>("goal.link", new { id = goal.Id, project = "web", piece = "terminal:" + _terminal, seen = (string?)null });
        var moment = await _host.NowAsync([_web], CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(("terminal:" + _terminal, goal.Id), (Assert.Single(moment.Pieces(moment.Projects[0])).Id, moment.Pieces(moment.Projects[0])[0].Goal?.Id));
        var after = Assert.Single(await Pieces());
        Assert.Equal(("branch:topic", goal.Id), (after.Id, after.Goal?.Id));
    }

    [Fact]
    public async Task ASuggestion_NeedsAProvenTerminalAndWorkThatIsThere()
    {
        await using var window = Window();
        await using var nobody = Nobody();
        await using var terminal = Terminal();
        Assert.Equal("no-identity", await window.Reason("goal.suggest", new { title = "Ship it" }));
        Assert.Equal("no-identity", await nobody.Reason("goal.suggest", new { title = "Ship it", processId = _terminal }));
        Assert.Equal("not-found", await terminal.Reason("goal.suggest", new { title = "Ship it", piece = "branch:gone" }));
        Assert.Equal("not-found", await terminal.Reason("goal.suggest", new { goal = "gone" }));
        Assert.Equal("bad-request", await terminal.Reason("goal.suggest", new { }));
        Assert.Equal("bad-request", await terminal.Reason("goal.suggest", new { goal = "g", title = "t" }));
        Assert.Empty(_host.Goals.Read().Suggestions);
    }

    [Fact]
    public async Task AnEdit_ChangesWhatItNames_AndSaysWhichDayItIsToHave()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = " Ship it ", dueOn = "2027-01-15" })).Goals[0];
        Assert.Equal("Ship it", goal.Title);
        var done = (await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 1, state = "done", dueOn = "2027-01-15" })).Goals[0];
        Assert.Equal(("Ship it", "done", "2027-01-15"), (done.Title, done.State, done.DueOn));
        // It may have meant that there is to be none: what is null is often left out on the way.
        Assert.Contains("dueOn", await window.Message("goal.edit", new { id = goal.Id, revision = 2, title = "Other" }));
        Assert.Equal(done, _host.Goals.Read().Goals[goal.Id]);
        Assert.Null((await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 2, dueOn = (string?)null })).Goals[0].DueOn);

        var stale = await window.Refused("goal.edit", new { id = goal.Id, revision = 1, title = "Other", dueOn = (string?)null });
        Assert.Equal(("changed", 3L), (stale.GetProperty("reason").GetString(), stale.GetProperty("goal").GetProperty("revision").GetInt64()));
        foreach (var bad in new object[] { new { title = "" }, new { title = "a\nb" }, new { title = "x", dueOn = "2027-02-30" }, new { title = "x", dueOn = 5 } })
            Assert.Equal("bad-request", await window.Reason("goal.create", bad));
        Assert.Equal("bad-request", await window.Reason("goal.edit", new { id = goal.Id, revision = 3, state = "later", dueOn = (string?)null }));
        Assert.Equal("bad-request", await window.Reason("goal.edit", new { id = goal.Id, title = "no revision", dueOn = (string?)null }));
        Assert.Equal("bad-request", await window.Reason("goal.link", new { id = goal.Id, project = "web", piece = "topic", seen = (string?)null }));
        Assert.Equal("bad-request", await window.Reason("goal.link", new { id = goal.Id, project = "web", piece = "branch:topic" }));
    }

    [Fact]
    public async Task AChoiceMadeOnWhatIsNoLongerShown_IsRefusedWithWhatItIsNow()
    {
        await using var window = Window();
        var ids = new List<string>();
        foreach (var title in new[] { "A", "B" }) ids.Add((await window.Call<GoalChange>("goal.create", new { title })).Goals[0].Id);
        Assert.Null(Assert.Single(await Pieces()).GoalChoice);
        var link = (await window.Call<GoalChange>("goal.link", new { id = ids[0], project = "web", piece = "branch:topic", seen = (string?)null })).Links[0];
        Assert.Equal(link.Version, Assert.Single(await Pieces()).GoalChoice);

        var refused = await window.Refused("goal.link", new { id = ids[1], project = "web", piece = "branch:topic", seen = (string?)null });
        Assert.Equal(("changed", ids[0]), (refused.GetProperty("reason").GetString(), refused.GetProperty("link").GetProperty("goalId").GetString()));
        Assert.Equal("changed", await window.Reason("goal.unlink", new { project = "web", piece = "branch:topic", seen = "0badcafe" }));
        // What is so already is no change, whatever was shown.
        Assert.Equal([link], (await window.Call<GoalChange>("goal.link", new { id = ids[0], project = "web", piece = "branch:topic", seen = (string?)null })).Links);
        // The list of goals names the choice too.
        var listed = (await window.Call<ProjectGoalsResponse>("project.goals", new { })).Goals[0].Pieces[0];
        Assert.Null((await window.Call<GoalChange>("goal.unlink", new { project = "web", piece = listed.Piece, seen = listed.Choice })).Links[0].GoalId);
        Assert.Null(Assert.Single(await Pieces()).Goal);
    }

    [Fact]
    public async Task ASuggestionTheUserIsNotShown_IsInNobodysWay()
    {
        await Pieces();
        await using var terminal = Terminal();
        // For work that is gone, as many as wait of one terminal at most.
        for (var i = 0; i < new GoalStore.Limits().OpenOfTerminal; i++)
            _host.Goals.Suggest(Key, $"branch:gone-{i}", new HashSet<string> { $"branch:gone-{i}" }, null, "Old", null, new GoalSuggester(_terminal));
        _time.Advance(TimeSpan.FromMinutes(1));
        await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
    }

    [Fact]
    public async Task WhatIsSaidOfABadId_IsTrue()
    {
        await using var window = Window();
        Assert.Contains("missing", await window.Message("goal.delete", new { revision = 1 }));
        Assert.Contains("longer", await window.Message("goal.delete", new { id = new string('x', GoalRules.MaxIdChars + 1), revision = 1 }));
    }

    [Fact]
    public async Task AMerge_TakesWhatItUnderstands_AndNamesTheRest()
    {
        await using var window = Window();
        var goal = new Goal("g", "Ship it", "open", 1, 1, 1) { Version = "0000000a" };
        var merged = await window.Call<GoalMergeResponse>("goal.merge", new { goals = new[] { goal, goal with { Id = "h", State = "a-newer-word" } }, links = new[]
        {
            new GoalLink(Key, "branch:topic", "g", 1, 1) { Version = "0000000a" }, new GoalLink("repo:/w/web", "branch:topic", "g", 1, 1) { Version = "0000000b" },
        } });
        Assert.Equal([goal], merged.Goals);
        Assert.Single(merged.Links);
        Assert.Equal([("repo:/w/web branch:topic", "one-host"), ("h", "bad-request")], merged.Refused.Select(r => (r.Record, r.Reason)));
        Assert.Equal("Ship it", Assert.Single(await Pieces()).Goal?.Title);

        Assert.Equal("bad-request", await window.Reason("goal.merge", new { goals = Enumerable.Range(0, GoalStore.MaxMerge + 1).Select(i => goal with { Id = $"{i}" }) }));
        Assert.Equal("bad-request", await window.Reason("goal.merge", new { goals = 5 }));
        Assert.Single(_host.Goals.Read().Goals);
    }

    [Fact]
    public async Task ARecordThisBuildCannotRead_KeepsNoOtherOut()
    {
        await using var window = Window();
        var sent = JsonSerializer.Deserialize<JsonElement>("""
            {"goals":[{"id":"a","title":"A","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000a"},
                      {"id":"b","title":"B","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000b","dueOn":{"day":"2027-01-15"}},
                      null,
                      {"id":"c","title":"C","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000c"}],
             "links":[{"project":"KEY","piece":"branch:x","goalId":"a","revision":"1","changedAt":1,"version":"0000000d"},
                      {"project":"KEY","piece":"branch:topic","goalId":"c","revision":1,"changedAt":1,"version":"0000000e"}]}
            """.Replace("KEY", Key));
        var merged = await window.Call<GoalMergeResponse>("goal.merge", sent);
        Assert.Equal(["a", "c"], merged.Goals.Select(g => g.Id));
        Assert.Equal(["branch:topic"], merged.Links.Select(l => l.Piece));
        Assert.Equal([("b", "bad-request"), ("", "bad-request"), (Key + " branch:x", "bad-request")], merged.Refused.Select(r => (r.Record, r.Reason)));
        Assert.Equal("C", Assert.Single(await Pieces()).Goal?.Title);
    }

    [Fact]
    public async Task ARecordThatCannotBeWrittenBack_KeepsNoOtherOut()
    {
        await using var window = Window();
        using var sent = JsonDocument.Parse("""
            {"window":true,
             "goals":[{"id":"a","title":"A","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000a","extra":"\ud800"},
                      {"\ud800":1,"id":"b","title":"B","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000b"},
                      {"id":"c","title":"C","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000c","extra":"\ud83d\ude00"}]}
            """);
        var answer = await window.Send("goal.merge", sent.RootElement);
        Assert.True(answer.TryGetProperty("result", out var result), answer.ToString());
        var merged = result.Deserialize<GoalMergeResponse>()!;
        Assert.Equal(["c"], merged.Goals.Select(g => g.Id));
        Assert.Equal([("a", "bad-request"), ("b", "bad-request")], merged.Refused.Select(r => (r.Record, r.Reason)));
        Assert.Equal(["c"], _host.Goals.Read().Goals.Keys);
    }

    [Fact]
    public async Task ALinkThatNamesNothing_HasAnEmptyName()
    {
        await using var window = Window();
        // The first is not understood, the second not read.
        var merged = await window.Call<GoalMergeResponse>("goal.merge", new { links = new object[] { new { revision = 1 }, new { revision = "1" } } });
        Assert.Equal(["", ""], merged.Refused.Select(r => r.Record));
    }

    [Fact]
    public async Task ASuggestionTakenOnWhatIsNoLongerShown_IsRefusedWithWhatItIsNow()
    {
        await Pieces();
        await using var terminal = Terminal();
        await using var window = Window();
        var suggested = await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        var other = (await window.Call<GoalChange>("goal.create", new { title = "Other" })).Goals[0];
        var link = (await window.Call<GoalChange>("goal.link", new { id = other.Id, project = "web", piece = "branch:topic", seen = (string?)null })).Links[0];

        Assert.Contains("seen", await window.Message("goal.take", new { suggestion = suggested.Id }));
        var refused = await window.Refused("goal.take", new { suggestion = suggested.Id, seen = (string?)null });
        Assert.Equal(("changed", other.Id), (refused.GetProperty("reason").GetString(), refused.GetProperty("link").GetProperty("goalId").GetString()));
        // Nothing of it was done: no goal was made, and the suggestion still waits.
        Assert.Equal([other], _host.Goals.Read().Goals.Values);
        Assert.Equal(suggested.Id, Assert.Single(Assert.Single(await Pieces()).Suggestions).Id);

        await window.Call<GoalChange>("goal.take", new { suggestion = suggested.Id, seen = link.Version });
        Assert.Equal("Ship it", Assert.Single(await Pieces()).Goal?.Title);
    }

    [Fact]
    public async Task WhatANewerBuildWroteInARecord_IsKeptThroughAChangeAndSentOn()
    {
        await using var window = Window();
        var sent = JsonSerializer.Deserialize<JsonElement>($$$"""
            {"goals":[{"id":"g","title":"Ship it","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"0000000a","about":{"why":"it pays"}}],
             "links":[{"project":"{{{Key}}}","piece":"branch:topic","goalId":"g","revision":1,"changedAt":1,"version":"0000000b","rank":3}]}
            """);
        Assert.Empty((await window.Call<GoalMergeResponse>("goal.merge", sent)).Refused);
        await window.Call<GoalChange>("goal.edit", new { id = "g", revision = 1, title = "Ship it well", dueOn = (string?)null });
        await window.Call<GoalChange>("goal.unlink", new { project = "web", piece = "branch:topic", seen = "0000000b" });
        var held = await window.Call<JsonElement>("goal.records", new { });
        var goal = held.GetProperty("goals")[0];
        Assert.Equal(("Ship it well", "it pays"), (goal.GetProperty("title").GetString(), goal.GetProperty("about").GetProperty("why").GetString()));
        Assert.Equal((JsonValueKind.Null, 3), (held.GetProperty("links")[0].GetProperty("goalId").ValueKind, held.GetProperty("links")[0].GetProperty("rank").GetInt32()));
        // Too much of it is refused, never cut.
        var much = new { goals = new[] { new { id = "h", title = "T", state = "open", revision = 1, changedAt = 1, createdAt = 1, version = "0000000c", about = new string('x', GoalRules.MaxUnknownChars) } } };
        Assert.Equal("bad-request", Assert.Single((await window.Call<GoalMergeResponse>("goal.merge", much)).Refused).Reason);
    }

    [Fact]
    public async Task ADay_IsOverWhenItIsOverForTheReader()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = "Ship it", dueOn = "2026-12-24" })).Goals[0];
        await window.Call<GoalChange>("goal.link", new { id = goal.Id, project = "web", piece = "branch:topic", seen = (string?)null });

        // It is half past eleven in the morning in UTC: the 25th has begun in the east, and the 24th has only begun in the west.
        foreach (var (hours, over) in new[] { (14, true), (0, false), (-11, false) })
        {
            _zone = TimeZoneInfo.CreateCustomTimeZone($"z{hours}", TimeSpan.FromHours(hours), null, null);
            var by = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.FromHours(hours)).ToUnixTimeMilliseconds();
            var listed = Assert.Single((await window.Call<ProjectGoalsResponse>("project.goals", new { })).Goals);
            Assert.Equal((long?)by, listed.DueBy);
            Assert.Equal(over, listed.Overdue);
            Assert.Equal(new WorkLate(over ? "late" : "in-time", "date", by, Goal: "Ship it"), Assert.Single(await Pieces()).Late);
        }

        // One that is reached holds nothing to its day.
        _zone = TimeZoneInfo.CreateCustomTimeZone("z14", TimeSpan.FromHours(14), null, null);
        await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 1, state = "done", dueOn = "2026-12-24" });
        Assert.False(Assert.Single((await window.Call<ProjectGoalsResponse>("project.goals", new { })).Goals).Overdue);
        Assert.NotEqual("date", Assert.Single(await Pieces()).Late?.By);
    }

    [Fact]
    public async Task TheList_IsForAnyone_AndSaysWhatIsUnderEach()
    {
        await using var window = Window();
        var ids = new List<string>();
        foreach (var (title, due) in new[] { ("B later", "2027-02-01"), ("A no day", null), ("C sooner", (string?)"2027-01-01"), ("D gone", null) })
            ids.Add((await window.Call<GoalChange>("goal.create", new { title, dueOn = due })).Goals[0].Id);
        await window.Call<GoalChange>("goal.link", new { id = ids[1], project = "web", piece = "branch:topic", seen = (string?)null });
        await window.Call<GoalChange>("goal.delete", new { id = ids[3], revision = 1 });

        await using var nobody = Nobody();
        var all = await nobody.Call<ProjectGoalsResponse>("project.goals", new { });
        Assert.Equal(("ok", null), (all.Store, all.Text));
        Assert.Equal(["C sooner", "B later", "A no day"], all.Goals.Select(g => g.Goal.Title));
        Assert.Equal([(Key, "branch:topic")], all.Goals[2].Pieces.Select(p => (p.Project, p.Piece)));
        Assert.Equal("D gone", (await nobody.Call<ProjectGoalsResponse>("project.goals", new { deleted = true })).Goals[^1].Goal.Title);
        Assert.Equal(["A no day"], (await nobody.Call<ProjectGoalsResponse>("project.goals", new { project = "web" })).Goals.Select(g => g.Goal.Title));
        Assert.Equal("not-found", await nobody.Reason("project.goals", new { project = "other" }));
        Assert.Equal((4, 1), ((await nobody.Call<GoalRecordsResponse>("goal.records", new { })).Goals.Count, (await nobody.Call<GoalRecordsResponse>("goal.records", new { })).Links.Count));
    }

    [Fact]
    public async Task GoalsThatCannotBeRead_AreSaid_AndTheWorkIsStillShown()
    {
        await using var window = Window();
        await window.Call<GoalChange>("goal.create", new { title = "Ship it" });
        File.Delete(Path.Combine(_temp.Path, "goals.db"));
        var listed = await window.Call<ProjectGoalsResponse>("project.goals", new { });
        Assert.Equal(("unavailable", true), (listed.Store, listed.Text is { Length: > 0 }));
        Assert.Equal("not-saved", await window.Reason("goal.create", new { title = "Other" }));
        Assert.Equal("not-read", await window.Reason("goal.records", new { }));
        Assert.Single(await Pieces());
        Assert.NotEqual("", (await _host.NowAsync([_web], CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Goals.Text ?? "");
    }

    /// <summary>The pieces a terminal is on, once GitHub has said which branch is the shared one.</summary>
    private async Task<IReadOnlyList<WorkPiece>> Pieces()
    {
        await _host.GitHub.GetAsync(_web.OriginUrl, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var moment = await _host.NowAsync([_web], CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return [.. moment.Pieces(moment.Projects[0]).Where(p => p.Terminals.Count > 0)];
    }
}
