using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// One model for everything posted to the user (<see cref="PostStore"/>): a notice and a question are the same
/// record, answered through one path (<see cref="AnswerDelivery"/>) — a question's answer reaches the poster as the
/// surface event <c>surface_ask</c> reads, a reply to a question without options goes to its mailbox — and the
/// stores it replaced are imported once, copy-never-move, with a failed import leaving them live.
/// Every store lives in a temp directory, never the developer's real files.
/// </summary>
public sealed partial class PostTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("posts");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private const string Agent = "p-agent";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    public PostTests()
    {
    }

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private string Repo(string name)
    {
        var repo = Path.Combine(_root, "work", name);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), "[core]\n");
        return repo;
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink, string? Token);

    private sealed record Rig(PostRpcHandler Handler, Peer Window, Peer Agent, Peer Stranger, List<(string Pid, string Text)> Mail)
    {
        public SurfaceStore Surfaces => Handler.Delivery.Surfaces;
    }

    private static Peer NewPeer(bool window = false, string? token = null)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        return new Peer(client, sink, token);
    }

    private Rig NewRig(string? launchCwd = null, Func<bool>? alive = null)
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home")));
        var mail = new List<(string, string)>();
        var h = new PostRpcHandler(new PostStore(null, _time), projects)
        {
            DescribeProcess = pid => pid == Agent && (alive?.Invoke() ?? true) ? ("claude · app", "claude", launchCwd) : null,
        };
        h.MailReply = (pid, _, text, _, _) => { lock (mail) mail.Add((pid, text)); return Task.FromResult(true); };
        return new Rig(h, NewPeer(window: true), NewPeer(token: ProcessTokens.Issue(Agent)), NewPeer(), mail);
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

    private static string Reason(JsonElement reply) =>
        reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private static object Question(string cwd) => new
    {
        cwd,
        title = "Which database?",
        question = new
        {
            options = new object[]
            {
                new { id = "pg", label = "Postgres", detail = "what prod runs" },
                new { id = "sqlite", label = "SQLite" },
            },
            recommended = "pg",
            freeText = true,
        },
    };

    private const string Other = "p-other";

    private static TerminalReference.Answer Locate(string who) => who switch
    {
        "%7" or Other or "psbash-neon" => new(new PostTerminal(Other, "psbash-neon", "%7")),
        "far" => new(new PostTerminal("p-far", "far", Host: "WINBOX")),
        _ => TerminalReference.Answer.Unknown(who),
    };

    [Theory]
    [InlineData("%7", Other, "psbash-neon")]
    [InlineData("psbash-neon", Other, "psbash-neon")]
    [InlineData("far", "p-far", "far")]
    public async Task A_post_names_the_terminal_it_is_about(string named, string process, string name)
    {
        var rig = NewRig();
        rig.Handler.LocateTerminal = Locate;
        var post = Result(await CallAsync(rig, rig.Agent, "post.post", new
        {
            project = Repo("app"), kind = "action", title = "Press y there", terminal = named,
            actions = new[] { new { id = "go", label = "Go", effect = "open-terminal:" + named } },
        })).GetProperty("post");
        Assert.Equal(process, post.GetProperty("terminal").GetProperty("processId").GetString());
        Assert.Equal(name, post.GetProperty("terminal").GetProperty("name").GetString());
        Assert.Equal(Agent, post.GetProperty("from").GetProperty("processId").GetString());
        // The window is given the process, not the words the poster used for it.
        Assert.Equal("open-terminal:" + process, post.GetProperty("actions")[0].GetProperty("effect").GetString());
    }

    [Fact]
    public async Task A_post_that_names_no_terminal_is_about_its_posters()
    {
        var rig = NewRig();
        var post = Result(await CallAsync(rig, rig.Agent, "post.post", new { project = Repo("app"), title = "Done" })).GetProperty("post");
        Assert.False(post.TryGetProperty("terminal", out var none) && none.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task A_post_that_names_a_folder_is_filed_under_the_project_its_remote_says_now()
    {
        var rig = NewRig();
        var folder = Repo("app");
        void Remote(string origin) => File.WriteAllText(Path.Combine(folder, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/acme/{origin}.git\n");
        async Task<string?> Post() => Result(await CallAsync(rig, rig.Agent, "post.post", new { project = folder, title = "Done" }))
            .GetProperty("post").GetProperty("projectKey").GetString();
        Remote("app-private");
        Assert.Equal("origin:github.com/acme/app-private", await Post());
        Remote("app");
        Assert.Equal("origin:github.com/acme/app", await Post());
    }

    [Fact]
    public void Posts_go_along_when_their_project_gets_another_key_and_the_move_removes_none()
    {
        var path = Path.Combine(_root, "posts.db");
        var store = new PostStore(path, _time, maxPerProject: 3);
        Post Add(string project, string title, string? key = null, bool read = false)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            var post = store.Add(new Post("", project, project, "info", "info", null, key, title, "b", null, [], new PostFrom(null, "n", null), default, default, null, null), out _);
            if (read) store.MarkRead([post.Id], null);
            return post;
        }
        var oldest = Add("old", "oldest", read: true);
        var waits = Add("old", "waits", key: "k");
        var latest = Add("old", "latest", read: true);
        var there = Add("new", "there", key: "k", read: true);

        store.MoveProject("old", "new", "New");
        store.MoveProject("old", "new", "New");

        foreach (var s in new[] { store, new PostStore(path, _time, maxPerProject: 3) })
        {
            Assert.Equal(["there", "latest", "waits"], s.List("new").Select(p => p.Title));
            Assert.Equal([oldest.Id], s.List("old").Select(p => p.Id));
            Assert.Equal(("New", "k", null), (s.Get(waits.Id)!.ProjectName, s.Get(waits.Id)!.Key, s.Get(there.Id)!.Key));
            Assert.Equal(latest.CreatedAt, s.Get(latest.Id)!.CreatedAt);
        }
    }

    [Fact]
    public async Task A_terminal_nobody_knows_is_an_error_to_the_poster_and_nothing_is_posted()
    {
        var rig = NewRig();
        rig.Handler.LocateTerminal = Locate;
        var (cwd, buttons) = (Repo("app"), new[] { new { id = "go", label = "Go", effect = "open-terminal:%99" } });
        Assert.Equal("no-terminal", Reason(await CallAsync(rig, rig.Agent, "post.post", new { project = cwd, title = "t", terminal = "%99" })));
        Assert.Equal("no-terminal", Reason(await CallAsync(rig, rig.Agent, "post.post", new { project = cwd, title = "t", actions = buttons })));
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Agent, "post.post", new { project = cwd, title = "t", terminal = 7 })));
        Assert.Empty(rig.Handler.Store.List());
    }

    [Fact]
    public async Task What_is_about_a_terminal_follows_its_agent_to_the_one_it_is_resumed_in()
    {
        var rig = NewRig();
        rig.Handler.LocateTerminal = Locate;
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", new
        {
            project = Repo("app"), kind = "action", title = "Press y there", terminal = "%7",
            actions = new[] { new { id = "go", label = "Go", effect = "open-terminal:%7" } },
        })).GetProperty("post").GetProperty("id").GetString()!;
        var before = rig.Handler.Store.Get(id)!;

        Assert.NotNull(rig.Handler.Store.Follow(Other, "p-new", "%9"));

        var post = rig.Handler.Store.Get(id)!;
        Assert.Equal(new PostTerminal("p-new", "psbash-neon", "%9"), post.Terminal);
        Assert.Equal("open-terminal:p-new", post.Actions[0].Effect);
        Assert.Equal(Agent, post.From.ProcessId);
        Assert.True(post.StillAsks(before));
    }

    /// <summary>A window that was connected gave the answer and did not hear so; the same answer then comes by the courier too.</summary>
    /// <summary>Every question takes the user's own words, with an option or alone, unless its asker said options only.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_question_takes_the_users_own_words_unless_its_asker_wants_options_only(bool? freeText, bool takesWords)
    {
        var rig = NewRig();
        var options = new[] { new { id = "pg", label = "Postgres" }, new { id = "sqlite", label = "SQLite" } };
        object question = freeText is { } said ? new { options, recommended = "pg", freeText = said } : new { options, recommended = "pg" };
        var post = Result(await CallAsync(rig, rig.Agent, "post.post", new { project = Repo("app"), kind = "action", title = "Which database?", question })).GetProperty("post");
        Assert.Equal(takesWords, post.GetProperty("question").GetProperty("freeText").GetBoolean());
        var (id, seen) = (post.GetProperty("id").GetString()!, post.GetProperty("updatedAt").GetDateTime());

        var given = await rig.Handler.AnswerAsync(new(id, null, null, [], "neither, use the file", seen, Origin: "h-x"), CancellationToken.None);

        if (!takesWords) { Assert.Equal(PostRpcHandler.BadAnswer, given.Reason); return; }
        var answer = rig.Handler.Store.Get(id)!.Answer!;
        Assert.Equal("neither, use the file", answer.Text);
        Assert.Empty(answer.Choices); // Never the recommendation nobody chose.
    }

    [Fact]
    public async Task An_answer_that_came_live_is_not_given_again_when_the_courier_brings_it()
    {
        var rig = NewRig();
        rig.Handler.Given = new DeliveryStore(new MailboxStore(Path.Combine(_root, "posts.db")), _time);
        var post = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post");
        var (id, seen) = (post.GetProperty("id").GetString()!, post.GetProperty("updatedAt").GetDateTime());
        var answer = "d-" + new string('1', 32);
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" }, answerId = answer }));
        var brought = await rig.Handler.AnswerAsync(new(id, null, null, ["pg"], null, seen, Id: answer, Origin: "h-" + new string('a', 32), Seq: 1), CancellationToken.None);
        Assert.Equal("repeat", brought.Via);
        // Another answer is too late, and the user hears why.
        var other = await rig.Handler.AnswerAsync(new(id, null, null, ["sqlite"], null, seen, Id: "d-" + new string('2', 32), Origin: "h-" + new string('a', 32), Seq: 2), CancellationToken.None);
        Assert.Equal((null, "answered"), (other.Via, other.Reason));
        Assert.True(MessageRpcHandler.GivenReasons.ContainsKey(other.Reason!));
    }

    /// <summary>A page a program drew is answered while it is on screen, with any action it raises: the host takes none that was kept, whatever the computer that kept it allowed.</summary>
    [Theory]
    [InlineData("approve", "[]")]
    [InlineData("send", """[{"id":"send","label":"Send","effect":{"type":"event"}}]""")]
    public async Task A_page_a_program_drew_takes_a_live_answer_and_none_that_was_kept(string action, string actions)
    {
        var rig = NewRig();
        var asked = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();
        var store = rig.Handler.Store;
        var page = store.Add(store.Get(asked)! with { Id = "page-1", Key = null, Ask = null, Surface = store.InternSurface("page", "frame", "panel", Json("""{"html":"<p>hi</p>"}"""), Json(actions)) }).Post;
        Task<PostRpcHandler.AnswerResult> Give(string origin) =>
            rig.Handler.AnswerAsync(new(page.Id, action, null, [], null, page.UpdatedAt, Origin: origin), CancellationToken.None);
        var kept = await Give("h-" + new string('a', 32));
        Assert.Equal((null, "only-live"), (kept.Via, kept.Reason));
        Assert.True(MessageRpcHandler.GivenReasons.ContainsKey(kept.Reason!));
        Assert.Null(store.Get(page.Id)!.Answer);
        Assert.Equal("event", (await Give(PostRpcHandler.Live)).Via);
    }

    /// <summary>Every reason a question gives for not taking an answer has words for the user whose answer came too late.</summary>
    [Fact]
    public async Task What_a_closed_question_says_has_words_for_an_answer_that_came_too_late()
    {
        var rig = NewRig();
        var post = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post");
        var (id, seen) = (post.GetProperty("id").GetString()!, post.GetProperty("updatedAt").GetDateTime());
        Task<PostRpcHandler.AnswerResult> Give(DateTime at, params string[] choices) =>
            rig.Handler.AnswerAsync(new(id, null, null, choices, null, at, Origin: "h-x"), CancellationToken.None);
        Assert.Equal("superseded", (await Give(seen.AddSeconds(-1), "pg")).Reason);
        Assert.Equal(PostRpcHandler.BadAnswer, (await Give(seen, "mysql")).Reason);
        Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id } }));
        var dismissed = (await Give(seen, "pg")).Reason!;
        foreach (var reason in new[] { "superseded", PostRpcHandler.BadAnswer, dismissed }) Assert.True(MessageRpcHandler.GivenReasons.ContainsKey(reason), reason);
    }

    [Fact]
    public void A_pin_given_while_this_host_was_away_is_set_only_if_it_is_still_as_the_user_saw_it()
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home")));
        var path = Repo("app");
        var key = projects.Registry.Record(path, projects.ResolveRepo(path), opened: true)!;
        Assert.Equal(MessageRpcHandler.SettingState.Applied, projects.PinIf(key, ["false"], "true").State);
        Assert.True(projects.Registry.Get(key)!.Pinned);
        // Already as they want it: nothing to refuse.
        Assert.Equal(MessageRpcHandler.SettingState.Applied, projects.PinIf(key, ["false"], "true").State);
        Assert.Equal(new(MessageRpcHandler.SettingState.Changed, "true"), projects.PinIf(key, ["false"], "false"));
        Assert.True(projects.Registry.Get(key)!.Pinned);
        Assert.Equal(MessageRpcHandler.SettingState.NotFound, projects.PinIf("folder:gone", ["false"], "true").State);
    }

    [Fact]
    public async Task A_question_is_a_post_that_asks_and_its_answer_reaches_the_poster_as_the_event_surface_ask_reads()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app"))));
        var post = posted.GetProperty("post");
        var id = post.GetProperty("id").GetString()!;
        var thread = posted.GetProperty("answerSurfaceId").GetString()!;
        Assert.Equal("action", post.GetProperty("kind").GetString());
        Assert.Equal("open", post.GetProperty("state").GetString());
        Assert.True(post.GetProperty("answerable").GetBoolean());
        Assert.Equal("pg", post.GetProperty("question").GetProperty("recommended")[0].GetString());

        // The poster's own answer path: an event on its queue, under the thread it was told.
        var waiting = rig.Surfaces.TakeEventsAsync(Agent, thread, Bound, CancellationToken.None);
        var reply = Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" }, text = "with pgvector" }));
        Assert.Equal("event", reply.GetProperty("via").GetString());
        var e = Assert.Single(await waiting.WaitAsync(Bound));
        Assert.Equal("answer", e.ActionId);
        Assert.Equal("pg", e.Values!.Value.GetProperty("choice").GetString());
        Assert.Equal("with pgvector", e.Values.Value.GetProperty("text").GetString());
        Assert.Equal("Postgres", e.Values.Value.GetProperty("labels")[0].GetString());

        var stored = rig.Handler.Store.Get(id)!;
        Assert.Equal(Post.Answered, stored.State);
        Assert.Equal(InboxRule.Answered, stored.Resolved!.Reason);
        Assert.Equal(["pg"], stored.Answer!.Choices);
        // Once: a second window's answer is refused, and nothing more is queued.
        Assert.Equal("answered", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "sqlite" } })));
        Assert.Equal(0, rig.Surfaces.EventCount(Agent));
    }

    [Fact]
    public async Task A_host_notice_is_filed_under_the_host_with_its_demand_and_bad_ones_are_refused()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), title = "Disk 95% full", scope = "host", demand = "ambient",
        })).GetProperty("notice");
        Assert.Equal(Post.HostProjectKey, posted.GetProperty("projectKey").GetString());
        Assert.Equal("host", posted.GetProperty("scope").GetString());
        Assert.Equal("ambient", posted.GetProperty("demand").GetString());
        var stored = rig.Handler.Store.Get(posted.GetProperty("id").GetString()!)!;
        Assert.Equal(Post.HostScope, stored.Scope);

        // A project notice says so on the wire, and carries no demand unless it was given one.
        var plain = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), title = "Built" })).GetProperty("notice");
        Assert.Equal("project", plain.GetProperty("scope").GetString());
        Assert.False(plain.TryGetProperty("demand", out var d) && d.ValueKind != JsonValueKind.Null);

        Assert.True((await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), title = "x", scope = "galaxy" })).TryGetProperty("error", out _));
        Assert.True((await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), title = "x", demand = "urgent" })).TryGetProperty("error", out _));
        Assert.True((await CallAsync(rig, rig.Agent, "notice.post", new { title = "x", scope = "host", project = "app" })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task An_option_preview_is_kept_and_sent_to_the_window_and_an_oversized_one_is_refused()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "post.post", new
        {
            cwd = Repo("app"),
            title = "Where should questions show?",
            question = new
            {
                options = new object[]
                {
                    new { id = "bar", label = "Top bar", preview = "<div>? 3 questions</div>" },
                    new { id = "inbox", label = "Inbox only", previewMarkdown = "`Inbox (3)`" },
                },
                recommended = "bar",
            },
        }));
        var options = posted.GetProperty("post").GetProperty("question").GetProperty("options");
        Assert.Equal("<div>? 3 questions</div>", options[0].GetProperty("preview").GetString());
        Assert.Equal("`Inbox (3)`", options[1].GetProperty("previewMarkdown").GetString());
        var stored = rig.Handler.Store.Get(posted.GetProperty("post").GetProperty("id").GetString()!)!;
        Assert.Equal("<div>? 3 questions</div>", stored.Ask!.Options[0].Preview);
        Assert.True(stored.Bytes > Encoding.UTF8.GetByteCount("<div>? 3 questions</div>"));

        var refused = await CallAsync(rig, rig.Agent, "post.post", new
        {
            cwd = Repo("app"),
            title = "Too big",
            question = new
            {
                options = new object[]
                {
                    new { id = "a", label = "A", preview = new string('x', PostAsks.MaxPreviewChars + 1) },
                    new { id = "b", label = "B" },
                },
            },
        });
        Assert.True(refused.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Only_a_window_answers_and_only_with_what_the_question_offers()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        // An agent can never answer the user's question, its own included.
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Agent, "post.answer", new { id, choices = new[] { "pg" } })));
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Stranger, "notice.answer", new { id, choices = new[] { "pg" } })));
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "mysql" } })));
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg", "sqlite" } })));
        Assert.Null(rig.Handler.Store.Get(id)!.Answer);
    }

    [Fact]
    public async Task A_question_without_options_takes_a_reply_that_goes_to_the_posters_mailbox()
    {
        var rig = NewRig();
        var notice = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), kind = "action", title = "Should I squash the commits?" }))
            .GetProperty("notice");
        var id = notice.GetProperty("id").GetString()!;
        Assert.True(notice.GetProperty("replyable").GetBoolean());

        var reply = Result(await CallAsync(rig, rig.Window, "notice.answer", new { id, text = "yes, into one" }));
        Assert.Equal("mailbox", reply.GetProperty("via").GetString());
        var (pid, text) = Assert.Single(rig.Mail);
        Assert.Equal(Agent, pid);
        Assert.Contains("yes, into one", text);
        Assert.Contains(id, text);
        Assert.Equal(Post.Answered, rig.Handler.Store.Get(id)!.State);
    }

    [Fact]
    public async Task A_post_that_asks_without_options_is_told_the_better_shapes_and_others_are_not()
    {
        var rig = NewRig();
        var repo = Repo("app");
        // n-ee7229dc304f43af's shape: three decisions in a body, nothing to choose.
        var posted = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = repo, kind = "action", title = "Fix is on a branch: merge and deploy?",
            body = "**Decide**\n1. Merge and deploy?\n2. Add UnsetEnvironment?\n3. Add a /tmp sweep?",
        }));
        var hint = posted.GetProperty("hint").GetString()!;
        Assert.Contains("interview_ask", hint);
        Assert.Contains("question.options", hint);
        Assert.True(posted.GetProperty("notice").GetProperty("replyable").GetBoolean());
        Assert.True(posted.GetProperty("notice").GetProperty("answerable").GetBoolean());

        // A question, an action with buttons and an update are already the right shape: no hint.
        Assert.False(Result(await CallAsync(rig, rig.Agent, "notice.post", Question(repo))).TryGetProperty("hint", out _));
        Assert.False(Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = repo, kind = "action", title = "Sign in", actions = new[] { new { id = "done", label = "Done", effect = "event" } },
        })).TryGetProperty("hint", out _));
        Assert.False(Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Gate green" })).TryGetProperty("hint", out _));

        // An update that ends in a question asks something the user cannot answer in place: point at question.options.
        var asked = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Gate green", summary = "Should I merge it? " }));
        Assert.Contains("question.options", asked.GetProperty("hint").GetString()!);
        Assert.Contains("question.options", Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, title = "Merge the fix?" }))
            .GetProperty("hint").GetString()!);
        // An answer restates the user's question in its title: no hint.
        Assert.False(Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = repo, kind = "answer", title = "Why did the deploy fail?" }))
            .TryGetProperty("hint", out _));
    }

    [Fact]
    public async Task A_reply_mailed_while_its_notice_was_replaced_is_not_recorded_on_the_new_one()
    {
        var rig = NewRig();
        var cwd = Repo("app");
        object Ask(string title) => new { cwd, kind = "action", key = "q", title };
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", Ask("Squash the commits?"))).GetProperty("notice").GetProperty("id").GetString()!;
        rig.Handler.MailReply = async (pid, _, text, _, _) =>
        {
            rig.Mail.Add((pid, text));
            if (rig.Mail.Count == 1) Result(await CallAsync(rig, rig.Agent, "notice.post", Ask("Delete the branch?"))); // within one tick of the clock
            return true;
        };

        var told = await CallAsync(rig, rig.Window, "notice.answer", new { id, text = "yes" });

        Assert.Contains("superseded", told.ToString());
        Assert.Contains("Squash the commits?", rig.Mail[0].Text);
        Assert.Contains("Squash the commits?", rig.Mail[1].Text); // which of the two it answers
        Assert.Equal(2, rig.Mail.Count);
        var now = rig.Handler.Store.Get(id)!;
        Assert.Equal(("Delete the branch?", Post.Open), (now.Title, now.State));
        Assert.Null(now.Answer);
    }

    [Fact]
    public void An_answer_to_a_round_that_closed_meanwhile_is_not_recorded()
    {
        var store = new PostStore(null, _time);
        var (asked, _) = store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "First?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Ask: new PostAsk([new PostOption("a", "A", null)], [], false, false)));
        store.Update(asked.Id, p => p with { Resolved = new PostResolved("expired", default) });
        Assert.Null(store.RecordAnswer(asked.Id, new PostAnswer("answer", ["a"], null, null, "event", default), asked));
        Assert.Null(store.Get(asked.Id)!.Answer);
    }

    [Fact]
    public void An_answer_is_recorded_only_on_the_version_it_was_checked_against()
    {
        var store = new PostStore(null, _time);
        var (first, _) = store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "First?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Ask: new PostAsk([new PostOption("a", "A", null)], [], false, false)));
        var answer = new PostAnswer("answer", ["a"], null, null, "event", default);
        var second = store.Update(first.Id, p => p with { Title = "Second?" })!; // within one tick of the clock

        Assert.Null(store.RecordAnswer(first.Id, answer, first));
        Assert.Null(store.Get(first.Id)!.Answer);
        _time.Advance(TimeSpan.FromSeconds(1));
        store.Update(first.Id, p => p); // posted again word for word: still the question that was answered
        store.MarkRead([first.Id], null);
        Assert.Equal(["a"], store.RecordAnswer(first.Id, answer, second)!.Answer!.Choices);
    }

    // 0 was read as "not given", which waits ten minutes.
    [Fact]
    public async Task A_wait_of_zero_for_an_answer_only_looks()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), kind = "action", title = "Merge the fix?" }))
            .GetProperty("notice").GetProperty("id").GetString()!;
        await CallAsync(rig, rig.Agent, "notice.waitAction", new { id, timeoutMs = 0 }).WaitAsync(Bound);
    }

    [Fact]
    public async Task A_reply_to_an_action_without_options_reaches_the_posters_wait_and_its_mailbox_once()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), kind = "action", title = "Merge and deploy the fix?" }))
            .GetProperty("notice").GetProperty("id").GetString()!;
        var waiter = NewPeer(token: rig.Agent.Token);
        var wait = CallAsync(rig, waiter, "notice.waitAction", new { id, timeoutMs = 60_000 });

        var reply = Result(await CallAsync(rig, rig.Window, "notice.answer", new { id, text = "yes, deploy after the gate" }));
        Assert.Equal("mailbox", reply.GetProperty("via").GetString());

        var got = Result(await wait.WaitAsync(Bound));
        Assert.Equal("answer", got.GetProperty("actionId").GetString());
        Assert.Equal("yes, deploy after the gate", got.GetProperty("answer").GetProperty("text").GetString());
        var (pid, text) = Assert.Single(rig.Mail);
        Assert.Equal(Agent, pid);
        Assert.Contains("yes, deploy after the gate", text);
        // The wait took the queued answer: the poster hears it once there.
        Assert.Equal(0, rig.Surfaces.EventCount(Agent));
        var stored = rig.Handler.Store.Get(id)!;
        Assert.Equal(Post.Answered, stored.State);
        Assert.Equal(InboxRule.Answered, stored.Resolved!.Reason);
        Assert.False(PostAsks.TakesAnswer(stored));
    }

    [Fact]
    public async Task An_answer_for_a_terminal_that_has_ended_is_refused_not_lost()
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        alive = false;
        Assert.Equal("poster-gone", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" } })));
        Assert.Null(rig.Handler.Store.Get(id)!.Answer);
    }

    private static object FileAlert(string cwd) => new
    {
        cwd, kind = "action", title = "The nightly check found a problem", actions = new[] { new { id = "show", label = "Show details", effect = "open-file:/w/app/report.md" } },
    };

    private static async Task<JsonElement> ListedAsync(Rig rig, string id) =>
        Result(await CallAsync(rig, rig.Window, "post.list", new { })).GetProperty("posts").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);

    [Fact]
    public async Task A_notice_whose_terminal_ended_offers_no_reply_and_leaves_once_it_is_read()
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", FileAlert(Repo("app")))).GetProperty("notice").GetProperty("id").GetString()!;
        Assert.True((await ListedAsync(rig, id)).GetProperty("replyable").GetBoolean());

        alive = false;
        var gone = await ListedAsync(rig, id);
        Assert.False(gone.GetProperty("replyable").GetBoolean());
        Assert.False(gone.GetProperty("answerable").GetBoolean());
        // Nobody has seen it, and its button still opens the file: it waits for the user until it is read.
        Assert.True(InboxRule.IsOpen(rig.Handler.Store.Get(id)!));

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id } }));
        Assert.Equal(InboxRule.PosterGoneReason, rig.Handler.Store.Get(id)!.Resolved?.Reason);
        // It is the record now, and the button on it still works.
        Result(await CallAsync(rig, rig.Window, "post.action", new { id, actionId = "show" }));
        Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id } }));
        Assert.DoesNotContain(rig.Handler.Store.List(), p => p.Id == id && p.InQueue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reply_is_still_offered_while_the_agent_can_be_resumed_or_may_not_have_ended(bool resumable)
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", FileAlert(Repo("app")))).GetProperty("notice").GetProperty("id").GetString()!;
        alive = false;
        rig.Handler.Store.AwaitsResume = _ => resumable;
        rig.Handler.Store.Settled = () => resumable;
        rig.Handler.Hold.Limit = TimeSpan.Zero;

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id } }));
        Assert.True((await ListedAsync(rig, id)).GetProperty("replyable").GetBoolean());
        Assert.True(InboxRule.IsOpen(rig.Handler.Store.Get(id)!));

        var frame = await CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" });
        if (resumable) Assert.Equal(InboxRule.Answered, Closing(frame));
        else Assert.Equal(PostRpcHandler.StillStarting, Reason(frame));
        Assert.Equal(!resumable, InboxRule.IsOpen(rig.Handler.Store.Get(id)!));

        string? Closing(JsonElement f) { Result(f); return rig.Handler.Store.Get(id)!.Resolved?.Reason; }
    }

    [Fact]
    public async Task A_button_that_only_tells_a_terminal_that_ended_goes_and_its_press_is_refused()
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), kind = "update", title = "The nightly check is done", actions = new object[]
            {
                new { id = "again", label = "Run it again" }, new { id = "show", label = "Show details", effect = "open-file:/w/app/report.md" },
            },
        })).GetProperty("notice").GetProperty("id").GetString()!;
        async Task<string[]> OfferedAsync() => [.. (await ListedAsync(rig, id)).GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()!)];
        Assert.Equal(["again", "show"], await OfferedAsync());

        alive = false;
        rig.Handler.Store.Settled = () => false;
        rig.Handler.Hold.Limit = TimeSpan.Zero;
        Assert.Equal(["again", "show"], await OfferedAsync());
        Assert.Equal(PostRpcHandler.StillStarting, Reason(await CallAsync(rig, rig.Window, "post.action", new { id, actionId = "again" })));

        rig.Handler.Store.Settled = () => true;
        var told = new List<string>();
        rig.Handler.Store.Changed = p => told.Add(p.Id);
        rig.Handler.Store.PosterGone(Agent);
        Assert.Contains(id, told);
        Assert.Equal(["show"], await OfferedAsync());
        Assert.Equal("poster-gone", Reason(await CallAsync(rig, rig.Window, "post.action", new { id, actionId = "again" })));
        Assert.Null(rig.Handler.Store.Get(id)!.Pressed);
        Result(await CallAsync(rig, rig.Window, "post.action", new { id, actionId = "show" }));
    }

    // ---- a daemon that is still taking its terminals over (TakeOverHold) ----------------------------------------

    /// <summary>A notice whose terminal a new daemon does not have yet, and a hold that only this test's clock moves.</summary>
    private async Task<(Rig Rig, string Id, FakeTimeProvider Clock, Action<bool> Settle)> StillToTakeOverAsync(object? notice = null)
    {
        var (alive, settled) = (true, true);
        var rig = NewRig(alive: () => alive);
        var clock = new FakeTimeProvider();
        rig.Handler.Hold.Time = clock;
        rig.Handler.Store.Settled = () => settled;
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", notice ?? FileAlert(Repo("app")))).GetProperty("notice").GetProperty("id").GetString()!;
        (alive, settled) = (false, false);
        return (rig, id, clock, here => (alive, settled) = (here, true));
    }

    private static async Task<JsonElement> OnceAnsweredAsync(Task<JsonElement> held, FakeTimeProvider clock)
    {
        using var bound = TestTimeouts.HangToken();
        while (!held.IsCompleted)
        {
            bound.Token.ThrowIfCancellationRequested();
            clock.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Yield();
        }
        return await held;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reply_waits_for_a_terminal_that_is_still_taken_over_and_is_given_once(bool here)
    {
        var (rig, id, clock, settle) = await StillToTakeOverAsync();
        var reply = CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" });
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(reply.IsCompleted);
        Assert.Empty(rig.Mail);

        settle(here);
        var frame = await OnceAnsweredAsync(reply, clock);
        if (here)
        {
            Assert.True(Result(frame).GetProperty("delivered").GetBoolean());
            Assert.Contains("run it again", Assert.Single(rig.Mail).Item2);
        }
        else
        {
            Assert.Equal(InboxRule.PosterGoneReason, Reason(frame));
            Assert.Empty(rig.Mail);
        }
    }

    [Fact]
    public async Task Two_replies_that_wait_are_one_answer()
    {
        var (rig, id, clock, settle) = await StillToTakeOverAsync();
        var second = NewPeer(window: true);
        var one = CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" });
        var two = CallAsync(rig, second, "post.answer", new { id, text = "leave it" });
        settle(true);
        JsonElement[] frames = [await OnceAnsweredAsync(one, clock), await OnceAnsweredAsync(two, clock)];
        Assert.Single(rig.Mail);
        Assert.Equal(InboxRule.Answered, Reason(Assert.Single(frames, f => f.TryGetProperty("error", out _))));
    }

    [Fact]
    public async Task A_reply_that_waits_is_not_given_to_what_was_posted_in_its_place()
    {
        object Alert(string title) => new { cwd = Repo("app"), kind = "action", key = "nightly", title };
        var (rig, id, clock, settle) = await StillToTakeOverAsync(Alert("The nightly check failed"));
        // No `seen`: what the request found is what the user answers.
        var reply = CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" });
        Assert.False(reply.IsCompleted);
        _time.Advance(TimeSpan.FromMinutes(1));
        settle(true);
        Assert.Equal(id, Result(await CallAsync(rig, rig.Agent, "notice.post", Alert("Delete the old backups?"))).GetProperty("notice").GetProperty("id").GetString());
        Assert.Equal(PostRpcHandler.Superseded, Reason(await OnceAnsweredAsync(reply, clock)));
        Assert.Empty(rig.Mail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_that_waits_is_not_given_to_another_round_asked_in_its_place(bool another)
    {
        var (rig, _, clock, settle) = await StillToTakeOverAsync();
        var id = rig.Handler.Store.Add(new Post("", "elsewhere", "elsewhere", "action", "info", null, null, "Ship it?", null, null, [],
            new PostFrom(Agent, null, null), default, default, null, null,
            Round: new PostRound(PostRound.EditKind, "e_1", PostRound.BindProcess, "ship"))).Post.Id;
        var given = 0;
        rig.Handler.AnswerRound = (p, _, _) => { given++; return (p, null, null); };
        var answer = CallAsync(rig, rig.Window, "post.answer", new { id });
        Assert.False(answer.IsCompleted);
        if (another) Assert.NotNull(rig.Handler.Store.Update(id, old => old with { Title = "Delete it?" }));
        settle(true);
        var frame = await OnceAnsweredAsync(answer, clock);
        if (another) Assert.Equal(PostRpcHandler.Superseded, Reason(frame));
        else Assert.True(Result(frame).GetProperty("delivered").GetBoolean());
        Assert.Equal(another ? 0 : 1, given);
    }

    [Fact]
    public async Task A_reply_waits_for_so_long_only_and_not_for_a_daemon_that_leaves()
    {
        var (rig, id, clock, _) = await StillToTakeOverAsync();
        var began = clock.GetUtcNow();
        Assert.Equal(PostRpcHandler.StillStarting, Reason(await OnceAnsweredAsync(CallAsync(rig, rig.Window, "post.answer", new { id, text = "x" }), clock)));
        Assert.True(clock.GetUtcNow() - began >= rig.Handler.Hold.Limit);

        rig.Handler.Hold.Leaving = () => true;
        var atOnce = CallAsync(rig, rig.Window, "post.answer", new { id, text = "x" });
        Assert.Equal(PostRpcHandler.StillStarting, Reason(await atOnce.WaitAsync(TestTimeouts.Hang)));
        Assert.True(InboxRule.IsOpen(rig.Handler.Store.Get(id)!));
        Assert.Empty(rig.Mail);
    }

    [Fact]
    public async Task A_reply_that_waits_is_not_given_once_its_window_is_gone()
    {
        var (rig, id, clock, settle) = await StillToTakeOverAsync();
        var reply = CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" });
        rig.Window.Client.MarkReadLoopEnded();
        settle(true);
        Assert.Equal(PostRpcHandler.StillStarting, Reason(await OnceAnsweredAsync(reply, clock)));
        Assert.Empty(rig.Mail);
    }

    [Fact]
    public async Task A_press_waits_for_a_terminal_that_is_still_taken_over_and_is_told_once()
    {
        var (rig, id, clock, settle) = await StillToTakeOverAsync(new
        {
            cwd = Repo("app"), kind = "update", title = "The nightly check is done", actions = new object[] { new { id = "again", label = "Run it again" } },
        });
        var told = 0;
        rig.Handler.Pressed = _ => { told++; return false; };
        var press = CallAsync(rig, rig.Window, "post.action", new { id, actionId = "again" });
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(press.IsCompleted);
        Assert.Equal(0, told);
        // Pressed again, by a phone that cannot tell what became of the first.
        var again = CallAsync(rig, NewPeer(window: true), "post.action", new { id, actionId = "again" });
        settle(true);
        Assert.Equal(PostRpcHandler.StillStarting, Reason(await OnceAnsweredAsync(press, clock)));
        Assert.True(Result(await OnceAnsweredAsync(again, clock)).GetProperty("delivered").GetBoolean());
        Assert.Equal(1, told);
    }

    [Fact]
    public async Task A_press_is_not_reported_as_delivered_when_the_terminal_ends_before_it_is_told()
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), kind = "action", title = "Run it again?", actions = new object[] { new { id = "again", label = "Run it again" } },
        })).GetProperty("notice").GetProperty("id").GetString()!;
        rig.Handler.Pressed = _ => { alive = false; return false; };

        Assert.Equal("poster-gone", Reason(await CallAsync(rig, rig.Window, "post.action", new { id, actionId = "again" })));
        Assert.False(InboxRule.IsOpen(rig.Handler.Store.Get(id)!));
    }

    [Fact]
    public async Task What_the_window_tells_a_draft_by_changes_only_when_a_post_is_posted_again()
    {
        var rig = NewRig();
        async Task<string> PostAsync() => Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), kind = "action", key = "nightly", title = "The nightly check failed",
        })).GetProperty("notice").GetProperty("id").GetString()!;
        async Task<(DateTime Created, DateTime Posted)> TimesAsync(string post)
        {
            var wire = await ListedAsync(rig, post);
            return (wire.GetProperty("createdAt").GetDateTime(), wire.GetProperty("postedAt").GetDateTime());
        }
        var id = await PostAsync();
        var first = await TimesAsync(id);

        _time.Advance(TimeSpan.FromMinutes(1));
        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id } }));
        Assert.Equal(first, await TimesAsync(id));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(id, await PostAsync());
        var again = await TimesAsync(id);
        Assert.Equal(first.Created, again.Created);
        Assert.Equal(first.Posted + TimeSpan.FromMinutes(2), again.Posted);
    }

    [Fact]
    public async Task A_reply_typed_while_the_terminal_ended_is_refused_and_the_notice_stops_asking()
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", FileAlert(Repo("app")))).GetProperty("notice").GetProperty("id").GetString()!;
        alive = false;

        Assert.Equal("poster-gone", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" })));
        var kept = rig.Handler.Store.Get(id)!;
        Assert.Null(kept.Answer);
        Assert.Equal(InboxRule.PosterGoneReason, kept.Resolved?.Reason);
        Assert.Empty(rig.Mail);
        // The next one, from a window that has not heard, is told the same and not that it was no question.
        Assert.Equal("poster-gone", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, text = "run it again" })));
    }

    private static async Task<string?> WaitsAsync(Rig rig, string id) =>
        (await ListedAsync(rig, id)).GetProperty("waits").GetString();

    /// <summary>A question marks its terminal until it is dealt with: being opened only takes the alarm off.</summary>
    [Theory]
    [InlineData("answer")]
    [InlineData("dismiss")]
    [InlineData("withdraw")]
    [InlineData("poster-gone")]
    public async Task A_question_that_was_opened_still_waits_on_the_user_until_it_is_dealt_with(string end)
    {
        var alive = true;
        var rig = NewRig(alive: () => alive);
        var posted = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app"))));
        var id = posted.GetProperty("post").GetProperty("id").GetString()!;
        Assert.Equal("new", posted.GetProperty("post").GetProperty("waits").GetString());

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id } }));
        Assert.Equal("seen", await WaitsAsync(rig, id));

        switch (end)
        {
            case "answer": Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" } })); break;
            case "dismiss": Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id } })); break;
            case "withdraw": rig.Handler.Store.Dismiss([id], null, reason: "withdrawn"); break;
            default: alive = false; rig.Handler.Store.PosterGone(Agent); break;
        }
        Assert.Equal("none", await WaitsAsync(rig, id));
    }

    private static async Task<bool> ClearedAsync(Rig rig, string id) =>
        (await ListedAsync(rig, id)).GetProperty("cleared").GetBoolean();

    /// <summary>Opening a question takes it off no list; the user's own "Mark read" does, and leaves it open to an answer.</summary>
    [Fact]
    public async Task A_question_stays_listed_when_it_is_opened_until_the_user_puts_it_away()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        Assert.False(await ClearedAsync(rig, id));

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id } }));
        Assert.False(await ClearedAsync(rig, id));

        // Already read: putting it away is still news.
        Assert.Equal(1, Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { id }, clear = true })).GetProperty("read").GetInt32());
        Assert.True(await ClearedAsync(rig, id));
        Assert.Equal("seen", await WaitsAsync(rig, id));

        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" } }));
        Assert.True(await ClearedAsync(rig, id));
    }

    /// <summary>The one word the Inbox, the status bar, the panel and the phone list and count by.</summary>
    [Fact]
    public void Needs_you_is_what_asks_for_an_answer_or_an_act_until_it_is_dealt_with()
    {
        var store = new PostStore(null, _time) { IsLive = _ => true };
        Post Add(string kind, PostAsk? ask, string? demand = null, string from = Agent) => store.Add(new Post("", "folder:/w/app", "app", kind, "info", null, null,
            "One", null, null, [], new PostFrom(from, "claude", "claude"), default, default, null, null, Ask: ask) { Demand = demand }).Item1;
        bool Needs(Post p) => store.NeedsYou(store.Get(p.Id)!);
        var choice = new PostAsk([new PostOption("a", "A", null)], [], false, false);

        // By what it asks, not by the kind it was posted as. Wanting something done is not asking.
        var question = Add("update", choice);
        var act = Add("action", null, "decide");
        Assert.True(Needs(question) && Needs(act));
        Assert.False(Needs(Add("update", null)) || Needs(Add("action", null)) || Needs(Add("action", null, "outcome")));

        store.MarkRead([question.Id, act.Id], null);
        Assert.True(Needs(question) && Needs(act));
        store.MarkRead([question.Id, act.Id], null, clear: true);
        Assert.False(Needs(question) || Needs(act));
    }

    /// <summary>What a call to act asks, and what only informs: the first stays until it is pressed, the second goes when it is read.</summary>
    [Fact]
    public async Task Reading_takes_off_what_only_informs_and_not_a_call_to_act()
    {
        var rig = NewRig();
        async Task<string> PostAsync(string kind, string title) => Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), kind, title, actions = new[] { new { id = "go", label = "Go" } },
        })).GetProperty("notice").GetProperty("id").GetString()!;
        var news = await PostAsync("update", "Built in 40 s");
        var act = await PostAsync("action", "Deploy?");

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids = new[] { news, act } }));
        Assert.Equal((true, false), (await ClearedAsync(rig, news), await ClearedAsync(rig, act)));

        Result(await CallAsync(rig, rig.Window, "notice.action", new { id = act, actionId = "go" }));
        Assert.True(await ClearedAsync(rig, act));
    }

    /// <summary>News that says its terminal is blocked stays listed while that terminal is there, and does not outlive it.</summary>
    [Fact]
    public void Blocked_news_that_was_read_goes_with_its_terminal()
    {
        var alive = true;
        var store = new PostStore(null, _time) { IsLive = _ => alive };
        var id = store.Add(new Post("", "folder:/w/app", "app", "update", "info", null, null, "Waiting for a key", null, null, [],
            new PostFrom(Agent, "claude", null), default, default, null, null) { Demand = "blocked" }).Item1.Id;
        store.MarkRead([id], null);
        Assert.False(store.Cleared(store.Get(id)!));

        alive = false;
        Assert.True(store.Cleared(store.Get(id)!));
    }

    /// <summary>A file from before <c>ClearedAt</c> says only that a question was read: it is listed again, and what informs is not.</summary>
    [Fact]
    public void A_question_opened_before_the_update_is_listed_again()
    {
        var db = Path.Combine(_root, "posts.db");
        var before = new PostStore(db, _time);
        Post Add(string kind, PostAsk? ask) => before.Add(new Post("", "folder:/w/app", "app", kind, "info", null, null, "One", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Ask: ask)).Item1;
        var question = Add("action", new PostAsk([new PostOption("a", "A", null)], [], false, false));
        var news = Add("update", null);
        before.MarkRead([question.Id, news.Id], null);
        using (var file = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            file.Open();
            using var row = file.CreateCommand();
            row.CommandText = "UPDATE posts SET post_json = json_remove(post_json, '$.clearedAt', '$.ClearedAt')";
            Assert.Equal(2, row.ExecuteNonQuery());
        }

        var after = new PostStore(db, _time);
        Assert.NotNull(after.Get(question.Id)!.ReadAt);
        Assert.False(after.Cleared(after.Get(question.Id)!));
        Assert.True(after.Cleared(after.Get(news.Id)!));

        after.MarkRead([question.Id], null, clear: true);
        Assert.True(new PostStore(db, _time) is { } again && again.Cleared(again.Get(question.Id)!));
    }

    /// <summary>A question asked again under its key is a new one: listed, whatever was done with the one before.</summary>
    [Fact]
    public void A_question_asked_again_is_listed_again()
    {
        var store = new PostStore(null, _time);
        Post Ask() => store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, "db", "Which?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null, Ask: new PostAsk([new PostOption("a", "A", null)], [], false, false))).Item1;
        store.MarkRead([Ask().Id], null, clear: true);
        Assert.False(store.Cleared(Ask()));
    }

    [Theory]
    [InlineData("""{"ids":["n1"]}""", false)]
    [InlineData("""{"ids":["n1"],"clear":true}""", true)]
    [InlineData("""{"ids":["n1"],"clear":"yes"}""", false)]
    public void The_window_passes_on_whether_a_post_was_opened_or_put_away(string payload, bool clear)
    {
        var args = BeagleTerm.App.Handlers.ProjectMessageHandler.ReadArgs(JsonDocument.Parse(payload).RootElement)!;
        Assert.Equal(new[] { "n1" }, (IEnumerable<string>)args["ids"]!);
        Assert.Equal(clear, args.ContainsKey("clear"));
        Assert.False(args.ContainsKey("versions"));
    }

    [Fact]
    public void The_window_passes_on_which_version_was_cleared_and_refuses_one_it_cannot_read()
    {
        static Dictionary<string, object?>? Args(string versions) => BeagleTerm.App.Handlers.ProjectMessageHandler.ReadArgs(
            JsonDocument.Parse("{\"ids\":[\"n1\"],\"clear\":true,\"versions\":" + versions + "}").RootElement);
        var passed = Assert.IsType<Dictionary<string, string>>(Args("""{"n1":"2026-12-01T09:00:00.1234567Z"}""")!["versions"]);
        Assert.Equal("2026-12-01T09:00:00.1234567Z", passed["n1"]);
        // Without them the clear would take whatever stands there.
        Assert.Null(Args("""{"n1":7}"""));
        Assert.Null(Args("7"));
    }

    /// <summary>
    /// tests/Statewalk/models/post-clear-race.kdl: a clear or a dismissal that names an older version leaves what was asked since, and its
    /// asker hears nothing. A client that names none clears what stands there, as before.
    /// </summary>
    [Theory]
    [InlineData("post.read", true, "shown", false)]
    [InlineData("post.read", true, "now", true)]
    [InlineData("post.read", true, null, true)]
    [InlineData("post.read", true, "not a time", false)]
    [InlineData("post.dismiss", true, "shown", false)]
    [InlineData("post.dismiss", true, "now", true)]
    [InlineData("post.dismiss", true, null, true)]
    [InlineData("post.dismiss", true, "not a time", false)]
    [InlineData("post.dismiss", false, "shown", false)]
    [InlineData("post.dismiss", false, "now", true)]
    [InlineData("post.dismiss", false, null, true)]
    public async Task A_question_asked_anew_while_its_clear_is_on_the_way_is_left(string method, bool options, string? names, bool cleared)
    {
        var rig = NewRig();
        async Task<JsonElement> AskAsync(string title) => Result(await CallAsync(rig, rig.Agent, "post.post", options
            ? new { cwd = Repo("app"), key = "db", title, question = new { options = new[] { new { id = "a", label = "A" }, new { id = "b", label = "B" } } } }
            : (object)new { cwd = Repo("app"), key = "db", kind = "action", title })).GetProperty("post");
        var shown = await AskAsync("Shall I merge it?");
        _time.Advance(TimeSpan.FromSeconds(1));
        var now = await AskAsync("Shall I delete it?");
        var id = now.GetProperty("id").GetString()!;
        Assert.Equal(shown.GetProperty("id").GetString(), id);

        var args = new Dictionary<string, object> { ["ids"] = new[] { id } };
        if (method == "post.read") args["clear"] = true;
        if (names is not null)
            args["versions"] = new Dictionary<string, string?>
            {
                [id] = names switch { "shown" => shown.GetProperty("postedAt").GetString(), "now" => now.GetProperty("postedAt").GetString(), _ => names },
            };
        var reply = Result(await CallAsync(rig, rig.Window, method, args));

        Assert.Equal(cleared ? 1 : 0, reply.GetProperty(method == "post.read" ? "read" : "dismissed").GetInt32());
        var post = rig.Handler.Store.Get(id)!;
        Assert.Equal(cleared, rig.Handler.Store.Cleared(post));
        if (!cleared) Assert.True(post is { ReadAt: null, State: Post.Open, InQueue: true });
        // Only a dismissal is heard. What is queued is there at once.
        var heard = await rig.Surfaces.TakeEventsAsync(Agent, post.AnswerThread, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(cleared && method == "post.dismiss" ? ["dismissed"] : Array.Empty<string>(), heard.Select(e => e.Type));
    }

    /// <summary>A list that is cleared at once: the ones that still stand go, the one asked anew stays.</summary>
    [Fact]
    public async Task A_clear_of_several_leaves_only_the_one_asked_anew()
    {
        var rig = NewRig();
        async Task<JsonElement> AskAsync(string key) => Result(await CallAsync(rig, rig.Agent, "post.post",
            new { cwd = Repo("app"), key, title = "Shall I merge it?" })).GetProperty("post");
        var one = await AskAsync("one");
        var two = await AskAsync("two");
        _time.Advance(TimeSpan.FromSeconds(1));
        await AskAsync("two");
        var ids = new[] { one.GetProperty("id").GetString()!, two.GetProperty("id").GetString()! };
        var versions = new Dictionary<string, string?> { [ids[0]] = one.GetProperty("postedAt").GetString(), [ids[1]] = two.GetProperty("postedAt").GetString() };

        Result(await CallAsync(rig, rig.Window, "post.read", new { ids, clear = true, versions }));
        Assert.Equal([true, false], ids.Select(id => rig.Handler.Store.Cleared(rig.Handler.Store.Get(id)!)));
    }

    /// <summary>A surface whose question is not the one that was dismissed stays up.</summary>
    [Fact]
    public void Dismissing_another_version_leaves_the_surface()
    {
        var rig = NewRig();
        var surfaces = new SurfaceRpcHandler(_ => null, rig.Surfaces, rig.Handler.Store);
        rig.Handler.UseDelivery(surfaces.Delivery);
        var record = new SurfaceRecord("plan", Agent, new SurfaceEmitter(Agent, "claude", "%1"), "cli", "markdown", "Ship it?", "panel",
            JsonSerializer.SerializeToElement(new { markdown = "# Plan" }),
            [new SurfaceAction("approve", "Approve", null, new SurfaceEffect("event", null, null), null)], "fresh", rig.Surfaces.NextSeq(),
            DateTime.UtcNow, 512);
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Put(record));
        var post = rig.Handler.Delivery.Opened(record, Repo("app"), null, null)!;

        Assert.False(rig.Handler.Delivery.Dismiss(Agent, "plan", post.PostedAt!.Value.AddSeconds(-1)));
        Assert.NotNull(rig.Surfaces.Get(Agent, "plan"));
        Assert.True(rig.Handler.Delivery.Dismiss(Agent, "plan", post.PostedAt));
        Assert.Null(rig.Surfaces.Get(Agent, "plan"));
    }

    [Fact]
    public async Task A_notice_that_only_informs_never_marks_its_terminal()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), kind = "update", title = "Built in 40 s" }));
        Assert.Equal("none", await WaitsAsync(rig, posted.GetProperty("notice").GetProperty("id").GetString()!));
    }

    [Fact]
    public async Task Dismissing_a_question_tells_the_poster_and_keeps_it_closed_as_the_record()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app"))));
        var id = posted.GetProperty("post").GetProperty("id").GetString()!;
        var thread = posted.GetProperty("answerSurfaceId").GetString()!;
        Result(await CallAsync(rig, rig.Window, "post.dismiss", new { ids = new[] { id } }));

        var e = Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, thread, Bound, CancellationToken.None));
        Assert.Equal("dismissed", e.Type);
        var kept = rig.Handler.Store.Get(id)!;
        Assert.Equal(Post.Dismissed, kept.State);
        Assert.False(kept.InQueue);
        // An older window's notice list no longer shows it; the post list keeps it.
        Assert.Empty(Result(await CallAsync(rig, rig.Window, "notice.list", new { })).GetProperty("notices").EnumerateArray());
        Assert.Single(Result(await CallAsync(rig, rig.Window, "post.list", new { })).GetProperty("posts").EnumerateArray());
    }

    [Fact]
    public async Task A_wait_returns_the_answer_and_the_queued_event_is_heard_once()
    {
        var rig = NewRig();
        var posted = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app"))));
        var id = posted.GetProperty("post").GetProperty("id").GetString()!;
        var waiter = NewPeer(token: rig.Agent.Token);
        var wait = CallAsync(rig, waiter, "notice.waitAction", new { id, timeoutMs = 60_000 });
        // Whether the answer lands before the wait registers or after, the wait returns it.
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "sqlite" } }));
        var got = Result(await wait.WaitAsync(Bound));
        Assert.Equal("answer", got.GetProperty("actionId").GetString());
        Assert.Equal("sqlite", got.GetProperty("answer").GetProperty("choice").GetString());
        // The wait took the event too: the poster does not hear the same answer twice.
        Assert.Equal(0, rig.Surfaces.EventCount(Agent));
    }

    [Fact]
    public async Task A_notice_wait_whose_reply_was_lost_returns_the_same_answer_again_also_after_a_restart()
    {
        // notice_wait reads the answer off the post, so it needs no acknowledgement: asking again is always the same.
        var db = Path.Combine(_root, "posts.db");
        Rig Over(PostStore store) => NewRig() with
        {
            Handler = new PostRpcHandler(store, new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home"))))
            {
                DescribeProcess = pid => pid == Agent ? ("claude · app", "claude", null) : null,
            },
        };
        var rig = Over(new PostStore(db, _time));
        rig.Handler.Delivery.IsLive = pid => pid == Agent;
        var id = Result(await CallAsync(rig, rig.Agent, "post.post", Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "sqlite" } }));
        for (var i = 0; i < 2; i++)
            Assert.Equal("sqlite", Result(await CallAsync(rig, rig.Agent, "notice.waitAction", new { id })).GetProperty("answer").GetProperty("choice").GetString());

        var next = Over(new PostStore(db, _time));
        Assert.Equal("sqlite", Result(await CallAsync(next, next.Agent, "notice.waitAction", new { id })).GetProperty("answer").GetProperty("choice").GetString());
        // Read there, it is not also waiting as a surface event.
        Assert.Empty(await next.Surfaces.TakeEventsAsync(Agent, PostAsks.ThreadOf(id), TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task Pressing_a_notice_button_is_delivered_on_the_same_path()
    {
        var rig = NewRig();
        var id = Result(await CallAsync(rig, rig.Agent, "notice.post", new
        {
            cwd = Repo("app"), kind = "action", title = "Deploy?", actions = new[] { new { id = "go", label = "Deploy" } },
        })).GetProperty("notice").GetProperty("id").GetString()!;
        Result(await CallAsync(rig, rig.Window, "notice.action", new { id, actionId = "go" }));
        var e = Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, PostAsks.ThreadOf(id), Bound, CancellationToken.None));
        Assert.Equal("go", e.ActionId);
    }

    [Fact]
    public void A_question_whose_terminal_ended_is_resolved_poster_gone_and_kept()
    {
        var rig = NewRig();
        var (q, _) = rig.Handler.Store.Add(new Post("", "folder:/w/app", "app", "action", "info", null, null, "Which?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null,
            Ask: new PostAsk([new PostOption("a", "A", null), new PostOption("b", "B", null)], [], false, false)));
        rig.Handler.Delivery.OwnerGone(Agent);
        var kept = rig.Handler.Store.Get(q.Id)!;
        Assert.Equal(InboxRule.PosterGoneReason, kept.Resolved!.Reason);
        Assert.False(PostAsks.TakesAnswer(kept));
        Assert.Equal(InboxRule.Verdict.None, InboxRule.ForPost(kept, InboxRule.Fact.PosterGone));
    }

    [Fact]
    public void Acting_in_the_terminal_reads_a_question_but_only_its_answer_resolves_it()
    {
        var q = new Post("n-1", "folder:/w/app", "app", "action", "info", null, null, "Which?", null, null, [],
            new PostFrom(Agent, "claude", "claude"), default, default, null, null,
            Ask: new PostAsk([], [], false, true));
        Assert.Equal(InboxRule.Verdict.Read, InboxRule.ForPost(q, InboxRule.Fact.Acted));
        Assert.Equal(InboxRule.Verdict.Resolved, InboxRule.ForPost(q, InboxRule.Fact.PosterGone));
    }

    [Fact]
    public async Task The_post_wire_carries_what_an_older_window_reads_as_a_notice()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Window, "notice.list", new { subscribe = true, window = true }));
        var n = Result(await CallAsync(rig, rig.Agent, "notice.post", new { cwd = Repo("app"), title = "done", body = "all green" })).GetProperty("notice");
        foreach (var field in new[] { "id", "projectKey", "projectName", "kind", "severity", "title", "body", "actions", "from", "createdAt" })
            Assert.True(n.TryGetProperty(field, out _), field);
        Assert.Contains("notice.changed", Encoding.UTF8.GetString(rig.Window.Sink.ToArray()));
        var listed = Assert.Single(Result(await CallAsync(rig, rig.Window, "notice.list", new { })).GetProperty("notices").EnumerateArray());
        Assert.Equal("all green", listed.GetProperty("body").GetString());
    }

    [Fact]
    public void Every_post_method_has_a_dispatch_policy()
    {
        foreach (var m in new[] { "post.post", "post.list", "post.get", "post.read", "post.dismiss", "post.action", "post.answer", "post.withdraw", "post.wait", "notice.answer" })
            Assert.True(DispatchOrdering.HasPolicy(m), m);
    }

    // ---- surfaces that ask -----------------------------------------------------------------------

    [Fact]
    public async Task A_surface_answered_as_another_window_dismisses_it_is_answered_and_not_dismissed_too()
    {
        var rig = NewRig();
        var surfaces = new SurfaceRpcHandler(_ => null, rig.Surfaces, rig.Handler.Store);
        rig.Handler.UseDelivery(surfaces.Delivery);
        rig.Handler.Delivery.IsLive = _ => true;
        var record = new SurfaceRecord("plan", Agent, new SurfaceEmitter(Agent, "claude", "%1"), "cli", "markdown", "Ship it?", "panel",
            JsonSerializer.SerializeToElement(new { markdown = "# Plan" }),
            [new SurfaceAction("approve", "Approve", null, new SurfaceEffect("event", null, null), null)], "fresh", rig.Surfaces.NextSeq(),
            DateTime.UtcNow, 512);
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Put(record));
        var post = rig.Handler.Delivery.Opened(record, Repo("app"), null, null)!;
        var removed = rig.Surfaces.Removed;
        rig.Surfaces.Removed = (owner, id, reason) =>
        {
            Assert.Equal(AnswerDelivery.Result.Delivered, rig.Handler.Delivery.Deliver(owner, id, "approve", null, postId: post.Id).Result);
            removed?.Invoke(owner, id, reason);
        };

        Assert.True(rig.Handler.Delivery.Dismiss(Agent, "plan"));

        Assert.Equal("approve", Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, "plan", Bound, CancellationToken.None)).ActionId);
        Assert.Equal(Post.Answered, rig.Handler.Store.Get(post.Id)!.State);
    }

    [Fact]
    public async Task A_surface_its_emitter_waits_on_is_a_post_answered_from_the_post_list()
    {
        var rig = NewRig();
        var surfaces = new SurfaceRpcHandler(_ => null, rig.Surfaces, rig.Handler.Store);
        rig.Handler.UseDelivery(surfaces.Delivery);
        rig.Handler.Delivery.IsLive = _ => true;
        var record = new SurfaceRecord("plan", Agent, new SurfaceEmitter(Agent, "claude", "%1"), "cli", "markdown", "Ship it?", "panel",
            JsonSerializer.SerializeToElement(new { markdown = "# Plan" }),
            [new SurfaceAction("approve", "Approve", null, new SurfaceEffect("event", null, null), null)], "fresh", rig.Surfaces.NextSeq(),
            DateTime.UtcNow, 512);
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Put(record));
        var post = rig.Handler.Delivery.Opened(record, Repo("app"), null, null)!;
        Assert.Equal("plan", post.AnswerThread);
        Assert.True(post.Asks);
        Assert.Equal("# Plan", post.Body);
        // Not a notice to an older window: it still shows the live surface, and would show it twice.
        Assert.Empty(Result(await CallAsync(rig, rig.Window, "notice.list", new { })).GetProperty("notices").EnumerateArray());

        Assert.Equal("no-action", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id = post.Id, actionId = "nope" })));
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id = post.Id, actionId = "approve", values = new { note = "go" } }));
        var e = Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, "plan", Bound, CancellationToken.None));
        Assert.Equal("approve", e.ActionId);
        Assert.Equal("go", e.Values!.Value.GetProperty("note").GetString());
        var answered = rig.Handler.Store.Get(post.Id)!;
        Assert.Equal(Post.Answered, answered.State);
        Assert.Equal("Approve", answered.Answer!.Label);
        Assert.True(SurfaceRpcHandler.IsArchived(answered));

        // The same question answered once more, by a window that shows the surface and by an answer that was kept while the host was away.
        Assert.Equal(AnswerDelivery.Result.Answered, rig.Handler.Delivery.Deliver(Agent, "plan", "approve", null, postId: post.Id).Result);
        var kept = await rig.Handler.AnswerAsync(new(post.Id, "approve", null, [], null, post.UpdatedAt, Id: "d-" + new string('3', 32), Origin: "h-" + new string('a', 32), Seq: 1), CancellationToken.None);
        Assert.Equal((null, "answered"), (kept.Via, kept.Reason));
        Assert.Equal(0, rig.Surfaces.EventCount(Agent));

        // Asked again on the same panel: an act on it is about that question, not the first one.
        _time.Advance(TimeSpan.FromMinutes(1));
        var again = record with { Title = "Ship it now?", Seq = rig.Surfaces.NextSeq() };
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Put(again));
        var second = rig.Handler.Delivery.Opened(again, Repo("app"), null, null)!;
        Assert.NotEqual(post.Id, second.Id);
        Assert.Equal(second.Id, rig.Handler.Delivery.PostOf(Agent, new SurfaceEvent("e-1", "plan", "action", "approve", null, DateTime.UtcNow))!.Id);
    }

    private SurfaceRecord Plan(Rig rig)
    {
        rig.Handler.UseDelivery(new SurfaceRpcHandler(_ => null, rig.Surfaces, rig.Handler.Store).Delivery);
        rig.Handler.Delivery.IsLive = _ => true;
        var record = new SurfaceRecord("plan", Agent, new SurfaceEmitter(Agent, "claude", "%1"), "cli", "markdown", "Ship it?", "panel",
            JsonSerializer.SerializeToElement(new { markdown = "# Plan" }),
            [new SurfaceAction("approve", "Approve", null, new SurfaceEffect("event", null, null), null)], "fresh", rig.Surfaces.NextSeq(),
            DateTime.UtcNow, 512, new SurfaceReview(SurfaceReview.Pending, DateTime.UtcNow, null, null));
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Put(record));
        return rig.Surfaces.Get(Agent, "plan")!;
    }

    /// <summary>tests/Statewalk/models/checked/answer-on-a-surface.kdl: another window dismisses it once this one's press was checked.</summary>
    [Fact]
    public async Task An_answer_to_a_surface_dismissed_meanwhile_is_refused_and_its_terminal_hears_only_the_dismissal()
    {
        var rig = NewRig();
        var shown = Plan(rig);
        Assert.True(rig.Handler.Delivery.Dismiss(Agent, "plan"));

        Assert.Equal(AnswerDelivery.Result.Changed, rig.Handler.Delivery.Deliver(Agent, "plan", "approve", null, shown: shown).Result);

        var heard = Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, "plan", Bound, CancellationToken.None));
        Assert.Equal("dismissed", heard.Type);
    }

    /// <summary>The user answers the surface while its wait is still making the post that asks it.</summary>
    [Fact]
    public async Task A_surface_answered_before_its_post_is_made_is_not_asked_again()
    {
        var rig = NewRig();
        var shown = Plan(rig);
        var delivery = rig.Handler.Delivery;
        var projectOf = delivery.ProjectOf;
        delivery.ProjectOf = (cwd, launch) =>
        {
            Assert.Equal(AnswerDelivery.Result.Delivered, delivery.Deliver(Agent, "plan", "approve", null, shown: shown).Result);
            return projectOf(cwd, launch);
        };

        Assert.Null(delivery.Opened(shown, Repo("app"), null, null));

        Assert.Null(rig.Handler.Store.OpenIn(Agent, "plan"));
        Assert.Equal("approve", Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, "plan", Bound, CancellationToken.None)).ActionId);
    }

    // ---- migration -------------------------------------------------------------------------------

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Writes a notices.db and a reviews.db as the build before this one left them.</summary>
    private (string Notices, string Reviews) LegacyStores(string dir)
    {
        Directory.CreateDirectory(dir);
        var notices = Path.Combine(dir, "notices.db");
        using (var db = new SqliteConnection($"Data Source={notices};Pooling=False"))
        {
            db.Open();
            Exec(db, "CREATE TABLE notices(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, notice_json TEXT NOT NULL); PRAGMA user_version = 1;");
            var json = JsonSerializer.Serialize(new
            {
                id = "n-old", projectKey = "folder:/w/app", projectName = "app", kind = "update", severity = "info", title = "Built",
                actions = Array.Empty<object>(), from = new { processId = "p-1", name = "claude" },
                createdAt = "2026-11-30T09:00:00Z", updatedAt = "2026-11-30T09:00:00Z",
            });
            using var ins = db.CreateCommand();
            ins.CommandText = "INSERT INTO notices(id, notice_json) VALUES('n-old', $j)";
            ins.Parameters.AddWithValue("$j", json);
            ins.ExecuteNonQuery();
        }
        var reviews = Path.Combine(dir, "reviews.db");
        using (var db = new SqliteConnection($"Data Source={reviews};Pooling=False"))
        {
            db.Open();
            Exec(db, "CREATE TABLE reviews(seq INTEGER PRIMARY KEY AUTOINCREMENT, archive_id TEXT NOT NULL UNIQUE, entry_json TEXT NOT NULL, page_hash TEXT); CREATE TABLE pages(hash TEXT PRIMARY KEY, body TEXT NOT NULL); PRAGMA user_version = 1;");
            var json = JsonSerializer.Serialize(new
            {
                archiveId = "rv-1", surfaceId = "plan", ownerProcessId = "p-1", emitterName = "claude", paneId = "%1", kind = "markdown",
                title = "Ship it?", outcome = "submitted", actionId = "approve", actionLabel = "Approve", values = new { comment = "yes" },
                data = new { markdown = "# Plan" }, cwd = "/w/app", askedAt = "2026-11-30T08:00:00Z", closedAt = "2026-11-30T08:05:00Z",
            });
            using var ins = db.CreateCommand();
            ins.CommandText = "INSERT INTO reviews(archive_id, entry_json) VALUES('rv-1', $j)";
            ins.Parameters.AddWithValue("$j", json);
            ins.ExecuteNonQuery();
        }
        return (notices, reviews);
    }

    private static PostLegacySources Sources(string notices, string reviews) =>
        new(notices, reviews, PostRpcHandler.LegacyProjectOf);

    [Fact]
    public void The_old_notices_and_closed_reviews_are_copied_once_and_the_old_files_left_unchanged()
    {
        var dir = Path.Combine(_root, "data");
        var (notices, reviews) = LegacyStores(dir);
        var before = (File.ReadAllBytes(notices), File.ReadAllBytes(reviews));
        var posts = Path.Combine(dir, "posts.db");

        var store = new PostStore(posts, _time, legacy: Sources(notices, reviews));
        Assert.False(store.IsLegacyMode);
        Assert.Equal(2, store.Count);
        var notice = store.Get("n-old")!;
        Assert.Equal("Built", notice.Title);
        Assert.Equal(Post.Open, notice.State);
        var review = store.Get("rv-1")!;
        Assert.Equal(Post.Answered, review.State);
        Assert.Equal("approve", review.Answer!.ActionId);
        Assert.Equal("yes", review.Answer.Values!.Value.GetProperty("comment").GetString());
        Assert.Equal("plan", review.AnswerThread);
        Assert.StartsWith("folder:", review.ProjectKey);
        Assert.True(SurfaceRpcHandler.IsArchived(review));
        // Copy, never move: the old files are byte for byte what they were.
        Assert.Equal(before.Item1, File.ReadAllBytes(notices));
        Assert.Equal(before.Item2, File.ReadAllBytes(reviews));

        // Once: a post dismissed after the import does not come back from notices.db on the next start.
        store.Dismiss(["n-old"], null);
        var reopened = new PostStore(posts, _time, legacy: Sources(notices, reviews));
        Assert.Null(reopened.Get("n-old"));
        Assert.NotNull(reopened.Get("rv-1"));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("written")]
    [InlineData("verified")]
    public void An_import_that_fails_part_way_leaves_the_old_stores_live_and_is_tried_again(string failAt)
    {
        var dir = Path.Combine(_root, "data-" + failAt);
        var (notices, reviews) = LegacyStores(dir);
        var posts = Path.Combine(dir, "posts.db");

        var store = new PostStore(posts, _time, legacy: Sources(notices, reviews),
            importStage: s => { if (s == failAt) throw new IOException("disk went away"); });
        // Running over notices.db, as the build before did: its notice is there, a new one lands there.
        Assert.True(store.IsLegacyMode);
        Assert.NotNull(store.Get("n-old"));
        var (added, _) = store.Add(new Post("", "folder:/w/app", "app", "update", "info", null, null, "New", null, null, [],
            new PostFrom("p-1", "claude", null), default, default, null, null));
        Assert.Contains(PostImport.ReadNotices(notices), p => p.Id == added.Id);
        // Nothing half-written in posts.db.
        using (var db = new SqliteConnection($"Data Source={posts};Pooling=False;Mode=ReadOnly"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM posts) + (SELECT COUNT(*) FROM meta)";
            Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
        }
        // reviews.db is untouched, so its entries are still there for the retry.
        Assert.Single(PostImport.ReadReviews(reviews).Reviews);

        // The next start imports it all, the notice posted in between included.
        var retried = new PostStore(posts, _time, legacy: Sources(notices, reviews));
        Assert.False(retried.IsLegacyMode);
        Assert.NotNull(retried.Get(added.Id));
        Assert.NotNull(retried.Get("rv-1"));
    }
}
