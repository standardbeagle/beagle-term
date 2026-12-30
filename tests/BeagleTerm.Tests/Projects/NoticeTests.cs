using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// Each project's notice queue (<c>notice.*</c>): an agent posts what the user must not lose in its
/// scrollback; the window reads, dismisses and presses its actions; it all survives a restart.
/// Every store lives in a temp directory, never the developer's real notices.db.
/// </summary>
public sealed class NoticeTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("notices");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private const string Agent = "p-agent";

    public NoticeTests()
    {
    }

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private string Repo(string name, string? origin = null)
    {
        var repo = Path.Combine(_root, "work", name);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), origin is null ? "[core]\n" : $"[remote \"origin\"]\n\turl = {origin}\n");
        return repo;
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink, string? Token);

    private sealed class Rig(PostRpcHandler h, ProjectRpcHandler projects, Peer window, Peer agent, Peer stranger)
    {
        public PostRpcHandler Handler { get; } = h;
        public ProjectRpcHandler Projects { get; } = projects;
        public Peer Window { get; } = window;
        public Peer Agent { get; } = agent;
        public Peer Stranger { get; } = stranger;
    }

    private static Peer NewPeer(bool window = false, string? token = null)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        return new Peer(client, sink, token);
    }

    private Rig NewRig(string? launchCwd = null, string? dataDir = null, PostStore? store = null)
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(dataDir is null ? null : Path.Combine(dataDir, "projects.db"), _time, home: Path.Combine(_root, "home")));
        store ??= new PostStore(dataDir is null ? null : Path.Combine(dataDir, "notices.db"), _time);
        var h = new PostRpcHandler(store, projects)
        {
            DescribeProcess = pid => pid == Agent ? ("claude · beagle-term", "claude", launchCwd) : null,
        };
        return new Rig(h, projects, NewPeer(window: true), NewPeer(token: ProcessTokens.Issue(Agent)), NewPeer());
    }

    private static async Task<JsonElement> CallAsync(Rig rig, Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (peer.Token is not null) node[ProcessTokens.Param] = peer.Token;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
        await rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var text = Encoding.UTF8.GetString(peer.Sink.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .First(l => l.Contains("\"id\":7"))).RootElement.Clone();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    /// <summary>The wire omits nulls.</summary>
    private static bool IsAbsent(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    private static string Reason(JsonElement reply) =>
        reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    [Fact]
    public async Task A_post_lands_in_the_callers_project_and_records_who_posted_it()
    {
        var bt = Repo("beagle-term", "git@github.com:standardbeagle/beagle-term.git");
        Directory.CreateDirectory(Path.Combine(bt, "src"));
        var rig = NewRig();
        await CallAsync(rig, rig.Window, "notice.list", new { subscribe = true, window = true });
        rig.Window.Sink.SetLength(0);

        var reply = await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Path.Combine(bt, "src"), kind = "answer", title = "Why the build failed", body = "It was **the lockfile**.",
            summary = "  The lockfile drifted; restore fixed it.  ", category = "kw.verify", severity = "warning",
            actions = new[] { new { id = "trace", label = "Open trace", effect = "open-file:/tmp/t.md:12" } },
        });

        var n = Result(reply).GetProperty("notice");
        Assert.Equal("origin:github.com/standardbeagle/beagle-term", n.GetProperty("projectKey").GetString());
        Assert.Equal("beagle-term", n.GetProperty("projectName").GetString());
        Assert.Equal("answer", n.GetProperty("kind").GetString());
        Assert.Equal("kw.verify", n.GetProperty("category").GetString());
        // The TL;DR the rail and inbox show instead of the body, trimmed.
        Assert.Equal("The lockfile drifted; restore fixed it.", n.GetProperty("summary").GetString());
        Assert.Equal("claude · beagle-term", n.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("claude", n.GetProperty("from").GetProperty("agent").GetString());
        Assert.Equal(Agent, n.GetProperty("from").GetProperty("processId").GetString());
        Assert.True(IsAbsent(n, "readAt"));
        // The window heard it, and the project is in the registry now.
        Assert.Contains("notice.changed", Encoding.UTF8.GetString(rig.Window.Sink.ToArray()));
        Assert.NotNull(rig.Projects.Registry.Get("origin:github.com/standardbeagle/beagle-term"));
    }

    [Fact]
    public async Task Without_a_token_a_post_is_refused_and_without_a_cwd_the_terminals_launch_directory_is_used()
    {
        var track = Repo("track");
        var rig = NewRig(launchCwd: track);
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "notice.post", new { title = "x" })));
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Window, "notice.post", new { title = "x" })));

        var n = Result(await CallAsync(rig, rig.Agent, "notice.post", new { title = "done" })).GetProperty("notice");
        Assert.Equal("track", n.GetProperty("projectName").GetString());
    }

    [Fact]
    public async Task A_project_is_named_by_key_name_or_path_and_an_ambiguous_name_lists_the_candidates()
    {
        var one = Repo("one/app", "https://github.com/acme/app");
        var two = Repo("two/app", "https://github.com/jdoe/app");
        var rig = NewRig();
        rig.Projects.Registry.Record(one, RepoIdentityResolverOf(one), false);
        rig.Projects.Registry.Record(two, RepoIdentityResolverOf(two), false);

        var amb = await CallAsync(rig, rig.Agent, "notice.post", new { project = "app", title = "x" });
        Assert.Equal("ambiguous", Reason(amb));
        Assert.Equal(2, amb.GetProperty("error").GetProperty("data").GetProperty("candidates").GetArrayLength());

        var byKey = Result(await CallAsync(rig, rig.Agent, "notice.post", new { project = "origin:github.com/jdoe/app", title = "x" }));
        Assert.Equal("origin:github.com/jdoe/app", byKey.GetProperty("notice").GetProperty("projectKey").GetString());
        Directory.CreateDirectory(Path.Combine(one, "lib"));
        var byPath = Result(await CallAsync(rig, rig.Agent, "notice.post", new { project = Path.Combine(one, "lib"), title = "x" }));
        Assert.Equal("origin:github.com/acme/app", byPath.GetProperty("notice").GetProperty("projectKey").GetString());
        Assert.Equal("not-found", Reason(await CallAsync(rig, rig.Agent, "notice.post", new { project = "nope", title = "x" })));
    }

    private static RepoIdentity RepoIdentityResolverOf(string path) => BeagleTerm.SessionServer.Capabilities.RepoIdentityResolver.Resolve(path);

    [Fact]
    public async Task A_post_with_the_same_key_replaces_the_earlier_one_in_place_and_is_unread_again()
    {
        var repo = Repo("compiler");
        var rig = NewRig();
        var first = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "build", title = "building 1/3" })).GetProperty("notice");
        var id = first.GetProperty("id").GetString()!;
        Result(await CallAsync(rig, rig.Window, "notice.read", new { ids = new[] { id } }));

        _time.Advance(TimeSpan.FromMinutes(1));
        var second = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "build", title = "building 3/3" }));
        Assert.True(second.GetProperty("replaced").GetBoolean());
        Assert.Equal(id, second.GetProperty("notice").GetProperty("id").GetString());
        Assert.True(IsAbsent(second.GetProperty("notice"), "readAt"));
        var list = Result(await CallAsync(rig, rig.Window, "notice.list", new { })).GetProperty("notices");
        Assert.Equal("building 3/3", Assert.Single(list.EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Bad_posts_are_refused_before_anything_is_stored()
    {
        var repo = Repo("r");
        var rig = NewRig();
        object[] bad =
        [
            new { cwd = repo },
            new { cwd = repo, title = "x", kind = "shout" },
            new { cwd = repo, title = "x", severity = "fatal" },
            new { cwd = repo, title = "x", category = "Has Spaces" },
            new { cwd = repo, title = "x", body = "a", html = "<p>b</p>" },
            new { cwd = repo, title = "x", summary = new string('s', PostRpcHandler.MaxSummaryChars + 1) },
            new { cwd = repo, title = "x", summary = "two\nlines" },
            new { cwd = repo, title = "x", actions = new[] { new { id = "a b", label = "x", effect = "event" } } },
            new { cwd = repo, title = "x", actions = new[] { new { id = "a", label = "x", effect = "rm:-rf" } } },
            new { cwd = repo, title = "x", actions = Enumerable.Range(0, 9).Select(i => new { id = $"a{i}", label = "x", effect = "event" }).ToArray() },
        ];
        foreach (var args in bad) Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Agent, "notice.post", args)));
        Assert.Equal("too-large", Reason(await CallAsync(rig, rig.Agent, "notice.post",
            new { cwd = repo, body = new string('x', PostRpcHandler.MaxBodyBytes + 1) })));
        Assert.Equal(0, rig.Handler.Store.Count);
    }

    [Fact]
    public async Task Only_the_window_reads_dismisses_or_presses_and_a_press_reaches_the_waiting_poster()
    {
        var repo = Repo("widgetco");
        var rig = NewRig();
        var n = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = repo, kind = "action", title = "Approve the deploy?",
            actions = new[] { new { id = "go", label = "Deploy", effect = "event" }, new { id = "no", label = "Hold", effect = "event" } },
        })).GetProperty("notice");
        var id = n.GetProperty("id").GetString()!;

        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Agent, "notice.read", new { ids = new[] { id } })));
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Agent, "notice.dismiss", new { ids = new[] { id } })));
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Agent, "notice.action", new { id, actionId = "go" })));

        // The poster waits; the user presses Deploy.
        var waiter = NewPeer(token: rig.Agent.Token);
        var wait = CallAsync(rig, waiter, "notice.waitAction", new { id, timeoutMs = 60_000 });
        Assert.Equal("not-found", Reason(await CallAsync(rig, rig.Window, "notice.action", new { id, actionId = "nope" })));
        await WaitForWaiterAsync(rig, id);
        Result(await CallAsync(rig, rig.Window, "notice.action", new { id, actionId = "go" }));
        var pressed = Result(await wait.WaitAsync(TestTimeouts.Hang));
        Assert.Equal("go", pressed.GetProperty("actionId").GetString());
        Assert.NotNull(rig.Handler.Store.Get(id)!.ReadAt);

        Result(await CallAsync(rig, rig.Window, "notice.dismiss", new { project = n.GetProperty("projectKey").GetString() }));
        Assert.Equal(0, rig.Handler.Store.Count);
    }

    private static async Task WaitForWaiterAsync(Rig rig, string id)
    {
        using var cts = TestTimeouts.HangToken();
        var field = typeof(PostRpcHandler).GetField("_waiters", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var waiters = (System.Collections.IDictionary)field.GetValue(rig.Handler)!;
        while (waiters[id] is not System.Collections.ICollection { Count: > 0 }) await Task.Delay(10, cts.Token);
    }

    [Fact]
    public async Task A_poster_withdraws_its_own_notices_by_key_never_anothers()
    {
        var repo = Repo("dev-setup");
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "status", title = "working" }));
        var other = new Post("", rig.Handler.Store.List().Single().ProjectKey, "dev-setup", "update", "info", null, "status2", "theirs",
            null, null, [], new PostFrom("p-other", "other", null), default, default, null, null);
        rig.Handler.Store.Add(other);
        var announced = new List<(IReadOnlyList<string> Ids, string Reason)>();
        var broadcast = rig.Handler.Store.Removed;
        rig.Handler.Store.Removed = (ids, reason) => { announced.Add((ids.Select(p => p.Id).ToList(), reason)); broadcast?.Invoke(ids, reason); };

        Assert.Equal(1, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { cwd = repo, key = "status" })).GetProperty("withdrawn").GetInt32());
        // Announced as withdrawn, not dismissed: a window showing it says the poster took it down.
        Assert.Equal("withdrawn", Assert.Single(announced).Reason);
        var theirs = rig.Handler.Store.List().Single();
        Assert.Equal(0, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { id = theirs.Id })).GetProperty("withdrawn").GetInt32());
        Assert.Equal(1, rig.Handler.Store.Count);
    }

    [Fact]
    public async Task A_withdraw_that_took_nothing_back_says_why()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        async Task<string?> WhyAsync(object args)
        {
            var r = Result(await CallAsync(rig, rig.Agent, "notice.withdraw", args));
            Assert.Equal(0, r.GetProperty("withdrawn").GetInt32());
            return r.GetProperty("reason").GetString();
        }
        async Task<string> PostAsync(object args) =>
            Result(await CallAsync(rig, rig.Agent, "notice.post", args)).GetProperty("notice").GetProperty("id").GetString()!;

        Assert.Equal("none", await WhyAsync(new { key = "build" }));
        Assert.Equal("none", await WhyAsync(new { id = "n-nope" }));

        var id = await PostAsync(new { key = "build", title = "Compiling" });
        rig.Handler.Store.Update(id, p => p with { From = p.From with { ProcessId = "p-other" } });
        Assert.Equal("not-yours", await WhyAsync(new { key = "build" }));
        Assert.Equal("not-yours", await WhyAsync(new { id }));

        // One the user closed stays as the record of the question; one that only informed is gone.
        var asked = await PostAsync(new { key = "ask", title = "Ship it?", question = new { freeText = true } });
        rig.Handler.Store.Dismiss([asked], null);
        Assert.Equal("already-closed", await WhyAsync(new { key = "ask" }));
        var told = await PostAsync(new { key = "told", title = "Done" });
        rig.Handler.Store.Dismiss([told], null);
        Assert.Equal("none", await WhyAsync(new { key = "told" }));

        // Withdrawn: no reason to give. A second time it is closed.
        await PostAsync(new { key = "again", title = "Ship it now?", question = new { freeText = true } });
        Assert.True(IsAbsent(Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "again" })), "reason"));
        Assert.Equal("already-closed", await WhyAsync(new { key = "again" }));
    }

    /// <summary>Another process of the same or another program: its own token, and no memory of the first.</summary>
    private static Peer NewRun(Rig rig, string processId)
    {
        var known = rig.Handler.DescribeProcess;
        rig.Handler.DescribeProcess = pid => pid == processId ? (processId, null, null) : known(pid);
        return NewPeer(token: ProcessTokens.Issue(processId));
    }

    private static async Task<object> OwnerAsync(Rig rig, Peer peer, string name) =>
        new { name, secret = Result(await CallAsync(rig, peer, "notice.owner", new { })).GetProperty("secret").GetString() };

    [Fact]
    public async Task A_later_run_takes_back_what_an_earlier_one_posted_when_it_shows_the_owners_secret()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var owner = await OwnerAsync(rig, rig.Agent, "nightly");
        var posted = await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "backup", title = "The backup is late", owner });
        Assert.Equal("nightly", Result(posted).GetProperty("notice").GetProperty("from").GetProperty("owner").GetString());
        Assert.DoesNotContain(NoticeOwner.Prefix, posted.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Handler.Store.List()[0].From.Owner!.Hash, posted.ToString(), StringComparison.Ordinal);

        var later = NewRun(rig, "p-later");
        async Task<JsonElement> WithdrawAsync(Peer who, object? by) =>
            Result(await CallAsync(rig, who, "notice.withdraw", new { cwd = repo, key = "backup", owner = by }));
        // Without it, with the name alone's worth (another secret of that name), and with a made-up one: another's.
        Assert.Equal("not-yours", (await WithdrawAsync(later, null)).GetProperty("reason").GetString());
        Assert.Equal("not-yours", (await WithdrawAsync(later, await OwnerAsync(rig, later, "nightly"))).GetProperty("reason").GetString());
        Assert.Equal("bad-owner", Reason(await CallAsync(rig, later, "notice.withdraw", new { cwd = repo, key = "backup", owner = new { name = "nightly", secret = "guess" } })));
        Assert.Equal("bad-owner", Reason(await CallAsync(rig, later, "notice.post", new { cwd = repo, title = "x", owner = new { name = "nightly" } })));
        Assert.Single(rig.Handler.Store.List());

        Assert.Equal(1, (await WithdrawAsync(later, owner)).GetProperty("withdrawn").GetInt32());
        Assert.Empty(rig.Handler.Store.List());
        Assert.Equal("none", (await WithdrawAsync(later, owner)).GetProperty("reason").GetString());

        // In the other order, and by a run in no terminal: the secret is proof enough.
        await CallAsync(rig, later, "notice.post", new { cwd = repo, key = "backup", title = "Late again", owner });
        Assert.Equal(1, (await WithdrawAsync(rig.Stranger, owner)).GetProperty("withdrawn").GetInt32());
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "notice.withdraw", new { cwd = repo, key = "backup" })));
    }

    [Fact]
    public async Task An_owner_outlives_a_restart_of_the_session_server()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        var repo = Repo("app");
        var first = NewRig(repo, data);
        var owner = await OwnerAsync(first, first.Agent, "nightly");
        await CallAsync(first, first.Agent, "notice.post", new { cwd = repo, key = "backup", title = "Ship it?", question = new { freeText = true }, owner });

        var second = NewRig(repo, data);
        var later = NewRun(second, "p-after-restart");
        Assert.Equal(1, Result(await CallAsync(second, later, "notice.withdraw", new { cwd = repo, key = "backup", owner })).GetProperty("withdrawn").GetInt32());
        Assert.Equal(Post.Withdrawn, second.Handler.Store.List()[0].State);
    }

    [Fact]
    public async Task Replacing_a_notice_that_is_not_shown_to_be_ones_own_is_said_to_the_poster()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var later = NewRun(rig, "p-later");
        var owner = await OwnerAsync(rig, rig.Agent, "nightly");
        async Task<JsonElement> PostAsync(Peer who, object? by) =>
            Result(await CallAsync(rig, who, "notice.post", new { cwd = repo, key = "backup", title = "Late", owner = by }));

        Assert.True(IsAbsent(await PostAsync(rig.Agent, owner), "hint"));
        Assert.True(IsAbsent(await PostAsync(rig.Agent, null), "hint")); // the same process
        await PostAsync(rig.Agent, owner);
        Assert.True(IsAbsent(await PostAsync(later, owner), "hint")); // the same owner
        var taken = await PostAsync(NewRun(rig, "p-other"), null);
        Assert.True(taken.GetProperty("replaced").GetBoolean());
        Assert.Equal(PostRpcHandler.ReplacedAnothersHint, taken.GetProperty("hint").GetString());
        Assert.Single(rig.Handler.Store.List());
        Assert.Equal(PostRpcHandler.ReplacedUnownedHint, (await PostAsync(later, owner)).GetProperty("hint").GetString());
    }

    /// <summary>A later run asks afresh under the same key: its answer is its own, never the earlier run's that still waits.</summary>
    [Fact]
    public async Task A_run_that_waits_on_a_question_a_later_run_replaced_does_not_get_the_later_ones_answer()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var owner = await OwnerAsync(rig, rig.Agent, "nightly");
        async Task<string> AskAsync(Peer who) => Result(await CallAsync(rig, who, "notice.post",
            new { cwd = repo, key = "ship", title = "Ship it?", question = new { freeText = true }, owner })).GetProperty("notice").GetProperty("id").GetString()!;
        var id = await AskAsync(rig.Agent);
        var waits = CallAsync(rig, rig.Agent, "notice.waitAction", new { id, timeoutMs = 60_000 });
        Assert.False(waits.IsCompleted);

        Assert.Equal(id, await AskAsync(NewRun(rig, "p-later")));

        Assert.Equal("replaced", Reason(await waits.WaitAsync(TestTimeouts.Hang)));
    }

    [Fact]
    public async Task A_question_asked_as_a_round_is_taken_back_by_the_id_or_key_its_poster_knows()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        Post Round(string id, string pid) => rig.Handler.Store.Add(new Post("", "elsewhere", "elsewhere", "action", "info", null, null, "Ship it?",
            null, null, [], new PostFrom(pid, null, null), default, default, null, null,
            Round: new PostRound(PostRound.QuestionKind, id, PostRound.BindProcess, "ship")), out _);
        async Task<JsonElement> WithdrawAsync(object args) => Result(await CallAsync(rig, rig.Agent, "notice.withdraw", args));

        Round("q_1", Agent);
        Assert.Equal(1, (await WithdrawAsync(new { cwd = repo, key = "ship" })).GetProperty("withdrawn").GetInt32());
        Round("q_2", Agent);
        Assert.Equal(1, (await WithdrawAsync(new { id = "q_2" })).GetProperty("withdrawn").GetInt32());
        Assert.Equal("already-closed", (await WithdrawAsync(new { id = "q_2" })).GetProperty("reason").GetString());
        Round("q_3", "p-other");
        Assert.Equal("none", (await WithdrawAsync(new { id = "q_3" })).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_resumed_agent_still_owns_a_notice_the_user_has_read()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "status", title = "Building" });
        rig.Handler.Store.MarkRead([rig.Handler.Store.List()[0].Id], null);

        Assert.NotNull(rig.Handler.Store.Follow(Agent, "p-resumed", null));

        Assert.Equal(1, Result(await CallAsync(rig, NewRun(rig, "p-resumed"), "notice.withdraw", new { cwd = repo, key = "status" })).GetProperty("withdrawn").GetInt32());
    }

    [Fact]
    public async Task A_host_notice_is_withdrawn_by_its_key_from_where_it_was_posted()
    {
        // #437: a host notice is filed under the host's queue, not the poster's project; withdraw --key looked in the
        // project alone and answered 0 for a notice posted with that very key from the same terminal.
        var repo = Repo("fleet-views");
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "disk", title = "Disk 95% full", scope = "host" }));
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "build", title = "building" }));
        Assert.Equal(Post.HostProjectKey, rig.Handler.Store.List().Single(p => p.Key == "disk").ProjectKey);

        Assert.Equal(1, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { cwd = repo, key = "disk" })).GetProperty("withdrawn").GetInt32());
        Assert.Equal("build", rig.Handler.Store.List().Single().Key);

        // Named, the lookup is the one queue: a project's key is not taken back by --scope host, nor a host's by --project.
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, key = "disk", title = "Disk 96% full", scope = "host" }));
        Assert.Equal(0, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { cwd = repo, key = "build", scope = "host" })).GetProperty("withdrawn").GetInt32());
        Assert.Equal(0, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { cwd = repo, key = "disk", project = repo })).GetProperty("withdrawn").GetInt32());
        Assert.Equal(1, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "disk", scope = "host" })).GetProperty("withdrawn").GetInt32());
        Assert.True((await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "disk", scope = "host", project = repo })).TryGetProperty("error", out _));

        // A caller standing in no project still reaches its host notices; another terminal's host notice is never its.
        // (A key names one notice per queue, whoever posted it, so the other terminal's has a key of its own.)
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { key = "disk", title = "Disk 97% full", scope = "host" }));
        rig.Handler.Store.Add(new Post("", Post.HostProjectKey, "host", "update", "info", null, "fan", "theirs",
            null, null, [], new PostFrom("p-other", "other", null), default, default, null, null, Scope: Post.HostScope));
        Assert.Equal(1, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "disk" })).GetProperty("withdrawn").GetInt32());
        Assert.Equal(0, Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "fan" })).GetProperty("withdrawn").GetInt32());
        Assert.Equal("theirs", rig.Handler.Store.List().Single(p => p.Key == "fan").Title);
    }

    [Fact]
    public async Task A_notice_with_a_large_page_and_a_question_keeps_the_page_across_a_restart()
    {
        var data = Path.Combine(_root, "data");
        var rig = NewRig(dataDir: data);
        var html = "<p>" + new string('x', 2_000_000) + "</p>";
        var utf8 = Encoding.UTF8.GetBytes(html);
        var hash = BeagleTerm.SessionServer.Pages.PageUploads.HashOf(utf8);
        var (page, _) = rig.Handler.Pages.Begin(rig.Agent.Client.Id, utf8.Length, hash);
        for (var at = 0; at < utf8.Length; at += BeagleTerm.SessionServer.Pages.PageUploads.MaxPartBytes)
        {
            var n = Math.Min(BeagleTerm.SessionServer.Pages.PageUploads.MaxPartBytes, utf8.Length - at);
            Assert.Null(rig.Handler.Pages.Part(rig.Agent.Client.Id, page, at, Convert.ToBase64String(utf8, at, n)).Refused);
        }
        Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("reports"), title = "Which layout?", page,
            question = new { options = new[] { new { id = "a", label = "A" }, new { id = "b", label = "B" } }, recommended = new[] { "a" }, freeText = true },
        }));
        Assert.Equal(0, rig.Handler.Pages.CountForTest);

        var again = NewRig(dataDir: data);
        var n2 = Assert.Single(again.Handler.Store.List());
        Assert.Null(n2.Html);
        Assert.Equal(html, again.Handler.Store.HtmlOf(n2));
        Assert.Equal(html, again.Handler.Store.PageOf(hash));
        var got = Result(await CallAsync(again, again.Window, "notice.get", new { id = n2.Id, pages = true })).GetProperty("notice");
        Assert.True(IsAbsent(got, "html"));
        Assert.Equal(hash, got.GetProperty("page").GetProperty("hash").GetString());
        Assert.Equal(utf8.Length, got.GetProperty("page").GetProperty("bytes").GetInt32());

        // What a daemon from before large pages leaves when it runs for a while: the row without its page, and no page.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(data, "notices.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE posts SET page_hash = NULL; DELETE FROM pages";
            Assert.Equal(2, cmd.ExecuteNonQuery());
        }
        Assert.Equal(html, Assert.Single(NewRig(dataDir: data).Handler.Store.List()).Html);

        // A message with a text has no page, whatever file was left beside it.
        var text = Result(await CallAsync(again, again.Agent, "notice.post", new { cwd = Repo("reports"), title = "Done", body = "All green" })).GetProperty("notice").GetProperty("id").GetString()!;
        File.WriteAllText(Path.Combine(data, "notices", text + ".html"), "<p>left over</p>");
        Assert.Null(NewRig(dataDir: data).Handler.Store.List().Single(p => p.Id == text).Html);
    }

    [Fact]
    public async Task Unread_notices_survive_a_restart_and_an_html_page_is_written_for_the_viewer()
    {
        var repo = Repo("reports");
        var data = Path.Combine(_root, "data");
        var rig = NewRig(dataDir: data);
        var posted = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Report", html = "<h1>Done</h1>" })).GetProperty("notice");
        var page = posted.GetProperty("htmlPath").GetString()!;
        Assert.Equal("<h1>Done</h1>", File.ReadAllText(page));
        Assert.True(IsAbsent(posted, "html"));

        var again = NewRig(dataDir: data);
        var n = Assert.Single(again.Handler.Store.List());
        Assert.Null(n.ReadAt);
        Assert.Equal("<h1>Done</h1>", n.Html);
        var got = Result(await CallAsync(again, again.Window, "notice.get", new { id = n.Id })).GetProperty("notice");
        Assert.Equal("<h1>Done</h1>", got.GetProperty("html").GetString());
        // And the project with unread notices is kept in the registry over the cap.
        Assert.True(again.Projects.Registry.Keep!(n.ProjectKey));

        Result(await CallAsync(again, again.Window, "notice.dismiss", new { ids = new[] { n.Id } }));
        Assert.False(File.Exists(page));
    }

    [Fact]
    public void Over_a_projects_bound_the_oldest_read_notice_goes_first_then_the_oldest_unread()
    {
        var store = new PostStore(null, _time, maxPerProject: 3);
        var removed = new List<string>();
        store.Removed = (ids, _) => removed.AddRange(ids.Select(p => p.Id));
        Post N(string title) => new("", "repo:/w/a", "a", "update", "info", null, null, title, null, null, [],
            new PostFrom("p", "p", null), default, default, null, null);
        var a = store.Add(N("a")).Post; _time.Advance(TimeSpan.FromSeconds(1));
        var b = store.Add(N("b")).Post; _time.Advance(TimeSpan.FromSeconds(1));
        var c = store.Add(N("c")).Post; _time.Advance(TimeSpan.FromSeconds(1));
        store.MarkRead([b.Id], null);

        store.Add(N("d")); _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([b.Id], removed);
        store.Add(N("e"));
        Assert.Equal([b.Id, a.Id], removed);
        Assert.Equal(["e", "d", "c"], store.List().Select(n => n.Title));
    }

    private static Post Ask(string title, string from = Agent) => new("", "repo:/w/a", "a", "action", "info", null, null, title, null, null, [],
        new PostFrom(from, "p", null), default, default, null, null, Ask: new PostAsk([], [], false, true));

    private static Post Update(string title) => new("", "repo:/w/a", "a", "update", "info", null, null, title, null, null, [],
        new PostFrom(Agent, "p", null), default, default, null, null);

    [Fact]
    public void No_bound_takes_a_question_that_waits_and_one_that_has_ended_still_goes()
    {
        var store = new PostStore(null, _time, maxPerProject: 3);
        var gone = new List<string>();
        store.Removed = (posts, _) => gone.AddRange(posts.Select(p => p.Title!));
        Post Next(Post p) { _time.Advance(TimeSpan.FromSeconds(1)); return store.Add(p).Post; }
        var seen = Next(Ask("seen"));
        store.MarkRead([seen.Id], null);
        Next(Ask("unseen"));
        var ended = Next(Ask("ended"));
        Next(Update("a"));
        Assert.Equal(["a"], store.List().Where(p => !p.Asks).Select(p => p.Title));
        Assert.Empty(gone.Except(["a"]));
        store.Dismiss([ended.Id], null);
        Next(Update("b"));
        Assert.Contains("ended", gone);
        for (var i = 0; i < 5; i++) Next(Ask($"more {i}"));
        for (var i = 0; i < 5; i++) Next(Update($"update {i}"));

        Assert.Equal(["more 0", "more 1", "more 2", "more 3", "more 4", "seen", "unseen"],
            store.List().Where(PostStore.StillWaits).Select(p => p.Title!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_host_full_of_questions_that_wait_refuses_the_next_post_and_keeps_every_one()
    {
        var rig = NewRig(Repo("app"), store: new PostStore(null, _time, maxPosts: 2));
        async Task<JsonElement> AskAsync(string key) =>
            await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), key, title = key, question = new { freeText = true } });
        Result(await AskAsync("one"));
        Result(await AskAsync("two"));

        Assert.Equal("full", Reason(await AskAsync("three")));
        Result(await AskAsync("two")); // asked again: it takes its own place
        Assert.Equal(["one", "two"], rig.Handler.Store.List().Select(p => p.Title!).Order(StringComparer.Ordinal));

        rig.Handler.Store.Dismiss([rig.Handler.Store.List().Single(p => p.Key == "one").Id], null);
        Result(await AskAsync("three"));
        Assert.Equal(["three", "two"], rig.Handler.Store.List().Select(p => p.Title!).Order(StringComparer.Ordinal));
    }

    /// <summary>Whoever waits is told how the question ended, at once, and is told the same when it asks afterwards.</summary>
    [Theory]
    [InlineData("dismissed", "dismissed")]
    [InlineData("withdrawn", "withdrawn")]
    [InlineData("poster-gone", "poster-gone")]
    [InlineData("project forgotten", "dismissed")]
    public async Task A_wait_ends_with_how_the_question_ended(string how, string reason)
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var asked = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Ship it?", question = new { freeText = true } })).GetProperty("notice");
        var id = asked.GetProperty("id").GetString()!;
        var waits = CallAsync(rig, NewPeer(token: rig.Agent.Token), "notice.waitAction", new { id, timeoutMs = 60_000 });
        Assert.False(waits.IsCompleted);

        switch (how)
        {
            case "dismissed": Result(await CallAsync(rig, rig.Window, "notice.dismiss", new { ids = new[] { id } })); break;
            case "withdrawn": Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { id })); break;
            case "poster-gone": rig.Handler.Delivery.OwnerGone(Agent); break;
            default: Assert.True(rig.Projects.Registry.Forget(asked.GetProperty("projectKey").GetString()!)); break;
        }

        Assert.Equal(reason, Reason(await waits.WaitAsync(TestTimeouts.Hang)));
        Assert.Equal(how == "project forgotten" ? "not-found" : reason,
            Reason(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id, timeoutMs = 60_000 }).WaitAsync(TestTimeouts.Hang)));
    }

    /// <summary>An action notice without buttons asks as much as a question does: its end is told and kept the same way.</summary>
    [Theory]
    [InlineData("dismissed")]
    [InlineData("withdrawn")]
    public async Task A_question_written_into_the_text_is_kept_with_how_it_ended(string how)
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, kind = "action", title = "Tell me which port" }))
            .GetProperty("notice").GetProperty("id").GetString()!;
        Assert.True(PostStore.StillWaits(rig.Handler.Store.Get(id)!));
        var waits = CallAsync(rig, NewPeer(token: rig.Agent.Token), "notice.waitAction", new { id, timeoutMs = 60_000 });

        if (how == "dismissed") Result(await CallAsync(rig, rig.Window, "notice.dismiss", new { ids = new[] { id } }));
        else Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { id }));

        Assert.Equal(how, Reason(await waits.WaitAsync(TestTimeouts.Hang)));
        Assert.Equal(how, Reason(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id, timeoutMs = 60_000 }).WaitAsync(TestTimeouts.Hang)));
        var listed = Result(await CallAsync(rig, rig.Agent, "notice.list", new { all = true, closed = true })).GetProperty("notices").EnumerateArray().Single();
        Assert.Equal((id, how), (listed.GetProperty("id").GetString()!, listed.GetProperty("ended").GetString()!));
    }

    /// <summary>A run that comes back to its question after another took its key is told so, not that the notice is another's and open.</summary>
    [Fact]
    public async Task A_wait_that_comes_after_the_question_was_replaced_is_told_so()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var other = NewRun(rig, "p-other");
        var question = new { cwd = repo, key = "ship", title = "Ship it?", question = new { freeText = true } };
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", question)).GetProperty("notice").GetProperty("id").GetString()!;
        Assert.Equal(id, Result(await CallAsync(rig, other, "notice.post", question)).GetProperty("notice").GetProperty("id").GetString());

        Assert.Equal("replaced", Reason(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id, timeoutMs = 60_000 }).WaitAsync(TestTimeouts.Hang)));
        Assert.True(PostStore.StillWaits(rig.Handler.Store.Get(id)!));
    }

    /// <summary>A phone clears what it shows as done; the question may have been asked again under its key since.</summary>
    [Fact]
    public async Task Clearing_what_is_done_never_dismisses_a_question_that_waits_again()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        async Task<string> AskAsync(string key) => Result(await CallAsync(rig, rig.Agent, "notice.post",
            new { cwd = repo, key, title = key, question = new { freeText = true } })).GetProperty("notice").GetProperty("id").GetString()!;
        var done = await AskAsync("done");
        var again = await AskAsync("again");
        foreach (var id in new[] { done, again }) Result(await CallAsync(rig, rig.Window, "notice.answer", new { id, text = "yes" }));
        Assert.Equal(again, await AskAsync("again"));

        var cleared = Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { done, again }, closed = true }));

        Assert.Equal([done], cleared.GetProperty("ids").EnumerateArray().Select(i => i.GetString()));
        Assert.True(PostStore.StillWaits(rig.Handler.Store.Get(again)!));
    }

    [Fact]
    public async Task Another_terminal_that_waits_is_told_that_and_how_the_question_ended_but_not_the_answer()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        var other = NewRun(rig, "p-other");
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Ship it?", question = new { freeText = true } }))
            .GetProperty("notice").GetProperty("id").GetString()!;
        Task<JsonElement> WaitAsync(string of) => CallAsync(rig, other, "notice.waitAction", new { id = of, timeoutMs = 60_000 }).WaitAsync(TestTimeouts.Hang);

        Assert.Equal("not-found", Reason(await WaitAsync("n-none")));
        Assert.Equal("not-yours", Reason(await WaitAsync(id)));
        Result(await CallAsync(rig, rig.Window, "notice.answer", new { id, text = "after the gate" }));
        var told = await WaitAsync(id);
        Assert.Equal("answered", Reason(told));
        Assert.DoesNotContain("after the gate", told.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_list_of_closed_questions_says_how_each_ended_and_never_what_was_answered()
    {
        var repo = Repo("app");
        var rig = NewRig(repo);
        async Task<string> AskAsync(string key) => Result(await CallAsync(rig, rig.Agent, "notice.post",
            new { cwd = repo, key, title = key, question = new { freeText = true } })).GetProperty("notice").GetProperty("id").GetString()!;
        var answered = await AskAsync("answered");
        var dismissed = await AskAsync("dismissed");
        await AskAsync("withdrawn");
        Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Done" }));
        Result(await CallAsync(rig, rig.Window, "notice.answer", new { id = answered, text = "after the gate" }));
        Result(await CallAsync(rig, rig.Window, "notice.dismiss", new { ids = new[] { dismissed } }));
        Result(await CallAsync(rig, rig.Agent, "notice.withdraw", new { key = "withdrawn" }));
        var gone = await AskAsync("poster-gone");
        rig.Handler.Delivery.OwnerGone(Agent);
        rig.Handler.Store.Add(Ask("open", "p-other"));

        var reply = Result(await CallAsync(rig, rig.Agent, "notice.list", new { all = true, closed = true }));
        var ended = reply.GetProperty("notices").EnumerateArray().ToDictionary(n => n.GetProperty("title").GetString()!, n => n.GetProperty("ended").GetString());
        Assert.Equal(4, ended.Count);
        Assert.All(ended, e => Assert.Equal(e.Key, e.Value));
        Assert.DoesNotContain("after the gate", reply.ToString(), StringComparison.Ordinal);

        // Cleared from Done afterwards: the first reason stands, and so does who took it away and when.
        using (PostStore.ActAs("phone")) rig.Handler.Store.Dismiss([gone], null);
        var kept = rig.Handler.Store.Get(gone)!;
        Assert.Equal((InboxRule.PosterGoneReason, "phone"), (kept.Resolved!.Reason, kept.DismissedOn));
        Assert.NotNull(kept.DismissedAt);
    }

    [Fact]
    public void Forgetting_a_project_takes_its_notices()
    {
        var rig = NewRig();
        var repo = Repo("gone");
        var key = rig.Projects.Registry.Record(repo, RepoIdentityResolverOf(repo), true)!;
        rig.Handler.Store.Add(new Post("", key, "gone", "update", "info", null, null, "x", null, null, [],
            new PostFrom("p", "p", null), default, default, null, null));
        Assert.True(rig.Projects.Registry.Forget(key));
        Assert.Equal(0, rig.Handler.Store.Count);
    }
}
