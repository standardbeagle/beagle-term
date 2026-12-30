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

/// <summary>
/// <c>project.overview</c> answers at once and reads behind the answer: what an ask starts, in which order, and what a
/// refresh, a failure and the daemon's end do to it. Drives the cases of project-overview-reads.kdl.
/// </summary>
public sealed class OverviewReadsTests : IAsyncDisposable
{
    /// <summary>gh, each repository's read held at its first request until the test lets it go.</summary>
    private sealed class HeldGh : IGitHubCli
    {
        public readonly GitHubReposTests.Gh Inner = new();
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _began = new(0);
        private readonly SemaphoreSlim _go = new(0);
        private readonly List<string> _started = [];
        public bool Hold;

        public async Task<CliAnswer?> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            if (args.FirstOrDefault(a => a.StartsWith("repos/", StringComparison.Ordinal)) is { } path)
            {
                lock (_gate) _started.Add(path.Split('/')[2]);
                _began.Release();
                if (Hold) await _go.WaitAsync(TestTimeouts.Hang, ct);
            }
            return await Inner.RunAsync(args, ct);
        }

        /// <summary>The repositories whose reads began, in that order.</summary>
        public string[] Started { get { lock (_gate) return [.. _started]; } }
        public async Task Began(int reads = 1) { for (; reads > 0; reads--) Assert.True(await _began.WaitAsync(TestTimeouts.Hang)); }
        public Task<bool> BeganWithin(TimeSpan wait) => _began.WaitAsync(wait);
        public void Go(int reads = 1) => _go.Release(reads);
    }

    private readonly HeldGh _gh = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly HostWork _host;
    private readonly ProjectOverviewRpcHandler _handler;
    private IReadOnlyList<ProjectEntry> _projects = [Entry("web")];
    private Func<Task> _review = () => Task.CompletedTask;
    /// <summary>The projects an agent works in.</summary>
    private string[] _busy = [];
    private bool _hangs;
    private Action _whileAnswering = () => { };
    private Task<BranchStarts.Start> _start = Task.FromResult(new BranchStarts.Start(null, Known: true));

    public OverviewReadsTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _host = new HostWork(_gh, _time, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Projects = () => _projects,
            Review = () => _review(),
            Starts = new BranchStarts(_time) { Read = (_, _) => _start },
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>(
                [.. _busy.Select((name, i) => (new LiveTerminal("%" + i, "claude", "claude", "working", default, null, "/w"),
                    _hangs ? null : new ProjectRef("key:" + name, name, "git"), _hangs ? RepoIdentity.Failed : new RepoIdentity(RepoIdentityStates.Repo, "/w", "/w", "topic")))]),
            Asking = all =>
            {
                _whileAnswering();
                return new([], [], [.. all.Select(t => new NeedsYou.Terminal(t.Terminal, t.Project))]);
            },
        };
        _handler = new ProjectOverviewRpcHandler(_host);
    }

    public async ValueTask DisposeAsync()
    {
        _gh.Go(100);
        await _handler.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        await _client.DisposeAsync();
    }

    private static ProjectEntry Entry(string name) => new("key:" + name, "git", name, "github.com/acme/" + name, "/w/" + name, null, [], default, default, false);

    private async Task<ProjectOverviewResponse> Ask(bool refresh = false)
    {
        var start = _output.Length;
        await _handler.HandleAsync("project.overview", _client, new JsonRpcRequest(1, "project.overview", JsonSerializer.SerializeToElement(new { refresh })), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        using var answer = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray(), (int)start, (int)(_output.Length - start)));
        return answer.RootElement.GetProperty("result").Deserialize<ProjectOverviewResponse>()!;
    }

    /// <summary>Asks as a view does, until the answer says that nothing more comes.</summary>
    private async Task<ProjectOverviewResponse> Settled()
    {
        using var hang = TestTimeouts.HangToken();
        while (true)
        {
            var answer = await Ask();
            if (answer.Reading == 0) return answer;
            await Task.Delay(5, hang.Token);
        }
    }

    [Fact]
    public async Task ItAnswersAtOnce_AndALaterAskKnowsWhatWasRead()
    {
        _projects = [Entry("web"), Entry("api"), Entry("notes") with { OriginUrl = null }];
        _gh.Hold = true;

        var first = await Ask();
        Assert.Equal((2, 3), (first.Reading, first.ProjectsTotal));
        Assert.Equal((2, null, null), (first.Attention.ProjectsNotRead, first.Projects[0].GitHub.State, first.Projects[0].Counts.PullRequests));
        Assert.Equal("not-github", first.Projects.Single(p => p.Name == "notes").GitHub.State);

        _gh.Go(2);
        var then = await Settled();
        Assert.Equal((0, "ok", 70), (then.Attention.ProjectsNotRead, then.Projects[0].GitHub.State, then.Projects[0].Counts.PullRequests));
        Assert.Equal("not-installed", then.Projects[0].Tasks.State);
        Assert.Equal(2, _gh.Started.Length);
    }

    [Fact]
    public async Task TwoAreReadAtATime_ThoseWithSomethingUnderWayFirst()
    {
        _projects = [.. new[] { "a", "b", "c", "d", "zeta" }.Select(Entry)];
        _busy = ["zeta"];
        _gh.Hold = true;

        Assert.Equal(5, (await Ask()).Reading);
        await _gh.Began(2);
        Assert.Contains("zeta", _gh.Started);
        // A third would begin at once: nothing holds it but the limit.
        Assert.False(await _gh.BeganWithin(TimeSpan.FromMilliseconds(300)));
        for (var read = 3; read <= 5; read++)
        {
            Assert.Equal(read - 1, _gh.Started.Length);
            // Another window's ask changes nothing about the line.
            await Ask();
            _gh.Go();
            await _gh.Began();
        }
        _gh.Go(2);
        Assert.Equal(["a", "b", "c", "d", "zeta"], (await Settled()).Projects.Select(p => p.Name).Order());
        Assert.Equal(5, _gh.Started.Length);
    }

    [Fact]
    public async Task OfTheOthers_TheLongestUnreadGoesFirst()
    {
        _projects = [.. new[] { "a", "b", "c", "d" }.Select(Entry)];
        foreach (var name in new[] { "d", "c", "b", "a" })
        {
            await _host.GitHub.GetAsync("github.com/acme/" + name, false, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        await _gh.Began(4);
        _time.Advance(OverviewReads.OthersEvery);
        _gh.Hold = true;
        await Ask();
        await _gh.Began(2);
        Assert.Equal(["c", "d"], _gh.Started.Skip(4).Order());
        _gh.Go(4);
        await Settled();
    }

    [Fact]
    public async Task OneThatWaitedFiveMinutes_GoesBeforeBusyOnesAskedAboutLater()
    {
        _projects = [.. new[] { "a", "b", "c", "d", "quiet" }.Select(Entry)];
        _busy = ["a", "b", "c", "d"];
        _gh.Hold = true;
        await Ask();
        await _gh.Began(2);
        _gh.Go(2);
        await _gh.Began(2);
        Assert.Equal(["a", "b", "c", "d"], _gh.Started.Order());

        // A and b are due again, and they are under way; the quiet one has waited its time.
        _time.Advance(OverviewReads.OthersEvery);
        await Ask();
        _gh.Go();
        await _gh.Began();
        Assert.Equal("quiet", _gh.Started[4]);
        _gh.Go(20);
        await Settled();
    }

    [Fact]
    public async Task ProjectsThatAreNotShown_AreReadToo()
    {
        _projects = [.. Enumerable.Range(0, ProjectOverviews.MaxProjects + 3).Select(i => Entry($"p{i:000}"))];
        var answer = await Ask();
        Assert.Equal((ProjectOverviews.MaxProjects, _projects.Count, _projects.Count), (answer.Projects.Count, answer.ProjectsTotal, answer.Attention.ProjectsNotRead));
        Assert.Equal(0, (await Settled()).Attention.ProjectsNotRead);
    }

    [Fact]
    public async Task ATerminalInAFolderThatDoesNotAnswer_IsSaid()
    {
        (_busy, _hangs) = (["web"], true);
        var answer = await Ask();
        Assert.Equal((1, 0), (answer.Attention.TerminalsNotPlaced, answer.Projects[0].Counts.Running));
        _hangs = false;
        answer = await Ask();
        Assert.Equal((0, 1), (answer.Attention.TerminalsNotPlaced, answer.Projects[0].Counts.Running));
    }

    [Fact]
    public async Task OnlyAnAskReads_WhatIsUnderWayAfterAMinute_TheRestAfterFive()
    {
        _projects = [Entry("web"), Entry("api")];
        _busy = ["web"];
        await Settled();
        Assert.Equal(2, _gh.Started.Length);

        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, (await Ask()).Reading);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, (await Ask()).Reading);
        await Settled();
        Assert.Equal("web", Assert.Single(_gh.Started.Skip(2)));

        _time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(3, _gh.Started.Length);
        Assert.Equal(2, (await Ask()).Reading);
        await Settled();
        Assert.Equal(5, _gh.Started.Length);
    }

    [Fact]
    public async Task ARefreshDuringARead_IsServedByAReadAfterIt()
    {
        _gh.Hold = true;
        await Ask();
        await _gh.Began();
        // Several refreshes, and a plain ask, share the one after it.
        await Ask(refresh: true);
        await Ask(refresh: true);
        Assert.Equal(1, (await Ask()).Reading);
        Assert.Single(_gh.Started);
        _gh.Go();
        await _gh.Began();
        _gh.Inner.ETag = "W/\"two\""; // the change the refresh is about
        _gh.Go();
        await Settled();
        Assert.Equal((2, 2), (_gh.Started.Length, _gh.Inner.Reads));
    }

    [Fact]
    public async Task AReadThatEndsWhileTheAnswerIsMade_IsStillToCome()
    {
        _whileAnswering = () =>
        {
            _whileAnswering = () => { };
            ReadNow();
        };
        var answer = await Ask();
        Assert.Null(answer.Projects[0].GitHub.State);
        Assert.Equal(1, answer.Reading);
        Assert.Equal("ok", (await Settled()).Projects[0].GitHub.State);
    }

    [Fact]
    public async Task ABranchWhoseStartIsStillRead_CountsAsReading_AndHoldsNoAnswerUp()
    {
        _busy = ["web"];
        // The branch its agent is on was merged before: whether newer work is on it, only git on this host knows.
        _gh.Inner.Body = _gh.Inner.Body.Replace("\"headRefName\":\"old\",\"headRefOid\":\"def\",\"baseRefName\":\"trial\",\"isCrossRepository\":true", "\"headRefName\":\"topic\",\"isCrossRepository\":false");
        var git = new TaskCompletionSource<BranchStarts.Start>(TaskCreationOptions.RunContinuationsAsynchronously);
        _start = git.Task;
        ReadNow();

        var first = await Ask();
        Assert.Equal((1, "no-basis"), (first.Reading, first.Projects[0].Pieces.Single(p => p.Branch == "topic").Late!.State));
        Assert.Equal(1, (await Ask()).Reading);
        Assert.Empty(_gh.Started.Skip(1));

        git.SetResult(new BranchStarts.Start(null, Known: true));
        Assert.Null((await Settled()).Projects[0].Pieces.Single(p => p.Branch == "topic").Late);
    }

    private void ReadNow()
    {
        _host.GitHub.GetAsync("github.com/acme/web", false, CancellationToken.None).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
        _host.Tasks.ReadAsync("github.com/acme/web", false, CancellationToken.None).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task AFailedRead_IsSaid_AndTriedAgainOnlyWhenItIsOldAgain()
    {
        _gh.Inner.Instead = _ => new("", "error connecting to api.github.com", 1);
        Assert.Equal("error", (await Settled()).Projects[0].GitHub.State);
        Assert.Single(_gh.Started);
        _gh.Inner.Instead = null;
        Assert.Equal(0, (await Ask()).Reading);
        _time.Advance(OverviewReads.OthersEvery);
        Assert.Equal("ok", (await Settled()).Projects[0].GitHub.State);
        Assert.Equal(2, _gh.Started.Length);
    }

    [Fact]
    public async Task WhileALoginIsPaused_GitHubIsNotAsked_NotEvenByARefresh()
    {
        _gh.Inner.Instead = _ => new("", "gh: API rate limit exceeded (HTTP 403)", 1);
        Assert.Equal("rate-limited", (await Settled()).Projects[0].GitHub.State);
        await Ask(refresh: true);
        Assert.Equal("rate-limited", (await Settled()).Projects[0].GitHub.State);
        Assert.Single(_gh.Started);
    }

    [Fact]
    public async Task OnceTheDaemonStops_NothingInLineIsStarted()
    {
        _projects = [Entry("a"), Entry("b"), Entry("c")];
        _gh.Hold = true;
        await Ask();
        await _gh.Began(2);
        await _handler.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        _gh.Go(3);
        await Ask(refresh: true);
        Assert.Equal(2, _gh.Started.Length);
    }

    [Fact]
    public async Task ARepositoryWhoseReadWasGivenUp_IsLeftAlone_AndWhatThatReadFindsAtLastIsShown()
    {
        _gh.Hold = true;
        await Ask();
        await _gh.Began();
        _time.Advance(OverviewReads.ReadLimit);
        Assert.Null((await Settled()).Projects[0].GitHub.State);
        // The read goes on, so a refresh takes no turn beside it.
        Assert.Equal(0, (await Ask(refresh: true)).Reading);
        Assert.Single(_gh.Started);

        _gh.Go();
        using var hang = TestTimeouts.HangToken();
        while ((await Ask()).Projects[0].GitHub.State != "ok") await Task.Delay(5, hang.Token);
    }

    [Fact]
    public async Task WhatIsNoLongerWorthListing_IsGoneFromTheFirstAnswer()
    {
        _projects = [Entry("web"), Entry("shell")];
        _review = () =>
        {
            _projects = [Entry("web")];
            return Task.CompletedTask;
        };
        Assert.Equal(["web"], (await Ask()).Projects.Select(p => p.Name));
    }

    [Fact]
    public async Task TwoProjectsOfOneRepository_AreOneRead()
    {
        _projects = [Entry("web"), Entry("web") with { Key = "key:web2", Name = "web2" }];
        _gh.Hold = true;
        Assert.Equal(2, (await Ask()).Reading);
        _gh.Go(2);
        Assert.All((await Settled()).Projects, p => Assert.Equal("ok", p.GitHub.State));
        Assert.Single(_gh.Started);
    }
}
