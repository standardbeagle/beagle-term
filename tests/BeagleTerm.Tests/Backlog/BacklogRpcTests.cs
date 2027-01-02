using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// <c>backlog.*</c>: clients pass facts and the daemon decides — which project a reference names, whether the agent and
/// priority are ones it knows — and a subscribed window hears every change. In memory: never a real backlog.db.
/// </summary>
public sealed class BacklogRpcTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("backlog-rpc");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly ProjectRegistry _projects;
    private readonly BacklogRpcHandler _handler;

    public BacklogRpcTests()
    {
        Directory.CreateDirectory(_root);
        _projects = new ProjectRegistry(null, _time, home: Path.Combine(_root, "home"));
        _projects.Record("/w/bt", Repo("/w/bt", "github.com/acme/beagle-term"), opened: false);
        _projects.Record("/w/one/app", Repo("/w/one/app", "github.com/acme/app"), opened: false);
        _projects.Record("/w/two/app", Repo("/w/two/app", "github.com/jdoe/app"), opened: false);
        var service = new BacklogService(new BacklogStore(null), _time, maxRunning: 2) { NudgeOnChange = false, HasAgent = _ => true, Files = new BacklogFiles(Path.Combine(_root, "backlog-files"), _time) };
        _handler = new BacklogRpcHandler(service, _projects);
    }

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private static RepoIdentity Repo(string root, string origin) =>
        new(RepoIdentityStates.Repo, root, root, "main", false, origin);

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private static Peer NewPeer(bool window = false)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        return new Peer(client, sink);
    }

    private async Task<JsonElement> CallAsync(Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await _handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        return Frames(peer).First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
    }

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    private PasteRpcHandler TakeFiles()
    {
        var paste = new PasteRpcHandler(Path.Combine(_root, "pasted-images"), _time);
        _handler.Uploads = paste;
        return paste;
    }

    private static string Uploaded(PasteRpcHandler paste, string name, string? question = BacklogFiles.UploadKey)
    {
        var id = paste.Begin(PasteRpcHandler.SafeName(name), 3, question, null)!;
        Helpers.PasteUploads.Finish(paste, id, [1, 2, 3]);
        return id;
    }

    [Fact]
    public async Task Attached_files_become_the_items_own_and_go_with_it()
    {
        var peer = NewPeer(window: true);
        Assert.False((await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("takesFiles").GetBoolean());
        var paste = TakeFiles();
        Assert.True((await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("takesFiles").GetBoolean());

        var upload = Uploaded(paste, "shot.png");
        var added = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", files = new[] { new { uploadId = upload } } })).GetProperty("result").GetProperty("item");
        var id = added.GetProperty("id").GetString()!;
        Assert.Equal("shot.png", added.GetProperty("title").GetString()); // files alone are a task
        Assert.Equal("shot.png", added.GetProperty("files")[0].GetProperty("name").GetString());
        var file = Assert.Single((await CallAsync(peer, "backlog.files", new { id })).GetProperty("result").GetProperty("item").GetProperty("files").EnumerateArray());
        var path = file.GetProperty("path").GetString()!;
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        Assert.StartsWith(Path.Combine(_root, "backlog-files", id), path);

        // An upload is one item's.
        Assert.Equal(AnswerFiles.GoneReason, Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", files = new[] { new { uploadId = upload } } })));
        Assert.Null(Reason(await CallAsync(peer, "backlog.remove", new { id })));
        Assert.False(File.Exists(path));
        Assert.NotNull(Reason(await CallAsync(peer, "backlog.files", new { id })));
    }

    [Fact]
    public async Task Planning_at_once_is_refused_where_nobody_plans_and_kept_for_the_host_that_will()
    {
        var peer = NewPeer(window: true);
        Assert.Equal("no-planner", Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", planNow = true, notifyOnPlan = true })));
        Assert.Empty(_handler.Service.List());
        var item = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", unassignedHost = true, planNow = true, notifyOnPlan = true })).GetProperty("result").GetProperty("item");
        Assert.True(item.GetProperty("planNow").GetBoolean() && item.GetProperty("notifyOnPlan").GetBoolean());
        var plain = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "y" })).GetProperty("result").GetProperty("item");
        Assert.All(["planNow", "notifyOnPlan"], (string f) => Assert.False(plain.TryGetProperty(f, out var v) && v.ValueKind != JsonValueKind.Null));
        var chosen = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", unassignedHost = true, proof = "report=always, video=never" })).GetProperty("result").GetProperty("item");
        Assert.Equal("video=never,report=always", chosen.GetProperty("proof").GetString());
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", unassignedHost = true, proof = "video=sometimes" })));
    }

    [Fact]
    public async Task A_window_that_knows_of_no_files_can_not_move_an_item_that_has_some()
    {
        var (peer, paste) = (NewPeer(window: true), TakeFiles());
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", files = new[] { new { uploadId = Uploaded(paste, "a.txt") } } }))
            .GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal("has-files", Reason(await CallAsync(peer, "backlog.hold", new { id, held = true, move = "m1" })));
        Assert.Null(_handler.Service.Store.Get(id)!.Move);
        Assert.Null(Reason(await CallAsync(peer, "backlog.hold", new { id, held = true, move = "m1", files = true })));
    }

    /// <summary>After a start nobody heard back from, the agent may be there and was told of the files.</summary>
    [Theory]
    [InlineData(BacklogStates.Failed, true)]
    [InlineData(BacklogStates.Finished, false)]
    public async Task Files_an_agent_was_told_of_outlive_their_item(string state, bool mayBeRunning)
    {
        var (peer, paste) = (NewPeer(window: true), TakeFiles());
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", files = new[] { new { uploadId = Uploaded(paste, "a.txt") } } }))
            .GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        var store = _handler.Service.Store;
        store.Put(store.Get(id)! with { State = state, MayBeRunning = mayBeRunning });
        var path = store.Get(id)!.Files![0].Path;
        Assert.Equal(BacklogService.Outcome.Done, _handler.Service.Remove(id));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task A_refused_add_leaves_the_files_to_the_draft()
    {
        var (peer, paste) = (NewPeer(), TakeFiles());
        var mine = new { uploadId = Uploaded(paste, "a.txt") };
        // One for an answer, one for nothing, and none at all.
        foreach (var other in new[] { Uploaded(paste, "x.txt", AnswerFiles.PostKey("p1")), Uploaded(paste, "x.txt", null), new string('0', 32) })
            Assert.Equal(AnswerFiles.GoneReason, Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", files = new[] { mine, new { uploadId = other } } })));
        Assert.NotNull(Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "gpt", files = new[] { mine } })));
        Assert.Empty(_handler.Service.List());
        Assert.Null(Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", files = new[] { mine } })));
        Assert.Single(Assert.Single(_handler.Service.List()).Files!);
    }

    [Fact]
    public async Task An_add_without_an_agent_stays_open_and_takes_no_model()
    {
        var peer = NewPeer(window: true);
        var item = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x" })).GetProperty("result").GetProperty("item");
        Assert.False(item.TryGetProperty("agent", out _));
        Assert.NotNull(Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", model = "opus" })));
        Assert.True((await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("takesUnassigned").GetBoolean());
    }

    [Fact]
    public async Task An_item_without_a_host_may_be_of_a_project_only_another_host_has()
    {
        var peer = NewPeer();
        const string far = "origin:github.com/acme/far";
        Assert.Equal("unknown-project", Reason(await CallAsync(peer, "backlog.add", new { project = far, prompt = "x", projectName = "far" })));
        var item = (await CallAsync(peer, "backlog.add", new { project = far, prompt = "x", projectName = "far", unassignedHost = true })).GetProperty("result").GetProperty("item");
        Assert.Equal((far, "far", true), (item.GetProperty("project").GetString(), item.GetProperty("projectName").GetString(), item.GetProperty("unassignedHost").GetBoolean()));
        Assert.Equal("no-host", item.GetProperty("waitingFor").GetString());
        var id = item.GetProperty("id").GetString();
        var listed = Assert.Single((await CallAsync(peer, "backlog.unassigned", new { })).GetProperty("result").GetProperty("items").EnumerateArray());
        Assert.Equal(id, listed.GetProperty("id").GetString());
        // This host does not have it either.
        Assert.Equal("no-project", Reason(await CallAsync(peer, "backlog.takeHere", new { id })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", cwd = _root, unassignedHost = true })));
    }

    [Fact]
    public async Task An_update_names_another_agent_or_leaves_it_open()
    {
        var peer = NewPeer();
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "claude", effort = "high" }))
            .GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        BacklogItem Item() => _handler.Service.Store.Get(id)!;
        Assert.Null(Reason(await CallAsync(peer, "backlog.update", new { id, priority = "high" })));
        Assert.Equal(("claude", "high"), (Item().Agent, Item().Effort));
        Assert.Equal("bad-agent", Reason(await CallAsync(peer, "backlog.update", new { id, agent = "gpt" })));
        Assert.Null(Reason(await CallAsync(peer, "backlog.update", new { id, agent = "agy" })));
        Assert.Equal(("agy", null), (Item().Agent, Item().Effort));
        Assert.Null(Reason(await CallAsync(peer, "backlog.update", new Dictionary<string, object?> { ["id"] = id, ["agent"] = null })));
        Assert.Null(Item().Agent);
        Assert.Equal("bad-model", Reason(await CallAsync(peer, "backlog.update", new { id, effort = "high" })));
    }

    [Fact]
    public async Task An_add_from_a_window_is_remembered_and_one_from_an_agent_is_not()
    {
        var window = NewPeer(window: true);
        await CallAsync(window, "backlog.list", new { });
        await CallAsync(window, "backlog.add",
            new { project = "beagle-term", prompt = "y", agent = "agy", priority = "high", source = new { kind = "window" } });
        await CallAsync(window, "backlog.choseHost", new { host = "dev@build:22" });
        // Whatever an agent says its item came from, and whichever host it names.
        var agent = NewPeer();
        await CallAsync(agent, "backlog.add",
            new { project = "beagle-term", prompt = "x", agent = "claude", priority = "low", source = new { kind = "window" } });
        Assert.Equal("window-only", Reason(await CallAsync(agent, "backlog.choseHost", new { host = "local" })));

        var choices = (await CallAsync(window, "backlog.list", new { })).GetProperty("result").GetProperty("choices");

        var one = Assert.Single(choices.GetProperty("projects").EnumerateArray());
        Assert.Equal(("agy", "high"), (one.GetProperty("agent").GetString(), one.GetProperty("priority").GetString()));
        Assert.Equal("dev@build:22", choices.GetProperty("host").GetProperty("host").GetString());
        Assert.Equal("bad-request", Reason(await CallAsync(window, "backlog.choseHost", new { host = "a\nb" })));
    }

    [Fact]
    public async Task Add_resolves_a_project_by_name_and_queues_a_session_for_any_agent_by_default()
    {
        var reply = await CallAsync(NewPeer(), "backlog.add", new { project = "beagle-term", prompt = "Fix the login bug\nDetails…" });

        var item = reply.GetProperty("result").GetProperty("item");
        Assert.Equal("origin:github.com/acme/beagle-term", item.GetProperty("project").GetString());
        Assert.Equal("beagle-term", item.GetProperty("projectName").GetString());
        Assert.False(item.TryGetProperty("agent", out _));
        Assert.Equal("normal", item.GetProperty("priority").GetString());
        Assert.Equal("queued", item.GetProperty("state").GetString());
        Assert.Equal("Fix the login bug", item.GetProperty("title").GetString());
        Assert.Equal("client", item.GetProperty("source").GetProperty("kind").GetString());
        Assert.StartsWith("bl_", item.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Add_from_a_folder_files_under_the_project_its_remote_says_now_not_the_one_it_was_recorded_under()
    {
        var folder = ProjectRegistry.NormalizeFolder(Directory.CreateDirectory(Path.Combine(_root, "app")).FullName)!;
        var elsewhere = Path.Combine(_root, "app-2");
        // Two folders of the old project, so nothing in the registry tells that this one has moved on.
        _projects.Record(folder, Repo(folder, "github.com/acme/app-private"), opened: true);
        _projects.Record(elsewhere, Repo(elsewhere, "github.com/acme/app-private"), opened: true);
        _handler.ResolveRepo = _ => Repo(folder, "github.com/acme/app-public");

        var item = (await CallAsync(NewPeer(), "backlog.add", new { project = folder, prompt = "x" })).GetProperty("result").GetProperty("item");

        Assert.Equal("origin:github.com/acme/app-public", item.GetProperty("project").GetString());
        var listed = await CallAsync(NewPeer(), "backlog.list", new { project = folder });
        Assert.Single(listed.GetProperty("result").GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task An_item_removed_as_another_change_to_it_is_announced_is_last_said_gone()
    {
        var window = NewPeer();
        await CallAsync(window, "backlog.list", new { subscribe = true });
        var added = await CallAsync(NewPeer(), "backlog.add", new { project = "beagle-term", prompt = "x" });
        var id = added.GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        window.Sink.SetLength(0);
        var say = _handler.Service.Changed!;
        _handler.Service.Changed = i =>
        {
            _handler.Service.Changed = say;
            Assert.Equal(BacklogService.Outcome.Done, _handler.Service.Remove(id));
            say(i);
        };

        await CallAsync(NewPeer(), "backlog.update", new { id, prompt = "y" });

        var last = Frames(window).Last(f => f.GetProperty("method").GetString() is "backlog.changed" or "backlog.removed");
        Assert.Equal("backlog.removed", last.GetProperty("method").GetString());
    }

    [Fact]
    public async Task Add_refuses_what_it_cannot_place_or_does_not_know()
    {
        var peer = NewPeer();
        Assert.Equal("unknown-project", Reason(await CallAsync(peer, "backlog.add", new { project = "nope", prompt = "x" })));
        var ambiguous = await CallAsync(peer, "backlog.add", new { project = "app", prompt = "x" });
        Assert.Equal("ambiguous-project", Reason(ambiguous));
        Assert.Equal(2, ambiguous.GetProperty("error").GetProperty("data").GetProperty("candidates").GetArrayLength());
        Assert.Equal("bad-agent", Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "bash" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", priority = "asap" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.add",
            new { project = "beagle-term", prompt = new string('x', BacklogRpcHandler.MaxPromptChars + 1) })));
        Assert.Equal("bad-cwd", Reason(await CallAsync(peer, "backlog.add", new { prompt = "x", cwd = Path.Combine(_root, "missing") })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.add",
            new { project = "beagle-term", prompt = "x", source = new { kind = "Not A Kind" } })));
        Assert.Empty(_handler.Service.List());
    }

    [Fact]
    public async Task A_change_that_cannot_be_saved_is_refused_with_the_reason()
    {
        var file = Path.Combine(_root, "backlog.db");
        _ = new BacklogStore(file);
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }
        using var service = new BacklogService(new BacklogStore(file), _time, maxRunning: 2) { NudgeOnChange = false, HasAgent = _ => true };
        var handler = new BacklogRpcHandler(service, _projects);
        var peer = NewPeer();
        foreach (var (method, args) in new (string, object)[]
                 {
                     ("backlog.add", new { project = "beagle-term", prompt = "x" }),
                     ("backlog.pause", new { }),
                     ("backlog.resume", new { project = "beagle-term" }),
                 })
        {
            peer.Sink.SetLength(0);
            await handler.HandleAsync(method, peer.Client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!, CancellationToken.None);
            var reply = Frames(peer).First(f => f.TryGetProperty("id", out _));
            Assert.Equal("not-saved", Reason(reply));
            Assert.Equal("Can't save the backlog: its file was written by a newer version of BeagleTerm. Nothing was changed",
                reply.GetProperty("error").GetProperty("message").GetString());
        }
    }

    /// <summary>
    /// A prompt is optional (a phone's "Start agent" with no task): the item queues with no prompt and the default
    /// title, and its terminal is the agent CLI alone, waiting at its own prompt. Whitespace counts as none.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public async Task Add_without_a_prompt_queues_an_agent_that_opens_at_its_own_prompt(string? prompt)
    {
        var reply = await CallAsync(NewPeer(), "backlog.add", new { project = "beagle-term", prompt, agent = "agy" });

        var item = reply.GetProperty("result").GetProperty("item");
        Assert.Equal("", item.GetProperty("prompt").GetString());
        Assert.Equal("Agent session", item.GetProperty("title").GetString());
        Assert.Equal("agy", item.GetProperty("agent").GetString());
        var (command, args) = BacklogAgents.Argv("agy", "");
        Assert.Equal("agy", command);
        Assert.Empty(args);
        Assert.Empty(BacklogAgents.Argv("claude", "  ").Args);
        Assert.Equal(["fix it"], BacklogAgents.Argv("claude", "fix it").Args);
        Assert.Equal(["-i", "fix it"], BacklogAgents.Argv("agy", "fix it").Args);
    }

    [Fact]
    public async Task Add_takes_a_model_and_an_effort_and_the_list_says_which_there_are()
    {
        var peer = NewPeer();
        var item = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "agy", model = "gemini-helium-high" }))
            .GetProperty("result").GetProperty("item");
        Assert.Equal("gemini-helium-high", item.GetProperty("model").GetString());
        Assert.False(item.TryGetProperty("effort", out _));
        Assert.Contains("only before risky commands", item.GetProperty("permissions").GetProperty("text").GetString());
        item = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "agy", skipPermissions = false }))
            .GetProperty("result").GetProperty("item");
        Assert.False(item.TryGetProperty("permissions", out _));
        Assert.True(item.GetProperty("asksPermissions").GetBoolean());

        // One that was at work before agy stopped asking still asks, and is not said to run without questions.
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "agy" }))
            .GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        _handler.Service.Store.Put(_handler.Service.Store.Get(id)! with { State = BacklogStates.Running, ProcessId = "p-old" });
        var old = (await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        Assert.False(old.TryGetProperty("permissions", out _));

        string? ReasonOf(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();
        Assert.Equal("bad-model", ReasonOf(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", agent = "agy", model = "gemini-4-argon-high" })));
        Assert.Equal("bad-model", ReasonOf(await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x", effort = "huge" })));

        var agents = (await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("agents").EnumerateArray()
            .ToDictionary(a => a.GetProperty("agent").GetString()!, a => a.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ToList());
        Assert.Contains("gemini-4-neon-high", agents["agy"]);
        Assert.DoesNotContain(agents["agy"], m => m!.Contains("argon"));
        Assert.Contains("opus", agents["claude"]);
    }

    [Fact]
    public async Task Add_with_only_a_folder_resolves_its_project_from_the_path()
    {
        var folder = Path.Combine(_root, "scratch");
        Directory.CreateDirectory(folder);
        _handler.ResolveRepo = _ => new RepoIdentity(RepoIdentityStates.None, null, null, null, false, null);

        var reply = await CallAsync(NewPeer(), "backlog.add", new { prompt = "tidy up", cwd = folder, agent = "agy" });

        var item = reply.GetProperty("result").GetProperty("item");
        Assert.Equal("folder:" + RepoPaths.Canonicalize(folder), item.GetProperty("project").GetString());
        Assert.Equal(folder, item.GetProperty("cwd").GetString());
        Assert.Equal("agy", item.GetProperty("agent").GetString());
    }

    [Fact]
    public async Task An_item_is_kept_open_for_a_bounded_time_and_says_what_keeps_it_open()
    {
        var peer = NewPeer();
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "a" })).GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal("not-running", Reason(await CallAsync(peer, "backlog.stayOpen", new { id, minutes = 30 })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.stayOpen", new { id })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.stayOpen", new { id, minutes = 24 * 60 + 1 })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.stayOpen", new { id, minutes = -1 })));
        Assert.Equal("not-found", Reason(await CallAsync(peer, "backlog.stayOpen", new { id = "bl_none", minutes = 5 })));

        var now = _time.GetUtcNow().UtcDateTime;
        _handler.Service.Store.Put(_handler.Service.Store.Get(id)! with
        {
            State = BacklogStates.Running, ProcessId = "p-a", LastMessage = "Done.",
            Close = BacklogClose.Next(null, BacklogCloseEvent.Looked, now, new BacklogKept(BacklogKeepsOpen.Request, "pull request #7 is a draft")),
        });
        var item = (await CallAsync(peer, "backlog.stayOpen", new { id, minutes = 30 })).GetProperty("result").GetProperty("item");
        Assert.Equal(now.AddMinutes(30), item.GetProperty("stayOpenUntil").GetDateTime().ToUniversalTime());
        Assert.Equal("Done.", item.GetProperty("lastMessage").GetString());
        Assert.Equal(("keptOpen", "request", "finished, stays open: pull request #7 is a draft"), (item.GetProperty("close").GetProperty("step").GetString(),
            item.GetProperty("close").GetProperty("reason").GetString(), item.GetProperty("close").GetProperty("text").GetString()));
        item = (await CallAsync(peer, "backlog.stayOpen", new { id, minutes = 0 })).GetProperty("result").GetProperty("item");
        Assert.False(item.TryGetProperty("stayOpenUntil", out _));
    }

    [Fact]
    public async Task An_ended_item_says_when_it_can_be_reopened_and_why_it_was_not()
    {
        var peer = NewPeer();
        var id = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "a" })).GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal("not-reopened", Reason(await CallAsync(peer, "backlog.reopen", new { id })));
        Assert.Equal("not-found", Reason(await CallAsync(peer, "backlog.reopen", new { id = "bl_none" })));
        var service = _handler.Service;
        service.Start = (item, _, _, _) => Task.FromResult(BacklogStartResult.Started(item.ProcessId!));
        var ended = service.Store.Get(id)! with { State = BacklogStates.Finished, Agent = "claude", RanIn = _root, Conversation = "claude:0b1f7a52-3c4d-4e5f-8a9b-0c1d2e3f4a5b" };
        service.Store.Put(ended);
        Assert.True(JsonSerializer.SerializeToElement(_handler.Wire(ended)).GetProperty("canReopen").GetBoolean());

        var item = (await CallAsync(peer, "backlog.reopen", new { id })).GetProperty("result").GetProperty("item");

        Assert.Equal("running", item.GetProperty("state").GetString());
        Assert.False(item.TryGetProperty("canReopen", out _));
    }

    [Fact]
    public async Task List_says_which_idle_agent_holds_a_slot_and_which_gave_it_up()
    {
        var peer = NewPeer();
        await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "a" });
        await CallAsync(peer, "backlog.add", new { project = "origin:github.com/jdoe/app", prompt = "b" });
        var service = _handler.Service;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        service.ProjectRoot = key => key.EndsWith("/app", StringComparison.Ordinal) ? other : _root;
        service.IsLive = _ => true;
        service.Start = (item, _, _, _) => Task.FromResult(BacklogStartResult.Started("p-" + item.Prompt));
        var since = _time.GetUtcNow().UtcDateTime;
        service.FactsOf = pid => pid == "p-a"
            ? new BacklogAgentFacts("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false, IdleSince: since)
            : new BacklogAgentFacts("ready", IdleSince: since);
        await service.TickAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _time.Advance(BacklogService.IdleGrace);
        await service.TickAsync(CancellationToken.None);

        var result = (await CallAsync(peer, "backlog.list", new { })).GetProperty("result");
        JsonElement Slot(string pid) => result.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("processId").GetString() == pid).GetProperty("slot");
        Assert.False(Slot("p-a").GetProperty("held").GetBoolean());
        Assert.Equal(BacklogSlot.FinishedText, Slot("p-a").GetProperty("text").GetString());
        Assert.True(Slot("p-b").GetProperty("held").GetBoolean());
        Assert.Contains("screen", Slot("p-b").GetProperty("text").GetString());
        Assert.Equal(since, Slot("p-b").GetProperty("idleSince").GetDateTime().ToUniversalTime());
        Assert.Equal((1, 1), (result.GetProperty("running").GetInt32(), result.GetProperty("finishedWaiting").GetInt32()));
    }

    [Fact]
    public async Task A_subscribed_window_hears_adds_removals_and_pauses()
    {
        var window = NewPeer(window: true);
        var listed = await CallAsync(window, "backlog.list", new { subscribe = true, window = true });
        Assert.Empty(listed.GetProperty("result").GetProperty("items").EnumerateArray());
        Assert.False(listed.GetProperty("result").GetProperty("paused").GetProperty("global").GetBoolean());

        var cli = NewPeer();
        window.Sink.SetLength(0);
        var added = await CallAsync(cli, "backlog.add", new { project = "beagle-term", prompt = "a" });
        var id = added.GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        Assert.Contains(Frames(window), f => f.GetProperty("method").GetString() == "backlog.changed"
            && f.GetProperty("params").GetProperty("item").GetProperty("id").GetString() == id);

        window.Sink.SetLength(0);
        var paused = await CallAsync(cli, "backlog.pause", new { project = "beagle-term" });
        Assert.Equal("origin:github.com/acme/beagle-term",
            Assert.Single(paused.GetProperty("result").GetProperty("paused").GetProperty("projects").EnumerateArray()).GetString());
        Assert.Contains(Frames(window), f => f.GetProperty("method").GetString() == "backlog.state");

        var list = await CallAsync(cli, "backlog.list", new { project = "beagle-term" });
        var row = Assert.Single(list.GetProperty("result").GetProperty("items").EnumerateArray());
        Assert.Equal("project-paused", row.GetProperty("waitingFor").GetString());

        window.Sink.SetLength(0);
        Assert.True((await CallAsync(cli, "backlog.remove", new { id })).GetProperty("result").GetProperty("removed").GetBoolean());
        Assert.Contains(Frames(window), f => f.GetProperty("method").GetString() == "backlog.removed");
        Assert.Equal("not-found", Reason(await CallAsync(cli, "backlog.remove", new { id })));

        _handler.CleanupClient(window.Client.Id);
        Assert.Equal(0, _handler.SubscriberCountForTest);
    }

    private sealed class FullMachine : IBacklogCapacity
    {
        public string Name => "fake";
        public BacklogRoom Check(BacklogItem item) => new(BacklogRoom.Full, "2 of 2 slots busy");
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct) => Task.FromResult<IBacklogGrant?>(null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_plan_says_there_is_no_room_only_when_the_machine_said_so(bool full)
    {
        var peer = NewPeer();
        var service = _handler.Service;
        service.Start = (item, _, _, _) => Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        for (var i = 0; i < 3; i++) await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "a" + i });
        if (full) service.Capacity = new FullMachine();
        // Without a provider both places fill and the third item waits for the running cap, which the plan counts itself.
        for (var i = 0; i < 3; i++) await service.TickAsync(CancellationToken.None);
        var assumed = (await CallAsync(peer, "backlog.plan", new { })).GetProperty("result").GetProperty("assumptions").ToString();
        Assert.Equal(full, assumed.Contains("There is no room now (2 of 2 slots busy)", StringComparison.Ordinal));
        Assert.DoesNotContain("room when an item", assumed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reorder_and_update_check_their_arguments_and_resume_clears_a_global_pause()
    {
        var peer = NewPeer();
        var a = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "a" })).GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        var b = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "b" })).GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;

        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = b })));
        await CallAsync(peer, "backlog.reorder", new { id = b, position = "top" });
        Assert.Equal([b, a], BacklogOrder.WithinProject(_handler.Service.List()).Select(i => i.Id));

        // Trying a move says what it makes later, and leaves the order alone.
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.plan", new { move = new { id = a } })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.plan", new { move = new { id = a, beforeId = b, priority = "low" } })));
        Assert.Equal("not-found", Reason(await CallAsync(peer, "backlog.plan", new { move = new { id = "bl_gone", position = "top" } })));
        var c = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "c" })).GetProperty("result").GetProperty("item").GetProperty("id").GetString()!;
        var plan = (await CallAsync(peer, "backlog.plan", new { move = new { id = c, position = "top" } })).GetProperty("result");
        // Two places are free: b still starts at once from the second place, so the move does nothing to it.
        Assert.Equal([(c, "earlier"), (b, null), (a, "later")], plan.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("id").GetString()!, i.TryGetProperty("effect", out var e) ? e.GetString() : null)));
        Assert.Equal([b, a, c], BacklogOrder.WithinProject(_handler.Service.List()).Select(i => i.Id));
        await CallAsync(peer, "backlog.remove", new { id = c });
        // The queue is no longer the one that plan showed.
        Assert.Equal("changed", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, position = "top", order = plan.GetProperty("order").GetString() })));

        // A move answers with the one that puts it back.
        var undo = (await CallAsync(peer, "backlog.reorder", new { id = a, position = "top", priority = "high" })).GetProperty("result").GetProperty("undo");
        await CallAsync(peer, "backlog.reorder", undo);
        Assert.Equal([(b, "normal"), (a, "normal")], BacklogOrder.WithinProject(_handler.Service.List()).Select(i => (i.Id, i.Priority)));
        Assert.Equal("changed", Reason(await CallAsync(peer, "backlog.reorder", undo)));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, rank = 5 })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, rank = 5, priority = "high" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, rank = 5, priority = "high", from = new { priority = "high" } })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, rank = "5", priority = "high" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.reorder", new { id = a, rank = 5, priority = "high", beforeId = b })));

        var updated = await CallAsync(peer, "backlog.update", new { id = a, priority = "urgent" });
        Assert.Equal("urgent", updated.GetProperty("result").GetProperty("item").GetProperty("priority").GetString());
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.update", new { id = a, priority = "soon" })));
        Assert.Equal("not-ended", Reason(await CallAsync(peer, "backlog.retry", new { id = a })));

        await CallAsync(peer, "backlog.pause", new { });
        Assert.True(_handler.Service.Pause.Global);
        var resumed = await CallAsync(peer, "backlog.resume", new { });
        Assert.False(resumed.GetProperty("result").GetProperty("paused").GetProperty("global").GetBoolean());
        Assert.Equal("unknown-project", Reason(await CallAsync(peer, "backlog.pause", new { project = "nope" })));
    }

    [Fact]
    public async Task The_limit_is_kept_in_the_hosts_file_and_a_mistake_there_is_not_written_over()
    {
        var file = BacklogSettings.In(_root, _ => null, _ => { });
        using var service = new BacklogService(new BacklogStore(null), _time, maxRunning: 2) { NudgeOnChange = false, SettingsFile = file, HasAgent = _ => true };
        file.Changed = () => service.Configure(file.Now);
        var handler = new BacklogRpcHandler(service, _projects);
        var peer = NewPeer();
        async Task<JsonElement> LimitAsync(object args)
        {
            peer.Sink.SetLength(0);
            await handler.HandleAsync("backlog.limit", peer.Client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "backlog.limit", args))!, CancellationToken.None);
            return Frames(peer).First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
        }

        Assert.Equal(3, (await LimitAsync(new { most = 3 })).GetProperty("result").GetProperty("maxRunning").GetInt32());
        Assert.Equal((3, 3), (service.MaxRunning, BacklogSettings.In(_root, _ => null, _ => { }).Now.MaxRunning));
        foreach (var bad in new object[] { new { most = 0 }, new { most = 65 }, new { most = "3" }, new { } })
            Assert.Equal("bad-request", Reason(await LimitAsync(bad)));

        File.WriteAllText(Path.Combine(_root, BacklogSettings.FileName), "max-running 3");
        var refused = await LimitAsync(new { most = 4 });
        Assert.Equal("not-saved", Reason(refused));
        Assert.Contains(BacklogSettings.FileName, refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(3, service.MaxRunning);
    }

    [Fact]
    public async Task A_running_item_says_what_its_terminal_asks_and_a_queued_one_says_nothing()
    {
        var service = _handler.Service;
        service.ProjectRoot = _ => _root;
        service.IsLive = _ => true;
        service.ActivityOf = _ => "needs-input";
        service.WhyOf = pid => pid == "p-1"
            ? new ActivityWhy.Why(ActivityWhy.NeedsYou, "Waiting on you", "Trust this folder?", null, null, null) : null;
        service.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Started("p-1"));
        var peer = NewPeer();
        var queued = (await CallAsync(peer, "backlog.add", new { project = "beagle-term", prompt = "x" })).GetProperty("result").GetProperty("item");
        Assert.True(!queued.TryGetProperty("why", out var none) || none.ValueKind == JsonValueKind.Null);

        await service.TickAsync(CancellationToken.None);

        var item = (await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("items")[0];
        Assert.Equal("running", item.GetProperty("state").GetString());
        Assert.Equal("Trust this folder?", item.GetProperty("why").GetProperty("detail").GetString());
        Assert.Equal("needs-you", item.GetProperty("why").GetProperty("level").GetString());
    }
}
