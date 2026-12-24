using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>The goals' methods: who may change one, what a terminal may suggest, and when a goal's day is over.</summary>
public sealed class ProjectGoalsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("goal-rpc");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 11, 30, 0, TimeSpan.Zero));
    private readonly string _terminal = "goal-test-" + Guid.NewGuid().ToString("N");
    private readonly ProjectEntry _web = new("key:web", "git", "web", "github.com/acme/web", "/w/web", null, [], default, default, false);
    private readonly HostWork _host;
    private readonly ProjectGoalRpcHandler _handler;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;

    public ProjectGoalsTests()
    {
        _host = new HostWork(new GitHubReposTests.Gh(), _time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Projects = () => [_web],
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>(
                [(new LiveTerminal(_terminal, "helper", "claude", "working", default, null, "/w/web"), new ProjectRef(_web.Key, "web", "git"),
                    new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "topic"))]),
            Goals = new GoalStore(Path.Combine(_temp.Path, "goals.db"), _time),
            Zone = () => _zone,
        };
        _handler = new ProjectGoalRpcHandler(_host) { Find = r => r is "web" or "key:web" ? (_web, []) : (null, []) };
    }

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
            var start = (int)_output.Length;
            await _handler.HandleAsync(method, _client, new JsonRpcRequest(1, method, JsonSerializer.SerializeToElement(all)), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            using var answer = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray(), start, (int)_output.Length - start));
            return answer.RootElement.Clone();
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

        public async Task<string?> Reason(string method, object args) => (await Refused(method, args)).GetProperty("reason").GetString();

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }

    private Connection Window() => new(_handler, new() { ["window"] = true });
    /// <summary>A program in the terminal, which also claims to be a window.</summary>
    private Connection Terminal() => new(_handler, new() { ["window"] = true, ["callerToken"] = ProcessTokens.Issue(_terminal) });
    private Connection Nobody() => new(_handler, []);

    public static TheoryData<string, string> Changes()
    {
        var all = new TheoryData<string, string>();
        foreach (var (method, args) in new[]
                 {
                     ("goal.create", """{"title":"Other"}"""), ("goal.edit", """{"id":"ID","revision":1,"title":"Other"}"""), ("goal.delete", """{"id":"ID","revision":1}"""),
                     ("goal.restore", """{"id":"ID","revision":1}"""), ("goal.link", """{"id":"ID","project":"web","piece":"branch:topic"}"""),
                     ("goal.unlink", """{"project":"web","piece":"branch:topic"}"""), ("goal.take", """{"suggestion":"ID"}"""), ("goal.refuse", """{"suggestion":"ID"}"""),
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
        Assert.Equal("window-only", await terminal.Reason(method, asked));
        Assert.Equal("window-only", await nobody.Reason(method, asked));
        Assert.Equal([goal], _host.Goals.Read().Goals.Values);
        Assert.Empty(_host.Goals.Read().Links);
    }

    [Fact]
    public async Task ATerminal_SuggestsForThePieceItIsOn_AndTheUserTakesIt()
    {
        await Pieces();
        await using var terminal = Terminal();
        var suggested = await terminal.Call<GoalSuggestion>("goal.suggest", new { title = "Ship it" });
        Assert.Equal(("key:web", "branch:topic", new GoalSuggester(_terminal, "helper", "claude")), (suggested.Project, suggested.Piece, suggested.From));
        var piece = Assert.Single(await Pieces());
        Assert.Null(piece.Goal);
        Assert.Equal([suggested], piece.Suggestions);

        await using var window = Window();
        await window.Call<GoalChange>("goal.take", new { suggestion = suggested.Id });
        piece = Assert.Single(await Pieces());
        Assert.Equal("Ship it", piece.Goal?.Title);
        Assert.Empty(piece.Suggestions);
        Assert.Equal("already-linked", await terminal.Reason("goal.suggest", new { title = "Ship it" }));
    }

    [Fact]
    public async Task AGoalChosenBeforeGitHubWasRead_StaysWithTheWork()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = "Ship it" })).Goals[0];
        await window.Call<GoalChange>("goal.link", new { id = goal.Id, project = "web", piece = "terminal:" + _terminal });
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
    public async Task AnEdit_ChangesWhatItNames_AndNullTakesTheDayOff()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = " Ship it ", dueOn = "2027-01-15" })).Goals[0];
        Assert.Equal("Ship it", goal.Title);
        var done = (await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 1, state = "done" })).Goals[0];
        Assert.Equal(("Ship it", "done", "2027-01-15"), (done.Title, done.State, done.DueOn));
        Assert.Null((await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 2, dueOn = (string?)null })).Goals[0].DueOn);

        var stale = await window.Refused("goal.edit", new { id = goal.Id, revision = 1, title = "Other" });
        Assert.Equal(("changed", 3L), (stale.GetProperty("reason").GetString(), stale.GetProperty("goal").GetProperty("revision").GetInt64()));
        foreach (var bad in new object[] { new { title = "" }, new { title = "a\nb" }, new { title = "x", dueOn = "2027-02-30" }, new { title = "x", dueOn = 5 } })
            Assert.Equal("bad-request", await window.Reason("goal.create", bad));
        Assert.Equal("bad-request", await window.Reason("goal.edit", new { id = goal.Id, revision = 3, state = "later" }));
        Assert.Equal("bad-request", await window.Reason("goal.edit", new { id = goal.Id, title = "no revision" }));
        Assert.Equal("bad-request", await window.Reason("goal.link", new { id = goal.Id, project = "web", piece = "topic" }));
    }

    [Fact]
    public async Task AMerge_TakesWhatItUnderstands_AndNamesTheRest()
    {
        await using var window = Window();
        var goal = new Goal("g", "Ship it", "open", 1, 1, 1);
        var merged = await window.Call<GoalMergeResponse>("goal.merge", new { goals = new[] { goal, goal with { Id = "h", State = "a-newer-word" } }, links = new[] { new GoalLink("key:web", "branch:topic", "g", 1, 1) } });
        Assert.Equal([goal], merged.Goals);
        Assert.Single(merged.Links);
        Assert.Equal([("h", "bad-request")], merged.Refused.Select(r => (r.Record, r.Reason)));
        Assert.Equal("Ship it", Assert.Single(await Pieces()).Goal?.Title);

        Assert.Equal("bad-request", await window.Reason("goal.merge", new { goals = Enumerable.Range(0, GoalStore.MaxMerge + 1).Select(i => goal with { Id = $"{i}" }) }));
        Assert.Equal("bad-request", await window.Reason("goal.merge", new { goals = 5 }));
        Assert.Equal("bad-request", await window.Reason("goal.merge", new { goals = new object?[] { null } }));
        Assert.Single(_host.Goals.Read().Goals);
    }

    [Fact]
    public async Task ADay_IsOverWhenItIsOverForTheReader()
    {
        await using var window = Window();
        var goal = (await window.Call<GoalChange>("goal.create", new { title = "Ship it", dueOn = "2026-12-24" })).Goals[0];
        await window.Call<GoalChange>("goal.link", new { id = goal.Id, project = "web", piece = "branch:topic" });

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
        await window.Call<GoalChange>("goal.edit", new { id = goal.Id, revision = 1, state = "done" });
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
        await window.Call<GoalChange>("goal.link", new { id = ids[1], project = "web", piece = "branch:topic" });
        await window.Call<GoalChange>("goal.delete", new { id = ids[3], revision = 1 });

        await using var nobody = Nobody();
        var all = await nobody.Call<ProjectGoalsResponse>("project.goals", new { });
        Assert.Equal(("ok", null), (all.Store, all.Text));
        Assert.Equal(["C sooner", "B later", "A no day"], all.Goals.Select(g => g.Goal.Title));
        Assert.Equal([new GoalPiece("key:web", "branch:topic")], all.Goals[2].Pieces);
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
