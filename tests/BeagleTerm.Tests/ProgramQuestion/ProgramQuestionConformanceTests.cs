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
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-pq-" + Guid.NewGuid().ToString("N")[..12]);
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
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
        Assert.True(q.GetProperty("limits").GetProperty("messageBytes").GetInt32() >= 65536);
        Assert.Equal("file", h.GetProperty("protocols").GetProperty("edit").GetProperty("views")[0].GetString());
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

    // ---- Edit -------------------------------------------------------------------------------------------

    private string File(string name, string content)
    {
        var path = Path.Combine(_root, name);
        System.IO.File.WriteAllText(path, content);
        return path;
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
}

/// <summary>The endpoint itself: line framing over a real Unix socket, and a connection's end closing its rounds.</summary>
public sealed class ProgramQuestionListenerTests
{
    [Fact]
    public async Task OverTheSocket_HelloAnswers_AndClosingTheConnectionEndsItsRounds()
    {
        if (OperatingSystem.IsWindows()) return; // the pipe transport is the same ServeAsync over a NamedPipeServerStream
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var home = Path.Combine(Path.GetTempPath(), "bt-pql-" + Guid.NewGuid().ToString("N")[..8]);
        var posts = new PostRpcHandler(new PostStore(null, time),
            new ProjectRpcHandler(new ProjectRegistry(null, time, home: home)))
        { DescribeProcess = pid => pid == "p-a" ? ("bash", null, null) : null };
        using var pq = new ProgramQuestionService(posts, time) { OwnerOf = t => t == "tok-a" ? "p-a" : null };
        var endpoint = Path.Combine(Path.GetTempPath(), $"pq-{Guid.NewGuid().ToString("N")[..8]}.sock");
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
        try { Directory.Delete(home, true); } catch (IOException) { }
    }
}
