using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Backlog;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>
/// <c>project.summary</c> and <c>turn.report</c> over the wire, with the daemon's sources replaced by fixtures: a
/// terminal reports its own turn (never another's), and the prompt it reported reaches the user's window only.
/// </summary>
public sealed class ProjectSummaryRpcHandlerTests : IAsyncDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly ProjectRef Web = new("origin:github.com/acme/web", "web", "git");
    private static readonly RepoIdentity WebRepo = new(RepoIdentityStates.Repo, "/w/web", "/w/web", "main", OriginUrl: "github.com/acme/web");

    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly string _agentId = "proc-" + Guid.NewGuid().ToString("N");
    private long _id;

    public ProjectSummaryRpcHandlerTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
    }

    public async ValueTask DisposeAsync()
    {
        ProcessTokens.Revoke(_agentId);
        await _client.DisposeAsync();
    }

    private ProjectSummaryRpcHandler Handler(TimeProvider? time = null) => new(time)
    {
        Live = () => [new LiveTerminal(_agentId, "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow.AddMinutes(-5), null, "/w/web")],
        ResolveProject = (dir, _) => dir == "/w/web" ? (Web, WebRepo) : null,
        Snapshot = () => null,
        ReadCommit = (_, _) => Task.FromResult<ProjectCommit?>(new ProjectCommit("abc1234", "init", 0)),
        UnreadNotices = _ => 2,
    };

    private async Task<JsonElement> Call(ProjectSummaryRpcHandler handler, ServerClient client, string method, object args)
    {
        var start = _output.Length;
        await handler.HandleAsync(method, client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None)
            .WaitAsync(Bound);
        var text = Encoding.UTF8.GetString(_output.ToArray(), (int)start, (int)(_output.Length - start)).Trim();
        return JsonDocument.Parse(text.Split('\n')[^1]).RootElement.Clone();
    }

    [Fact]
    public async Task ATerminalReportsItsTurn_AndOnlyTheWindowSeesThePrompt()
    {
        var handler = Handler();
        var token = ProcessTokens.Issue(_agentId);
        await using var agentConn = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });

        var prompt = await Call(handler, agentConn, "turn.report", new { @event = "prompt", prompt = "fix the login bug", callerToken = token });
        Assert.True(prompt.GetProperty("result").GetProperty("recorded").GetBoolean(), prompt.ToString());
        var tool = await Call(handler, agentConn, "turn.report", new { @event = "tool", files = new[] { "/w/web/login.ts" }, callerToken = token });
        Assert.True(tool.GetProperty("result").GetProperty("recorded").GetBoolean());

        // Not the window: the turn is listed, its prompt is not.
        var anon = await Call(handler, agentConn, "project.summary", new { key = Web.Key });
        var anonTurn = anon.GetProperty("result").GetProperty("projects")[0].GetProperty("turns")[0];
        // The wire omits nulls: no prompt, or a null one.
        Assert.True(!anonTurn.TryGetProperty("prompt", out var withheld) || withheld.ValueKind == JsonValueKind.Null, anonTurn.ToString());
        Assert.False(anon.GetProperty("result").GetProperty("promptsShown").GetBoolean());

        var window = await Call(handler, _client, "project.summary", new { key = Web.Key, window = true });
        var result = window.GetProperty("result");
        Assert.True(result.GetProperty("promptsShown").GetBoolean());
        var project = result.GetProperty("projects")[0];
        Assert.Equal("web", project.GetProperty("name").GetString());
        Assert.Equal(2, project.GetProperty("counts").GetProperty("unreadNotices").GetInt32());
        var turn = project.GetProperty("turns")[0];
        Assert.Equal("fix the login bug", turn.GetProperty("prompt").GetString());
        Assert.Equal("/w/web/login.ts", turn.GetProperty("files")[0].GetString());
        Assert.Equal("running", turn.GetProperty("outcome").GetString());
        Assert.Equal("init", project.GetProperty("features")[0].GetProperty("lastCommit").GetProperty("subject").GetString());
    }

    [Fact]
    public async Task AStopThatAsksInText_IsToldToPostACard_UnlessOneIsOpen()
    {
        var handler = Handler();
        var open = false;
        handler.HasOpenQuestion = id => id == _agentId && open;
        var token = ProcessTokens.Issue(_agentId);
        await using var agentConn = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        async Task<string?> Stop(string said, bool canContinue = true)
        {
            var r = await Call(handler, agentConn, "turn.report", new { @event = "stop", said, canContinue, callerToken = token });
            return r.GetProperty("result").TryGetProperty("nudge", out var n) ? n.GetString() : null;
        }

        Assert.Contains("Shall I merge it?", await Stop("All green. Shall I merge it?"));
        Assert.Null(await Stop("All green, merged."));
        Assert.Null(await Stop("All green. Shall I merge it?", canContinue: false));
        open = true;
        Assert.Null(await Stop("All green. Shall I merge it?"));
    }

    [Fact]
    public async Task WhereAnAgentStands_IsToldWhenItTakesAPromptAndWhenItsTurnEnds_ReadThen()
    {
        var handler = Handler();
        var branch = "main";
        var fresh = new List<bool>();
        var stood = new List<(string, string?, string?)>();
        handler.ResolveProject = (_, f) => { fresh.Add(f); return branch == "" ? null : (Web, WebRepo with { Branch = branch }); };
        handler.Stood = (t, project, repo) => stood.Add((t.ProcessId, project?.Key, repo?.Branch));
        var token = ProcessTokens.Issue(_agentId);
        await using var agentConn = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });

        await Call(handler, agentConn, "turn.report", new { @event = "prompt", prompt = "x", callerToken = token });
        branch = "fix/login";
        await Call(handler, agentConn, "turn.report", new { @event = "tool", files = Array.Empty<string>(), callerToken = token });
        await Call(handler, agentConn, "turn.report", new { @event = "stop", callerToken = token });

        // Outside every project too: what it waits for there is nobody's work here.
        branch = "";
        await Call(handler, agentConn, "turn.report", new { @event = "stop", callerToken = token });

        Assert.Equal([(_agentId, Web.Key, "main"), (_agentId, Web.Key, "fix/login"), (_agentId, null, null)], stood);
        Assert.All(fresh, Assert.True);
    }

    [Fact]
    public async Task ATurnReport_IsAnswered_WhenItsRepositoryCannotBeRead()
    {
        var handler = Handler();
        handler.ResolveProject = (_, _) => throw new IOException("gone");
        await using var agentConn = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        var reply = await Call(handler, agentConn, "turn.report", new { @event = "prompt", prompt = "x", callerToken = ProcessTokens.Issue(_agentId) });
        Assert.False(reply.GetProperty("result").GetProperty("recorded").GetBoolean());
    }

    [Fact]
    public async Task ATurnReport_WithoutAToken_IsRefused()
    {
        var reply = await Call(Handler(), _client, "turn.report", new { @event = "prompt", prompt = "x" });
        Assert.Equal("no-identity", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AListing_HasNoTurns_AndAnUnknownEventIsRefused()
    {
        var handler = Handler();
        var list = await Call(handler, _client, "project.summary", new { window = true });
        var project = list.GetProperty("result").GetProperty("projects")[0];
        Assert.Equal(0, project.GetProperty("turns").GetArrayLength());
        Assert.False(list.GetProperty("result").GetProperty("detail").GetBoolean());

        var token = ProcessTokens.Issue(_agentId);
        await using var agentConn = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        var bad = await Call(handler, agentConn, "turn.report", new { @event = "explode", callerToken = token });
        Assert.Equal("bad-request", bad.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AFolderThatHangs_HoldsUpNoAnswer_AndIsLookedAtOnce()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var answers = new ManualResetEventSlim();
        using var hang = TestTimeouts.HangToken();
        var looks = 0;
        var handler = new ProjectSummaryRpcHandler(time)
        {
            Snapshot = () => null,
            Live = () =>
            [
                new LiveTerminal("a", "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, "/w/web"),
                new LiveTerminal("b", "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, "/mnt/gone"),
            ],
            ResolveProject = (dir, _) =>
            {
                if (dir == "/mnt/gone")
                {
                    Interlocked.Increment(ref looks);
                    answers.Wait(hang.Token);
                }
                return (Web, WebRepo);
            },
        };
        try
        {
            // How soon the other folder answers is the machine's business: asked again until it did within the budget.
            IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)> placed;
            do
            {
                var ask = handler.EveryTerminalAsync(CancellationToken.None);
                while (!ask.IsCompleted)
                {
                    await Task.Delay(5, hang.Token);
                    time.Advance(ProjectSummaryRpcHandler.PlaceBudget);
                }
                placed = await ask;
                Assert.Equal((null, RepoIdentityStates.Error), (placed[1].Project, placed[1].Repo.State));
            }
            while (placed[0].Project != Web);

            // However late that look began in the last round, it has had its time from here on.
            time.Advance(ProjectSummaryRpcHandler.PlaceBudget);
            // The one look that runs serves whoever asks meanwhile.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.EveryTerminalAsync(new CancellationToken(canceled: true)));
            // It has had its time, so this answer does not wait for it: the clock stands still here.
            placed = await handler.EveryTerminalAsync(CancellationToken.None).WaitAsync(Bound);
            Assert.Equal((Web, null, RepoIdentityStates.Error), (placed[0].Project, placed[1].Project, placed[1].Repo.State));
            Assert.Equal(1, looks);
            answers.Set();
            while ((await handler.EveryTerminalAsync(CancellationToken.None).WaitAsync(Bound))[1].Project != Web) await Task.Delay(5, hang.Token);
        }
        finally { answers.Set(); }
    }

    /// <summary>A clock that does something when it is read.</summary>
    private sealed class ReadClock : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        public Action? OnRead { get; set; }

        public override long GetTimestamp()
        {
            OnRead?.Invoke();
            return base.GetTimestamp();
        }
    }

    [Fact]
    public async Task WhoeverGaveUpMeanwhile_GetsNoAnswer_EvenIfEveryFolderHasOne()
    {
        var time = new ReadClock();
        using var hang = TestTimeouts.HangToken();
        using var over = new ManualResetEventSlim();
        var looks = 0;
        var handler = new ProjectSummaryRpcHandler(time)
        {
            Snapshot = () => null,
            Live = () => [new LiveTerminal("a", "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, "/mnt/slow")],
            ResolveProject = (_, _) =>
            {
                // The first look is slow. The next one stands still, so that from then on only the asker reads the clock.
                if (Interlocked.Increment(ref looks) == 1) time.Advance(ProjectSummaryRpcHandler.PlaceBudget);
                else over.Wait(hang.Token);
                return (Web, WebRepo);
            },
        };
        try
        {
            // From the slow look on, what it said is there for the next answer at once: nothing is left to wait for.
            while (!(await handler.EveryTerminalAsync(CancellationToken.None).WaitAsync(Bound))[0].Terminal.PlacedEarlier) await Task.Delay(5, hang.Token);

            // The clock is read when that is looked up, which is after the terminals' folders are known.
            using var asker = new CancellationTokenSource();
            time.OnRead = asker.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.EveryTerminalAsync(asker.Token)).WaitAsync(Bound);
            time.OnRead = null;
        }
        finally { over.Set(); }
    }

    [Fact]
    public async Task AFolderThatIsAlwaysSlow_IsPlacedByWhatItSaidLast_ForAShortTime()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var says = new SemaphoreSlim(0);
        using var began = new SemaphoreSlim(0);
        using var hang = TestTimeouts.HangToken();
        var handler = new ProjectSummaryRpcHandler(time)
        {
            Snapshot = () => null,
            Live = () => [new LiveTerminal("a", "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, "/mnt/slow")],
            ResolveProject = (_, _) =>
            {
                began.Release();
                says.Wait(hang.Token);
                return (Web, WebRepo);
            },
        };
        async Task<ProjectRef?> Place()
        {
            var (terminal, project, _) = (await handler.EveryTerminalAsync(CancellationToken.None).WaitAsync(Bound))[0];
            // Whoever is told where it stood is told that it may have moved since.
            Assert.Equal(project is not null, terminal.PlacedEarlier);
            return project;
        }
        try
        {
            var ask = handler.EveryTerminalAsync(CancellationToken.None);
            Assert.True(await began.WaitAsync(Bound));
            time.Advance(ProjectSummaryRpcHandler.PlaceBudget);
            Assert.Null((await ask.WaitAsync(Bound))[0].Project);

            says.Release();
            // The clock stands still, so an answer that waited for the next look would never come.
            while (await Place() != Web) await Task.Delay(5, hang.Token);
            Assert.True(await began.WaitAsync(Bound));

            // That look hangs now, and what was said before it gets too old.
            time.Advance(ProjectSummaryRpcHandler.LateFor - TimeSpan.FromSeconds(1));
            Assert.Equal(Web, await Place());
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Null(await Place());
        }
        finally { says.Release(10); }
    }

    [Fact]
    public async Task AProjectsTerminals_AreItsOwn_WithTheTreeEachStandsIn()
    {
        var handler = Handler(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        handler.Live = () =>
        [
            new LiveTerminal("a", "claude", "claude", ActivityClassifier.Working, DateTime.UtcNow, null, "/w/web"),
            new LiveTerminal("b", "sh", null, ActivityClassifier.Working, DateTime.UtcNow, null, "/home/me"),
            new LiveTerminal("c", "sh", null, ActivityClassifier.Working, DateTime.UtcNow, 7, "/w/web"),
            new LiveTerminal("d", "sh", null, ActivityClassifier.Working, DateTime.UtcNow, 8, "/home/me"),
        ];
        handler.DeepestCwd = (pid, _) => pid == 7 ? "/home/me" : "/w/web";
        var fresh = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        handler.ResolveProject = (dir, again) =>
        {
            fresh.Enqueue(again);
            return dir == "/w/web" ? (Web, WebRepo) : null;
        };
        var everywhere = await handler.EveryTerminalAsync(CancellationToken.None).WaitAsync(Bound);
        var placed = HostWork.Placed(everywhere, Web.Key, []);
        Assert.Equal(["a", "d"], placed.Select(p => p.Terminal.ProcessId));
        Assert.All(placed, p => Assert.Equal((WebRepo, false), (p.Repo, p.Terminal.PlacedEarlier)));
        Assert.All(fresh, Assert.True);

        // One the backlog started for the project comes along from wherever it went.
        static BacklogItem Started(string id, string state = BacklogStates.Running) => new()
            { Id = "bl_" + id, Project = Web.Key, ProjectName = "web", Agent = "claude", Prompt = "p", Title = "t", State = state, ProcessId = id };
        placed = HostWork.Placed(everywhere, Web.Key, [Started("a"), Started("b"), Started("c", BacklogStates.Finished)]);
        Assert.Equal([("a", false), ("b", true), ("d", false)], placed.Select(p => (p.Terminal.ProcessId, p.Elsewhere)));
        Assert.Empty(HostWork.Placed(everywhere, "origin:other", []));
    }
}
