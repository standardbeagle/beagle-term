using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What the phone's Terminals list needs from the daemon (W3-contract.md §3.4, §3.6):
/// <c>process.listActivity</c> describes every live terminal as <c>process.activity</c> would — its agent, title and
/// unread ended turn — plus the project it was started in, so a client that just connected lists all of them (it used to
/// see only working and waiting ones); and <c>process.spawnInProject</c> starts the user's shell in a project's checkout
/// from a project key alone.
/// </summary>
public class ProjectTerminalRpcTests
{
    private sealed class QuietPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new BlockingReader();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class BlockingReader : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    /// <summary>What a client is sent, with something that happens the moment it is.</summary>
    private sealed class SentStream : MemoryStream
    {
        public Action? Once;
        private void Sent() => Interlocked.Exchange(ref Once, null)?.Invoke();
        public override void Write(byte[] b, int o, int c) { base.Write(b, o, c); Sent(); }
        public override void Write(ReadOnlySpan<byte> b) { base.Write(b); Sent(); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) { base.Write(b.Span); Sent(); return default; }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) { base.Write(b, o, c); Sent(); return Task.CompletedTask; }
    }

    private sealed class Conn
    {
        public readonly SentStream Sink = new();
        public readonly ServerClient Client;
        public Conn() => Client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(Sink, new UTF8Encoding(false)) { AutoFlush = true });
    }

    private static ManagedProcess Process(string id, string? launchCwd)
    {
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        return new ManagedProcess(model, new QuietPty(), onExited: null) { ProcessTable = () => [], LaunchCwd = launchCwd };
    }

    private static (ProcessRpcHandler Handler, Conn Window) Make()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var window = new Conn();
        clients[window.Client.Id] = window.Client;
        Assert.True(window.Client.TryDeclareWindow());
        return (handler, window);
    }

    private static async Task<JsonElement> CallAsync(ProcessRpcHandler handler, Conn conn, string method, object args)
    {
        conn.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await handler.HandleAsync(method, conn.Client, request, CancellationToken.None);
        var lines = Encoding.UTF8.GetString(conn.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return JsonDocument.Parse(lines.Single(l => l.Contains("\"id\":7"))).RootElement.Clone();
    }

    /// <summary>Null or left out (the wire omits nulls): either reads as "none" to every client.</summary>
    private static bool IsAbsent(JsonElement row, string name) =>
        !row.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r)
            ? r.GetString() : null;

    [Fact]
    public async Task TheListing_NamesEachTerminalsProject_AndItsUnreadEndedTurn_ReadingAProjectOncePerFolder()
    {
        var (handler, window) = Make();
        var id = "pt-" + Guid.NewGuid().ToString("N");
        var other = "pt-" + Guid.NewGuid().ToString("N");
        var bare = "pt-" + Guid.NewGuid().ToString("N");
        handler.SeedProcessForTest(Process(id, "/work/demo"));
        handler.SeedProcessForTest(Process(other, "/work/demo"));
        handler.SeedProcessForTest(Process(bare, null));
        var reads = 0;
        handler.ProjectOfCwd = cwd => { reads++; return cwd == "/work/demo" ? ("repo:/work/demo", "demo") : null; };
        var at = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        handler.OutcomeOf = pid => pid == id ? new ActivityPublisher.TurnOutcome(at, "All tests pass.") : null;

        var reply = await CallAsync(handler, window, "process.listActivity", new { });
        var rows = reply.GetProperty("result").GetProperty("processes").EnumerateArray()
            .ToDictionary(r => r.GetProperty("processId").GetString()!);

        Assert.Equal("repo:/work/demo", rows[id].GetProperty("project").GetProperty("key").GetString());
        Assert.Equal("demo", rows[id].GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("demo", rows[other].GetProperty("project").GetProperty("name").GetString());
        Assert.True(IsAbsent(rows[bare], "project"));
        Assert.Equal(1, reads);
        var outcome = rows[id].GetProperty("outcome");
        Assert.Equal(new DateTimeOffset(at).ToUnixTimeMilliseconds(), outcome.GetProperty("at").GetInt64());
        Assert.Equal("All tests pass.", outcome.GetProperty("said").GetString());
        Assert.Equal("finished", outcome.GetProperty("kind").GetString());
        Assert.True(IsAbsent(rows[other], "outcome"));
    }

    [Fact]
    public async Task TheListing_SaysEachProjectsBranch_AndAFolderLabel_ForATerminalInNoProject()
    {
        var (handler, window) = Make();
        var onMain = "pt-" + Guid.NewGuid().ToString("N");
        var onFeature = "pt-" + Guid.NewGuid().ToString("N");
        var loose = "pt-" + Guid.NewGuid().ToString("N");
        var atHome = "pt-" + Guid.NewGuid().ToString("N");
        var nowhere = "pt-" + Guid.NewGuid().ToString("N");
        handler.SeedProcessForTest(Process(onMain, "/work/demo"));
        handler.SeedProcessForTest(Process(onFeature, "/work/demo-wt"));
        handler.SeedProcessForTest(Process(loose, "/srv/scratch/notes"));
        handler.SeedProcessForTest(Process(atHome, "/home/me"));
        handler.SeedProcessForTest(Process(nowhere, null));
        handler.HomeDirectory = "/home/me";
        handler.ProjectOfCwd = cwd => cwd is "/work/demo" or "/work/demo-wt" ? ("repo:/work/demo", "demo") : null;
        handler.BranchOfCwd = cwd => cwd == "/work/demo" ? "main" : cwd == "/work/demo-wt" ? "feature/cards" : null;

        var reply = await CallAsync(handler, window, "process.listActivity", new { });
        var rows = reply.GetProperty("result").GetProperty("processes").EnumerateArray()
            .ToDictionary(r => r.GetProperty("processId").GetString()!);

        // One project, two checkouts: the branch is what differs, and it is the daemon's to say.
        Assert.Equal("demo", rows[onMain].GetProperty("project").GetProperty("name").GetString());
        Assert.Equal("main", rows[onMain].GetProperty("project").GetProperty("branch").GetString());
        Assert.Equal("feature/cards", rows[onFeature].GetProperty("project").GetProperty("branch").GetString());
        Assert.True(IsAbsent(rows[onMain], "folder"));
        // No project: the folder's last two segments, or relative to home; nothing at all with no folder.
        Assert.True(IsAbsent(rows[loose], "project"));
        Assert.Equal("scratch/notes", rows[loose].GetProperty("folder").GetString());
        Assert.Equal("~", rows[atHome].GetProperty("folder").GetString());
        Assert.True(IsAbsent(rows[nowhere], "folder"));
    }

    [Fact]
    public async Task SpawnInProject_TakesAProjectKey_AndRefusesWithAReason()
    {
        var (handler, window) = Make();
        Assert.Equal("bad-request", Reason(await CallAsync(handler, window, "process.spawnInProject", new { })));

        handler.ProjectRoot = _ => null;
        Assert.Equal("no-folder", Reason(await CallAsync(handler, window, "process.spawnInProject", new { project = "repo:/gone" })));

        // A host with no live session manager has nothing to start it in; nothing connects one.
        handler.ProjectRoot = _ => AppContext.BaseDirectory;
        Assert.Equal("no-session", Reason(await CallAsync(handler, window, "process.spawnInProject", new { project = "repo:/work/demo" })));
    }

    /// <summary>
    /// A PowerShell remoting tab is a session manager of this daemon that starts no programs here. Ids are random, so
    /// "the first one" was the remoting tab as often as not, and the terminal, the backlog item or the action failed
    /// beside a local session that would have started it.
    /// </summary>
    [Fact]
    public async Task WithARemotingTabOpen_TheLocalSessionStartsTheWork_AndAloneThereIsNoSessionYet()
    {
        var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
        var handler = new ProcessRpcHandler(managers, new ConcurrentDictionary<string, ServerClient>())
        {
            ProjectRoot = _ => AppContext.BaseDirectory,
        };
        using var remoting = new SessionManagerInstance("sm-a-remoting", "test", ConnectionKind.PsRemote, "psremote://ops@srv01?transport=wsman");
        managers[remoting.Id] = remoting;

        Assert.Null(handler.SessionManagerForAgentTerminal(null));
        Assert.False(handler.CanStartBacklogItem);
        Assert.False(handler.CanStartActions);
        Assert.Equal("no-session", Reason(await CallAsync(handler, new Conn(), "process.spawnInProject", new { project = "repo:/work/demo" })));

        using var local = new SessionManagerInstance("sm-b-local", "test");
        managers[local.Id] = local;

        Assert.Same(local, handler.AnyLocalManager);
        Assert.Same(local, handler.SessionManagerForAgentTerminal(null));
        Assert.True(handler.CanStartBacklogItem);
        Assert.True(handler.CanStartActions);
    }

    [Fact]
    public async Task SpawnInProject_SaysWhenNobodyCanTellWhetherItStarted()
    {
        var (handler, window) = Make();
        handler.ProjectRoot = _ => AppContext.BaseDirectory;
        handler.SpawnInProjectOverride = (_, _, _, _) =>
            throw new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new TimeoutException("no answer"));
        Assert.Equal("start-unsure", Reason(await CallAsync(handler, window, "process.spawnInProject", new { project = "repo:/work/demo" })));
    }

    [Fact]
    public async Task SpawnInProject_StartsTheUsersShell_InTheProjectsFolder_Unheld_AndListsIt()
    {
        var (handler, window) = Make();
        var root = AppContext.BaseDirectory;
        handler.ProjectRoot = key => key == "repo:/work/demo" ? root : null;
        string? startedShell = null, startedIn = null;
        var id = "pt-" + Guid.NewGuid().ToString("N");
        handler.SpawnInProjectOverride = (_, shell, cwd, _) =>
        {
            startedShell = shell;
            startedIn = cwd;
            return Task.FromResult(Process(id, null));
        };

        var reply = await CallAsync(handler, window, "process.spawnInProject", new { project = "repo:/work/demo" });

        Assert.Equal(id, reply.GetProperty("result").GetProperty("processId").GetString());
        Assert.Equal(root, startedIn);
        Assert.False(string.IsNullOrEmpty(startedShell));
        Assert.True(handler.TryGetLiveProcess(id, out var managed));
        Assert.Equal(root, managed.LaunchCwd);
        // Unheld: no client's disconnect ends it, and the window's dock lists it until a desktop shows it.
        Assert.False(handler.TryGetOwnerClient(id, out _));
        var list = await CallAsync(handler, window, "process.listActivity", new { });
        Assert.Contains(list.GetProperty("result").GetProperty("processes").EnumerateArray(), r => r.GetProperty("processId").GetString() == id);
    }

    /// <summary>The phone attaches on the answer, and the server only then starts to read the terminal for nobody.</summary>
    [Fact]
    public async Task SpawnInProject_AWindowThatAttachesOnTheAnswer_KeepsTheTerminal()
    {
        var (handler, window) = Make();
        handler.ProjectRoot = _ => AppContext.BaseDirectory;
        var process = Process("pt-" + Guid.NewGuid().ToString("N"), null);
        handler.SpawnInProjectOverride = (_, _, _, _) => Task.FromResult(process);
        var attached = false;
        window.Sink.Once = () => attached = process.TryClaim(window.Client, 80, 24);

        await CallAsync(handler, window, "process.spawnInProject", new { project = "repo:/work/demo" });

        Assert.True(attached);
        Assert.Equal(window.Client.Id, process.AttachedClientId);
    }
}
