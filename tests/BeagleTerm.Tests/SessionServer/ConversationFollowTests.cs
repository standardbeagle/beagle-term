using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Following;

/// <summary>
/// What waits for an agent follows it when it is closed and resumed as a new process (<see cref="ConversationFollow"/>),
/// through the RPCs an agent and the window use. tests/Statewalk/models/follow-resumed-agent.kdl walks the whole model;
/// these are its edges: what a claim gets, which process a conversation's mail belongs to, what a full disk does, and how
/// long anything is kept.
/// </summary>
public sealed partial class ConversationFollowTests : IDisposable
{
    private const string Uuid = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b";
    private const string OtherUuid = "7aa1f0c2-5b6d-4c3e-9f10-aabbccddeeff";

    private readonly TestTempDir _temp = TestTempDir.Create("follow");
    private string _dir => _temp.Path;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly List<Rig> _rigs = [];

    public void Dispose()
    {
        foreach (var r in _rigs) r.Dispose();
        _temp.Dispose();
    }

    // ---- the rig -------------------------------------------------------------------------------------

    private sealed class EndablePty : IPtyConnection
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EndablePty() => ReaderStream = new Reader(_ended.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => _ended.Task.IsCompleted;
        public void Kill() => _ended.TrySetResult();
        public void Resize(int c, int r) { }
        public void Dispose() => _ended.TrySetResult();

        private sealed class Reader(Task ended) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await ended.WaitAsync(ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    /// <summary>One daemon's handlers over the files; another one over the same files is the next daemon.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
        private readonly Dictionary<string, (ManagedProcess Process, EndablePty Pty)> _terminals = [];
        public ProcessRpcHandler Processes { get; }
        public MessageRpcHandler Messages { get; }
        public SurfaceRpcHandler Surfaces { get; }
        public PostRpcHandler Posts { get; }
        public ConversationFollow Follow { get; }

        /// <param name="timed">Posts, and what the user does, are at <paramref name="time"/> too.</param>
        public Rig(string db, TimeProvider time, bool timed = false)
        {
            Processes = new ProcessRpcHandler(new(), _clients);
            var posts = new PostStore(db, timed ? time : null);
            Messages = new MessageRpcHandler(Processes, mailboxes: new ProcessMailboxes(new MailboxStore(db)));
            Surfaces = new SurfaceRpcHandler(Messages.Resolve, timed ? new SurfaceStore(() => time.GetUtcNow().UtcDateTime) : null);
            Posts = new PostRpcHandler(posts, new ProjectRpcHandler())
            {
                DescribeProcess = pid => Processes.TryGetLiveProcess(pid, out var p) ? (p.Model.Name, p.DetectedAgent, p.LaunchCwd) : null,
                MailReply = async (pid, sender, text, id, ct) => (await Messages.SendFromDaemonAsync(pid, sender, text, typed: false, ct, id)).Delivered,
            };
            Posts.UseDelivery(Surfaces.UsePosts(posts));
            Follow = ConversationFollow.Over(Processes, Messages, Surfaces, Posts, time);
        }

        public void Run(string id, string name, string command)
        {
            var pty = new EndablePty();
            var process = new ManagedProcess(new ProcessModel
            {
                Id = id, SessionManagerId = "sm-1", Kind = ProcessKind.Pty, Command = command, Name = name,
                StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
            }, pty, Processes.OnProcessExited, hasScreen: true);
            process.AttachAndStartReading(null);
            Processes.SeedProcessForTest(process);
            _terminals[id] = (process, pty);
            Follow.Changed(id);
        }

        public async Task EndAsync(string id)
        {
            await GoneAsync(id);
            await PassAsync();
        }

        /// <summary>The terminal ends; done once the daemon has told everyone, whatever the pass over the conversations does.</summary>
        /// <param name="before">What happens here between its end and the daemon hearing of it.</param>
        public async Task GoneAsync(string id, Action? before = null)
        {
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Processes.ProcessGone = pid =>
            {
                if (pid == id) before?.Invoke();
                Messages.OnProcessGone(pid);
                Surfaces.OnProcessGone(pid);
                Follow.Changed(pid);
                if (pid == id) gone.TrySetResult();
            };
            _terminals[id].Pty.Kill();
            await gone.Task.WaitAsync(TestTimeouts.Hang);
        }

        public Task PassAsync() => Follow.Schedule().WaitAsync(TestTimeouts.Hang);

        /// <param name="as">The process whose terminal's token the call carries; null is the user's window.</param>
        public async Task<JsonElement> CallAsync(RpcHandlerBase handler, string? @as, string method, object args)
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            _clients[client.Id] = client;
            var node = JsonSerializer.SerializeToNode(args)!.AsObject();
            if (@as is null) Assert.True(client.TryDeclareWindow());
            else node[ProcessTokens.Param] = ProcessTokens.Issue(@as);
            await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!, CancellationToken.None);
            _clients.TryRemove(client.Id, out _);
            return Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).Single(f => f.TryGetProperty("id", out _));
        }

        public void Dispose()
        {
            Processes.ProcessGone = null;
            Follow.Dispose();
            foreach (var (id, t) in _terminals)
            {
                ProcessTokens.Revoke(id);
                t.Process.Dispose();
            }
        }
    }

    private Rig Daemon()
    {
        var rig = new Rig(Path.Combine(_dir, "posts.db"), _time);
        _rigs.Add(rig);
        rig.Run(P("peer"), "peer", "bash");
        return rig;
    }

    private string P(string name) => $"p-{name}-{_tag}";

    private Task StartAsync(Rig rig, string name, params string[] options) => StartInAsync(rig, name, "/src", options);

    private async Task StartInAsync(Rig rig, string name, string cwd, params string[] options)
    {
        rig.Follow.Seen(P(name), ClaudeResumeArgv.ForNamedSession(["claude", .. options], cwd));
        rig.Run(P(name), name, "claude");
        await rig.PassAsync();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static string Reason(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private async Task<string> SendAsync(Rig rig, string to, string text) =>
        Result(await rig.CallAsync(rig.Messages, P("peer"), "msg.send", new { to = P(to), text })).GetProperty("messageId").GetString()!;

    /// <summary>The mail a terminal reads, without what BeagleTerm itself tells it.</summary>
    private async Task<string[]> ReadAsync(Rig rig, string name) => [.. (await ReadAllAsync(rig, name)).Where(t => !t.StartsWith("You resumed", StringComparison.Ordinal))];

    private async Task<string[]> ReadAllAsync(Rig rig, string name) =>
        [.. Result(await rig.CallAsync(rig.Messages, P(name), "msg.recv", new { })).GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)];

    private async Task<string> AskAsync(Rig rig, string name, string title = "Ship it?") =>
        Result(await rig.CallAsync(rig.Posts, P(name), "notice.post", new
        {
            kind = "action", title, scope = "host",
            question = new { options = new[] { new { id = "yes", label = "Yes" }, new { id = "no", label = "No" } } },
        })).GetProperty("post").GetProperty("id").GetString()!;

    private static Task<JsonElement> AnswerAsync(Rig rig, string post, string choice = "yes") =>
        rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, choices = new[] { choice } });

    private async Task<JsonElement[]> HearAsync(Rig rig, string name)
    {
        var events = Result(await rig.CallAsync(rig.Surfaces, P(name), "surface.waitEvent", new { waitMs = 0, ack = Array.Empty<string>() }))
            .GetProperty("events").EnumerateArray().ToArray();
        if (events.Length > 0)
            Result(await rig.CallAsync(rig.Surfaces, P(name), "surface.ack", new { ids = events.Select(e => e.GetProperty("eventId").GetString()).ToArray() }));
        return events;
    }

    private static Post? Notice(Rig rig) => rig.Posts.Store.List(filter: p => p.Category == ConversationFollow.Category && p.DismissedAt is null).SingleOrDefault();

    // ---- what follows --------------------------------------------------------------------------------

    [Fact]
    public async Task MailSentWhileItRan_AndAnswersGivenAfterItEnded_ReachTheResumedAgent_OnceAndInOrder()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        await SendAsync(rig, "old", "two");
        var first = await AskAsync(rig, "old", "First?");
        var second = await AskAsync(rig, "old", "Second?");
        await rig.EndAsync(P("old"));

        Result(await AnswerAsync(rig, first));
        Result(await AnswerAsync(rig, second, "no"));
        await StartAsync(rig, "new", "--resume", Uuid);

        Assert.Equal(["one", "two"], await ReadAsync(rig, "new"));
        Assert.Empty(await ReadAllAsync(rig, "new"));
        var heard = await HearAsync(rig, "new");
        Assert.Equal([rig.Posts.Store.Get(first)!.AnswerThread, rig.Posts.Store.Get(second)!.AnswerThread],
            heard.Select(e => e.GetProperty("surfaceId").GetString()!));
        Assert.Empty(await HearAsync(rig, "new"));
    }

    /// <summary>The ended agent left nothing of its own; what another one posted about it still finds it.</summary>
    [Fact]
    public async Task WhatAnotherTerminalPostedAboutAnEndedAgent_LeadsToTheOneThatResumesIt()
    {
        var rig = Daemon();
        rig.Posts.LocateTerminal = rig.Surfaces.LocateTerminal = who => new(new PostTerminal(who, "neon"));
        await StartAsync(rig, "old", "--session-id", Uuid);
        rig.Run(P("author"), "author", "bash");
        var post = Result(await rig.CallAsync(rig.Posts, P("author"), "notice.post", new { kind = "action", title = "Press a key there", scope = "host", terminal = P("old") }))
            .GetProperty("post").GetProperty("id").GetString()!;
        Result(await rig.CallAsync(rig.Surfaces, P("author"), "surface.post", new { id = "s", kind = "markdown", data = new { markdown = "there" }, terminal = P("old") }));
        await rig.EndAsync(P("old"));
        await StartAsync(rig, "new", "--resume", Uuid);

        Assert.Equal(P("new"), rig.Posts.Store.Get(post)!.Terminal!.ProcessId);
        Assert.Equal(P("new"), rig.Surfaces.Store.Get(P("author"), "s")!.Terminal!.ProcessId);
        Assert.Equal(P("author"), rig.Posts.Store.Get(post)!.From.ProcessId);
    }

    [Fact]
    public async Task TheResumedAgentIsTold_WhatItInherits()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var answered = await AskAsync(rig, "old", "First?");
        var open = await AskAsync(rig, "old", "Second?");
        await rig.EndAsync(P("old"));
        Result(await AnswerAsync(rig, answered));
        await StartAsync(rig, "new", "--resume", Uuid);

        var told = Assert.Single(await ReadAllAsync(rig, "new"));
        Assert.Contains($"bctl notice wait {answered}", told);
        Assert.Contains($"still open: \"Second?\" ({open})", told);
        Assert.Contains("(Claude Code)", told);
    }

    [Fact]
    public async Task AnOpenQuestionOfAnEndedAgent_StaysAnswerable_AndSaysItWaits()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));

        var shown = Result(await rig.CallAsync(rig.Posts, null, "post.get", new { id = post })).GetProperty("post");
        Assert.True(shown.GetProperty("answerable").GetBoolean());
        Assert.True(shown.GetProperty("awaitsResume").GetBoolean());

        await StartAsync(rig, "new", "--resume", Uuid);
        shown = Result(await rig.CallAsync(rig.Posts, null, "post.get", new { id = post })).GetProperty("post");
        Assert.Equal(P("new"), shown.GetProperty("from").GetProperty("processId").GetString());
        Assert.False(shown.TryGetProperty("awaitsResume", out var waits) && waits.ValueKind == JsonValueKind.True);
        Result(await AnswerAsync(rig, post));
        Assert.Single(await HearAsync(rig, "new"));
    }

    /// <summary>The terminal goes on waiting for its page, and hears when the user will look at it.</summary>
    [Fact]
    public async Task AWaitOnASnoozedPage_SaysUntilWhen()
    {
        var rig = Daemon();
        await StartAsync(rig, "asker", "--session-id", Uuid);
        Result(await rig.CallAsync(rig.Surfaces, P("asker"), "surface.post", new
        {
            id = "plan", kind = "markdown", title = "The plan", data = new { markdown = "Read it." },
            actions = new[] { new { id = "ok", label = "OK", effect = new { type = "event" } } },
        }));
        async Task<JsonElement> WaitAsync() => Result(await rig.CallAsync(rig.Surfaces, P("asker"), "surface.waitEvent", new { surfaceId = "plan", waitMs = 100 }));
        Assert.False((await WaitAsync()).TryGetProperty("snoozedUntil", out _));

        var until = DateTime.UtcNow.AddHours(1);
        Assert.Single(rig.Posts.Store.Snooze([rig.Posts.Store.List().Single(p => p.Title == "The plan").Id], until));
        var waited = await WaitAsync();
        Assert.Equal(until, waited.GetProperty("snoozedUntil").GetDateTime());
        Assert.Equal(0, waited.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task ANoticeOfAnEndedAgent_StopsTakingAReply_WhenTheAgentIsForgotten()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        // Put away, nothing of it waits for the agent: only the reply box is left.
        var post = Result(await rig.CallAsync(rig.Posts, P("old"), "notice.post", new { kind = "update", title = "Shall I go on?", scope = "host" }))
            .GetProperty("post").GetProperty("id").GetString()!;
        Result(await rig.CallAsync(rig.Posts, null, "post.read", new { ids = new[] { post }, clear = true }));
        bool? shown = null;
        rig.Posts.Store.Changed = p => { if (p.Id == post) shown = rig.Posts.Store.IsReplyable(p); };
        rig.Follow.LetGo = rig.Posts.Store.PosterGone;
        await rig.EndAsync(P("old"));

        Assert.False(rig.Follow.AwaitsResume(P("old")));
        Assert.False(rig.Posts.Store.IsReplyable(rig.Posts.Store.Get(post)!));
        Assert.False(shown);
    }

    /// <summary>Reading a question an update asked in words does not answer it: it waits for the agent to resume, as any question does.</summary>
    [Fact]
    public async Task AQuestionInWordsOfAnEndedAgent_ReadButNotAnswered_StillTakesAReply()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = Result(await rig.CallAsync(rig.Posts, P("old"), "notice.post", new { kind = "update", title = "Shall I go on?", scope = "host" }))
            .GetProperty("post").GetProperty("id").GetString()!;
        Result(await rig.CallAsync(rig.Posts, null, "post.read", new { ids = new[] { post } }));
        rig.Follow.LetGo = rig.Posts.Store.PosterGone;
        await rig.EndAsync(P("old"));

        Assert.True(rig.Follow.AwaitsResume(P("old")));
        Assert.True(rig.Posts.Store.IsReplyable(rig.Posts.Store.Get(post)!));
    }

    public enum Replied { Resumed, Gone, Running, Heard }

    /// <summary>
    /// The agent that resumed owns a notice the user has read, so its reply box stays, and what is typed there reaches it once by
    /// each way a reply takes: a message in its mailbox, and the act a wait on the notice hears. An answered one stays answered:
    /// no box again, and nothing that waits on the user, whenever the reply came (<see cref="Replied"/>).
    /// </summary>
    [Theory]
    [InlineData("update", Replied.Resumed)]
    [InlineData("action", Replied.Resumed)]
    [InlineData("update", Replied.Gone)]
    [InlineData("action", Replied.Gone)]
    [InlineData("update", Replied.Running)]
    [InlineData("action", Replied.Running)]
    [InlineData("update", Replied.Heard)]
    [InlineData("action", Replied.Heard)]
    public async Task ANoticeTheUserHasRead_GoesToTheResumedAgent_WhichHearsTheReplyOnce(string kind, Replied when)
    {
        const string Said = "yes, go on";
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = Result(await rig.CallAsync(rig.Posts, P("old"), "notice.post", new { kind, title = "Shall I go on?", scope = "host" }))
            .GetProperty("post").GetProperty("id").GetString()!;
        Result(await rig.CallAsync(rig.Posts, null, "post.read", new { ids = new[] { post } }));
        async Task<JsonElement> ShownAsync() => Result(await rig.CallAsync(rig.Posts, null, "post.get", new { id = post })).GetProperty("post");
        async Task<(int Mails, int Acts)> HeardAsync(string name) =>
            ((await ReadAllAsync(rig, name)).Count(t => t.Contains(Said)), (await HearAsync(rig, name)).Count(e => e.ToString().Contains(Said)));
        var answered = false;
        var asksAgain = 0;
        rig.Posts.Store.Changed = p =>
        {
            if (answered && p.Id == post && (rig.Posts.Store.IsReplyable(p) || rig.Posts.Store.Waits(p) != PostStore.WaitNone)) asksAgain++;
        };
        rig.Follow.LetGo = rig.Posts.Store.PosterGone;
        async Task ReplyAsync()
        {
            Assert.True((await ShownAsync()).GetProperty("replyable").GetBoolean());
            Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, text = Said }));
            answered = true;
        }

        if (when is Replied.Running or Replied.Heard) await ReplyAsync();
        if (when == Replied.Heard) Assert.Equal((1, 1), await HeardAsync("old"));
        await SendAsync(rig, "old", "one"); // what keeps the ended agent known until it is resumed
        await rig.EndAsync(P("old"));
        if (when == Replied.Gone) await ReplyAsync();
        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.False(rig.Follow.AwaitsResume(P("old")));
        Assert.Equal(P("new"), (await ShownAsync()).GetProperty("from").GetProperty("processId").GetString());
        if (when == Replied.Resumed) await ReplyAsync();

        Assert.Equal(when == Replied.Heard ? (0, 0) : (1, 1), await HeardAsync("new"));
        Assert.Equal((0, 0), await HeardAsync("new"));
        var shown = await ShownAsync();
        Assert.False(shown.GetProperty("replyable").GetBoolean());
        Assert.Equal(PostStore.WaitNone, shown.GetProperty("waits").GetString());
        Assert.NotEqual(JsonValueKind.Null, shown.GetProperty("readAt").ValueKind);
        Assert.Equal(Said, shown.GetProperty("answer").GetProperty("text").GetString());
        Assert.Equal(0, asksAgain);
        Assert.Equal("answered", Reason(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, text = "again" })));
    }

    /// <param name="mailed">The dismissal is also a message to its agent, as in the running daemon.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AQuestionDismissedWhileItsAgentIsGone_IsToldAsDismissed_AndIsNoAnswerToComeBackFor(bool mailed)
    {
        var rig = Daemon();
        if (mailed) rig.Messages.WireAnswers(rig.Posts.Delivery, id => rig.Processes.TryGetLiveProcess(id, out _));
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskAsync(rig, "old", "First?");
        await rig.EndAsync(P("old"));
        Result(await rig.CallAsync(rig.Posts, null, "post.dismiss", new { ids = new[] { post } }));
        await rig.PassAsync();
        Assert.Equal(mailed ? 1 : 0, rig.Messages.Mailboxes.WaitingFor(P("old")));
        Assert.Null(Notice(rig));

        await StartAsync(rig, "new", "--resume", Uuid);
        var told = Assert.Single(await ReadAllAsync(rig, "new"));
        Assert.Contains(mailed ? $"The user dismissed \"First?\" ({post}) without answering it" : "the user dismissed \"First?\" without an answer", told);
        Assert.DoesNotContain("the user answered", told);
        Assert.Equal("dismissed", Reason(await rig.CallAsync(rig.Posts, P("new"), "notice.waitAction", new { id = post, timeoutMs = 1 })));
        Assert.Empty(await HearAsync(rig, "new"));
    }

    [Fact]
    public async Task AWindowThatShowsTheQuestion_IsToldItsAgentEnded_AndThatItWasResumed()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskAsync(rig, "old");
        var told = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var changed = rig.Posts.Store.Changed;
        rig.Posts.Store.Changed = p =>
        {
            changed?.Invoke(p);
            if (p.Id != post) return;
            var wire = JsonSerializer.SerializeToElement(rig.Posts.Store.Wire(p, withHtml: false));
            told.Enqueue(wire.GetProperty("awaitsResume").ValueKind == JsonValueKind.True);
        };

        await rig.EndAsync(P("old"));
        Assert.Equal([true], told);

        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Equal([true, false], told);
    }

    /// <summary>Nobody can resume it, so what others sent it is over and they are told; the user can still answer what it asked.</summary>
    [Fact]
    public async Task TheQuestionOfAProcessWithNoKnownConversation_StaysAnswerable_AndItsMailIsGone()
    {
        var rig = Daemon();
        await StartAsync(rig, "old"); // a bare `claude`: the daemon does not know which conversation it runs
        var post = await AskAsync(rig, "old");
        await SendAsync(rig, "old", "one");
        await rig.EndAsync(P("old"));

        Assert.Null(Notice(rig));
        Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(post)!));
        Assert.Equal((false, true), (rig.Messages.Mailboxes.Keeps(P("old")), rig.Messages.Mailboxes.KeepsUsers(P("old"))));
        // Held only until its sender has been told.
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (rig.Messages.Mailboxes.HeldCount > 0)
        {
            Assert.True(DateTime.UtcNow < until, "its mail is still held");
            await Task.Delay(10);
        }
        Result(await AnswerAsync(rig, post));
        Assert.NotNull(rig.Posts.Store.Get(post)!.Answer);
    }

    /// <summary>Nobody can resume it, but it asked something: what the user sent it while it ran is kept, BeagleTerm's own notes are not.</summary>
    /// <param name="end">Its end is heard of at once, after another act has looked at all mail, or only by the next daemon.</param>
    [Theory]
    [InlineData("heard")]
    [InlineData("pruned-first")]
    [InlineData("no-daemon")]
    public async Task WhatTheUserSentAnAgentWithNoKnownConversation_IsKept_AndBeagleTermsOwnNotesAreNot(string end)
    {
        var rig = Daemon();
        await StartAsync(rig, "old");
        await AskAsync(rig, "old");
        foreach (var sender in new[] { PostRpcHandler.ReplySenderName, "BeagleTerm" })
            Assert.True((await rig.Messages.SendFromDaemonAsync(P("old"), sender, "while it ran", typed: false, CancellationToken.None)).Delivered);
        var elsewhere = new ProcessMailboxes.Sender("build/beagleterm", null, null, "BeagleTerm", "c1", Host: "build", HostId: "h1");
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, rig.Messages.Mailboxes.Enqueue(
            new("n1", "n1", null, elsewhere, rig.Messages.CurrentAddress(P("old"))!, P("old"), "not read there", "mailbox", DateTime.UtcNow)));
        if (end == "no-daemon")
        {
            rig.Follow.Freeze();
            rig = Daemon();
            await rig.Messages.SweepNeverTakenOverAsync();
        }
        else await rig.GoneAsync(P("old"), end == "pruned-first" ? () => rig.Messages.Mailboxes.Prune(rig.Messages.CurrentAddress) : null);
        await rig.PassAsync();

        Assert.Equal((1, 1), (rig.Messages.Mailboxes.WaitingFor(P("old")), rig.Messages.Mailboxes.HeldCount));
        Assert.StartsWith("1 message waits", Notice(rig)!.Title);
        Assert.False((await rig.Messages.SendFromDaemonAsync(P("old"), "BeagleTerm", "after it ended", typed: false, CancellationToken.None)).Delivered);
        Assert.True((await rig.Messages.SendFromDaemonAsync(P("old"), PostRpcHandler.ReplySenderName, "after it ended", typed: false, CancellationToken.None)).Delivered);
        Assert.Equal(2, rig.Messages.Mailboxes.WaitingFor(P("old")));
    }

    /// <summary>
    /// A terminal older than the record of conversations: no daemon it was handed to ever saw its resume record written. When it
    /// ended, its questions were closed ("poster-gone") and the agent resumed a moment later never heard of them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalTakenOverWithoutItsConversation_KeepsItsQuestion_AndTheResumedAgentGetsIt_WhenItsRecordNamesIt(bool recorded)
    {
        var older = Daemon();
        older.Run(P("old"), "old", "claude");
        var post = await AskAsync(older, "old");
        older.Follow.Freeze();

        var next = Daemon();
        next.Run(P("old"), "old", "claude");
        next.Follow.OnProcessesAdopted([P("old")], id => recorded && id == P("old") ? ClaudeResumeArgv.ForNamedSession(["claude", "--session-id", Uuid], "/src") : null);
        await next.PassAsync();
        await next.EndAsync(P("old"));
        Assert.Null(next.Posts.Store.Get(post)!.Resolved);

        await StartAsync(next, "new", "--resume", Uuid);
        Assert.Equal(P(recorded ? "new" : "old"), next.Posts.Store.Get(post)!.From.ProcessId);
        if (!recorded)
        {
            // Nobody can show that it is theirs: the user can still answer, the answer is kept, and nobody else is told it.
            Result(await AnswerAsync(next, post));
            await next.PassAsync();
            Assert.Empty(await HearAsync(next, "new"));
            Assert.NotNull(next.Posts.Store.Get(post)!.Answer);
            Assert.Single(next.Posts.Store.Answers.Read(P("old"))!);
            Assert.Contains("is not known", Notice(next)!.Body);
            return;
        }
        Result(await AnswerAsync(next, post));
        Assert.Single(await HearAsync(next, "new"));
    }

    [Fact]
    public async Task ALinkMadeAfterARestart_IsAsGoodAsOneMadeBefore()
    {
        var first = Daemon();
        await StartAsync(first, "old", "--session-id", Uuid);
        await SendAsync(first, "old", "one");
        var post = await AskAsync(first, "old");
        await first.EndAsync(P("old"));
        Result(await AnswerAsync(first, post));
        first.Follow.Freeze();

        var next = Daemon();
        await next.PassAsync();
        Assert.Equal("1 message and 1 answer wait for an agent that ended", Notice(next)!.Title);
        await StartAsync(next, "new", "--resume", Uuid);
        Assert.Equal(["one"], await ReadAsync(next, "new"));
        Assert.Single(await HearAsync(next, "new"));
        await next.PassAsync();
        Assert.Null(Notice(next));
    }

    [Fact]
    public async Task AReplyToANoticeOfAnEndedAgent_IsKeptForTheOneThatResumesIt()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = Result(await rig.CallAsync(rig.Posts, P("old"), "notice.post", new { kind = "action", title = "Look at this", scope = "host" }))
            .GetProperty("post").GetProperty("id").GetString()!;
        await rig.EndAsync(P("old"));
        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, text = "use the other branch" }));
        await rig.PassAsync();
        Assert.Equal("1 message waits for an agent that ended", Notice(rig)!.Title);
        await StartAsync(rig, "new", "--resume", Uuid);

        // Once in the mailbox, and as the event a `notice wait` on that notice returns: as for an agent that runs.
        Assert.Contains("use the other branch", Assert.Single(await ReadAllAsync(rig, "new")));
        Assert.Single(await HearAsync(rig, "new"));
    }

    private async Task<string> AskWithASurfaceAsync(Rig rig, string name, string title)
    {
        Result(await rig.CallAsync(rig.Surfaces, P(name), "surface.post", new
        {
            id = "plan", kind = "form", title,
            data = new { fields = new object[] { new { name = "user" }, new { name = "pin", type = "password" } } },
            actions = new[] { new { id = "ok", label = "OK" } },
        }));
        Result(await rig.CallAsync(rig.Surfaces, P(name), "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 })); // now it asks
        return rig.Posts.Store.OpenFrom(P(name)).Single(p => p.Title == title).Id;
    }

    [Fact]
    public async Task ASurfacesQuestion_IsAnsweredForTheResumedAgent_ButNeverWithAMaskedValue()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskWithASurfaceAsync(rig, "old", "Sign in");
        await rig.EndAsync(P("old"));

        // It could only be kept without the value, which the agent would never get.
        var refused = await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, actionId = "ok", values = new { user = "sam", pin = "zq-9931-zq" } });
        Assert.Equal("not-saved", Reason(refused));
        Assert.True(InboxRule.IsOpen(rig.Posts.Store.Get(post)!));

        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, actionId = "ok", values = new { user = "sam" } }));
        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Equal("sam", Assert.Single(await HearAsync(rig, "new")).GetProperty("values").GetProperty("user").GetString());
    }

    /// <summary>The value of a masked field outlives the read mail; the answer itself is heard, so nothing of it waits for an agent.</summary>
    [Fact]
    public async Task AMaskedAnswerThatWasReadAsMail_IsNotReportedUnread_WhenItsTerminalEnds()
    {
        var rig = Daemon();
        rig.Messages.WireAnswers(rig.Posts.Delivery, id => rig.Processes.TryGetLiveProcess(id, out _));
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskWithASurfaceAsync(rig, "old", "Sign in");
        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, actionId = "ok", values = new { user = "sam", pin = "zq-9931-zq" } }));
        Assert.Contains("Masked fields (pin)", Assert.Single(await ReadAsync(rig, "old")));
        await rig.EndAsync(P("old"));

        Assert.Null(Notice(rig));
        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Empty(await ReadAllAsync(rig, "new"));
        Assert.Empty(await HearAsync(rig, "new"));
    }

    private async Task<JsonElement[]> WaitOnPlanAsync(Rig rig) =>
        [.. Result(await rig.CallAsync(rig.Surfaces, P("old"), "surface.waitEvent", new { surfaceId = "plan", waitMs = 1 })).GetProperty("events").EnumerateArray()];

    private async Task<Rig> WithAPinAsync()
    {
        var rig = Daemon();
        rig.Messages.WireAnswers(rig.Posts.Delivery, id => rig.Processes.TryGetLiveProcess(id, out _));
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskWithASurfaceAsync(rig, "old", "Sign in");
        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = post, actionId = "ok", values = new { user = "sam", pin = "zq-9931-zq" } }));
        return rig;
    }

    private static readonly object[] CodeField = [new { name = "code", type = "password" }];

    /// <summary>New fields are a new question, whether they came before or after the old answer's mail was read; a title is not.</summary>
    [Theory]
    [InlineData("data", true, false)]
    [InlineData("data", false, false)]
    [InlineData("title", true, true)]
    [InlineData("title", false, true)]
    public async Task ARedrawnCard_GivesItsOldMaskedValue_OnlyWhenItStillAsksTheSame(string redraw, bool readFirst, bool given)
    {
        var rig = await WithAPinAsync();
        if (readFirst) Assert.Single(await ReadAsync(rig, "old"));
        Result(await rig.CallAsync(rig.Surfaces, P("old"), "surface.update", redraw == "data"
            ? (object)new { id = "plan", data = new { fields = CodeField } }
            : new { id = "plan", title = "Signing in..." }));
        if (!readFirst) Assert.Single(await ReadAsync(rig, "old"));

        var acts = await WaitOnPlanAsync(rig);
        if (given) Assert.Equal("zq-9931-zq", Assert.Single(acts).GetProperty("values").GetProperty("pin").GetString());
        else Assert.Empty(acts);
        // The wait for the value does not ask the user again; the wait on the new question does.
        Assert.Equal(given ? 0 : 1, rig.Posts.Store.OpenFrom(P("old")).Count());
    }

    /// <summary>A donor from before <see cref="SurfaceEvent.Masked"/> hands the value over without saying that it is masked.</summary>
    [Fact]
    public async Task AMaskedValueFromAnOlderDonor_StaysForItsWait()
    {
        var donor = await WithAPinAsync();
        var handed = donor.Surfaces.Store.ExportOwner(P("old"))!;
        handed = handed with { Events = [.. handed.Events.Select(e => e with { Masked = null })] };
        var next = Daemon();
        next.Surfaces.Store.ImportOwner(handed);

        next.Surfaces.Store.ReadInMailbox(P("old"), [Assert.Single(handed.Events).EventId]);

        var act = Assert.Single(await next.Surfaces.Store.OfferEventsAsync(P("old"), "plan", TimeSpan.Zero, claim: false, CancellationToken.None));
        Assert.Equal("zq-9931-zq", act.Values!.Value.GetProperty("pin").GetString());
    }

    [Fact]
    public async Task AQuestionTheResumedAgentAlreadyAsksAgain_ReplacesTheOldOne()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var before = await AskWithASurfaceAsync(rig, "old", "First draft");
        await rig.EndAsync(P("old"));
        // The agent asks again under the same surface id before the daemon has heard which conversation it runs.
        await StartAsync(rig, "new");
        var again = await AskWithASurfaceAsync(rig, "new", "Second draft");
        rig.Follow.Seen(P("new"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid], "/src"));
        await rig.PassAsync();

        Assert.Equal(Post.Withdrawn, rig.Posts.Store.Get(before)!.State);
        Result(await rig.CallAsync(rig.Posts, null, "post.answer", new { id = again, actionId = "ok", values = new { user = "sam" } }));
        Assert.Single(await HearAsync(rig, "new"));
    }

    // ---- proof ---------------------------------------------------------------------------------------

    [Fact]
    public async Task AProcessThatOnlySaysWhoItIs_GetsNothing()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        await rig.EndAsync(P("old"));

        // Its own token, another's name.
        Assert.Equal("not-you", Reason(await rig.CallAsync(rig.Messages, P("peer"), "msg.recv", new { @as = P("old") })));
        Assert.Equal("not-you", Reason(await rig.CallAsync(rig.Surfaces, P("peer"), "surface.waitEvent", new { @as = P("old"), waitMs = 0 })));
        // Another conversation, the newest of the folder, and a fork of this one.
        await StartAsync(rig, "other", "--resume", OtherUuid);
        await StartAsync(rig, "newest", "--continue");
        await StartAsync(rig, "fork", "--resume", Uuid, "--fork-session");
        foreach (var name in new[] { "other", "newest", "fork" }) Assert.Empty(await ReadAllAsync(rig, name));

        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Equal(["one"], await ReadAsync(rig, "new"));
    }

    [Fact]
    public async Task ASecondResume_GetsNothing_IsSaidInTheInbox_AndTakesOverWhenTheFirstEnds()
    {
        var rig = Daemon();
        await StartAsync(rig, "a", "--session-id", Uuid);
        await StartAsync(rig, "b", "--resume", Uuid);
        await SendAsync(rig, "a", "one");
        Assert.Null(Notice(rig)); // closing one and resuming in another overlaps for a moment

        _time.Advance(ConversationFollow.SecondAfter);
        await rig.PassAsync();
        Assert.Equal("One conversation runs in two terminals", Notice(rig)!.Title);
        Assert.Empty(await ReadAllAsync(rig, "b"));

        await rig.EndAsync(P("a"));
        Assert.Equal(["one"], await ReadAsync(rig, "b"));
        Assert.Null(Notice(rig));
    }

    [Fact]
    public async Task AnAgentThatLeavesItsConversation_OwnsTheNextOne()
    {
        // `/clear` starts another conversation in the same terminal: what came before was read there, what waits is the terminal's.
        var rig = Daemon();
        await StartAsync(rig, "a", "--session-id", Uuid);
        rig.Follow.Seen(P("a"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", OtherUuid], "/src"));
        await SendAsync(rig, "a", "after the clear");
        await rig.EndAsync(P("a"));

        await StartAsync(rig, "before", "--resume", Uuid);
        Assert.Empty(await ReadAllAsync(rig, "before"));
        await StartAsync(rig, "after", "--resume", OtherUuid);
        Assert.Equal(["after the clear"], await ReadAsync(rig, "after"));
    }

    /// <summary>What an agent asked before the user cleared its conversation is still open, and its terminal hears the answer.</summary>
    [Fact]
    public async Task AQuestionAskedBeforeAClear_StaysOpen_AndGoesOnWithTheTerminalsNextConversation()
    {
        var rig = Daemon();
        await StartAsync(rig, "a", "--session-id", Uuid);
        var first = await AskAsync(rig, "a", "First?");
        var second = await AskAsync(rig, "a", "Second?");
        rig.Follow.Seen(P("a"), null);
        rig.Follow.Seen(P("a"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", OtherUuid], "/src"));
        await rig.PassAsync();
        Assert.All(new[] { first, second }, id => Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(id)!)));
        Result(await AnswerAsync(rig, first));
        Assert.Single(await HearAsync(rig, "a"));

        await rig.EndAsync(P("a"));
        Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(second)!));
        await StartAsync(rig, "after", "--resume", OtherUuid);
        Assert.Equal(P("after"), rig.Posts.Store.Get(second)!.From.ProcessId);
        Result(await AnswerAsync(rig, second));
        Assert.Single(await HearAsync(rig, "after"));
    }

    /// <summary>Kept, not for ever: after the time any conversation is kept, a question nobody can take up is closed and says so.</summary>
    [Fact]
    public async Task AQuestionOfAnAgentWithoutAConversation_IsClosedWhenNobodyTookItUpInTime()
    {
        var rig = Daemon();
        rig.Run(P("old"), "old", "claude");
        rig.Follow.LetGo = rig.Posts.Delivery.LetGo;
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));
        Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(post)!));

        _time.Advance(ConversationFollow.MaxAge + TimeSpan.FromDays(1));
        await rig.PassAsync();

        Assert.Equal(InboxRule.PosterGoneReason, rig.Posts.Store.Get(post)!.Resolved?.Reason);
        Assert.False(rig.Follow.Knows(P("old")));
    }

    /// <summary>The time runs from when the agent was last seen, which may be a day before it asked: over is over, not kept anew.</summary>
    [Fact]
    public async Task AKnownConversationThatIsLetGo_DoesNotComeBackAsAnUnknownOne()
    {
        var rig = Daemon();
        rig.Follow.LetGo = rig.Posts.Delivery.LetGo;
        rig.Run(P("old"), "old", "claude");
        rig.Follow.Seen(P("old"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid], "/src"));
        await rig.PassAsync();
        var post = await AskAsync(rig, "old");
        var later = _time.GetUtcNow().UtcDateTime.AddDays(2);
        rig.Posts.Store.Update(post, p => p with { PostedAt = later });
        await rig.EndAsync(P("old"));

        _time.Advance(ConversationFollow.MaxAge + TimeSpan.FromDays(1));
        await rig.PassAsync();

        Assert.Equal(InboxRule.PosterGoneReason, rig.Posts.Store.Get(post)!.Resolved?.Reason);
        Assert.False(rig.Follow.Knows(P("old")));
    }

    /// <summary>It ended before this daemon had read what the one before knew: that names the conversation, and stands.</summary>
    [Fact]
    public async Task AnAgentThatEndedBeforeItsConversationWasRead_GetsItWhenItIs()
    {
        var rig = Daemon();
        rig.Run(P("old"), "old", "claude");
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));
        Assert.True(rig.Follow.Knows(P("old")));

        rig.Follow.OnProcessesAdopted([P("old")], _ => ClaudeResumeArgv.ForNamedSession(["claude", "--resume", Uuid], "/src"));
        await StartAsync(rig, "new", "--resume", Uuid);
        await rig.PassAsync();

        Assert.Equal(P("new"), rig.Posts.Store.Get(post)!.From.ProcessId);
    }

    [Fact]
    public async Task ATerminalThatEndsBeforeThePassAfterAClear_KeepsItsMailAndItsQuestion()
    {
        var rig = Daemon();
        await StartAsync(rig, "a", "--session-id", Uuid);
        using var go = new ManualResetEventSlim();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Follow.Settled = () =>
        {
            reached.TrySetResult();
            return go.Wait(TestTimeouts.Hang);
        };
        rig.Follow.Seen(P("a"), ClaudeResumeArgv.ForNamedSession(["claude", "--resume", OtherUuid], "/src"));
        await reached.Task.WaitAsync(TestTimeouts.Hang);
        // The pass that /clear started is held. Everything until the end happens before it.
        await SendAsync(rig, "a", "after the clear");
        var post = await AskAsync(rig, "a");
        await rig.GoneAsync(P("a"));
        go.Set();
        await rig.PassAsync();

        var shown = Result(await rig.CallAsync(rig.Posts, null, "post.get", new { id = post })).GetProperty("post");
        Assert.True(shown.GetProperty("answerable").GetBoolean());
        await StartAsync(rig, "after", "--resume", OtherUuid);
        Assert.Equal(["after the clear"], await ReadAsync(rig, "after"));
    }

    [Fact]
    public async Task AClearReadFromATerminalThatHasJustExited_KeepsItsMail()
    {
        var rig = Daemon();
        await StartAsync(rig, "a", "--session-id", Uuid);
        await SendAsync(rig, "a", "one");
        rig.Processes.ExitObserved = (id, _) =>
        {
            if (id == P("a")) rig.Follow.Seen(id, ClaudeResumeArgv.ForNamedSession(["claude", "--resume", OtherUuid], "/src"));
        };
        await rig.EndAsync(P("a"));

        await StartAsync(rig, "after", "--resume", OtherUuid);
        Assert.Equal(["one"], await ReadAsync(rig, "after"));
    }

    [Fact]
    public async Task APassThatFailed_IsTriedAgainByItself()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        await rig.EndAsync(P("old"));
        var (address, told) = (rig.Follow.AddressOf, rig.Follow.MailArrived);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Follow.MailArrived = id =>
        {
            told?.Invoke(id);
            arrived.TrySetResult();
        };
        rig.Follow.AddressOf = _ => throw new InvalidOperationException("injected");
        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Equal(0, rig.Messages.Mailboxes.Count(rig.Messages.CurrentAddress(P("new"))!));

        rig.Follow.AddressOf = address;
        _time.Advance(ConversationFollow.RetryAfter);
        await arrived.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["one"], await ReadAsync(rig, "new"));
    }

    [Fact]
    public async Task AnAgentThatQuitInAShellThatStillRuns_IsFollowedWhenItIsResumedElsewhere()
    {
        var rig = Daemon();
        rig.Run(P("shell"), "shell", "bash");
        rig.Follow.Seen(P("shell"), ClaudeResumeArgv.ForNamedSession(["claude", "--session-id", Uuid], "/src"));
        await SendAsync(rig, "shell", "one");
        rig.Follow.Seen(P("shell"), null);
        await rig.PassAsync();
        Assert.Null(Notice(rig)); // the shell has it

        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Equal(["one"], await ReadAsync(rig, "new"));
        Assert.Empty(await ReadAllAsync(rig, "shell"));
    }

    // ---- when it cannot be done now --------------------------------------------------------------------

    [Fact]
    public async Task NothingIsGivenAway_WhileAnEarlierDaemonsTerminalsMayStillCome()
    {
        var first = Daemon();
        await StartAsync(first, "old", "--session-id", Uuid);
        await SendAsync(first, "old", "one");
        first.Follow.Freeze();

        var settled = false;
        var next = Daemon();
        next.Follow.Settled = () => settled;
        await StartAsync(next, "new", "--resume", Uuid);
        Assert.Empty(await ReadAllAsync(next, "new"));

        // It comes: it holds the conversation, and the one that resumed it meanwhile does not.
        next.Run(P("old"), "old", "claude");
        next.Messages.OnProcessesAdopted();
        settled = true;
        next.Follow.OnProcessesAdopted();
        await next.PassAsync();
        Assert.Empty(await ReadAllAsync(next, "new"));
        Assert.Equal(["one"], await ReadAsync(next, "old"));
    }

    [Fact]
    public async Task AnswersThatCouldNotBeMoved_AreMovedLater_Once()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));
        Result(await AnswerAsync(rig, post));
        var full = true;
        rig.Posts.Store.Answers.Fault = op => { if (full && op == "follow") throw new IOException("no space left on device"); };

        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Empty(await HearAsync(rig, "new"));
        Assert.Equal(P("old"), rig.Posts.Store.Get(post)!.From.ProcessId);

        full = false;
        _time.Advance(ConversationFollow.RetryAfter);
        await rig.PassAsync();
        Assert.Single(await HearAsync(rig, "new"));
        Assert.Single(await ReadAllAsync(rig, "new")); // told once, whatever the retries
    }

    [Fact]
    public async Task MailOnItsWayToTheOldReader_IsNotGivenToTheNewOne_UntilThatReaderIsGone()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        var box = rig.Messages.Mailboxes;
        var sink = new MemoryStream();
        var reader = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        var args = new JsonObject { ["willAck"] = true, [ProcessTokens.Param] = ProcessTokens.Issue(P("old")) };
        await rig.Messages.HandleAsync("msg.recv", reader, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "msg.recv", args))!, CancellationToken.None);
        Assert.Contains("one", Encoding.UTF8.GetString(sink.ToArray()));
        await rig.EndAsync(P("old"));

        await StartAsync(rig, "new", "--resume", Uuid);
        Assert.Empty(await ReadAsync(rig, "new"));
        rig.Messages.CleanupClient(reader.Id); // gone without saying it has it
        await rig.PassAsync();
        Assert.Equal(["one"], await ReadAsync(rig, "new"));
        Assert.Equal(0, box.HeldCount);
    }

    // ---- what the user sees, and for how long ----------------------------------------------------------

    [Fact]
    public async Task WhatWaitsForAnAgentNobodyResumed_IsInTheInbox_WithTheCommandThatResumesIt()
    {
        var rig = Daemon();
        await StartInAsync(rig, "old", "/work/app", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        await rig.EndAsync(P("old"));

        var notice = Notice(rig)!;
        Assert.Equal("1 message waits for an agent that ended", notice.Title);
        Assert.Contains($"claude --resume {Uuid}", notice.Body);
        Assert.Contains("/work/app", notice.Body);
        Assert.Equal(1, rig.Messages.Mailboxes.HeldCount);
    }

    [Fact]
    public async Task ADismissedNotice_DoesNotComeBack_UntilSomethingNewWaits()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));
        Result(await rig.CallAsync(rig.Posts, null, "notice.dismiss", new { ids = new[] { Notice(rig)!.Id } }));

        await rig.PassAsync();
        Assert.Null(Notice(rig));
        rig.Follow.Freeze();
        var next = Daemon();
        await next.PassAsync();
        Assert.Null(Notice(next));

        Result(await AnswerAsync(next, post));
        await next.PassAsync();
        Assert.NotNull(Notice(next));
    }

    /// <summary>The answer went to nobody, and the post says so instead of looking heard.</summary>
    [Fact]
    public async Task AnAnswerNobodyCameFor_IsMarkedNeverHeard_WhenItIsLetGo()
    {
        var rig = Daemon();
        rig.Follow.LetGo = rig.Posts.Delivery.LetGo;
        await StartAsync(rig, "old", "--session-id", Uuid);
        var post = await AskAsync(rig, "old");
        await rig.EndAsync(P("old"));
        Result(await AnswerAsync(rig, post));
        Assert.Null(rig.Posts.Store.Get(post)!.Answer!.NeverHeard);

        _time.Advance(ConversationFollow.MaxAge + TimeSpan.FromDays(1));
        await rig.PassAsync();

        Assert.True(rig.Posts.Store.Get(post)!.Answer!.NeverHeard);
    }

    /// <summary>Another terminal asked again under the same key, before or after the agent ended: its return is told that, not "not yours".</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuestionReplacedByAnotherTerminal_IsToldAsReplaced_ToTheOneThatResumesIt(bool whileItRuns)
    {
        var rig = Daemon();
        async Task<string> AskByKeyAsync(string name) => Result(await rig.CallAsync(rig.Posts, P(name), "notice.post", new
        {
            kind = "action", key = "ship", title = "Ship it?", scope = "host", question = new { freeText = true },
        })).GetProperty("post").GetProperty("id").GetString()!;
        await StartAsync(rig, "old", "--session-id", Uuid);
        var id = await AskByKeyAsync("old");
        if (whileItRuns) Assert.Equal(id, await AskByKeyAsync("peer"));
        await rig.EndAsync(P("old"));
        if (!whileItRuns) Assert.Equal(id, await AskByKeyAsync("peer"));
        await rig.PassAsync(); // nothing waits for it any more, only the word that it was replaced
        Assert.Null(Notice(rig));

        await StartAsync(rig, "new", "--resume", Uuid);

        Assert.Equal("replaced", Reason(await rig.CallAsync(rig.Posts, P("new"), "notice.waitAction", new { id, timeoutMs = 0 })));
        Assert.Equal(P("peer"), rig.Posts.Store.Get(id)!.From.ProcessId);
        Assert.True(PostStore.StillWaits(rig.Posts.Store.Get(id)!));
    }

    [Fact]
    public async Task WhatNobodyCameFor_IsLetGo_AfterNinetyDays()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await SendAsync(rig, "old", "one");
        await rig.EndAsync(P("old"));
        _time.Advance(ConversationFollow.MaxAge - TimeSpan.FromHours(1));
        await rig.PassAsync();
        Assert.True(rig.Follow.AwaitsResume(P("old")));

        _time.Advance(TimeSpan.FromHours(2));
        await rig.PassAsync();
        Assert.False(rig.Follow.AwaitsResume(P("old")));
    }

    [Fact]
    public async Task AnAgentThatEndedWithNothingWaiting_LeavesNoRecordBehind()
    {
        var rig = Daemon();
        await StartAsync(rig, "old", "--session-id", Uuid);
        await rig.EndAsync(P("old"));
        Assert.False(rig.Follow.AwaitsResume(P("old")));
        Assert.Null(Notice(rig));
    }
}
