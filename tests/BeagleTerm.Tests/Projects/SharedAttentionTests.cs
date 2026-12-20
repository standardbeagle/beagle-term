using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// The shared model of what waits on the user (docs/design/shared-attention.md): a question is ONE daemon record that
/// every client renders. The first answer wins — from the desktop window, another window, or the phone through the web
/// host — and every later answer is told where it was settled instead of failing; the record says which client
/// settled it; and every change is announced on a revisioned feed, so a client that lost a frame knows to list again.
/// </summary>
public sealed class SharedAttentionTests : IDisposable
{
    private readonly string _root;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private const string Agent = "p-agent";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    public SharedAttentionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "bt-attention-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path.Combine(_root, "app", ".git"));
        File.WriteAllText(Path.Combine(_root, "app", ".git", "HEAD"), "ref: refs/heads/main\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Cwd => Path.Combine(_root, "app");

    private sealed record Peer(ServerClient Client, MemoryStream Sink, string? Token);

    private sealed record Rig(PostRpcHandler Handler, Peer Desktop, Peer Desktop2, Peer Phone, Peer Agent);

    private static Peer NewPeer(WindowOrigin? window = null, string? token = null)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window is { } origin) Assert.True(client.TryDeclareWindow(origin));
        return new Peer(client, sink, token);
    }

    private Rig NewRig()
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home")));
        var h = new PostRpcHandler(new PostStore(null, _time), projects)
        {
            DescribeProcess = pid => pid == Agent ? ("claude · app", "claude", Cwd) : null,
        };
        h.MailReply = (_, _, _, _, _) => Task.FromResult(true);
        return new Rig(h, NewPeer(WindowOrigin.Local), NewPeer(WindowOrigin.Local), NewPeer(WindowOrigin.Remote),
            NewPeer(token: ProcessTokens.Issue(Agent)));
    }

    private static int _seq = 100;

    private static async Task<JsonElement> CallAsync(Rig rig, Peer peer, string method, object args)
    {
        var id = Interlocked.Increment(ref _seq);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (peer.Token is not null) node[ProcessTokens.Param] = peer.Token;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        await rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        return Lines(peer).First(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
    }

    private static List<JsonElement> Lines(Peer peer)
    {
        string text;
        text = Encoding.UTF8.GetString(peer.Sink.ToArray());
        // Only whole lines: the feed's drain task may be mid-write.
        var end = text.LastIndexOf('\n');
        if (end < 0) return [];
        return text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static JsonElement Error(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e : throw new Xunit.Sdk.XunitException("not refused: " + reply);

    private static string Reason(JsonElement reply) => Error(reply).GetProperty("data").GetProperty("reason").GetString()!;

    private object Question(string? key = null, string title = "Which database?") => new
    {
        cwd = Cwd,
        key,
        title,
        question = new
        {
            options = new object[] { new { id = "pg", label = "Postgres" }, new { id = "sqlite", label = "SQLite" } },
            recommended = "pg",
        },
    };

    private async Task<string> AskAsync(Rig rig, string? key = null, string title = "Which database?") =>
        Result(await CallAsync(rig, rig.Agent, "post.post", Question(key, title))).GetProperty("post").GetProperty("id").GetString()!;

    [Fact]
    public async Task An_answer_on_the_desktop_records_where_and_the_phone_is_told_so_not_failed()
    {
        var rig = NewRig();
        var id = await AskAsync(rig);
        Result(await CallAsync(rig, rig.Desktop, "post.answer", new { id, choices = new[] { "pg" } }));
        Assert.Equal(ClientKinds.Desktop, rig.Handler.Store.Get(id)!.Resolved!.On);

        var late = await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "sqlite" } });
        Assert.Equal("answered", Reason(late));
        Assert.Equal("desktop", Error(late).GetProperty("data").GetProperty("on").GetString());
        Assert.Equal("Already answered on the desktop", Error(late).GetProperty("message").GetString());
        Assert.Equal(["pg"], rig.Handler.Store.Get(id)!.Answer!.Choices);
    }

    [Fact]
    public async Task An_answer_on_the_phone_is_recorded_as_the_web_client_and_every_list_shows_it()
    {
        var rig = NewRig();
        var id = await AskAsync(rig);
        Result(await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "sqlite" } }));

        var listed = Result(await CallAsync(rig, rig.Desktop2, "post.list", new { window = true }));
        var post = listed.GetProperty("posts").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id);
        Assert.Equal("answered", post.GetProperty("state").GetString());
        Assert.False(post.GetProperty("answerable").GetBoolean());
        Assert.Equal("web", post.GetProperty("resolved").GetProperty("on").GetString());
        Assert.Equal("Already answered on the web client",
            Error(await CallAsync(rig, rig.Desktop, "post.answer", new { id, choices = new[] { "pg" } })).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Two_clients_answering_at_once_deliver_exactly_one_answer_and_the_other_is_told_answered()
    {
        for (var round = 0; round < 20; round++)
        {
            var rig = NewRig();
            var id = await AskAsync(rig);
            var thread = rig.Handler.Store.Get(id)!.AnswerThread;
            var replies = await Task.WhenAll(
                Task.Run(() => CallAsync(rig, rig.Desktop, "post.answer", new { id, choices = new[] { "pg" } })),
                Task.Run(() => CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "sqlite" } })));
            Assert.Single(replies, r => r.TryGetProperty("result", out _));
            Assert.Equal("answered", Reason(Assert.Single(replies, r => r.TryGetProperty("error", out _))));
            var events = await rig.Handler.Delivery.Surfaces.TakeEventsAsync(Agent, thread, Bound, CancellationToken.None);
            Assert.Single(events);
        }
    }

    [Fact]
    public async Task A_dismissed_question_refuses_a_later_answer_as_dismissed_naming_where()
    {
        var rig = NewRig();
        var id = await AskAsync(rig);
        Result(await CallAsync(rig, rig.Phone, "post.dismiss", new { ids = new[] { id } }));
        var late = await CallAsync(rig, rig.Desktop, "post.answer", new { id, choices = new[] { "pg" } });
        Assert.Equal("dismissed", Reason(late));
        Assert.Equal("Already dismissed on the web client", Error(late).GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_withdrawn_question_refuses_an_answer_as_withdrawn()
    {
        var rig = NewRig();
        var id = await AskAsync(rig, key: "db");
        Result(await CallAsync(rig, rig.Agent, "post.withdraw", new { id }));
        Assert.Equal("withdrawn", Reason(await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "pg" } })));
    }

    [Fact]
    public async Task A_question_reposted_since_the_user_read_it_is_superseded_and_never_answered_blind()
    {
        var rig = NewRig();
        var id = await AskAsync(rig, key: "db");
        var seen = rig.Handler.Store.Get(id)!.UpdatedAt.ToString("o");
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(id, await AskAsync(rig, key: "db", title: "Which database, now that prod is on MySQL?"));

        var stale = await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "pg" }, seen });
        Assert.Equal("superseded", Reason(stale));
        Assert.Null(rig.Handler.Store.Get(id)!.Answer);

        var current = rig.Handler.Store.Get(id)!.UpdatedAt.ToString("o");
        Result(await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "pg" }, seen = current }));
    }

    [Fact]
    public async Task Every_change_is_announced_with_the_next_revision_and_a_list_says_which_it_is_current_to()
    {
        var rig = NewRig();
        var listed = Result(await CallAsync(rig, rig.Desktop2, "post.list", new { subscribe = true, window = true }));
        var at = listed.GetProperty("rev").GetInt64();
        Assert.Equal(SessionServer.SessionServer.InstanceId, listed.GetProperty("daemonInstanceId").GetString());

        var id = await AskAsync(rig);
        Result(await CallAsync(rig, rig.Phone, "post.answer", new { id, choices = new[] { "pg" } }));
        Result(await CallAsync(rig, rig.Desktop, "post.dismiss", new { ids = new[] { id } }));

        var changes = await WaitForAsync(rig.Desktop2, l => l.Count(IsPostFrame) >= 3);
        var revs = changes.Where(IsPostFrame).Select(l => l.GetProperty("params").GetProperty("rev").GetInt64()).ToArray();
        // In order, one apart, from the list's revision: a gap is how a client knows it lost one.
        Assert.Equal(Enumerable.Range(1, revs.Length).Select(i => at + i).ToArray(), revs);
        var answered = changes.Where(IsPostFrame).Select(l => l.GetProperty("params").GetProperty("post"))
            .First(p => p.GetProperty("state").GetString() == "answered");
        Assert.Equal("web", answered.GetProperty("resolved").GetProperty("on").GetString());
        var last = rig.Handler.Feed.Rev;
        Assert.True(last >= at + 3);

        // A client that lists again is current to the feed's revision.
        Assert.Equal(last, Result(await CallAsync(rig, rig.Desktop, "post.list", new { window = true })).GetProperty("rev").GetInt64());
    }

    [Fact]
    public async Task A_client_that_leaves_is_dropped_from_the_feed()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Phone, "post.list", new { subscribe = true, window = true }));
        Assert.Equal(1, rig.Handler.Feed.SubscriberCount);
        rig.Handler.CleanupClient(rig.Phone.Client.Id);
        Assert.Equal(0, rig.Handler.Feed.SubscriberCount);
    }

    private static bool IsPostFrame(JsonElement l) =>
        l.TryGetProperty("method", out var m) && m.GetString() is "post.changed" or "post.removed";

    private static async Task<List<JsonElement>> WaitForAsync(Peer peer, Func<List<JsonElement>, bool> done)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var lines = Lines(peer);
            if (done(lines)) return lines;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("feed frames never arrived: " + lines.Count);
            await Task.Delay(10);
        }
    }
}
