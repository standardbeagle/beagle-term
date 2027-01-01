using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// A started item lets go of files of its plan (docs/design/backlog/READY.md), over a real repository: which paths it may release, what git says of them,
/// and what becomes of the item that waits. The order of steps is the model's (tests/Statewalk/models/checked/backlog-ready.kdl).
/// </summary>
public sealed class BacklogReleaseTests : IDisposable
{
    private static readonly string[] Files = ["src/a.cs", "src/b.cs", "src/c.cs", "src/d.cs"];
    private readonly TestTempDir _temp = TestTempDir.Create("release");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly HashSet<string> _live = [];
    private readonly List<string> _issued = [];
    private readonly BacklogService _service;
    private readonly BacklogRpcHandler _handler;

    public BacklogReleaseTests()
    {
        var projects = new ProjectRegistry(null, _time, home: Path.Combine(_temp.Path, "home"));
        projects.Record(Checkout, new RepoIdentity(RepoIdentityStates.Repo, Checkout, Checkout, "main", false, "github.com/acme/app"), opened: false);
        var main = new BacklogMain(_time);
        _service = new BacklogService(new BacklogStore(null), _time, maxRunning: 6, plansFirst: true)
        {
            NudgeOnChange = false, InstanceId = "d1", ProjectRoot = _ => Checkout, IsLive = _live.Contains, AgentFolders = () => [Checkout],
            Worktrees = new GitBacklogWorktrees(), Main = main,
            Branches = new BranchLedger(main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time) { FoldersOf = _ => [Checkout], RequestsOf = (_, _) => Task.FromResult<GitHubWork?>(null) },
            FactsOf = pid => _live.Contains(pid) ? new BacklogAgentFacts("working", OwnWord: true, TurnEnded: false, WakeUps: 0, Asked: false) : null,
            Start = (item, _, _, _) =>
            {
                _live.Add("p-" + item.Id);
                return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
            },
        };
        _handler = new BacklogRpcHandler(_service, projects);
    }

    public void Dispose()
    {
        foreach (var p in _issued) ProcessTokens.Revoke(p);
        _service.Dispose();
        _temp.Dispose();
    }

    private string Checkout => Path.Combine(_temp.Path, "app");

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private static Task Change(string folder, string file, string text = "changed\n") => File.WriteAllTextAsync(Path.Combine(folder, file), text);

    private async Task<string> Add(string title, params string[] touches)
    {
        var id = _service.Add(new BacklogService.AddRequest("github.com/acme/app", "app", BacklogAgents.Claude, title, title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        var plan = new WorkPlan { Revision = 0, Summary = title, Touches = touches, CheckedCommit = await Git(Checkout, "rev-parse", "HEAD"), CheckedAt = DateTime.UnixEpoch, WrittenBy = WorkPlan.Client, WrittenAt = DateTime.UnixEpoch };
        Assert.Equal(BacklogService.Outcome.Done, _service.SetPlan(id, plan, 0).Outcome);
        return id;
    }

    /// <summary>One item at work in its worktree, and a second one that waits for its files.</summary>
    private async Task<(BacklogItem Running, string Waiting)> OneWaitsForTheOther(string[] plan, string[]? other = null)
    {
        Directory.CreateDirectory(Path.Combine(Checkout, "src"));
        await Git(Checkout, "init", "-q", "-b", "main");
        foreach (var f in Files) await Change(Checkout, f, "first\n");
        await Git(Checkout, "add", ".");
        await Git(Checkout, "commit", "-q", "-m", "first");
        var id = await Add("Long", plan);
        await Ticks();
        var running = Get(id);
        Assert.Equal(BacklogStates.Running, running.State);
        Assert.NotNull(running.Worktree);
        var waiting = await Add("Small", other ?? Files);
        await Ticks();
        Assert.Equal((BacklogStates.Entered, NotReady.Overlaps), (Get(waiting).State, _service.NotReadyBecause(Get(waiting))?.Why));
        return (running, waiting);
    }

    /// <summary>A start reads main first, and begins in a later tick.</summary>
    private async Task Ticks()
    {
        for (var i = 0; i < 4; i++) await _service.TickAsync(CancellationToken.None);
    }

    private BacklogItem Get(string id) => _service.Store.Get(id)!;

    private Task<(BacklogService.Outcome Outcome, BacklogItem? Item, string? Problem)> Release(BacklogItem item, params string[] paths) =>
        _service.ReleaseFilesAsync(item.Id, paths, item.ProcessId, byUser: false, CancellationToken.None);

    private async Task Refused(BacklogItem item, string about, params string[] paths)
    {
        var (outcome, _, problem) = await Release(item, paths);
        Assert.Equal(BacklogService.Outcome.Refused, outcome);
        Assert.Contains(about, problem);
        Assert.Null(Get(item.Id).ReleasedFiles);
    }

    [Fact]
    public async Task A_waiting_item_starts_after_the_release()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/a.cs")).Outcome);

        // Three common files hold nothing back.
        Assert.Equal(BacklogStates.Ready, Get(waiting).State);
        var released = Assert.Single(Get(running.Id).ReleasedFiles!);
        Assert.Equal(("src/a.cs", _time.GetUtcNow().UtcDateTime), (released.Path, released.At));
        Assert.Equal(Files, Get(running.Id).Plan!.Touches);
        await Ticks();
        Assert.Equal(BacklogStates.Running, Get(waiting).State);
    }

    /// <summary>Nobody told the daemon of the agent's own branches and folders: a release comes within the turn that made them.</summary>
    [Theory]
    [InlineData("committed")]
    [InlineData("uncommitted")]
    [InlineData("left branch")]
    [InlineData("left commit")]
    [InlineData("named branch")]
    [InlineData("own folder")]
    [InlineData("detached folder")]
    public async Task A_file_with_open_changes_is_refused_until_they_are_on_main(string how)
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        var given = running.Worktree!;
        var (folder, own) = (given.Path, Path.Combine(_temp.Path, "own"));
        if (how == "left branch") await Git(folder, "checkout", "-q", "-b", "fix/a");
        if (how == "left commit") await Git(folder, "checkout", "-q", "--detach");
        if (how is "named branch" or "own folder") await Git(folder, "worktree", "add", "-q", "-b", how == "own folder" ? "fix/a" : given.Branch + "-part2", own);
        if (how == "detached folder") await Git(folder, "worktree", "add", "-q", "--detach", own);
        if (Directory.Exists(own)) folder = own;
        await Change(folder, "src/a.cs");
        var open = how is "uncommitted" or "own folder" or "detached folder";
        if (!open) await Git(folder, "commit", "-q", "-a", "-m", "a");
        var tip = await Git(folder, "rev-parse", "HEAD");
        if (how.StartsWith("left", StringComparison.Ordinal)) await Git(folder, "checkout", "-q", given.Branch);
        if (how == "named branch") await Git(given.Path, "worktree", "remove", own);

        // All or nothing.
        await Refused(running, "src/a.cs", "src/b.cs", "src/a.cs");
        Assert.Equal(BacklogStates.Entered, Get(waiting).State);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/b.cs")).Outcome);

        if (open)
        {
            await Git(folder, "commit", "-q", "-a", "-m", "a");
            tip = await Git(folder, "rev-parse", "HEAD");
        }
        await Git(Checkout, "merge", "-q", "--squash", tip);
        await Git(Checkout, "commit", "-q", "-m", "a (#1)");
        var (outcome, _, problem) = await Release(running, "src/a.cs");
        Assert.Equal((BacklogService.Outcome.Done, null), (outcome, problem));
        Assert.Equal(["src/b.cs", "src/a.cs"], Get(running.Id).ReleasedFiles!.Select(r => r.Path));
    }

    [Fact]
    public async Task What_others_change_in_their_own_folders_refuses_nothing()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/a.cs")).Outcome);
        await Ticks();
        await Change(Get(waiting).Worktree!.Path, "src/b.cs");
        await Change(Checkout, "src/b.cs");
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/b.cs")).Outcome);
    }

    [Fact]
    public async Task Nothing_is_released_when_git_cannot_say_what_changed()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        // Git hides this file on Windows, where a hidden file can't be written over.
        var link = Path.Combine(running.Worktree!.Path, ".git");
        File.Delete(link);
        await File.WriteAllTextAsync(link, "gitdir: nowhere\n");
        await Refused(running, "Git can't say", "src/a.cs");
        Assert.Equal(BacklogStates.Entered, Get(waiting).State);
    }

    [Fact]
    public async Task A_released_file_that_is_changed_again_is_held_again()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/a.cs")).Outcome);
        Assert.Equal(BacklogStates.Ready, Get(waiting).State);

        await Change(running.Worktree!.Path, "src/a.cs");
        await _service.WatchAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Entered, NotReady.Overlaps), (Get(waiting).State, _service.NotReadyBecause(Get(waiting))?.Why));
        // Its plan does not say so any more.
        Assert.Equal(ChangeSource.Branch, _service.CommonFiles(Get(waiting), running.Id).Single(f => f.Path == "src/a.cs").OtherBy);

        await Git(running.Worktree.Path, "checkout", "-q", "src/a.cs");
        await _service.WatchAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Ready, Get(waiting).State);
    }

    [Fact]
    public async Task A_file_released_in_a_planned_folder_is_free_for_who_names_the_file_and_not_for_who_names_the_folder()
    {
        var (running, waiting) = await OneWaitsForTheOther(["src"]);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "./src/a.cs")).Outcome);
        Assert.Equal(BacklogStates.Ready, Get(waiting).State);

        var (shared, one) = (SharedFiles.For([]), Get(running.Id));
        PlannedItem Planned(string id, string[] released, params string[] touches) => new(id, "r", one.Plan! with { Touches = touches }, true, [], false, Released: released);
        var holder = Planned("a", ["src/a.cs"], "src");
        Assert.Empty(BacklogReadiness.CommonFiles(holder, Planned("b", [], "src/a.cs"), shared));
        Assert.Equal(["src"], BacklogReadiness.CommonFiles(holder, Planned("b", [], "src"), shared));
        // The narrower path is free, and the folder both name is not.
        Assert.Equal(["src"], BacklogReadiness.CommonFiles(holder, Planned("b", [], "src", "src/a.cs"), shared));
        // All of it released: only what it changed there counts.
        Assert.Equal(["src/b.cs"], BacklogReadiness.CommonFiles(Planned("a", ["src"], "src") with { Changed = ["src/b.cs"] }, Planned("b", [], "src"), shared));
    }

    [Fact]
    public async Task Only_its_own_agent_or_the_user_releases_files_and_only_those_of_its_plan()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        await Refused(running, "does not name docs", "src/a.cs", "docs");
        await Refused(running, "does not name src", "src");
        await Refused(running, "Not a path", "../a.cs");
        foreach (var by in new[] { null, "p-" + waiting })
            Assert.Equal(BacklogService.Outcome.Refused, (await _service.ReleaseFilesAsync(running.Id, ["src/a.cs"], by, byUser: false, CancellationToken.None)).Outcome);
        Assert.Equal(BacklogService.Outcome.Refused, (await _service.ReleaseFilesAsync(waiting, ["src/a.cs"], null, byUser: true, CancellationToken.None)).Outcome);
        Assert.Equal(BacklogService.Outcome.Done, (await _service.ReleaseFilesAsync(running.Id, ["src/a.cs"], null, byUser: true, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_retry_begins_with_the_whole_plan()
    {
        var (running, _) = await OneWaitsForTheOther(Files);
        Assert.Equal(BacklogService.Outcome.Done, (await Release(running, "src/a.cs")).Outcome);
        _live.Remove(running.ProcessId!);
        _service.OnExited(running.ProcessId!, 1);
        Assert.Equal(BacklogService.Outcome.Done, _service.Retry(running.Id).Outcome);
        Assert.Null(Get(running.Id).ReleasedFiles);
    }

    [Fact]
    public async Task Clients_see_the_release_and_a_refusal_names_the_command()
    {
        var (running, waiting) = await OneWaitsForTheOther(Files);
        var token = ProcessTokens.Issue(running.ProcessId!);
        _issued.Add(running.ProcessId!);
        var command = $"bctl backlog release-files {running.Id} PATH…";

        var plan = new { commit = Get(waiting).Plan!.CheckedCommit, summary = "less", touches = new[] { "src/b.cs" } };
        Assert.Contains(command, Error(await CallAsync("backlog.setPlan", new { id = running.Id, revision = 1, plan }), "not-queued"));
        Assert.Contains(command, Error(await CallAsync("backlog.start", new { id = waiting, revision = 1 }), "not-ready"));
        // The row every window shows is as it was.
        Assert.DoesNotContain("bctl", JsonSerializer.SerializeToElement(_handler.Wire(Get(waiting))).GetProperty("planning").GetProperty("why").GetProperty("text").GetString());

        foreach (var paths in new object?[] { null, "src/a.cs", Array.Empty<string>(), new object[] { 5 }, Enumerable.Repeat("src/a.cs", 101).ToArray() })
            Error(await CallAsync("backlog.releaseFiles", new { id = running.Id, paths, callerToken = token }), "bad-request");
        Error(await CallAsync("backlog.releaseFiles", new { id = running.Id, paths = new[] { "src/a.cs" } }), "not-released");
        Error(await CallAsync("backlog.releaseFiles", new { id = "bl_none", paths = new[] { "src/a.cs" }, callerToken = token }), "not-found");
        var planning = (await CallAsync("backlog.releaseFiles", new { id = running.Id, paths = new[] { "src/a.cs" }, callerToken = token })).GetProperty("result").GetProperty("item").GetProperty("planning");
        var released = Assert.Single(planning.GetProperty("released").EnumerateArray());
        Assert.Equal(("src/a.cs", _time.GetUtcNow().ToUnixTimeMilliseconds(), 1), (released.GetProperty("path").GetString(), released.GetProperty("at").GetInt64(), planning.GetProperty("releasedTotal").GetInt32()));
    }

    private static string Error(JsonElement reply, string reason)
    {
        var error = reply.GetProperty("error");
        Assert.Equal(reason, error.GetProperty("data").GetProperty("reason").GetString());
        return error.GetProperty("message").GetString()!;
    }

    private async Task<JsonElement> CallAsync(string method, object args)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        await _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!, CancellationToken.None);
        return Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
    }
}
