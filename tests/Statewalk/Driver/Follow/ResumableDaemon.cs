using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Surfaces;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// One daemon's handlers over one state directory, as far as a resumed agent reaches: terminals, mailboxes, surfaces and
/// posts over one <c>posts.db</c>, the resume records, and <see cref="ConversationFollow"/> over them, wired as SessionServer
/// wires them. The next daemon is another of these over the same directory: nothing of the first one's memory reaches it.
/// </summary>
sealed class ResumableDaemon : IDisposable
{
    /// <summary>The conversation every agent of these models runs.</summary>
    public const string Conversation = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly Dictionary<string, (ManagedProcess Process, FeedPty Pty)> _terminals = new(StringComparer.Ordinal);
    private readonly TranscriptStore _records;
    private readonly ConcurrentDictionary<string, JsonElement> _shown = new(StringComparer.Ordinal);
    /// <summary>What the window listed when it connected to this daemon.</summary>
    private readonly Dictionary<string, JsonElement> _listed;
    private bool _settled;

    /// <param name="settled">False: it may still take terminals over, as a daemon that starts after a crash or an upgrade.</param>
    /// <param name="pids">The programs that ask and run now, by pid; this machine's processes, as every daemon here sees them.</param>
    /// <param name="postTime">The clock of the posts, where the model moves it.</param>
    public ResumableDaemon(string directory, FakeTimeProvider time, bool settled = true, IReadOnlyDictionary<int, bool>? pids = null,
        TimeProvider? postTime = null)
    {
        Directory.CreateDirectory(directory);
        var db = Path.Combine(directory, "posts.db");
        _settled = settled;
        _records = new TranscriptStore(Path.Combine(directory, "transcripts"));
        Processes = new ProcessRpcHandler(new(), _clients);
        var posts = new PostStore(db, postTime);
        Messages = new MessageRpcHandler(Processes, mailboxes: new ProcessMailboxes(new MailboxStore(db)));
        Surfaces = new SurfaceRpcHandler(Messages.Resolve, postTime is null ? null : new SurfaceStore(() => postTime.GetUtcNow().UtcDateTime));
        Posts = new PostRpcHandler(posts, new ProjectRpcHandler())
        {
            DescribeProcess = pid => Processes.TryGetLiveProcess(pid, out var p) ? (p.Model.Name, p.DetectedAgent, p.LaunchCwd) : null,
            MailReply = async (pid, sender, text, id, ct) => (await Messages.SendFromDaemonAsync(pid, sender, text, typed: false, ct, id)).Delivered,
        };
        var changed = posts.Changed;
        posts.Changed = p =>
        {
            changed?.Invoke(p);
            _shown[p.Id] = JsonSerializer.SerializeToElement(posts.Wire(p, withHtml: false));
        };
        Posts.UseDelivery(Surfaces.UsePosts(posts));
        Follow = ConversationFollow.Over(Processes, Messages, Surfaces, Posts, time);
        Follow.Settled = posts.Settled = () => _settled;
        void PosterGone(string pid)
        {
            Posts.Delivery.OwnerGone(pid);
            posts.PosterGone(pid);
        }
        Follow.LetGo = pid =>
        {
            Posts.Delivery.LetGo(pid);
            posts.PosterGone(pid);
        };
        Follow.OnSettled = () => { foreach (var pid in posts.GonePosters()) PosterGone(pid); posts.WakeDue(); };
        _records.ResumeRecorded = Follow.Seen;
        Questions = new ProgramQuestionService(Posts, time, () => _settled)
        {
            AgentAsking = (_, pid) => pids?.TryGetValue(pid, out var agent) == true && agent ? pid : null,
            ProcessStart = pid => pids?.ContainsKey(pid) == true ? 1 : null,
        };
        Processes.ProcessGone = pid =>
        {
            Messages.OnProcessGone(pid);
            Surfaces.OnProcessGone(pid);
            posts.PosterGone(pid);
            Follow.Changed(pid);
        };
        Window = NewPeer();
        Window.Client.TryDeclareWindow();
        _listed = posts.List().ToDictionary(p => p.Id, p => JsonSerializer.SerializeToElement(posts.Wire(p, withHtml: false)), StringComparer.Ordinal);
    }

    public ProcessRpcHandler Processes { get; }
    public MessageRpcHandler Messages { get; }
    public SurfaceRpcHandler Surfaces { get; }
    public PostRpcHandler Posts { get; }
    public ConversationFollow Follow { get; }
    public ProgramQuestionService Questions { get; }
    public Peer Window { get; }

    public Peer NewPeer() => new(_clients);

    /// <summary>
    /// Starts a terminal with <paramref name="argv"/>. Its resume record is written first and by the spawn's own rule
    /// (SessionManagerInstance: ClaudeResumeArgv.ForNamedSession), which is the daemon's evidence of what it runs.
    /// </summary>
    public async Task SpawnAsync(string id, string name, params string[] argv)
    {
        Record(id, argv);
        Run(id, name, argv[0]);
        await Follow.Schedule();
    }

    /// <summary>What the terminal runs now, by its resume record.</summary>
    public void Record(string id, params string[] argv) => ProgramResumeStore.Save(_records, id, ClaudeResumeArgv.ForNamedSession(argv, "/src"));

    /// <summary>A terminal this daemon has: started here, or taken over from the daemon before it.</summary>
    public void Run(string id, string name, string command)
    {
        var pty = new FeedPty();
        var process = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = command, Name = name,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, Processes.OnProcessExited, hasScreen: true) { ProcessTable = () => [] };
        process.AttachAndStartReading(Window.Client);
        Processes.SeedProcessForTest(process);
        Processes.SeedOwnerForTest(id, Window.Client.Id);
        _terminals[id] = (process, pty);
        Follow.Changed(id);
    }

    /// <summary>Every terminal there is to take over has been: SessionServer.AdoptHandover's last steps, and recovery's end.</summary>
    public async Task SettleAsync()
    {
        Posts.Store.Reload();
        Messages.OnProcessesAdopted();
        Follow.OnProcessesAdopted([.. _terminals.Keys], id => ProgramResumeStore.LoadAsync(_records, id, CancellationToken.None).GetAwaiter().GetResult());
        _settled = true;
        await Follow.Schedule();
        Questions.Sweep();
    }

    public bool IsLive(string id) => Processes.TryGetLiveProcess(id, out _);

    /// <summary>The terminal's program ends; done once the daemon has told everyone, and what follows from it is done.</summary>
    /// <param name="pass">False: not the pass over the conversations, which the caller holds.</param>
    public async Task<bool> EndAsync(string id, bool pass = true)
    {
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = Processes.ProcessGone;
        Processes.ProcessGone = pid =>
        {
            told?.Invoke(pid);
            if (pid == id) gone.TrySetResult();
        };
        _terminals[id].Pty.Kill();
        try { await gone.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { return false; }
        finally { Processes.ProcessGone = told; }
        if (pass) await Follow.Schedule();
        Questions.Sweep();
        return true;
    }

    /// <summary>What the process <paramref name="id"/> is offered now, left offered: mail texts, and the outcomes of questions.</summary>
    public async Task<(List<string> Mail, List<(string EventId, string Type)> Answers)> OfferedAsync(string id, string token)
    {
        var peer = NewPeer();
        var mail = await Rpc.CallAsync(Messages, peer, "msg.recv", new JsonObject { ["callerToken"] = token, ["peek"] = true });
        if (Rpc.Refusal(mail) is { } refused) throw new InvalidOperationException($"msg.recv refused for {id}: {refused.Code}");
        var acts = await Rpc.CallAsync(Surfaces, peer, "surface.waitEvent",
            new JsonObject { ["callerToken"] = token, ["waitMs"] = 0, ["ack"] = new JsonArray() });
        if (Rpc.Refusal(acts) is { } refusedActs) throw new InvalidOperationException($"surface.waitEvent refused for {id}: {refusedActs.Code}");
        return (
            [.. mail.GetProperty("result").GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)],
            [.. acts.GetProperty("result").GetProperty("events").EnumerateArray()
                .Select(e => (e.GetProperty("eventId").GetString()!, e.GetProperty("type").GetString()!))]);
    }

    /// <summary>What BeagleTerm itself says in the Inbox about the conversation, or null.</summary>
    public (string Title, string Body)? Notice =>
        Posts.Store.List(filter: p => p.Category == ConversationFollow.Category).SingleOrDefault() is { } p ? (p.Title!, p.Body!) : null;

    /// <summary>Asks a question as the terminal <paramref name="token"/> proves. Its post's id, or the refusal.</summary>
    public async Task<(string? Id, Reply? Refused)> AskAsync(string token)
    {
        var frame = await Rpc.CallAsync(Posts, NewPeer(), "notice.post", new JsonObject
        {
            ["callerToken"] = token, ["kind"] = "action", ["title"] = "Ship it?", ["scope"] = "host",
            ["question"] = new JsonObject
            {
                ["options"] = new JsonArray(
                    new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" }),
            },
        });
        return Rpc.Refusal(frame) is { } refused ? (null, refused)
            : (frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString(), null);
    }

    /// <summary>Asks the same as a round of the open protocol, bound to the program <paramref name="pid"/>. Its post's id, or the refusal.</summary>
    public async Task<(string? Id, Reply? Refused)> AskRoundAsync(string processId, int pid)
    {
        var reply = await RoundAsync(processId, "question.ask", new JsonObject
        {
            ["title"] = "Ship it?", ["bind"] = "process", ["pid"] = pid,
            ["questions"] = new JsonArray(new JsonObject
            {
                ["id"] = "answer", ["kind"] = "choice",
                ["options"] = new JsonArray(
                    new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" }),
            }),
        });
        if (reply.TryGetProperty("error", out var error)) return (null, Reply.Refused("ask", error.ToString()));
        var round = reply.GetProperty("result").GetProperty("id").GetString();
        return (Posts.Store.List(filter: p => p.Round?.RoundId == round).Single().Id, null);
    }

    /// <summary>One request of the open protocol from the terminal <paramref name="processId"/>.</summary>
    public async Task<JsonElement> RoundAsync(string processId, string method, JsonObject args)
    {
        args["token"] = ProcessTokens.IssueQuestion(processId);
        var line = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToJsonString();
        return JsonDocument.Parse((await Questions.HandleLineAsync(new PqConnection(), line, CancellationToken.None))!).RootElement.Clone();
    }

    public Task<JsonElement> AnswerAsync(string post) => Rpc.CallAsync(Posts, Window, "post.answer", AnswerTo(post));

    /// <summary>A valid answer to the post, whether a notice or a round.</summary>
    public JsonObject AnswerTo(string post) => Posts.Store.Get(post)?.Round is null
        ? AnswerOf(post)
        : new JsonObject { ["id"] = post, ["answers"] = new JsonObject { ["answer"] = new JsonObject { ["choices"] = new JsonArray("yes") } } };

    public static JsonObject AnswerOf(string post) => new() { ["id"] = post, ["choices"] = new JsonArray("yes") };

    /// <summary>
    /// Whether a window that has been open all along says the post waits for its agent, from the last change it was told of;
    /// null when it was told of none since this daemon started (it listed the posts then, as post.get says them).
    /// </summary>
    public bool? ShownAwaiting(string post) =>
        _shown.TryGetValue(post, out var p) ? p.TryGetProperty("awaitsResume", out var w) && w.ValueKind == JsonValueKind.True : null;

    /// <summary>The post as that window has it: from the last change it was told of, else as it listed it.</summary>
    public JsonElement Shown(string post) => _shown.TryGetValue(post, out var p) ? p : _listed[post];

    /// <summary>Whether that window offers a reply box on the post: from the last change it was told of, else as it listed it.</summary>
    public bool ShownReplyable(string post) =>
        Shown(post).GetProperty("replyable").GetBoolean();

    /// <summary>Whether no other daemon holds a terminal it should have: once settled, it can find one that does.</summary>
    public void HoldsAll(bool yes) => _settled = yes;

    /// <summary>It stops serving: nothing it does after this reaches the files.</summary>
    public void Stop()
    {
        Follow.Freeze();
        Posts.Store.StopAlarm();
    }

    /// <summary>The resume records are on disk, where the next daemon reads them.</summary>
    public Task FlushRecordsAsync() => _records.FlushAsync();

    /// <summary>Leaves the files as a daemon that kept no record of conversations does.</summary>
    public void ForgetConversations()
    {
        using var db = Posts.Store.OpenFile!();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM agent_conversations";
        cmd.ExecuteNonQuery();
    }

    /// <summary>For the end of the scenario only: ending a terminal here revokes its token, which outlives a daemon that dies.</summary>
    public void Dispose()
    {
        Processes.ProcessGone = null;
        Questions.Dispose();
        Follow.Dispose();
        // Its timers run on the machine's clock: left on, they keep every scenario's daemon in memory until the driver ends.
        Processes.DisposeChatQueue();
        foreach (var (process, _) in _terminals.Values)
            try { process.Dispose(); } catch (Exception) { }
        try { _records.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10)); } catch (Exception) { }
    }
}
