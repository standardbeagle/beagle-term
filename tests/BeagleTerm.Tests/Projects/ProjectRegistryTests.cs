using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// The daemon's project registry (SPEC §6.4) and <c>project.*</c>: what is recorded (git from any
/// read, a folder only where something was opened, never home), how it is keyed, its bounds, its
/// persistence, and the identify read that keeps a terminal from staying "Unknown repository".
/// Everything lives in a temp directory: never the developer's real projects.db.
/// </summary>
public sealed class ProjectRegistryTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("projects");
    private string _root => _rootTemp.Path;
    private readonly string _home;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public ProjectRegistryTests()
    {
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private string Db => Path.Combine(_root, "data", "projects.db");

    private ProjectRegistry NewRegistry(string? path = null, int max = ProjectRegistry.MaxProjects) =>
        new(path, _time, max, _home);

    private static RepoIdentity Repo(string root, string? origin = null, string branch = "main", string? mainRoot = null) =>
        new(RepoIdentityStates.Repo, root, mainRoot ?? root, branch, mainRoot is not null && mainRoot != root, origin);

    private string MakeRepo(string name, string? origin = null)
    {
        var repo = Path.Combine(_root, "work", name);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        var config = "[core]\n\tbare = false\n";
        if (origin is not null) config += $"[remote \"origin\"]\n\turl = {origin}\n";
        File.WriteAllText(Path.Combine(git, "config"), config);
        return repo;
    }

    [Fact]
    public void A_repository_with_an_origin_is_keyed_by_it_and_named_by_its_last_segment()
    {
        var reg = NewRegistry();
        var key = reg.Record("/w/bt/src", Repo("/w/bt", "github.com/Acme/Beagle-Term"), opened: false);

        Assert.Equal("origin:github.com/acme/beagle-term", key);
        var e = reg.Get(key!)!;
        Assert.Equal(ProjectRegistry.KindGit, e.Kind);
        Assert.Equal("Beagle-Term", e.Name);
        Assert.Equal("/w/bt", Assert.Single(e.Checkouts).Root);
    }

    [Fact]
    public void A_threads_copy_is_never_the_folder_new_work_starts_in()
    {
        var main = MakeRepo("app");
        var copy = Directory.CreateDirectory(Path.Combine(_root, "work", "app-thread-1")).FullName;
        var own = Directory.CreateDirectory(Path.Combine(_root, "work", "app-feature")).FullName;
        var reg = NewRegistry();
        var key = reg.Record(main, Repo(main), opened: false)!;
        _time.Advance(TimeSpan.FromMinutes(1));
        reg.Record(copy, Repo(copy, branch: "thread/1", mainRoot: main), opened: false);
        Assert.Equal(main, ProjectRegistry.RootOf(reg.Get(key)));

        // A worktree the user made is still a folder of theirs, and the latest.
        _time.Advance(TimeSpan.FromMinutes(1));
        reg.Record(own, Repo(own, branch: "feature", mainRoot: main), opened: false);
        Assert.Equal(own, ProjectRegistry.RootOf(reg.Get(key)));
    }

    [Fact]
    public void The_backlog_works_from_the_main_checkout_whichever_worktree_was_used_last()
    {
        var main = MakeRepo("app", "github.com/acme/app");
        var somebodys = Directory.CreateDirectory(Path.Combine(_root, "elsewhere", "topic")).FullName;
        var reg = NewRegistry();
        // Known from the worktree alone, too: nobody need have been in the main checkout.
        var key = reg.Record(somebodys, Repo(somebodys, "github.com/acme/app", "topic", main), opened: false)!;
        Assert.Equal(somebodys, ProjectRegistry.RootOf(reg.Get(key)));
        Assert.Equal(main, ProjectRegistry.MainCheckoutOf(reg.Get(key)));

        // A clone of its own is a main checkout, and the latest one counts.
        _time.Advance(TimeSpan.FromMinutes(1));
        var clone = MakeRepo("clone", "github.com/acme/app");
        reg.Record(clone, Repo(clone, "github.com/acme/app"), opened: false);
        Assert.Equal(clone, ProjectRegistry.MainCheckoutOf(reg.Get(key)));
        Assert.Null(ProjectRegistry.MainCheckoutOf(null));
    }

    [Fact]
    public void The_backlog_stays_in_the_worktree_where_there_is_no_main_checkout()
    {
        var bare = Directory.CreateDirectory(Path.Combine(_root, "work", "app.git")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(_root, "work", "app-main")).FullName;
        var reg = NewRegistry();
        var key = reg.Record(worktree, Repo(worktree, mainRoot: bare), opened: false)!;

        Assert.Equal(worktree, ProjectRegistry.MainCheckoutOf(reg.Get(key)));
    }

    [Fact]
    public void A_repository_without_an_origin_is_keyed_by_its_main_root_and_worktrees_are_its_checkouts()
    {
        var reg = NewRegistry();
        var k1 = reg.Record("/w/track", Repo("/w/track"), opened: false);
        var k2 = reg.Record("/w/track-wt", Repo("/w/track-wt", branch: "feat", mainRoot: "/w/track"), opened: false);

        Assert.Equal("repo:/w/track", k1);
        Assert.Equal(k1, k2);
        var e = reg.Get(k1!)!;
        Assert.Equal("track", e.Name);
        Assert.Equal(["/w/track", "/w/track-wt"], e.Checkouts.Select(c => c.Root).Order());
        Assert.True(e.Checkouts.Single(c => c.Root == "/w/track-wt").IsLinkedWorktree);
    }

    [Fact]
    public void A_folder_is_a_project_only_where_something_was_opened_and_never_home_or_a_root()
    {
        var reg = NewRegistry();
        var folder = Path.Combine(_root, "notes");

        Assert.Null(reg.Record(folder, RepoIdentity.NoRepo, opened: false));
        Assert.Null(reg.Record(_home, RepoIdentity.NoRepo, opened: true));
        Assert.Null(reg.Record("/", RepoIdentity.NoRepo, opened: true));
        Assert.Null(reg.Record(folder, RepoIdentity.Failed, opened: true));

        var key = reg.Record(folder + "/", RepoIdentity.NoRepo, opened: true);
        Assert.Equal("folder:" + RepoPaths.Canonicalize(folder), key);
        var e = reg.Get(key!)!;
        Assert.Equal(ProjectRegistry.KindFolder, e.Kind);
        Assert.Equal("notes", e.Name);
        Assert.Equal(RepoPaths.Canonicalize(folder), e.Folder);
    }

    [Fact]
    public void Last_active_is_written_at_most_once_a_minute_but_a_branch_change_at_once()
    {
        var reg = NewRegistry();
        var changes = 0;
        reg.Changed = _ => changes++;
        reg.Record("/w/a", Repo("/w/a"), opened: false);
        Assert.Equal(1, changes);

        _time.Advance(TimeSpan.FromSeconds(10));
        reg.Record("/w/a", Repo("/w/a"), opened: false);
        Assert.Equal(1, changes);

        reg.Record("/w/a", Repo("/w/a", branch: "other"), opened: false);
        Assert.Equal(2, changes);

        _time.Advance(ProjectRegistry.TouchInterval);
        reg.Record("/w/a", Repo("/w/a", branch: "other"), opened: false);
        Assert.Equal(3, changes);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, reg.Get("repo:/w/a")!.LastActive);
    }

    [Fact]
    public void Over_the_cap_the_least_recently_active_unpinned_unheld_entry_goes_and_is_announced()
    {
        var reg = NewRegistry(max: 3);
        var removed = new List<(string, string)>();
        reg.Removed = (k, r) => removed.Add((k, r));
        reg.Keep = k => k == "repo:/w/b";
        reg.Record("/w/a", Repo("/w/a"), false); _time.Advance(TimeSpan.FromMinutes(2));
        reg.Record("/w/b", Repo("/w/b"), false); _time.Advance(TimeSpan.FromMinutes(2));
        reg.Record("/w/c", Repo("/w/c"), false); _time.Advance(TimeSpan.FromMinutes(2));
        reg.SetPinned("repo:/w/a", true);

        reg.Record("/w/d", Repo("/w/d"), false);

        Assert.Equal([("repo:/w/c", "over-cap")], removed);
        Assert.Equal(["repo:/w/a", "repo:/w/b", "repo:/w/d"], reg.List().Select(e => e.Key).Order());
    }

    [Fact]
    public void Entries_pins_and_forgets_survive_a_reopen()
    {
        var reg = NewRegistry(Db);
        Assert.True(reg.IsPersistent);
        reg.Record("/w/a", Repo("/w/a", "github.com/acme/a"), false);
        reg.Record("/w/b", Repo("/w/b"), false);
        reg.SetPinned("origin:github.com/acme/a", true);
        Assert.True(reg.Forget("repo:/w/b"));

        var again = NewRegistry(Db);
        var e = Assert.Single(again.List());
        Assert.Equal("origin:github.com/acme/a", e.Key);
        Assert.True(e.Pinned);
        Assert.Equal("/w/a", Assert.Single(e.Checkouts).Root);
    }

    [Fact]
    public void A_newer_schema_is_left_alone_and_the_registry_runs_in_memory()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }
        var reg = NewRegistry(Db);
        Assert.False(reg.IsPersistent);
        Assert.NotNull(reg.Record("/w/a", Repo("/w/a"), false));
    }

    [Fact]
    public void Find_takes_a_key_a_name_or_a_path_inside_a_checkout_and_reports_an_ambiguous_name()
    {
        var reg = NewRegistry();
        reg.Record("/w/one/app", Repo("/w/one/app", "github.com/acme/app"), false);
        reg.Record("/w/two/app", Repo("/w/two/app", "github.com/jdoe/app"), false);
        reg.Record("/w/track", Repo("/w/track"), false);

        Assert.Equal("repo:/w/track", reg.Find("repo:/w/track").Entry?.Key);
        Assert.Equal("repo:/w/track", reg.Find("TRACK").Entry?.Key);
        Assert.Equal("repo:/w/track", reg.Find("/w/track/src/x").Entry?.Key);
        var (none, ambiguous) = reg.Find("app");
        Assert.Null(none);
        Assert.Equal(2, ambiguous.Count);
        Assert.Equal("origin:github.com/jdoe/app", reg.Find("/w/two/app/lib").Entry?.Key);
    }

    // ---- project.* -------------------------------------------------------------------------------

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private static Peer NewPeer(bool window)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        return new Peer(client, sink);
    }

    private static async Task<JsonElement> CallAsync(ProjectRpcHandler h, Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await h.HandleAsync(method, peer.Client, request, CancellationToken.None);
        // The reply, not a broadcast a subscribed window heard first.
        return Frames(peer).First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
    }

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();

    /// <summary>
    /// The Unknown-repository bug: a restored tile (no <c>startRepo</c>), a tile spawned before
    /// identities existed, and an agent's launch cwd were each bound only to a path, and the window
    /// had nothing to resolve it against unless some shell on that host had stood there. Now it asks
    /// the host, and gets the repository for all three, from a subdirectory too.
    /// </summary>
    [Fact]
    public async Task Identify_answers_the_repository_of_any_path_a_terminal_was_launched_in_and_records_it()
    {
        var bt = MakeRepo("beagle-term", "git@github.com:standardbeagle/beagle-term.git");
        var track = MakeRepo("track");
        var agentCwd = Path.Combine(MakeRepo("widgetco", "https://example.com/client/widgetco.git"), "src");
        Directory.CreateDirectory(agentCwd);
        var plain = Path.Combine(_root, "scratch");
        Directory.CreateDirectory(plain);
        var h = new ProjectRpcHandler(NewRegistry());

        var reply = await CallAsync(h, NewPeer(window: true), "project.identify", new { paths = new[] { bt, track, agentCwd, plain } });

        var ids = reply.GetProperty("result").GetProperty("identities").EnumerateArray().ToArray();
        Assert.Equal(4, ids.Length);
        Assert.All(ids.Take(3), i => Assert.Equal("repo", i.GetProperty("repo").GetProperty("state").GetString()));
        Assert.Equal("origin:github.com/standardbeagle/beagle-term", ids[0].GetProperty("projectKey").GetString());
        Assert.Equal("repo:" + RepoPaths.Canonicalize(RepoPaths.RealPath(track)), ids[1].GetProperty("projectKey").GetString());
        Assert.Equal("origin:example.com/client/widgetco", ids[2].GetProperty("projectKey").GetString());
        Assert.Equal("none", ids[3].GetProperty("repo").GetProperty("state").GetString());
        Assert.Equal("folder:" + RepoPaths.Canonicalize(plain), ids[3].GetProperty("projectKey").GetString());
        Assert.Equal(4, h.Registry.Count);
    }

    [Fact]
    public async Task Identify_refuses_bad_input_without_reading_anything()
    {
        var h = new ProjectRpcHandler(NewRegistry());
        var peer = NewPeer(window: false);
        foreach (var args in new object[] { new { }, new { paths = Array.Empty<string>() }, new { paths = new[] { "a\0b" } },
                     new { paths = Enumerable.Repeat("/x", ProjectRpcHandler.MaxPaths + 1).ToArray() } })
        {
            var reply = await CallAsync(h, peer, "project.identify", args);
            Assert.Equal("bad-request", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        }
        Assert.Equal(0, h.Registry.Count);
    }

    [Fact]
    public async Task A_subscribed_window_hears_changes_and_only_a_window_pins_or_forgets()
    {
        var repo = MakeRepo("compiler", "https://github.com/acme/compiler");
        var h = new ProjectRpcHandler(NewRegistry());
        var window = NewPeer(window: true);
        var cli = NewPeer(window: false);

        var listed = await CallAsync(h, window, "project.list", new { subscribe = true, window = true });
        Assert.Empty(listed.GetProperty("result").GetProperty("projects").EnumerateArray());

        window.Sink.SetLength(0);
        h.Observe(repo, RepoIdentityResolver.Resolve(repo), opened: false);
        var changed = Assert.Single(Frames(window));
        Assert.Equal("project.changed", changed.GetProperty("method").GetString());
        var key = changed.GetProperty("params").GetProperty("project").GetProperty("key").GetString()!;

        Assert.Equal("window-only", (await CallAsync(h, cli, "project.pin", new { key, pinned = true }))
            .GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal("window-only", (await CallAsync(h, cli, "project.forget", new { key }))
            .GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        Directory.CreateDirectory(Path.Combine(repo, "src"));
        var pinned = await CallAsync(h, window, "project.pin", new { path = Path.Combine(repo, "src"), pinned = true });
        Assert.True(pinned.GetProperty("result").GetProperty("project").GetProperty("pinned").GetBoolean());
        Assert.True(h.Registry.Get(key)!.Pinned);

        var forgot = await CallAsync(h, window, "project.forget", new { key });
        Assert.True(forgot.GetProperty("result").GetProperty("forgotten").GetBoolean());
        Assert.Equal(0, h.Registry.Count);
        Assert.Equal("not-found", (await CallAsync(h, window, "project.forget", new { key }))
            .GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public void The_daemon_records_every_identity_its_cache_reads_and_every_spawn_cwd_as_opened()
    {
        var repo = MakeRepo("dev-setup");
        var folder = Path.Combine(_root, "plain");
        Directory.CreateDirectory(folder);
        var h = new ProjectRpcHandler(NewRegistry());
        var cache = new RepoIdentityCache(_time);
        cache.Observed = (cwd, id) => h.Observe(cwd, id, opened: false);

        cache.Get(repo);
        cache.Get(folder);
        Assert.Single(h.Registry.List());

        h.Observe(folder, cache.Get(folder), opened: true);
        Assert.Equal(2, h.Registry.Count);
    }

    [Fact]
    public void TheProjectKey_IsCarriedOnTheIdentity_SoEveryReaderKeysAlike()
    {
        // The window's Projects lens takes projectKey off the identity the daemon sends; project.summary and the
        // registry take it from the same property. One rule, serialized with the identity.
        var origin = new RepoIdentity(RepoIdentityStates.Repo, "/w/app", "/w/app", "main", OriginUrl: "github.com/Acme/App");
        var worktree = new RepoIdentity(RepoIdentityStates.Repo, "/w/wt", "/w/main", "x", IsLinkedWorktree: true);
        Assert.Equal("origin:github.com/acme/app", origin.ProjectKey);
        Assert.Equal("repo:/w/main", worktree.ProjectKey);
        Assert.Null(RepoIdentity.NoRepo.ProjectKey);
        Assert.Equal(origin.ProjectKey, ProjectRegistry.KeyOf(origin, "/w/app"));
        Assert.Equal(worktree.ProjectKey, ProjectRegistry.KeyOf(worktree, "/w/wt"));
        Assert.Contains("\"projectKey\":\"origin:github.com/acme/app\"", JsonSerializer.Serialize(origin), StringComparison.Ordinal);
        // An identity read back (the GUI relays the daemon's) keeps it.
        Assert.Equal(origin, JsonSerializer.Deserialize<RepoIdentity>(JsonSerializer.Serialize(origin)));
    }
}
