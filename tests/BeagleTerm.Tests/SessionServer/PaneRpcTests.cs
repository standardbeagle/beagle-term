using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Panes;

/// <summary>
/// <c>pane.*</c>, what the fake tmux answers from. The caller is beaglectl on its own connection; the
/// window holding the leader is told about every change to the leader's window so it can show a
/// teammate as a tile beside it.
/// </summary>
public class PaneRpcTests
{
    /// <summary>A terminal that runs until it is killed, and then exits at once.</summary>
    private sealed class KillablePty : IPtyConnection
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public KillablePty() => ReaderStream = new Reader(_killed.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool Killed => _killed.Task.IsCompleted;
        public bool WaitForExit(int ms) => Killed;
        public void Kill() => _killed.TrySetResult();
        public void Resize(int c, int r) { }
        public void Dispose() => _killed.TrySetResult();

        private sealed class Reader(Task killed) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await killed.WaitAsync(ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private sealed class Rig
    {
        public required ProcessRpcHandler Handler { get; init; }
        public required Peer Window { get; init; }
        public required Peer Cli { get; init; }
        public required ConcurrentDictionary<string, ServerClient> Clients { get; init; }
        public required int Leader { get; init; }
        public required KillablePty LeaderPty { get; init; }
        public List<ProcessRpcHandler.PaneSpawn> Spawns { get; } = [];
        public Dictionary<string, KillablePty> Ptys { get; } = [];
    }

    private static Peer NewPeer(ConcurrentDictionary<string, ServerClient> clients)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        return new Peer(client, sink);
    }

    private static ManagedProcess NewProcess(string id, string command, KillablePty pty) =>
        new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null);

    /// <summary>Leader p1 (its own window), held by <c>Window</c>; <c>Cli</c> is the fake tmux.</summary>
    private static Rig NewRig()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var pty = new KillablePty();
        var leader = NewProcess("p1", "bash", pty);
        leader.AttachAndStartReading(null);
        handler.SeedProcessForTest(leader);
        var window = NewPeer(clients);
        handler.SeedOwnerForTest("p1", window.Client.Id);
        var number = handler.Panes.Allocate();
        handler.Panes.Bind("p1", number, number, cwd: Path.GetTempPath());

        var rig = new Rig
        {
            Handler = handler, Window = window, Cli = NewPeer(clients), Clients = clients,
            Leader = number, LeaderPty = pty,
        };
        var next = 0;
        handler.SpawnPaneOverride = (spawn, _) =>
        {
            rig.Spawns.Add(spawn);
            var id = $"t{++next}";
            var p = new KillablePty();
            rig.Ptys[id] = p;
            return Task.FromResult(NewProcess(id, spawn.Command, p));
        };
        return rig;
    }

    private static async Task<JsonElement> CallAsync(Rig rig, string method, object args)
    {
        rig.Cli.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await rig.Handler.HandleAsync(method, rig.Cli.Client, request, CancellationToken.None);
        return JsonDocument.Parse(rig.Cli.Sink.ToArray()).RootElement.Clone();
    }

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

    /// <summary>Notifications are written without being awaited; give the write a moment to land.</summary>
    private static async Task<JsonElement> NotificationAsync(Peer p, string method)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            var hit = Frames(p).FirstOrDefault(f => f.TryGetProperty("method", out var m) && m.GetString() == method);
            if (hit.ValueKind != JsonValueKind.Undefined) return hit.GetProperty("params");
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no {method} notification");
            await Task.Delay(10);
        }
    }

    private static string LeaderId(Rig rig) => PaneRegistry.PaneId(rig.Leader);

    [Fact]
    public async Task Split_JoinsTheSourcesWindow_AndTellsTheWindowHoldingIt()
    {
        var rig = NewRig();
        var cwd = Path.GetTempPath();
        var reply = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" }, cwd });

        var result = reply.GetProperty("result");
        var paneId = result.GetProperty("paneId").GetString()!;
        Assert.NotEqual(LeaderId(rig), paneId);
        Assert.Equal(PaneRegistry.WindowId(rig.Leader), result.GetProperty("windowId").GetString());
        Assert.Equal("t1", result.GetProperty("processId").GetString());

        var spawn = Assert.Single(rig.Spawns);
        Assert.Equal("sm-7", spawn.SessionManagerId);
        Assert.Equal(paneId, spawn.PaneId);
        Assert.Equal(cwd, spawn.Cwd);
        Assert.Equal((100, 30), (spawn.Cols, spawn.Rows)); // the source's geometry
        Assert.Equal(["-c", "cat"], spawn.Args); // one argument is a shell command line, as tmux runs it

        var opened = await NotificationAsync(rig.Window, "process.paneOpened");
        var pane = opened.GetProperty("pane");
        Assert.Equal("t1", pane.GetProperty("processId").GetString());
        Assert.Equal(paneId, pane.GetProperty("paneId").GetString());
        Assert.Equal(PaneRegistry.WindowId(rig.Leader), pane.GetProperty("windowId").GetString());
        Assert.Equal("sm-7", pane.GetProperty("sessionManagerId").GetString());
        Assert.Equal("p1", opened.GetProperty("sourceProcessId").GetString());
        Assert.Equal("p1", opened.GetProperty("rootProcessId").GetString());
        Assert.DoesNotContain(Frames(rig.Cli), f => f.TryGetProperty("method", out _));
    }

    [Fact]
    public async Task ASplitOfATeammate_StaysInTheLeadersWindow_AndTheLeadersHolderIsTold()
    {
        // The teammate has no holder of its own yet: the window attaches it after it hears of it.
        var rig = NewRig();
        var first = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) }))
            .GetProperty("result").GetProperty("paneId").GetString();
        rig.Window.Sink.SetLength(0);

        var second = await CallAsync(rig, "pane.split", new { target = first });
        Assert.Equal(PaneRegistry.WindowId(rig.Leader), second.GetProperty("result").GetProperty("windowId").GetString());
        var opened = await NotificationAsync(rig.Window, "process.paneOpened");
        Assert.Equal("t1", opened.GetProperty("sourceProcessId").GetString());
        Assert.Equal("p1", opened.GetProperty("rootProcessId").GetString());
    }

    [Fact]
    public async Task OnlyTheWindowHolder_IsTold()
    {
        var rig = NewRig();
        var otherWindow = NewPeer(rig.Clients);
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) });
        await NotificationAsync(rig.Window, "process.paneOpened");
        Assert.Empty(Frames(otherWindow));
    }

    [Fact]
    public async Task List_PutsTheLeaderFirst_AndFocusesTheNamedPane()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" } }))
            .GetProperty("result").GetProperty("paneId").GetString();
        await CallAsync(rig, "pane.setTitle", new { target = mate, title = "researcher" });

        var byWindow = (await CallAsync(rig, "pane.list", new { target = PaneRegistry.WindowId(rig.Leader) })).GetProperty("result");
        var panes = byWindow.GetProperty("panes").EnumerateArray().ToArray();
        Assert.Equal([LeaderId(rig), mate], panes.Select(p => p.GetProperty("paneId").GetString()));
        Assert.Equal([0, 1], panes.Select(p => p.GetProperty("index").GetInt32()));
        Assert.True(panes[0].GetProperty("active").GetBoolean());
        Assert.False(panes[1].GetProperty("active").GetBoolean());
        Assert.Equal("p1", panes[0].GetProperty("processId").GetString());
        Assert.Equal("researcher", panes[1].GetProperty("title").GetString());
        Assert.Equal(LeaderId(rig), byWindow.GetProperty("focus").GetString());
        Assert.True(Path.IsPathRooted(byWindow.GetProperty("defaultShell").GetString()));

        var byPane = (await CallAsync(rig, "pane.list", new { target = mate })).GetProperty("result");
        Assert.Equal(mate, byPane.GetProperty("focus").GetString());
        Assert.Equal(PaneRegistry.WindowId(rig.Leader), byPane.GetProperty("windowId").GetString());
    }

    [Fact]
    public async Task List_LeavesOutAPaneWhoseProcessExited()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) }))
            .GetProperty("result").GetProperty("paneId").GetString();
        // A pane whose process is no longer live (still registered, its exit not processed yet).
        rig.Handler.Panes.Bind("ghost", rig.Handler.Panes.Allocate(), rig.Leader);
        var panes = (await CallAsync(rig, "pane.list", new { target = LeaderId(rig) }))
            .GetProperty("result").GetProperty("panes").EnumerateArray().Select(p => p.GetProperty("paneId").GetString());
        Assert.Equal([LeaderId(rig), mate], panes);
    }

    [Fact]
    public async Task Respawn_WithoutKill_IsRefused_LikeTmux()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, "pane.respawn", new { target = LeaderId(rig), argv = new[] { "bash" } });
        Assert.Equal("pane-active", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(rig.Spawns);
        Assert.False(rig.LeaderPty.Killed);
    }

    [Fact]
    public async Task Respawn_StartsANewTerminalUnderTheSamePane_AndTellsTheWindowWhatItReplaces()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" } }))
            .GetProperty("result").GetProperty("paneId").GetString()!;
        await CallAsync(rig, "pane.setTitle", new { target = mate, title = "tester" });
        rig.Window.Sink.SetLength(0);

        var reply = await CallAsync(rig, "pane.respawn",
            new { target = mate, kill = true, argv = new[] { "cd /w && env A=b claude --agent x" } });

        var result = reply.GetProperty("result");
        Assert.Equal(mate, result.GetProperty("paneId").GetString());
        Assert.Equal("t2", result.GetProperty("processId").GetString());
        Assert.Equal("t2", rig.Handler.Panes.ResolveProcess(mate));
        Assert.False(rig.Handler.Panes.TryGet("t1", out _));
        Assert.True(rig.Ptys["t1"].Killed);
        Assert.Equal(["-c", "cd /w && env A=b claude --agent x"], rig.Spawns[1].Args);
        Assert.Equal(mate, rig.Spawns[1].PaneId);

        var respawned = await NotificationAsync(rig.Window, "process.paneRespawned");
        Assert.Equal("t1", respawned.GetProperty("replacesProcessId").GetString());
        var pane = respawned.GetProperty("pane");
        Assert.Equal("t2", pane.GetProperty("processId").GetString());
        Assert.Equal(mate, pane.GetProperty("paneId").GetString());
        Assert.Equal("tester", pane.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Respawn_KeepsThePanesDirectory_WhenNoneIsGiven()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.respawn", new { target = LeaderId(rig), kill = true });
        Assert.Equal(Path.GetTempPath(), Assert.Single(rig.Spawns).Cwd);
    }

    [Fact]
    public async Task Kill_EndsTheTerminal_AndTellsTheWindowToTakeTheTileAway()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) }))
            .GetProperty("result").GetProperty("paneId").GetString();
        rig.Window.Sink.SetLength(0);

        var reply = await CallAsync(rig, "pane.kill", new { target = mate });
        Assert.Equal(mate, reply.GetProperty("result").GetProperty("paneId").GetString());
        Assert.True(reply.GetProperty("result").GetProperty("exited").GetBoolean());
        Assert.True(rig.Ptys["t1"].Killed);

        var closed = await NotificationAsync(rig.Window, "process.paneClosed");
        Assert.Equal("t1", closed.GetProperty("processId").GetString());
        Assert.Equal(mate, closed.GetProperty("paneId").GetString());
    }

    [Fact]
    public async Task SetTitle_NamesTheTile_WithoutControlCharacters_AndBounded()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, "pane.setTitle", new { target = LeaderId(rig), title = "  lead\u001b[31m" + new string('x', 200) });
        var title = reply.GetProperty("result").GetProperty("title").GetString()!;
        Assert.StartsWith("lead[31m", title);
        Assert.Equal(ProcessRpcHandler.MaxPaneTitleChars, title.Length);
        Assert.DoesNotContain(title, char.IsControl);

        var titled = await NotificationAsync(rig.Window, "process.paneTitled");
        Assert.Equal("p1", titled.GetProperty("processId").GetString());
        Assert.Equal(title, titled.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("pane.split")]
    [InlineData("pane.respawn")]
    [InlineData("pane.kill")]
    [InlineData("pane.setTitle")]
    [InlineData("pane.list")]
    public async Task AnUnknownTarget_IsNoPane(string method)
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, method, new { target = "%999", kill = true, title = "x" });
        Assert.Equal("no-pane", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(rig.Spawns);
        Assert.Empty(Frames(rig.Window));
    }

    [Fact]
    public async Task ASplitWhoseProgramIsMissing_IsNotFound_AndOpensNoPane()
    {
        var rig = NewRig();
        rig.Handler.SpawnPaneOverride = (_, _) => throw new ExecutableNotFoundException("nope");
        var reply = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "nope", "x" } });
        Assert.Equal("not-found", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Single(rig.Handler.Panes.InWindow(rig.Leader));
        Assert.Empty(Frames(rig.Window));
    }

    [Fact]
    public void PaneCommand_None_IsTheUsersShell()
    {
        var (command, args) = ProcessRpcHandler.PaneCommand([], () => "/posix/sh");
        Assert.False(string.IsNullOrEmpty(command));
        Assert.NotEqual("/posix/sh", command);
        Assert.Empty(args);
    }

    [Fact]
    public void PaneCommand_One_IsAShellCommandLine()
    {
        var (command, args) = ProcessRpcHandler.PaneCommand(["cd /w && claude"], () => "/posix/sh");
        Assert.Equal("/posix/sh", command);
        Assert.Equal(["-c", "cd /w && claude"], args);
    }

    [Fact]
    public void PaneCommand_Many_IsArgv()
    {
        var (command, args) = ProcessRpcHandler.PaneCommand(["claude", "--agent", "x y"], () => "/posix/sh");
        Assert.Equal("claude", command);
        Assert.Equal(["--agent", "x y"], args);
    }

    [Fact]
    public void PaneCommand_ShellPaths_MapToTheHostsShell_OnWindowsOnly()
    {
        var (command, args) = ProcessRpcHandler.PaneCommand(["/bin/sh", "-c", "claude"], () => "C:/Git/bin/bash.exe");
        Assert.Equal(OperatingSystem.IsWindows() ? "C:/Git/bin/bash.exe" : "/bin/sh", command);
        Assert.Equal(["-c", "claude"], args);
        var (env, _) = ProcessRpcHandler.PaneCommand(["/usr/bin/env", "A=b", "claude"], () => "x");
        Assert.Equal(OperatingSystem.IsWindows() ? "env" : "/usr/bin/env", env);
    }

    [Fact]
    public void PosixShell_IsAnAbsolutePath()
    {
        // show-options -Av default-shell: Claude Code falls back to /bin/sh for anything else.
        Assert.True(Path.IsPathRooted(ProcessRpcHandler.PosixShell()));
    }

    [Fact]
    public void PaneMethods_AreRegistered_WithOrderingPolicies()
    {
        var handler = new ProcessRpcHandler(new(), new());
        foreach (var method in new[] { "pane.split", "pane.respawn", "pane.kill", "pane.list", "pane.setTitle" })
        {
            Assert.Contains(method, handler.RegisteredMethods);
            Assert.True(DispatchOrdering.HasPolicy(method), method);
        }
    }

    [Fact]
    public void SplitAndList_RunAtOnce_ChangesToOnePaneStayInOrder()
    {
        static string? Key(string method, string target) => DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, new { target }))!, authenticated: true);

        Assert.Null(Key("pane.split", "%1"));
        Assert.Null(Key("pane.list", "%1"));
        Assert.NotNull(Key("pane.kill", "%2"));
        Assert.Equal(Key("pane.respawn", "%2"), Key("pane.kill", "%2"));
        Assert.Equal(Key("pane.setTitle", "%2"), Key("pane.kill", "%2"));
        Assert.NotEqual(Key("pane.kill", "%2"), Key("pane.kill", "%3"));
        // Never the process's own chain: a pane change must not queue behind the pane's own input.
        Assert.NotEqual(Key("pane.kill", "%2"), DispatchOrdering.KeyFor(
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.input", new { processId = "%2" }))!, true));
    }
}
