using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>Which tasks a project gets, how often worktrack is asked, and what is said when it cannot be. The fake answers as <c>worktrack call</c> does.</summary>
public sealed class WorktrackTasksTests
{
    private const string Origin = "github.com/acme/web";

    internal sealed class Worktrack : IWorktrackCli
    {
        private readonly Lock _gate = new();
        private readonly List<(string Verb, JsonElement Args)> _calls = [];
        public bool Installed = true;
        public CliAnswer? Instead;
        /// <summary>Answers one call by itself; null leaves it to the rest.</summary>
        public Func<string, JsonElement, CliAnswer?>? For;
        /// <summary>Holds every search until it is set.</summary>
        public Task Gate = Task.CompletedTask;
        public string Workspaces = """[{"name":"web","repoRemote":"git@github.com:Acme/web.git"},{"name":"api","repoRemote":"https://github.com/acme/api"},{"name":"odd"}]""";
        /// <summary>The pages of one search, by the cursor that asks for each.</summary>
        public Dictionary<string, string> Pages = new() { [""] = """{"tasks":[]}""" };
        public string? Web { get; set; } = "https://tasks.example";

        public async Task<CliAnswer?> CallAsync(string verb, string arguments, CancellationToken ct)
        {
            var args = JsonDocument.Parse(arguments).RootElement.Clone();
            lock (_gate) _calls.Add((verb, args));
            if (verb == "task_search") await Gate.WaitAsync(TestTimeouts.Hang, ct);
            if (!Installed) return null;
            if (Instead is not null) return Instead;
            if (For?.Invoke(verb, args) is { } own) return own;
            var body = verb == "workspace_list" ? Workspaces : Pages[args.TryGetProperty("after", out var a) ? a.GetString()! : ""];
            return new(body, "", 0);
        }

        public int Count(string verb) { lock (_gate) return _calls.Count(c => c.Verb == verb); }
        public JsonElement LastArgs { get { lock (_gate) return _calls[^1].Args; } }
    }

    private readonly Worktrack _worktrack = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly WorktrackTasks _tasks;

    public WorktrackTasksTests() => _tasks = new WorktrackTasks(_worktrack, _time);

    private Task<TrackedTasks> Get(string? origin = Origin, bool refresh = false) =>
        _tasks.GetAsync(origin, refresh, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private static string T(string id, string status, string? priority = null, string created = "2026-12-01T10:00:00+00:00", string extra = "") =>
        $$"""{"id":"{{id}}","workspace":"web","title":"Task {{id}}","body":"long","status":"{{status}}",{{(priority is null ? "" : $"\"priority\":\"{priority}\",")}}{{extra}}"createdAt":"{{created}}","updatedAt":"{{created}}","leaseEpoch":0}""";

    private void Tasks(params string[] tasks) => _worktrack.Pages[""] = $$"""{"tasks":[{{string.Join(",", tasks)}}]}""";

    [Fact]
    public async Task AProjectGetsTheOpenTasksOfItsWorkspace_WhatIsUnderWayFirst_ThenTheMostUrgent()
    {
        Tasks(T("a", "backlog", "critical"), T("b", "todo", "low"), T("c", "todo", "high", "2026-12-02T10:00:00+00:00"),
            T("d", "todo", "high", extra: "\"parentId\":\"p\",\"size\":\"s\",\"tags\":[\"race\"],"), T("e", "todo"), T("f", "doing"), T("g", "blocked"));

        var got = await Get();

        Assert.Equal(TrackedTaskStates.Ok, got.State);
        Assert.Null(got.Text);
        Assert.Equal(["f", "g", "d", "c", "b", "e", "a"], got.Tasks.Select(t => t.Id));
        Assert.Equal((7, 4, 1), (got.Total, got.Counts["todo"], got.Counts["doing"]));
        Assert.Equal(["web"], got.Workspaces);
        Assert.Equal("web", _worktrack.LastArgs.GetProperty("workspace").GetString());
        Assert.Equal(["doing", "blocked", "todo", "backlog"], _worktrack.LastArgs.GetProperty("status").EnumerateArray().Select(s => s.GetString()));
        var d = got.Tasks[2];
        Assert.Equal(("p", "s", "high", "https://tasks.example/ui/t/d"), (d.ParentId, d.Size, d.Priority, d.Url));
        Assert.Equal(["race"], d.Tags);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), d.CreatedAt);
    }

    [Fact]
    public async Task AWorkspaceWithoutOpenTasks_IsNotAFault()
    {
        var got = await Get();
        Assert.Equal(TrackedTaskStates.Ok, got.State);
        Assert.Empty(got.Tasks);
        Assert.NotNull(got.ReadAt);
    }

    [Theory]
    [InlineData("old", "web")]
    [InlineData("web", "old")]
    public async Task AnEmptyWorkspaceOfTheSameRepository_HidesNoTasks_AndIsNotNamed(string first, string second)
    {
        _worktrack.Workspaces = $$"""[{"name":"{{first}}","repoRemote":"https://github.com/acme/web"},{"name":"{{second}}","repoRemote":"git@github.com:acme/web.git"}]""";
        Tasks(T("a", "todo"));
        _worktrack.For = (verb, args) => verb == "task_search" && args.GetProperty("workspace").GetString() == "old" ? new("""{"tasks":[]}""", "", 0) : null;

        var got = await Get();
        Assert.Equal((TrackedTaskStates.Ok, 1), (got.State, got.Total));
        Assert.Equal("a", Assert.Single(got.Tasks).Id);
        Assert.Equal(["web"], got.Workspaces);

        // Its last task done: both are empty, and both are named.
        Tasks();
        got = await Get(refresh: true);
        Assert.Equal((TrackedTaskStates.Ok, 0), (got.State, got.Total));
        Assert.Equal([first, second], got.Workspaces);
    }

    [Theory]
    [InlineData("github.com/acme/other")]
    [InlineData(null)]
    [InlineData("")]
    public async Task AProjectWithoutAWorkspace_GetsNoOtherProjectsTasks(string? origin)
    {
        Tasks(T("a", "todo"));
        var got = await Get(origin);
        Assert.Equal(TrackedTaskStates.NoWorkspace, got.State);
        Assert.NotNull(got.Text);
        Assert.Empty(got.Tasks);
        Assert.Equal(0, _worktrack.Count("task_search"));
    }

    [Fact]
    public async Task EveryPageIsRead_AndWhatLiesBeyondTheLastIsSaid()
    {
        _worktrack.Pages = new()
        {
            [""] = $$"""{"tasks":[{{T("a", "todo")}}],"next":"1"}""", ["1"] = $$"""{"tasks":[{{T("b", "todo")}}]}""",
        };
        var got = await Get();
        Assert.Equal(["a", "b"], got.Tasks.Select(t => t.Id));
        Assert.Equal(2, got.Total);
        Assert.False(got.More);

        for (var i = 0; i <= WorktrackTasks.MaxPages; i++)
            _worktrack.Pages[i == 0 ? "" : $"{i}"] = $$"""{"tasks":[{{string.Join(",", Enumerable.Range(0, 20).Select(n => T($"{i}-{n}", "todo")))}}],"next":"{{i + 1}}"}""";
        got = await Get(refresh: true);
        Assert.True(got.More);
        Assert.Equal((WorktrackTasks.MaxPages - 1) * 20, got.Total);
        Assert.Equal(WorktrackTasks.MaxShown, got.Tasks.Count);
    }

    [Fact]
    public async Task OneReadServesEveryone_AndTheListOfWorkspacesIsSharedByAllProjects()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Get()));
        await Get("github.com/acme/api");
        Assert.Equal((1, 2), (_worktrack.Count("workspace_list"), _worktrack.Count("task_search")));

        _time.Advance(WorktrackTasks.Fresh);
        await Get();
        Assert.Equal((1, 3), (_worktrack.Count("workspace_list"), _worktrack.Count("task_search")));

        // A refresh may come right after a workspace was made.
        await Get(refresh: true);
        Assert.Equal((2, 4), (_worktrack.Count("workspace_list"), _worktrack.Count("task_search")));
    }

    public static TheoryData<int, string, string> Refusals => new()
    {
        { 3, "", TrackedTaskStates.NotConnected },
        { 1, """{"problem":{"code":"unauthorized","path":"authorization","message":"secret detail"}}""", TrackedTaskStates.NotSignedIn },
        { 1, """{"problem":{"code":"server_unreachable","path":"$","message":"secret detail"}}""", TrackedTaskStates.Error },
        { 1, "secret detail", TrackedTaskStates.Error },
        { 0, "[", TrackedTaskStates.Error },
    };

    [Theory, MemberData(nameof(Refusals))]
    public async Task AFailedRead_SaysWhy_KeepsTheLastTasks_AndIsTriedAgain(int exit, string stdout, string state)
    {
        _worktrack.Instead = new CliAnswer(stdout, "secret detail", exit);
        var never = await Get();
        Assert.Equal(state, never.State);
        Assert.Null(never.ReadAt);
        Assert.Empty(never.Tasks);
        Assert.DoesNotContain("secret", never.Text);

        _worktrack.Instead = null;
        Tasks(T("a", "todo"));
        _time.Advance(WorktrackTasks.Fresh);
        var read = await Get();
        Assert.Equal(TrackedTaskStates.Ok, read.State);

        _worktrack.Instead = new CliAnswer(stdout, "secret detail", exit);
        _time.Advance(WorktrackTasks.Fresh);
        var old = await Get();
        Assert.Equal((state, read.ReadAt), (old.State, old.ReadAt));
        Assert.Equal(["a"], old.Tasks.Select(t => t.Id));
    }

    [Fact]
    public async Task AHostWithoutWorktrack_IsAskedOnceAMinute()
    {
        _worktrack.Installed = false;
        Assert.Equal(TrackedTaskStates.NotInstalled, (await Get()).State);
        await Get();
        await Get("github.com/acme/api");
        Assert.Equal(1, _worktrack.Count("workspace_list"));
    }

    [Fact]
    public async Task AWorkspaceTheLoginLost_TakesItsTasksWithIt()
    {
        Tasks(T("a", "todo"));
        await Get();
        _worktrack.Workspaces = "[]";
        var got = await Get(refresh: true);
        Assert.Equal(TrackedTaskStates.NoWorkspace, got.State);
        Assert.Empty(got.Tasks);
    }

    [Fact]
    public async Task AnAnswerStoppedForItsSize_IsNotReadAsAll()
    {
        _worktrack.Instead = new CliAnswer("[]", "", 0, Complete: false);
        Assert.Equal(TrackedTaskStates.Error, (await Get()).State);
    }

    private const string TwoWorkspaces = """[{"name":"web","repoRemote":"git@github.com:acme/web.git"},{"name":"web2","repoRemote":"https://github.com/acme/web"}]""";
    private static readonly CliAnswer Forbidden = new("""{"problem":{"code":"workspace_forbidden","path":"workspace","message":"no"}}""", "", 1);

    [Fact]
    public async Task OneLostWorkspace_DoesNotHideTheOthers_AndTheListIsReadAgain()
    {
        _worktrack.Workspaces = TwoWorkspaces;
        Tasks(T("a", "todo"));
        _worktrack.For = (verb, args) => verb == "task_search" && args.GetProperty("workspace").GetString() == "web2" ? Forbidden : null;
        var got = await Get();
        Assert.Equal(TrackedTaskStates.Ok, got.State);
        Assert.Equal(["web"], got.Workspaces);
        Assert.Equal(["a"], got.Tasks.Select(t => t.Id));

        _time.Advance(WorktrackTasks.Fresh);
        await Get();
        Assert.Equal(2, _worktrack.Count("workspace_list"));

        _worktrack.For = (verb, _) => verb == "task_search" ? Forbidden : null;
        got = await Get(refresh: true);
        Assert.Equal(TrackedTaskStates.NoWorkspace, got.State);
        Assert.Empty(got.Tasks);
    }

    [Fact]
    public async Task AFailureOnALaterPage_KeepsTheLastWholeRead()
    {
        Tasks(T("a", "todo"));
        await Get();
        _worktrack.Pages[""] = $$"""{"tasks":[{{T("b", "todo")}}],"next":"1"}""";
        _worktrack.For = (_, args) => args.TryGetProperty("after", out var _) ? new CliAnswer("", "", 1) : null;
        var got = await Get(refresh: true);
        Assert.Equal(TrackedTaskStates.Error, got.State);
        Assert.Equal(["a"], got.Tasks.Select(t => t.Id));
    }

    [Fact]
    public async Task WhenThereAreMoreThanOneReadHolds_WhatIsUnderWayIsStillThere()
    {
        _worktrack.For = (verb, args) =>
        {
            if (verb != "task_search") return null;
            var status = args.GetProperty("status").EnumerateArray().Select(s => s.GetString()!).ToList();
            if (status is ["doing"]) return new CliAnswer($$"""{"tasks":[{{T("newest", "doing")}}]}""", "", 0);
            var page = args.TryGetProperty("after", out var after) ? int.Parse(after.GetString()!) : 0;
            return new CliAnswer($$"""{"tasks":[{{T($"{status[^1]}-{page}", status[^1])}}],"next":"{{page + 1}}"}""", "", 0);
        };
        var got = await Get();
        Assert.True(got.More);
        Assert.Equal("newest", got.Tasks[0].Id);
        Assert.Equal(WorktrackTasks.MaxPages, _worktrack.Count("task_search"));
    }

    [Fact]
    public async Task ASlowServer_HoldsNobodyBack_AndItsAnswerIsKept()
    {
        Tasks(T("a", "todo"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _worktrack.Gate = gate.Task;
        var asked = Get();
        while (!asked.IsCompleted) { _time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
        var early = await asked;
        Assert.Equal(TrackedTaskStates.Reading, early.State);
        Assert.NotNull(early.Text);
        Assert.Empty(early.Tasks);

        gate.SetResult();
        Assert.Equal(["a"], (await Get()).Tasks.Select(t => t.Id));
        Assert.Equal(1, _worktrack.Count("task_search"));
    }

    [Theory]
    [InlineData("ssh.github.com:443/acme/web")]
    [InlineData("www.github.com/acme/web")]
    public async Task GitHubsOtherAddresses_AreTheSameRepository(string origin)
    {
        Tasks(T("a", "todo"));
        Assert.Equal(["a"], (await Get(origin)).Tasks.Select(t => t.Id));
    }

    [Fact]
    public async Task ATaskWithoutAReadableTime_IsNotTheOldest()
    {
        Tasks(T("a", "todo", created: "soon"), T("b", "todo"));
        Assert.Equal(["b", "a"], (await Get()).Tasks.Select(t => t.Id));
    }

    [Theory]
    [InlineData("server \"https://tasks.example/\"", "https://tasks.example")]
    [InlineData("  server \"http://10.0.0.5:8080\" // home", "http://10.0.0.5:8080")]
    [InlineData("// server \"https://old\"", null)]
    [InlineData("server \"javascript:alert(1)\"", null)]
    [InlineData("server \"https://ann:pw@tasks.example\"", null)]
    [InlineData("request-timeout \"30s\"", null)]
    public void TheLinkAddress_IsAWebAddressWithoutALogin(string config, string? expected) =>
        Assert.Equal(expected, WorktrackCli.ServerIn([config]));
}
