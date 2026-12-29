using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProgramQuestion;

/// <summary>
/// The Program Question / Edit protocols, driven from the spec (docs/protocols/program-question.md,
/// program-edit.md) the way a program drives them — one JSON line in, one out — against the daemon's service over a
/// private post store. Each test names the spec rule it holds. The window side answers through <c>post.answer</c>,
/// as the real window does; there is no answer method on the wire.
/// </summary>
public sealed class ProgramQuestionConformanceTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("pq");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
    private readonly HashSet<string> _live = ["p-a", "p-b"];
    private readonly Dictionary<int, ulong?> _pids = new();
    private readonly PostRpcHandler _posts;
    private readonly ProgramQuestionService _pq;
    private readonly ServerClient _window;
    private readonly MemoryStream _windowSink = new();

    public ProgramQuestionConformanceTests()
    {
        Directory.CreateDirectory(_root);
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home")));
        _posts = new PostRpcHandler(new PostStore(null, _time), projects)
        {
            DescribeProcess = pid => _live.Contains(pid) ? ("bash", null, null) : null,
        };
        _pq = new ProgramQuestionService(_posts, _time)
        {
            OwnerOf = t => t switch { "tok-a" => "p-a", "tok-b" => "p-b", _ => null },
            ProcessStart = pid => _pids.TryGetValue(pid, out var s) ? s : null,
        };
        _window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(_windowSink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(_window.TryDeclareWindow());
    }

    public void Dispose()
    {
        _pq.Dispose();
        _rootTemp.Dispose();
    }

    private int _id;

    private async Task<JsonElement> Call(PqConnection conn, string method, object? args = null, string token = "tok-a")
    {
        var node = JsonSerializer.SerializeToNode(args ?? new { })!.AsObject();
        if (token is not null) node["token"] = token;
        var line = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++_id, method, @params = node });
        var reply = await _pq.HandleLineAsync(conn, line, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(reply!).RootElement.Clone();
    }

    private static JsonElement Ok(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static (int Code, string Reason) Err(JsonElement reply)
    {
        var e = reply.GetProperty("error");
        return (e.GetProperty("code").GetInt32(), e.GetProperty("data").GetProperty("reason").GetString()!);
    }

    private static object Choice(string title = "Deploy where?", object? extra = null)
    {
        var node = JsonSerializer.SerializeToNode(new
        {
            title,
            app = "deploy",
            questions = new object[]
            {
                new { id = "env", kind = "choice", prompt = "Environment",
                    options = new object[] { new { id = "staging", label = "Staging" }, new { id = "prod", label = "Production" } } },
            },
        })!.AsObject();
        if (extra is not null)
            foreach (var kv in JsonSerializer.SerializeToNode(extra)!.AsObject().ToList())
                node[kv.Key] = kv.Value?.DeepClone();
        return node;
    }

    private Post PostOf(string roundId) => _posts.Store.List(filter: p => p.Round?.RoundId == roundId).Single();

    private async Task<JsonElement> Answer(string roundId, object payload)
    {
        _windowSink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(payload)!.AsObject();
        node["id"] = PostOf(roundId).Id;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(9, "post.answer", node))!;
        await _posts.HandleAsync("post.answer", _window, request, CancellationToken.None);
        var text = Encoding.UTF8.GetString(_windowSink.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).First(l => l.Contains("\"id\":9"))).RootElement.Clone();
    }

    // ---- Authentication ---------------------------------------------------------------------------------

    [Fact]
    public async Task EveryRequest_WithoutAKnownToken_IsBadToken()
    {
        var conn = new PqConnection();
        Assert.Equal((-32001, "bad-token"), Err(await Call(conn, "hello", token: null!)));
        Assert.Equal((-32001, "bad-token"), Err(await Call(conn, "question.ask", Choice(), token: "forged")));
        _live.Remove("p-a");
        // A revoked owner (its terminal ended) is the same as an unknown token.
        Assert.Equal((-32001, "bad-token"), Err(await Call(conn, "hello")));
    }

    [Fact]
    public async Task Hello_ListsBothProtocolsWithRevisionKindsAndLimits()
    {
        var h = Ok(await Call(new PqConnection(), "hello"));
        var q = h.GetProperty("protocols").GetProperty("question");
        Assert.Equal("0.1", q.GetProperty("revision").GetString());
        Assert.Contains("beagleterm.scale", q.GetProperty("kinds").EnumerateArray().Select(k => k.GetString()));
        Assert.Equal("file", h.GetProperty("protocols").GetProperty("edit").GetProperty("views")[0].GetString());
    }

    // A program reads a limit by the published name, so each limit the schema names is there and no lower than it says.
    [Theory]
    [InlineData("question")]
    [InlineData("edit")]
    public async Task Hello_CarriesEveryLimitThePublishedSchemaNames(string protocol)
    {
        using var schema = JsonDocument.Parse(System.IO.File.ReadAllText(SchemaPath()));
        var limits = Ok(await Call(new PqConnection(), "hello")).GetProperty("protocols").GetProperty(protocol).GetProperty("limits");
        var named = schema.RootElement.GetProperty("$defs").GetProperty("helloResult").GetProperty("properties").GetProperty("protocols")
            .GetProperty("properties").GetProperty(protocol).GetProperty("properties").GetProperty("limits").GetProperty("properties");
        Assert.NotEmpty(named.EnumerateObject());
        foreach (var limit in named.EnumerateObject())
        {
            Assert.True(limits.TryGetProperty(limit.Name, out var sent), $"{protocol}: no {limit.Name}");
            if (limit.Value.TryGetProperty("minimum", out var least))
                Assert.True(sent.GetInt32() >= least.GetInt32(), $"{protocol}.{limit.Name}: {sent} is below {least}");
        }
    }

    private static string SchemaPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "protocols", "program-question.schema.json");
            if (System.IO.File.Exists(path)) return path;
        }
        throw new FileNotFoundException("docs/protocols/program-question.schema.json is not above the test directory");
    }

    [Fact]
    public async Task UnknownMethod_IsMethodNotFound_AndThereIsNoAnswerMethod()
    {
        var conn = new PqConnection();
        foreach (var m in new[] { "question.answer", "question.dismiss", "nope" })
            Assert.Equal(-32601, (await Call(conn, m)).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task BadJson_IsParseError_AndANotificationGetsNoReply()
    {
        var conn = new PqConnection();
        var reply = JsonDocument.Parse((await _pq.HandleLineAsync(conn, "{not json", CancellationToken.None))!).RootElement;
        Assert.Equal(-32700, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Null(await _pq.HandleLineAsync(conn, """{"jsonrpc":"2.0","method":"hello","params":{"token":"tok-a"}}""", CancellationToken.None));
    }

    // ---- Validation and limits --------------------------------------------------------------------------

    [Fact]
    public async Task Ask_IsValidatedWhole_AndAnInvalidOneChangesNothing()
    {
        var conn = new PqConnection();
        // A length limit is a size refusal (too-large); a malformed value is bad-request. Both are -32602.
        Assert.Equal((-32602, "too-large"), Err(await Call(conn, "question.ask", Choice(new string('x', 201)))));
        Assert.Equal((-32602, "unsupported-kind"), Err(await Call(conn, "question.ask", new
        {
            title = "T", questions = new object[] { new { id = "a", kind = "secret" } },
        })));
        Assert.Equal((-32602, "too-large"), Err(await Call(conn, "question.ask", Choice(extra: new { body = new string('b', 16385) }))));
        Assert.Equal((-32602, "bad-request"), Err(await Call(conn, "question.ask", Choice(extra: new { title = "bad\nline" }))));
        Assert.Empty(_posts.Store.List());
    }

    [Fact]
    public async Task OpenRounds_AreLimitedPerToken_WithRetryAfter()
    {
        var conn = new PqConnection();
        for (var i = 0; i < ProgramQuestionService.MaxOpenRounds; i++) Ok(await Call(conn, "question.ask", Choice()));
        var refused = await Call(conn, "question.ask", Choice());
        Assert.Equal((-32005, "rate-limited"), Err(refused));
        Assert.True(refused.GetProperty("error").GetProperty("data").GetProperty("retryAfter").GetInt32() > 0);
        // Another terminal's token has its own allowance.
        Ok(await Call(conn, "question.ask", Choice(), token: "tok-b"));
    }

    [Fact]
    public async Task AnOversizedMessage_IsTooLarge()
    {
        var reply = await _pq.HandleLineAsync(new PqConnection(), new string(' ', ProgramQuestionService.MaxMessageBytes + 1), CancellationToken.None);
        Assert.Contains("too-large", reply);
    }

    // ---- The round and its answer -----------------------------------------------------------------------

    [Fact]
    public async Task Ask_ReturnsAnOpenRound_WithARandomIdOfAtLeast96Bits()
    {
        var r = Ok(await Call(new PqConnection(), "question.ask", Choice()));
        var id = r.GetProperty("id").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{16,64}$", id);
        Assert.True(id.Length - 2 >= 16, "≥96 bits of base64url");
        Assert.Equal("open", r.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("closedAt").ValueKind);
        var post = PostOf(id);
        Assert.Equal("p-a", post.From.ProcessId); // attributed to the VERIFIED terminal; app is only a claim
        Assert.Equal("deploy", post.Round!.App);
    }

    [Fact]
    public async Task TheWindowsAnswer_ClosesTheRound_AndEveryWaitGetsTheSameOutcome()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        var waiting = Call(conn, "question.wait", new { id });
        Assert.False(waiting.IsCompleted);
        Ok(await Answer(id, new { answers = new { env = new { choices = new[] { "prod" } } } }));
        var first = Ok(await waiting);
        Assert.Equal("answered", first.GetProperty("state").GetString());
        Assert.Equal("prod", first.GetProperty("answer").GetProperty("questions").GetProperty("env").GetProperty("choices")[0].GetString());
        // Idempotent: again, from another connection, still the same outcome.
        var again = Ok(await Call(new PqConnection(), "question.wait", new { id, timeout = 0 }));
        Assert.Equal(first.GetProperty("answer").GetRawText(), again.GetProperty("answer").GetRawText());
        // Answered once.
        Assert.True((await Answer(id, new { answers = new { env = new { choices = new[] { "staging" } } } })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task AnAnswerThatDoesNotFit_IsRefused_AndTheRoundStaysOpen()
    {
        var id = Ok(await Call(new PqConnection(), "question.ask", Choice())).GetProperty("id").GetString()!;
        Assert.True((await Answer(id, new { answers = new { env = new { choices = new[] { "staging", "prod" } } } })).TryGetProperty("error", out _));
        Assert.True((await Answer(id, new { answers = new { env = new { choices = new[] { "moon" } } } })).TryGetProperty("error", out _));
        Assert.Equal("open", RoundState.Of(PostOf(id)));
    }

    [Fact]
    public async Task Wait_OnAnotherTokensRound_IsNotFound_AsIfItNeverExisted()
    {
        var id = Ok(await Call(new PqConnection(), "question.ask", Choice())).GetProperty("id").GetString()!;
        Assert.Equal((-32004, "not-found"), Err(await Call(new PqConnection(), "question.wait", new { id, timeout = 0 }, token: "tok-b")));
        Assert.Equal((-32004, "not-found"), Err(await Call(new PqConnection(), "question.wait", new { id = "q_neverexistedxxxxx", timeout = 0 })));
    }

    [Fact]
    public async Task Wait_TimesOutOpen()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        var waiting = Call(conn, "question.wait", new { id, timeout = 30 });
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("open", Ok(await waiting).GetProperty("state").GetString());
    }

    // ---- Lifecycle table --------------------------------------------------------------------------------

    [Fact]
    public async Task Withdraw_ClosesWithItsReason_AndOnAClosedRoundOnlyReturnsItsState()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        var w = Ok(await Call(conn, "question.withdraw", new { id, reason = "Answered at the prompt" }));
        Assert.Equal("withdrawn", w.GetProperty("state").GetString());
        Assert.Equal("Answered at the prompt", w.GetProperty("reason").GetString());
        Assert.Equal("withdrawn", Ok(await Call(conn, "question.withdraw", new { id })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task TheUserDismissing_IsDismissed_NotAnAnswer()
    {
        var id = Ok(await Call(new PqConnection(), "question.ask", Choice())).GetProperty("id").GetString()!;
        _posts.Store.Dismiss([PostOf(id).Id], null);
        var r = Ok(await Call(new PqConnection(), "question.wait", new { id, timeout = 0 }));
        Assert.Equal("dismissed", r.GetProperty("state").GetString());
        Assert.False(r.TryGetProperty("answer", out _));
    }

    [Fact]
    public async Task Expiry_ClosesExpired_AndTheTerminalDoesNotApplyTheDefault()
    {
        var conn = new PqConnection();
        var r = Ok(await Call(conn, "question.ask", Choice(extra: new
        {
            expires = 60,
            questions = new object[]
            {
                new { id = "env", kind = "choice", @default = new[] { "staging" },
                    options = new object[] { new { id = "staging", label = "Staging" }, new { id = "prod", label = "Production" } } },
            },
        })));
        Assert.NotEqual(JsonValueKind.Null, r.GetProperty("expiresAt").ValueKind);
        var id = r.GetProperty("id").GetString()!;
        _time.Advance(TimeSpan.FromSeconds(61));
        _pq.Sweep();
        var after = Ok(await Call(conn, "question.wait", new { id, timeout = 0 }));
        Assert.Equal("expired", after.GetProperty("state").GetString());
        Assert.False(after.TryGetProperty("answer", out _));
    }

    [Fact]
    public async Task TheBoundConnectionClosing_ClosesOwnerGone()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        _pq.ConnectionClosed(conn);
        Assert.Equal("owner-gone", Ok(await Call(new PqConnection(), "question.wait", new { id, timeout = 0 })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task AProcessBoundRound_OutlivesItsConnection_UntilThatProcessEndsOrItsPidIsReused()
    {
        _pids[4242] = 100;
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice(extra: new { bind = "process", pid = 4242 }))).GetProperty("id").GetString()!;
        _pq.ConnectionClosed(conn);
        _pq.Sweep();
        Assert.Equal("open", RoundState.Of(PostOf(id)));
        _pids[4242] = 999; // same pid, a different process
        _pq.Sweep();
        Assert.Equal("owner-gone", RoundState.Of(PostOf(id)));
    }

    [Fact]
    public async Task ThePseudoTerminalEnding_ClosesItsRoundsOwnerGone()
    {
        var id = Ok(await Call(new PqConnection(), "question.ask", Choice(extra: new { bind = "process", pid = 1 }))).GetProperty("id").GetString()!;
        _pids[1] = 1;
        _posts.Delivery.OwnerGone("p-a");
        Assert.Equal("owner-gone", RoundState.Of(PostOf(id)));
    }

    /// <summary>bctl asks from a shell the agent ran it in; that shell ends at once, and the agent is who waits.</summary>
    [Fact]
    public async Task ARoundTheAgentAsked_StaysWhileItsTerminalRuns_AndThenWhileItsQuestionsAreKept()
    {
        var kept = new HashSet<string>();
        _posts.Delivery.AwaitsResume = kept.Contains;
        _pq.AgentAsking = (_, asker) => asker == 501 ? 500 : null;
        _pids[500] = 1; _pids[501] = 1; _pids[777] = 1;
        async Task<string> Ask(int pid) =>
            Ok(await Call(new PqConnection(), "question.ask", Choice(extra: new { bind = "process", pid }))).GetProperty("id").GetString()!;
        var (agents, scripts) = (await Ask(501), await Ask(777));
        Assert.Equal((500, true), (PostOf(agents).Round!.Pid, PostOf(agents).OfAgent));
        Assert.Equal((777, false), (PostOf(scripts).Round!.Pid, PostOf(scripts).OfAgent));

        _pids.Clear();
        _pq.Sweep();
        Assert.Equal("open", RoundState.Of(PostOf(agents)));
        Assert.Equal("owner-gone", RoundState.Of(PostOf(scripts)));

        // The terminal is gone, and this looks before anybody was told: its end is told first (ConversationFollow.KeepAsked).
        _posts.Delivery.Ended = pid => kept.Add(pid);
        _live.Remove("p-a");
        _pq.Sweep();
        Assert.Equal("open", RoundState.Of(PostOf(agents)));

        _posts.Delivery.Ended = null;
        kept.Clear();
        _pq.Sweep();
        Assert.Equal("owner-gone", RoundState.Of(PostOf(agents)));
    }

    /// <summary>Its questions stay open after an agent has quit to its shell; the next agent there is not refused for them.</summary>
    [Fact]
    public async Task RoundsOfAnAgentThatQuit_StayOpen_AndLeaveTheNextOneItsPlaces()
    {
        _pq.AgentAsking = (_, asker) => asker;
        _pids[500] = 1; _pids[600] = 1;
        async Task<JsonElement> Ask(int pid) => await Call(new PqConnection(), "question.ask", Choice(extra: new { bind = "process", pid }));
        for (var i = 0; i < ProgramQuestionService.MaxOpenRounds; i++) Ok(await Ask(500));
        Assert.Equal((-32005, "rate-limited"), Err(await Ask(600)));

        _pids.Remove(500);
        for (var i = 0; i < ProgramQuestionService.MaxOpenRounds; i++) Ok(await Ask(600));
        Assert.Equal((-32005, "rate-limited"), Err(await Ask(600)));
        _pq.Sweep();
        Assert.Equal(2 * ProgramQuestionService.MaxOpenRounds, _posts.Store.List(filter: PostStore.StillWaits).Count);
    }

    /// <summary>The user forgets the project of an open round: whoever waits on it hears that it is over, then and afterwards.</summary>
    [Fact]
    public async Task ForgettingARound_EndsTheWaitOnIt()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        var waiting = Call(conn, "question.wait", new { id });
        Assert.False(waiting.IsCompleted);

        Assert.Equal(1, _posts.Store.Forget([PostOf(id).Id]));

        Assert.Equal("dismissed", Ok(await waiting).GetProperty("state").GetString());
    }

    [Fact]
    public async Task TheSameKey_UpdatesTheOpenRoundInPlace_ButNeverAnotherOwnersOrAClosedOne()
    {
        var conn = new PqConnection();
        var first = Ok(await Call(conn, "question.ask", Choice("First", new { key = "deploy-target" })));
        var waiting = Call(conn, "question.wait", new { id = first.GetProperty("id").GetString() });
        var second = Ok(await Call(conn, "question.ask", Choice("Second", new { key = "deploy-target" })));
        Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        Assert.Equal(first.GetProperty("createdAt").GetString(), second.GetProperty("createdAt").GetString());
        Assert.Equal("Second", PostOf(second.GetProperty("id").GetString()!).Title);
        Assert.False(waiting.IsCompleted, "outstanding waits are kept across an update");
        var other = Ok(await Call(conn, "question.ask", Choice("Theirs", new { key = "deploy-target" }), token: "tok-b"));
        Assert.NotEqual(first.GetProperty("id").GetString(), other.GetProperty("id").GetString());
        await Call(conn, "question.withdraw", new { id = first.GetProperty("id").GetString() });
        await waiting;
        var fresh = Ok(await Call(conn, "question.ask", Choice("Third", new { key = "deploy-target" })));
        Assert.NotEqual(first.GetProperty("id").GetString(), fresh.GetProperty("id").GetString());
    }

    /// <summary>What the user put away was the question they saw: another one under its key is new to them, the same one again is not.</summary>
    [Fact]
    public async Task TheSameKey_WithAnotherQuestion_IsNewToTheUser()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice("First", new { key = "deploy-target" }))).GetProperty("id").GetString()!;
        _posts.Store.MarkRead([PostOf(id).Id], null, clear: true);
        Ok(await Call(conn, "question.ask", Choice("First", new { key = "deploy-target" })));
        Assert.True(_posts.Store.Cleared(PostOf(id)));
        Ok(await Call(conn, "question.ask", Choice("Second", new { key = "deploy-target" })));
        Assert.False(_posts.Store.Cleared(PostOf(id)));
        Assert.Null(PostOf(id).ReadAt);
    }

    /// <summary>tests/Statewalk/models/post-clear-race.kdl: a clear names the version it was pressed on. The same question again is the same one.</summary>
    [Fact]
    public async Task TheSameKey_WithAnotherQuestion_IsAnotherVersion()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "question.ask", Choice("First", new { key = "deploy-target" }))).GetProperty("id").GetString()!;
        var shown = PostOf(id).PostedAt!.Value;
        Ok(await Call(conn, "question.ask", Choice("First", new { key = "deploy-target" })));
        Assert.True(PostStore.IsVersion(PostOf(id), shown));
        _time.Advance(TimeSpan.FromSeconds(1));
        Ok(await Call(conn, "question.ask", Choice("Second", new { key = "deploy-target" })));
        Assert.False(PostStore.IsVersion(PostOf(id), shown));
    }

    [Fact]
    public async Task List_HasOpenRoundsAndRecentClosedOnes_OfThisTokenOnly()
    {
        var conn = new PqConnection();
        var a = Ok(await Call(conn, "question.ask", Choice())).GetProperty("id").GetString()!;
        await Call(conn, "question.withdraw", new { id = a });
        Ok(await Call(conn, "question.ask", Choice()));
        Ok(await Call(conn, "question.ask", Choice(), token: "tok-b"));
        var rounds = Ok(await Call(conn, "question.list")).GetProperty("rounds").EnumerateArray().ToList();
        Assert.Equal(2, rounds.Count);
        Assert.Equal("open", rounds[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task AskWithWait_HoldsTheReplyUntilTheRoundCloses()
    {
        var conn = new PqConnection();
        var asking = Call(conn, "question.ask", Choice(extra: new { wait = true }));
        // The round exists before the reply is held: ask creates it, then waits.
        var id = _posts.Store.List(filter: p => p.Round is not null).Single().Round!.RoundId;
        Assert.False(asking.IsCompleted);
        Ok(await Answer(id, new { answers = new { env = new { choices = new[] { "staging" } } } }));
        Assert.Equal("answered", Ok(await asking).GetProperty("state").GetString());
    }

    [Fact]
    public async Task AChoiceWithFreeText_TakesTheUsersWords_WithAnOptionOrAlone()
    {
        var conn = new PqConnection();
        foreach (var choices in new[] { new[] { "staging" }, [] })
        {
            var asked = Ok(await Call(conn, "question.ask", new
            {
                title = "Deploy where?",
                questions = new[] { new { id = "env", kind = "choice", freeText = true, options = new[] { new { id = "staging", label = "Staging" }, new { id = "prod", label = "Production" } } } },
            }));
            var id = asked.GetProperty("id").GetString()!;
            Ok(await Answer(id, new { answers = new { env = new { choices, text = "after lunch" } } }));
            var got = Ok(await Call(conn, "question.wait", new { id, timeout = 5 })).GetProperty("answer").GetProperty("questions").GetProperty("env");
            Assert.Equal(choices, got.GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
            Assert.Equal("after lunch", got.GetProperty("text").GetString());
        }
    }

    // ---- Edit -------------------------------------------------------------------------------------------

    private string File(string name, string content)
    {
        var path = Path.Combine(_root, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task OpenEdits_HaveTheirOwnLimit_SoAToolCanOpenEveryChangedFile()
    {
        var conn = new PqConnection();
        for (var i = 0; i < ProgramQuestionService.MaxOpenEdits; i++)
            Ok(await Call(conn, "edit.request", new { path = File($"f{i}.md", "x\n"), title = "Edit" }));
        Assert.Equal((-32005, "rate-limited"), Err(await Call(conn, "edit.request", new { path = File("more.md", "x\n"), title = "Edit" })));
        // Edits leave the questions their own allowance.
        Ok(await Call(conn, "question.ask", Choice()));
    }

    [Fact]
    public async Task EditRequest_NeedsATitleAndAnAbsoluteExistingTextFile()
    {
        var conn = new PqConnection();
        var path = File("plan.md", "# plan\n");
        Assert.Equal("bad-request", Err(await Call(conn, "edit.request", new { path })).Reason);
        Assert.Equal("bad-request", Err(await Call(conn, "edit.request", new { path = "plan.md", title = "Edit" })).Reason);
        Assert.Equal("not-found", Err(await Call(conn, "edit.request", new { path = Path.Combine(_root, "missing.md"), title = "Edit" })).Reason);
        var bin = Path.Combine(_root, "bin.dat");
        System.IO.File.WriteAllBytes(bin, [0x41, 0x00, 0x42]);
        Assert.Equal((-32008, "binary"), Err(await Call(conn, "edit.request", new { path = bin, title = "Edit" })));
        if (!OperatingSystem.IsWindows())
            Assert.Equal((-32007, "not-permitted"), Err(await Call(conn, "edit.request", new { path = _root, title = "Edit" })));
    }

    [Fact]
    public async Task EditRequest_WithAStaleBaseHash_IsConflict_CarryingTheCurrentHash()
    {
        var path = File("COMMIT_EDITMSG", "fix\n");
        var reply = await Call(new PqConnection(), "edit.request", new { path, title = "Commit message", baseHash = new string('0', 64) });
        Assert.Equal((-32009, "conflict"), Err(reply));
        Assert.Equal(EditFiles.HashOf(Encoding.UTF8.GetBytes("fix\n")),
            reply.GetProperty("error").GetProperty("data").GetProperty("hash").GetString());
    }

    [Fact]
    public async Task Edit_SavedReportsWhatIsOnDisk_WithInlineContent()
    {
        var conn = new PqConnection();
        var path = File("COMMIT_EDITMSG", "fix\n");
        var round = Ok(await Call(conn, "edit.request", new { path, title = "Commit message", inline = true }));
        var id = round.GetProperty("id").GetString()!;
        Assert.StartsWith("e_", id);
        Assert.Equal(Path.GetFullPath(path), PostOf(id).Round!.Path);
        System.IO.File.WriteAllText(path, "fix: the thing\n"); // the editor saved
        Ok(await Answer(id, new { edit = new { outcome = "saved", hash = "whatever the window says" } }));
        var r = Ok(await Call(conn, "edit.wait", new { id, timeout = 0 }));
        Assert.Equal("saved", r.GetProperty("state").GetString());
        Assert.Equal(EditFiles.HashOf(Encoding.UTF8.GetBytes("fix: the thing\n")), r.GetProperty("hash").GetString());
        Assert.Equal(15, r.GetProperty("bytes").GetInt32());
        Assert.Equal("fix: the thing\n", r.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Edit_ClosedOverAConflict_IsConflict_CarryingTheHashOnDiskNow_NotTheWindowsWord()
    {
        var conn = new PqConnection();
        var path = File("plan.md", "mine\n");
        var id = Ok(await Call(conn, "edit.request", new { path, title = "Plan", inline = true })).GetProperty("id").GetString()!;
        System.IO.File.WriteAllText(path, "someone else's\n"); // changed underneath; the user did not overwrite
        Ok(await Answer(id, new { edit = new { outcome = "conflict", hash = "not this" } }));
        var r = Ok(await Call(conn, "edit.wait", new { id, timeout = 0 }));
        Assert.Equal("conflict", r.GetProperty("state").GetString());
        Assert.Equal(EditFiles.HashOf(Encoding.UTF8.GetBytes("someone else's\n")), r.GetProperty("hash").GetString());
        // A conflict is not a save: nothing of the file is handed over, inline or not.
        Assert.False(r.TryGetProperty("content", out _));
        Assert.False(r.TryGetProperty("bytes", out _));
    }

    [Fact]
    public async Task Edit_DismissedOrClosedUnsaved_IsCancelled()
    {
        var conn = new PqConnection();
        var a = Ok(await Call(conn, "edit.request", new { path = File("a.txt", "a"), title = "A" })).GetProperty("id").GetString()!;
        Ok(await Answer(a, new { edit = new { outcome = "cancelled" } }));
        Assert.Equal("cancelled", Ok(await Call(conn, "edit.wait", new { id = a, timeout = 0 })).GetProperty("state").GetString());
        var b = Ok(await Call(conn, "edit.request", new { path = File("b.txt", "b"), title = "B" })).GetProperty("id").GetString()!;
        _posts.Store.Dismiss([PostOf(b).Id], null);
        Assert.Equal("cancelled", Ok(await Call(conn, "edit.wait", new { id = b, timeout = 0 })).GetProperty("state").GetString());
    }

    [Fact]
    public async Task EditOpen_IsAnOffer_ThatReadsNothing_AndReturnsOnlyAnId()
    {
        var conn = new PqConnection();
        var r = Ok(await Call(conn, "edit.open", new { path = File("x.cs", "class X {}"), line = 3 }));
        var id = r.GetProperty("id").GetString()!;
        Assert.Single(r.EnumerateObject());
        var post = PostOf(id);
        Assert.Equal(PostRound.OfferKind, post.Round!.Protocol);
        Assert.Equal(3, post.Round.Line);
        Assert.Null(post.Round.BaseHash);
        Assert.Equal("bad-request", Err(await Call(conn, "edit.open", new { path = File("y.cs", ""), view = "diff" })).Reason);
    }

    // ---- Diff offers ------------------------------------------------------------------------------------

    private async Task<JsonElement> WindowCall(string method, object payload)
    {
        _windowSink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(9, method, payload))!;
        await _posts.HandleAsync(method, _window, request, CancellationToken.None);
        var text = Encoding.UTF8.GetString(_windowSink.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).First(l => l.Contains("\"id\":9"))).RootElement.Clone();
    }

    private static string? WindowReason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    [Fact]
    public async Task Hello_ListsTheDiffView_AndPathAlways()
    {
        var edit = Ok(await Call(new PqConnection(), "hello")).GetProperty("protocols").GetProperty("edit");
        Assert.Contains("diff", edit.GetProperty("views").EnumerateArray().Select(v => v.GetString()));
        var against = edit.GetProperty("diffAgainst").EnumerateArray().Select(v => v.GetString()).ToArray();
        Assert.Contains("path", against);
        Assert.Equal(EditDiff.GitAvailable, against.Contains("git"));
    }

    [Fact]
    public async Task EditOpen_DiffAgainstAPath_ReadsBothSidesOnlyWhenTheWindowOpensIt()
    {
        var conn = new PqConnection();
        var before = File("before.txt", "one\ntwo\n");
        var after = File("after.txt", "one\n2\n");
        var id = Ok(await Call(conn, "edit.open", new { path = after, view = "diff", against = new { path = before }, title = "Proposed" }))
            .GetProperty("id").GetString()!;
        var round = PostOf(id).Round!;
        Assert.Equal(("diff", Path.GetFullPath(before)), (round.View, round.AgainstPath));
        // What the user sees is what is on disk when they open it, not when it was offered.
        System.IO.File.WriteAllText(after, "one\nTWO\n");
        var diff = Ok(await WindowCall("post.roundDiff", new { id = PostOf(id).Id }));
        Assert.Equal("one\ntwo\n", diff.GetProperty("left").GetProperty("content").GetString());
        Assert.Equal("one\nTWO\n", diff.GetProperty("right").GetProperty("content").GetString());
        Assert.Equal(Path.GetFullPath(before), diff.GetProperty("left").GetProperty("label").GetString());
        // The other side is checked as the file is: gone since is refused, never read around.
        System.IO.File.Delete(before);
        Assert.Equal("not-found", WindowReason(await WindowCall("post.roundDiff", new { id = PostOf(id).Id })));
    }

    [Fact]
    public async Task EditOpen_DiffNeedsExactlyOneValidAgainst()
    {
        var conn = new PqConnection();
        var path = File("z.txt", "z");
        async Task<string> Reason(object args) => Err(await Call(conn, "edit.open", args)).Reason;
        Assert.Equal("bad-request", await Reason(new { path, view = "diff", against = new { path, git = "HEAD" } }));
        Assert.Equal("bad-request", await Reason(new { path, view = "diff", against = new { } }));
        Assert.Equal("bad-request", await Reason(new { path, against = new { path } })); // against without view: diff
        Assert.Equal("bad-request", await Reason(new { path, view = "split" }));
        Assert.Equal("not-found", await Reason(new { path, view = "diff", against = new { path = Path.Combine(_root, "nope.txt") } }));
        // A revision is one name: never an option, a range, or a path of its own.
        foreach (var rev in new[] { "--output=/tmp/x", "main..HEAD", "HEAD:../secret", "HEAD x", "" })
            Assert.Equal("bad-request", await Reason(new { path, view = "diff", against = new { git = rev } }));
    }

    [Fact]
    public async Task RoundDiff_IsTheWindowsOnly_AndOnlyForADiffOffer()
    {
        var conn = new PqConnection();
        var id = Ok(await Call(conn, "edit.open", new { path = File("f.txt", "f") })).GetProperty("id").GetString()!;
        Assert.Equal("not-a-diff", WindowReason(await WindowCall("post.roundDiff", new { id = PostOf(id).Id })));
        Assert.Equal("not-found", WindowReason(await WindowCall("post.roundDiff", new { id = "nope" })));
        var sink = new MemoryStream();
        var agent = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(9, "post.roundDiff", new { id = PostOf(id).Id }))!;
        await _posts.HandleAsync("post.roundDiff", agent, request, CancellationToken.None);
        Assert.Contains("window-only", Encoding.UTF8.GetString(sink.ToArray()));
    }

    [Fact]
    public async Task EditOpen_DiffAgainstAGitRevision_ReadsThatRevisionWithoutChangingTheRepository()
    {
        if (!EditDiff.GitAvailable) return; // hello does not list git here, and an against.git is refused (above)
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        async Task Git(params string[] args)
        {
            var all = new List<string> { "-C", repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false" };
            all.AddRange(args);
            var (_, err, code) = await BeagleTerm.Utilities.ProcessRunner.RunAsync("git", all, CancellationToken.None, timeout: TimeSpan.FromSeconds(30));
            Assert.True(code == 0, $"git {string.Join(' ', args)}: {err}");
        }
        await Git("init", "-q");
        var file = Path.Combine(repo, "plan.md");
        System.IO.File.WriteAllText(file, "v1\n");
        await Git("add", "plan.md");
        await Git("commit", "-q", "-m", "one");
        System.IO.File.WriteAllText(file, "v2\n");
        var added = Path.Combine(repo, "new.md");
        System.IO.File.WriteAllText(added, "fresh\n");
        var index = System.IO.File.ReadAllBytes(Path.Combine(repo, ".git", "index"));

        var conn = new PqConnection();
        var id = Ok(await Call(conn, "edit.open", new { path = file, view = "diff", against = new { git = "HEAD" } })).GetProperty("id").GetString()!;
        var diff = Ok(await WindowCall("post.roundDiff", new { id = PostOf(id).Id }));
        Assert.Equal("v1\n", diff.GetProperty("left").GetProperty("content").GetString());
        Assert.Equal("plan.md @ HEAD", diff.GetProperty("left").GetProperty("label").GetString());
        Assert.Equal("v2\n", diff.GetProperty("right").GetProperty("content").GetString());

        // Not in that revision: the other side is empty (added), not an error.
        var nid = Ok(await Call(conn, "edit.open", new { path = added, view = "diff", against = new { git = "HEAD" } })).GetProperty("id").GetString()!;
        var ndiff = Ok(await WindowCall("post.roundDiff", new { id = PostOf(nid).Id }));
        Assert.True(ndiff.GetProperty("left").GetProperty("missing").GetBoolean());
        Assert.False(ndiff.GetProperty("left").TryGetProperty("content", out var absent) && absent.ValueKind != JsonValueKind.Null);
        Assert.False(diff.GetProperty("left").GetProperty("missing").GetBoolean());

        // A revision the repository does not have is the program's mistake.
        var bid = Ok(await Call(conn, "edit.open", new { path = file, view = "diff", against = new { git = "no-such-branch" } })).GetProperty("id").GetString()!;
        Assert.Equal("not-found", WindowReason(await WindowCall("post.roundDiff", new { id = PostOf(bid).Id })));

        Assert.Equal(index, System.IO.File.ReadAllBytes(Path.Combine(repo, ".git", "index")));
    }
}

/// <summary>The endpoint itself: line framing over a real Unix socket, and a connection's end closing its rounds.</summary>
public sealed class ProgramQuestionListenerTests
{
    [Fact]
    public async Task OverTheSocket_HelloAnswers_AndClosingTheConnectionEndsItsRounds()
    {
        if (OperatingSystem.IsWindows()) return; // the pipe transport is the same ServeAsync over a NamedPipeServerStream
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var dir = ShortSocketDir.Create("pql"); // it binds pq.sock
        var home = dir.File("home");
        var posts = new PostRpcHandler(new PostStore(null, time),
            new ProjectRpcHandler(new ProjectRegistry(null, time, home: home)))
        { DescribeProcess = pid => pid == "p-a" ? ("bash", null, null) : null };
        using var pq = new ProgramQuestionService(posts, time) { OwnerOf = t => t == "tok-a" ? "p-a" : null };
        var endpoint = dir.File("pq.sock");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = posts.RoundChanged;
        posts.RoundChanged = p => { heard?.Invoke(p); if (RoundState.IsClosed(p)) closed.TrySetResult(); };
        await using var listener = new ProgramQuestionListener(pq, endpoint);
        await listener.StartAsync(CancellationToken.None);

        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(endpoint));
            await using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            async Task<JsonElement> Send(string line)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
                var reply = await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
                return JsonDocument.Parse(reply!).RootElement.Clone();
            }
            var hello = await Send("""{"jsonrpc":"2.0","id":1,"method":"hello","params":{"token":"tok-a"}}""");
            Assert.Equal("0.1", hello.GetProperty("result").GetProperty("protocols").GetProperty("question").GetProperty("revision").GetString());
            var ask = await Send("""{"jsonrpc":"2.0","id":2,"method":"question.ask","params":{"token":"tok-a","title":"Q?","questions":[{"id":"a","kind":"text"}]}}""");
            Assert.Equal("open", ask.GetProperty("result").GetProperty("state").GetString());
        }
        await closed.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("owner-gone", RoundState.Of(posts.Store.List(filter: p => p.Round is not null).Single()));
    }

    /// <summary>A server that takes long to end closes this beside the next server, which has bound the path by then.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closed_ItDeletesItsPath_UnlessThatIsAnotherServersByNow(bool another)
    {
        if (OperatingSystem.IsWindows()) return; // a pipe leaves no file
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var dir = ShortSocketDir.Create("pql");
        var posts = new PostRpcHandler(new PostStore(null, time), new ProjectRpcHandler(new ProjectRegistry(null, time, home: dir.File("home"))));
        using var pq = new ProgramQuestionService(posts, time);
        var listener = new ProgramQuestionListener(pq, dir.File("pq.sock"));
        await listener.StartAsync(CancellationToken.None);

        await (another ? listener.LeaveAsync() : listener.DisposeAsync());

        Assert.Equal(another, File.Exists(dir.File("pq.sock")));
    }
}
