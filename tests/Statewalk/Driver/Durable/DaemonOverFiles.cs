using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Statewalk;

/// <summary>
/// One daemon's handlers over a <c>posts.db</c>, as far as answers and mail reach: terminals (ProcessRpcHandler), mailboxes
/// (MessageRpcHandler over a MailboxStore), surfaces and posts (SurfaceRpcHandler and PostRpcHandler over one PostStore),
/// wired as SessionServer wires them. A daemon that dies is dropped, and the next one is another of these over the same
/// files: nothing of the first one's memory reaches it. A terminal that outlives its daemon is a new
/// <see cref="ManagedProcess"/> under the same id, and its token stays the one it has.
/// </summary>
sealed class DaemonOverFiles : IDisposable
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly Dictionary<string, (ManagedProcess Process, FeedPty Pty)> _terminals = new(StringComparer.Ordinal);

    public DaemonOverFiles(string db, TimeProvider? time = null)
    {
        // The mailboxes after the posts, as SessionServer opens them: the post store makes the file.
        var posts = new PostStore(db);
        Processes = new ProcessRpcHandler(new(), _clients);
        Messages = new MessageRpcHandler(Processes, mailboxes: new ProcessMailboxes(new MailboxStore(db), time));
        Surfaces = new SurfaceRpcHandler(Messages.Resolve);
        Posts = new PostRpcHandler(posts, new ProjectRpcHandler())
        {
            DescribeProcess = pid => Processes.TryGetLiveProcess(pid, out var p) ? (p.Model.Name, p.DetectedAgent, p.LaunchCwd) : null,
        };
        Posts.UseDelivery(Surfaces.UsePosts(posts));
        Posts.Pages = Surfaces.Pages;
        Messages.WireAnswers(Posts.Delivery, IsLive);
        Posts.Given = Messages.Deliveries;
        Messages.GiveAnswer = Posts.AnswerAsync;
        var notices = new HostNotices(posts);
        Messages.GivenEnded = end => notices.GivenEnded(end.Id, end.Title, end.Body);
        Processes.ProcessGone = pid =>
        {
            Surfaces.OnProcessGone(pid);
            Messages.OnProcessGone(pid);
        };
        Window = NewPeer();
        Window.Client.TryDeclareWindow();
    }

    public ProcessRpcHandler Processes { get; }
    public MessageRpcHandler Messages { get; }
    public SurfaceRpcHandler Surfaces { get; }
    public PostRpcHandler Posts { get; }
    public Peer Window { get; }

    public Peer NewPeer() => new(_clients);

    public void Terminal(string id, string command)
    {
        var pty = new FeedPty();
        var process = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, Processes.OnProcessExited, hasScreen: true) { ProcessTable = () => [] };
        process.AttachAndStartReading(Window.Client);
        Processes.SeedProcessForTest(process);
        Processes.SeedOwnerForTest(id, Window.Client.Id);
        _terminals[id] = (process, pty);
    }

    public bool IsLive(string id) => Processes.TryGetLiveProcess(id, out _);

    /// <summary>The terminal's program ends; done once the daemon has told everyone it went.</summary>
    public async Task<bool> EndAsync(string id)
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
        // Its end includes telling who wrote to it, after which its mail is dropped: the daemon does that beside the exit.
        await Messages.SweepNeverTakenOverAsync();
        return !IsLive(id);
    }

    /// <summary>
    /// Sends a request on a connection whose peer is gone by the time the reply is written. True when the daemon found out.
    /// </summary>
    public async Task<bool> OnADyingConnectionAsync(RpcHandlerBase handler, string method, JsonObject args)
    {
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(new BrokenPipe(), new UTF8Encoding(false)) { AutoFlush = true }) { Callers = new CallerDirectory(_clients) };
        _clients[client.Id] = client;
        try
        {
            await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { _clients.TryRemove(client.Id, out _); }
        return client.IsFaulted;
    }

    /// <summary>
    /// For the end of the scenario only: ending a terminal here revokes its token, which is this process's, and a daemon
    /// that dies takes neither. One that has ended is left alone until then.
    /// </summary>
    public void Dispose()
    {
        Processes.ProcessGone = null;
        // Its timers run on the machine's clock: left on, they keep every scenario's daemon in memory until the driver ends.
        Processes.DisposeChatQueue();
        foreach (var (process, _) in _terminals.Values)
            try { process.Dispose(); } catch (Exception) { }
    }

    private sealed class BrokenPipe : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("broken pipe");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("broken pipe");
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("broken pipe");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("broken pipe");
    }
}

/// <summary>The scenario's <c>posts.db</c>, read past the daemon (what is really on disk) and made to refuse writes.</summary>
sealed class PostsFile(string directory)
{
    public string Path { get; } = System.IO.Path.Combine(directory, "posts.db");

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    /// <summary>The first column of every row of <paramref name="sql"/>.</summary>
    public List<string> Read(string sql, string? value = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        if (value is not null) cmd.Parameters.AddWithValue("$v", value);
        var rows = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add(r.GetString(0));
        return rows;
    }

    /// <summary>From here on one row cannot be saved in <paramref name="table"/>, and every other can.</summary>
    public void RefuseOne(string table, string id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"CREATE TRIGGER statewalk_one BEFORE INSERT ON {table} WHEN NEW.id = '{id}' BEGIN SELECT RAISE(ABORT, 'this row fails'); END";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// From here on these writes to <paramref name="table"/> fail inside SQLite, for every connection and every later
    /// daemon, as they do on a full disk; or they work again.
    /// </summary>
    public void Refuse(string table, bool refuse, params string[] writes)
    {
        using var db = Open();
        foreach (var write in writes)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = refuse
                ? $"CREATE TRIGGER statewalk_{write} BEFORE {write} ON {table} BEGIN SELECT RAISE(ABORT, 'database or disk is full'); END"
                : $"DROP TRIGGER statewalk_{write}";
            cmd.ExecuteNonQuery();
        }
    }
}
