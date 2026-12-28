using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Panes;

/// <summary>
/// <c>pane.*</c>, what the fake tmux answers from. The caller is bctl on its own connection; the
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
        public int Pid { get; init; }
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool Killed => _killed.Task.IsCompleted;
        public bool WaitForExit(int ms) => Killed;
        /// <summary>What happens elsewhere while this one is being ended.</summary>
        public Action? OnKill { get; set; }
        public void Kill()
        {
            OnKill?.Invoke();
            _killed.TrySetResult();
        }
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

    private static ManagedProcess NewProcess(string id, string command, KillablePty pty, string[]? args = null) =>
        new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = command, Args = args ?? [], Name = command,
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
        handler.Panes.Bind("p1", number, number, cwd: AppContext.BaseDirectory);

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
            return Task.FromResult(NewProcess(id, spawn.Command, p, spawn.Args));
        };
        return rig;
    }

    /// <summary>
    /// Sends from the fake tmux. Like the real one, it runs inside the pane the request names as
    /// <c>caller</c>, so it carries that pane's process token; the daemon believes the token, and
    /// <c>caller</c> only confirms it.
    /// </summary>
    private static async Task<JsonElement> CallAsync(Rig rig, string method, object args)
    {
        rig.Cli.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (node["caller"]?.GetValue<string>() is { Length: > 0 } caller && !node.ContainsKey(ProcessTokens.Param)
            && (caller[0] == '%' ? rig.Handler.Panes.ResolveProcess(caller) : caller) is { } callerPid)
            node[ProcessTokens.Param] = ProcessTokens.Issue(callerPid);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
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
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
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
        var cwd = AppContext.BaseDirectory;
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
        // The window records the command line it is told, and a restart after the daemon's runs it:
        // an empty list here came back as a bare `ssh` printing its usage.
        Assert.Equal(["-c", "cat"], pane.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray());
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
        // As in tmux, split-window (without -d) made the new pane the window's active one; the leader
        // still lists first.
        Assert.False(panes[0].GetProperty("active").GetBoolean());
        Assert.True(panes[1].GetProperty("active").GetBoolean());
        Assert.Equal("p1", panes[0].GetProperty("processId").GetString());
        Assert.Equal("researcher", panes[1].GetProperty("title").GetString());
        Assert.Equal(mate, byWindow.GetProperty("focus").GetString());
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
            new { target = mate, kill = true, caller = LeaderId(rig), argv = new[] { "cd /w && env A=b claude --agent x" } });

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
    public async Task Respawn_OfAPaneThatEndsWhileTheNewProgramStarts_LeavesNothingRunningWithoutAPane()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        GiveTile(rig, "t1");
        var spawn = rig.Handler.SpawnPaneOverride!;
        rig.Handler.SpawnPaneOverride = (s, ct) =>
        {
            rig.Handler.OnProcessExited("sm-7", "t1", 0);
            return spawn(s, ct);
        };

        var reply = await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = LeaderId(rig) });

        Assert.Equal("no-pane", Reason(reply));
        Assert.True(rig.Ptys["t2"].Killed);
        Assert.Null(rig.Handler.Panes.ResolveProcess(mate));
        // A restart of the tile names t1: told of t2, which was ended, it would start nothing.
        Assert.Equal(("t1", false), rig.Handler.TileStarts.Of("tile"));
    }

    [Fact]
    public async Task Respawn_OfAPaneAnotherOneRespawnsFirst_LeavesTheOthersProgramInIt()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        GiveTile(rig, "t1");
        var spawn = rig.Handler.SpawnPaneOverride!;
        var other = NewPeer(rig.Clients); // each tmux command is a connection of its own, so the two run side by side
        Task<TileStarts.Outcome>? waits = null;
        bool? underWay = null;
        rig.Handler.SpawnPaneOverride = async (s, ct) =>
        {
            rig.Handler.SpawnPaneOverride = spawn;
            waits = WaitForTile(rig, "t1");
            var second = JsonSerializer.SerializeToNode(new { target = mate, kill = true, caller = LeaderId(rig) })!.AsObject();
            second[ProcessTokens.Param] = ProcessTokens.Issue("p1");
            await rig.Handler.HandleAsync("pane.respawn", other.Client,
                JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(8, "pane.respawn", second))!, ct);
            var mine = await spawn(s, ct);
            rig.Ptys["t3"].OnKill = () => underWay ??= rig.Handler.TileStarts.Of("tile").UnderWay;
            return mine;
        };

        var reply = await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = LeaderId(rig) });

        Assert.Equal("t2", rig.Handler.Panes.ResolveProcess(mate));
        Assert.False(rig.Ptys["t2"].Killed);
        Assert.Equal("no-pane", Reason(reply));
        Assert.True(rig.Ptys["t3"].Killed);
        // What a shutdown of the desktop ends for the tile: the program that has the pane. It waits until the other has ended.
        Assert.Equal(("t2", false), rig.Handler.TileStarts.Of("tile"));
        Assert.True(underWay);
        // A window that waited to start the tile looks again, and is given t2.
        Assert.Equal(TileStarts.Outcome.Abandoned, await waits!.WaitAsync(TestTimeouts.Hang));
        Assert.Equal("t2", rig.Handler.TileStarts.Take([new("tile:tile", "t1")], "a").Current?.ProcessId);
    }

    [Fact]
    public async Task Respawn_ThatCannotStart_DoesNotRefuseAWindowThatWaitedToStartTheTile()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        GiveTile(rig, "t1");
        Task<TileStarts.Outcome>? waits = null;
        rig.Handler.SpawnPaneOverride = (_, _) =>
        {
            waits = WaitForTile(rig, "t1");
            throw new InvalidOperationException("no such program");
        };

        var reply = await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = LeaderId(rig) });

        Assert.True(reply.TryGetProperty("error", out _));
        Assert.Equal(TileStarts.Outcome.Abandoned, await waits!.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(("t1", false), rig.Handler.TileStarts.Of("tile"));
    }

    /// <summary>Another window asks to start the pane's tile in the place of <paramref name="replaces"/>, and waits for the respawn.</summary>
    private static Task<TileStarts.Outcome> WaitForTile(Rig rig, string replaces) =>
        rig.Handler.TileStarts.WaitAsync(rig.Handler.TileStarts.Take([new("tile:tile", replaces)], "a").Other!, CancellationToken.None);

    /// <summary>The window made the pane's tile, and its row names the pane's first program: nothing has written it since.</summary>
    private static void GiveTile(Rig rig, string processId)
    {
        rig.Handler.TileStarts.RowTile = id => id == processId ? "tile" : null;
        rig.Handler.TileStarts.RowProcess = tile => tile == "tile" ? (processId, null) : null;
    }

    [Fact]
    public async Task Respawn_OfTheActivePane_LeavesItActive()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        Assert.True(rig.Handler.Panes.TryGet("t1", out var pane));
        rig.Handler.Panes.SetActive(pane.Window, "t1");

        await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = LeaderId(rig) });

        Assert.Equal("t2", rig.Handler.Panes.ActiveOf(pane.Window));
    }

    [Fact]
    public async Task Respawn_OfAPaneThatIsJoinedToAnotherWindowMeanwhile_TellsThatWindow()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        var elsewhere = NewPeer(rig.Clients);
        var window = rig.Handler.Panes.Allocate();
        rig.Handler.SeedProcessForTest(NewProcess("p2", "bash", new KillablePty()));
        rig.Handler.SeedOwnerForTest("p2", elsewhere.Client.Id);
        rig.Handler.Panes.Bind("p2", window, window, cwd: AppContext.BaseDirectory);
        var spawn = rig.Handler.SpawnPaneOverride!;
        rig.Handler.SpawnPaneOverride = (s, ct) =>
        {
            rig.Handler.Panes.Move("t1", window);
            return spawn(s, ct);
        };

        await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = LeaderId(rig) });

        var told = await NotificationAsync(elsewhere, "process.paneRespawned");
        Assert.Equal(PaneRegistry.WindowId(window), told.GetProperty("pane").GetProperty("windowId").GetString());
    }

    [Fact]
    public async Task Split_OfAPaneThatIsMovedWhileTheNewProgramStarts_LandsBesideIt()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig); // t1
        var window = rig.Handler.Panes.Allocate();
        var spawn = rig.Handler.SpawnPaneOverride!;
        rig.Handler.SpawnPaneOverride = (s, ct) =>
        {
            rig.Handler.Panes.Move("t1", window);
            return spawn(s, ct);
        };

        var reply = await CallAsync(rig, "pane.split", new { target = mate, caller = LeaderId(rig) });

        Assert.Equal(PaneRegistry.WindowId(window), reply.GetProperty("result").GetProperty("windowId").GetString());
        Assert.True(rig.Handler.Panes.TryGet("t2", out var pane));
        Assert.Equal(window, pane.Window);
    }

    [Fact]
    public async Task Respawn_KeepsThePanesDirectory_WhenNoneIsGiven()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.respawn", new { target = LeaderId(rig), kill = true, caller = LeaderId(rig) });
        Assert.Equal(AppContext.BaseDirectory, Assert.Single(rig.Spawns).Cwd);
    }

    [Fact]
    public async Task Kill_EndsTheTerminal_AndTellsTheWindowToTakeTheTileAway()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) }))
            .GetProperty("result").GetProperty("paneId").GetString();
        rig.Window.Sink.SetLength(0);

        var reply = await CallAsync(rig, "pane.kill", new { target = mate, caller = LeaderId(rig) });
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

    // -- Layout: split placement, new-window, break/join, layout commands, windows ------------------

    /// <summary>
    /// A split from a template (<c>bctl term split --template</c>): the daemon expands it, the
    /// template's program is argv (never PaneCommand's one-string shell line), the task is one
    /// argument, and the pane is named from the template and tagged with it.
    /// </summary>
    [Fact]
    public async Task Split_FromATemplate_StartsItsArgv_NamedAndTagged()
    {
        var rig = NewRig();
        using var temp = TestTempDir.Create("pane-templates");
        var dir = temp.Path;
        File.WriteAllText(Path.Combine(dir, "reviewer.kdl"),
            "command \"claude\" \"--append-system-prompt\" \"{role}\"\nrole \"Read only.\"\nenv \"MODE\" \"review\"\nname-prefix \"rev\"\n");
        rig.Handler.Templates = new BeagleTerm.SessionServer.Templates.AgentTemplateStore(() => dir);
        const string task = "look at \"x\" $(id)\nthen y";

        var reply = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), template = "reviewer", task });

        var result = reply.GetProperty("result");
        var spawn = Assert.Single(rig.Spawns);
        Assert.Equal("claude", spawn.Command);
        Assert.Equal(["--append-system-prompt", "Read only.", task], spawn.Args);
        Assert.Equal("review", spawn.Env!["MODE"]);
        var processId = result.GetProperty("processId").GetString()!;
        Assert.Contains("template:reviewer", rig.Handler.TagsOf(processId));
        Assert.True(rig.Handler.Panes.TryGet(processId, out var pane));
        Assert.Equal($"rev-{pane.Number}", pane.Title);

        var missing = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), template = "nope", task });
        Assert.Equal("template-not-found", missing.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        var both = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), template = "reviewer", argv = new[] { "cat" } });
        Assert.Equal("template-and-command", both.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Single(rig.Spawns); // neither refusal started anything
    }

    [Fact]
    public async Task Split_RelaysHowThePaneWasPlaced()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig), dir = "h", before = true, percent = 30, full = true });
        var split = (await NotificationAsync(rig.Window, "process.paneOpened")).GetProperty("split");
        Assert.Equal("h", split.GetProperty("dir").GetString());
        Assert.True(split.GetProperty("before").GetBoolean());
        Assert.Equal(30, split.GetProperty("percent").GetInt32());
        Assert.True(split.GetProperty("full").GetBoolean());
    }

    [Fact]
    public async Task Split_WithNoPlacement_IsTmuxsDefault_Stacked()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig), percent = 400 });
        var split = (await NotificationAsync(rig.Window, "process.paneOpened")).GetProperty("split");
        Assert.Equal("v", split.GetProperty("dir").GetString());
        Assert.False(split.TryGetProperty("percent", out var pc) && pc.ValueKind != JsonValueKind.Null);
        Assert.False(split.GetProperty("before").GetBoolean());
    }

    [Fact]
    public async Task NewWindow_MakesADesktop_AWindowOfItsOwn_AndTellsTheWindowThatAsked()
    {
        var rig = NewRig();
        var made = new List<string>();
        rig.Handler.CreateWindowDesktop = name => { made.Add(name); return "desk-1"; };

        var reply = await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig), name = "fleet", argv = new[] { "htop" }, detached = true });
        var result = reply.GetProperty("result");
        var paneId = result.GetProperty("paneId").GetString()!;
        // Numbered by its own pane, like any spawn — not the leader's window.
        Assert.Equal("@" + paneId[1..], result.GetProperty("windowId").GetString());
        Assert.NotEqual(PaneRegistry.WindowId(rig.Leader), result.GetProperty("windowId").GetString());
        Assert.Equal("desk-1", result.GetProperty("desktopId").GetString());
        Assert.Equal(["fleet"], made);

        var opened = await NotificationAsync(rig.Window, "process.windowOpened");
        Assert.Equal("desk-1", opened.GetProperty("desktop").GetProperty("id").GetString());
        Assert.Equal("fleet", opened.GetProperty("desktop").GetProperty("name").GetString());
        Assert.Equal("t1", opened.GetProperty("pane").GetProperty("processId").GetString());
        Assert.Equal("p1", opened.GetProperty("sourceProcessId").GetString());
        Assert.True(opened.GetProperty("detached").GetBoolean());
    }

    [Fact]
    public async Task ANewWindow_IsATargetByName_AndASplitOfItReachesTheAskerBeforeAnyoneHoldsIt()
    {
        var rig = NewRig();
        rig.Handler.CreateWindowDesktop = _ => "desk-1";
        await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig), name = "fleet" });
        rig.Window.Sink.SetLength(0);

        // split-window -t fleet, at once: the new window has no holder yet; its opener speaks for it.
        var split = await CallAsync(rig, "pane.split", new { target = "fleet" });
        var windowId = split.GetProperty("result").GetProperty("windowId").GetString();
        Assert.NotEqual(PaneRegistry.WindowId(rig.Leader), windowId);
        var opened = await NotificationAsync(rig.Window, "process.paneOpened");
        Assert.Equal("t1", opened.GetProperty("sourceProcessId").GetString());

        var list = await CallAsync(rig, "pane.list", new { target = "fleet" });
        Assert.Equal("fleet", list.GetProperty("result").GetProperty("windowName").GetString());
        Assert.Equal(2, list.GetProperty("result").GetProperty("panes").GetArrayLength());
    }

    [Fact]
    public async Task NewWindow_WithNoDesktopStore_StillRuns_ButTellsNoWindow()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig) });
        var result = reply.GetProperty("result");
        Assert.True(result.TryGetProperty("paneId", out _));
        Assert.False(result.TryGetProperty("desktopId", out var d) && d.ValueKind != JsonValueKind.Null);
        await Task.Delay(50);
        Assert.DoesNotContain(Frames(rig.Window), f => f.TryGetProperty("method", out var m) && m.GetString() == "process.windowOpened");
    }

    [Fact]
    public async Task Windows_ListsEveryWindow_WithItsName_AndMarksTheTargetsCurrent()
    {
        var rig = NewRig();
        rig.Handler.CreateWindowDesktop = _ => "desk-1";
        rig.Handler.DesktopsOfProcesses = () => new Dictionary<string, (string Id, string Name)> { ["p1"] = ("d-main", "Main") };
        await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig), name = "fleet" });

        var windows = (await CallAsync(rig, "pane.windows", new { target = LeaderId(rig) })).GetProperty("result").GetProperty("windows");
        Assert.Equal(2, windows.GetArrayLength());
        Assert.Equal("Main", windows[0].GetProperty("name").GetString()); // the leader's desktop names its window
        Assert.Equal("d-main", windows[0].GetProperty("desktopId").GetString());
        Assert.True(windows[0].GetProperty("current").GetBoolean());
        Assert.Equal("fleet", windows[1].GetProperty("name").GetString());
        Assert.Equal("desk-1", windows[1].GetProperty("desktopId").GetString());
        Assert.False(windows[1].GetProperty("current").GetBoolean());
    }

    [Fact]
    public async Task Break_MovesThePaneToAWindowAndDesktopOfItsOwn_AndRefusesALonePane()
    {
        var rig = NewRig();
        rig.Handler.CreateWindowDesktop = _ => "desk-2";
        var lone = await CallAsync(rig, "pane.break", new { target = LeaderId(rig) });
        Assert.Equal("can't break with only one pane", lone.GetProperty("error").GetProperty("message").GetString());

        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) })).GetProperty("result").GetProperty("paneId").GetString()!;
        var broke = (await CallAsync(rig, "pane.break", new { target = mate, name = "solo" })).GetProperty("result");
        Assert.Equal("@" + mate[1..], broke.GetProperty("windowId").GetString());
        var opened = await NotificationAsync(rig.Window, "process.windowOpened");
        Assert.Equal("t1", opened.GetProperty("movedProcessId").GetString());
        Assert.Equal("solo", opened.GetProperty("desktop").GetProperty("name").GetString());
        Assert.False(opened.TryGetProperty("pane", out _));

        var leaderWindow = (await CallAsync(rig, "pane.list", new { target = LeaderId(rig) })).GetProperty("result");
        Assert.Equal(1, leaderWindow.GetProperty("panes").GetArrayLength());
        Assert.True(rig.Ptys["t1"].Killed is false);
    }

    [Fact]
    public async Task Join_BringsAPaneIntoTheTargetsWindow_AndTellsItWhereToSplit()
    {
        var rig = NewRig();
        rig.Handler.CreateWindowDesktop = _ => "desk-1";
        var other = (await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig) })).GetProperty("result").GetProperty("paneId").GetString()!;
        rig.Window.Sink.SetLength(0);

        await CallAsync(rig, "pane.join", new { source = other, target = LeaderId(rig), dir = "h", caller = LeaderId(rig) });
        var layout = await NotificationAsync(rig.Window, "process.paneLayout");
        Assert.Equal("join", layout.GetProperty("op").GetString());
        Assert.Equal("t1", layout.GetProperty("processId").GetString());
        Assert.Equal("p1", layout.GetProperty("otherProcessId").GetString());
        Assert.Equal("h", layout.GetProperty("split").GetProperty("dir").GetString());
        var list = (await CallAsync(rig, "pane.list", new { target = LeaderId(rig) })).GetProperty("result");
        Assert.Equal(2, list.GetProperty("panes").GetArrayLength());

        var same = await CallAsync(rig, "pane.join", new { source = LeaderId(rig), target = LeaderId(rig) });
        Assert.True(same.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task SelectLayout_IsRelayed_WithEveryPaneOfTheWindow()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) });
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) });
        rig.Window.Sink.SetLength(0);

        var reply = await CallAsync(rig, "pane.layout", new { target = LeaderId(rig), op = "select-layout", layout = "tiled" });
        Assert.True(reply.TryGetProperty("result", out _));
        var layout = await NotificationAsync(rig.Window, "process.paneLayout");
        Assert.Equal("tiled", layout.GetProperty("layout").GetString());
        Assert.Equal(["p1", "t1", "t2"], layout.GetProperty("panes").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Theory]
    [InlineData("select-layout", "spiral", null, null, "invalid layout")]
    [InlineData("select-dir", null, "X", null, "invalid direction")]
    [InlineData("resize-to", null, null, "z", "invalid size")]
    [InlineData("rotate", null, null, null, "unknown layout command")]
    public async Task ALayoutCommand_ThatTmuxWouldRefuse_IsRefused(string op, string? layout, string? direction, string? axis, string message)
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, "pane.layout", new { target = LeaderId(rig), op, layout, direction, axis });
        Assert.Equal(message, reply.GetProperty("error").GetProperty("message").GetString());
        await Task.Delay(30);
        Assert.Empty(Frames(rig.Window));
    }

    [Fact]
    public async Task Focus_MakesThePaneTheWindowsActiveOne_AndResizeCarriesThePanesCells()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) })).GetProperty("result").GetProperty("paneId").GetString()!;
        await CallAsync(rig, "pane.layout", new { target = mate, op = "focus" });
        var list = (await CallAsync(rig, "pane.list", new { target = PaneRegistry.WindowId(rig.Leader) })).GetProperty("result");
        Assert.Equal(mate, list.GetProperty("panes").EnumerateArray().Single(p => p.GetProperty("active").GetBoolean()).GetProperty("paneId").GetString());
        Assert.Equal("t1", rig.Handler.Panes.ResolveProcess(PaneRegistry.WindowId(rig.Leader)));

        rig.Window.Sink.SetLength(0);
        await CallAsync(rig, "pane.layout", new { target = LeaderId(rig), op = "resize", direction = "R", cells = 10 });
        var layout = await NotificationAsync(rig.Window, "process.paneLayout");
        Assert.Equal(10, layout.GetProperty("cells").GetInt32());
        Assert.Equal(100, layout.GetProperty("paneCols").GetInt32());
        Assert.Equal(30, layout.GetProperty("paneRows").GetInt32());
    }

    [Fact]
    public async Task Swap_NamesTheOtherPane_AndAnUnknownOneIsNoPane()
    {
        var rig = NewRig();
        var mate = (await CallAsync(rig, "pane.split", new { target = LeaderId(rig) })).GetProperty("result").GetProperty("paneId").GetString()!;
        rig.Window.Sink.SetLength(0);
        await CallAsync(rig, "pane.layout", new { target = LeaderId(rig), op = "swap", other = mate });
        Assert.Equal("t1", (await NotificationAsync(rig.Window, "process.paneLayout")).GetProperty("otherProcessId").GetString());
        var bad = await CallAsync(rig, "pane.layout", new { target = LeaderId(rig), op = "swap", other = "%999" });
        Assert.Equal("can't find pane", bad.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task RenameWindow_MakesTheNameATarget()
    {
        var rig = NewRig();
        await CallAsync(rig, "pane.renameWindow", new { target = LeaderId(rig), name = "work" });
        Assert.Equal(rig.Leader, rig.Handler.Panes.ResolveWindow("work"));
        Assert.Equal("p1", rig.Handler.Panes.ResolveProcess("work"));
    }

    [Fact]
    public async Task ACommandWithNoTarget_MeansTheSessionsCurrentPane_LikeTmuxAfterNewWindowAndSplit()
    {
        // tmux new-window -n fleet; tmux split-window -t fleet; tmux select-pane -T web — the title
        // lands on the new pane, not on the pane the script runs in.
        var rig = NewRig();
        rig.Handler.CreateWindowDesktop = _ => "desk-1";
        Assert.Equal("p1", rig.Handler.Panes.ResolveProcess("~" + LeaderId(rig))); // nothing opened yet
        await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig), name = "fleet" });
        Assert.Equal("t1", rig.Handler.Panes.ResolveProcess("~" + LeaderId(rig)));
        await CallAsync(rig, "pane.split", new { target = "fleet" });
        Assert.Equal("t2", rig.Handler.Panes.ResolveProcess("~" + LeaderId(rig)));

        await CallAsync(rig, "pane.setTitle", new { target = "~" + LeaderId(rig), title = "web" });
        Assert.True(rig.Handler.Panes.TryGet("t2", out var titled));
        Assert.Equal("web", titled.Title);

        // -d leaves the current pane where it was.
        await CallAsync(rig, "pane.split", new { target = "fleet", detached = true });
        Assert.Equal("t2", rig.Handler.Panes.ResolveProcess("~" + LeaderId(rig)));
    }

    // -- Scope: a destructive verb reaches the caller's own session only -----------------------------

    /// <summary>Makes <paramref name="holder"/> hold a process, as the window does once it shows a tile.</summary>
    private static async Task HoldAsync(Rig rig, string processId, Peer holder)
    {
        Assert.True(rig.Handler.TryGetLiveProcess(processId, out var managed));
        Assert.True(await managed.AttachAsync(holder.Client, null, null));
    }

    /// <summary>A terminal of another desktop: its own window and session, held by <paramref name="holder"/>.</summary>
    private static (string PaneId, KillablePty Pty) OtherTerminal(Rig rig, Peer holder, string id = "p9")
    {
        var pty = new KillablePty();
        var managed = NewProcess(id, "bash", pty);
        managed.AttachAndStartReading(holder.Client);
        rig.Handler.SeedProcessForTest(managed);
        var number = rig.Handler.Panes.Allocate();
        rig.Handler.Panes.Bind(id, number, number);
        return (PaneRegistry.PaneId(number), pty);
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    private static async Task<string> SplitAsync(Rig rig) =>
        (await CallAsync(rig, "pane.split", new { target = LeaderId(rig), caller = LeaderId(rig) }))
        .GetProperty("result").GetProperty("paneId").GetString()!;

    /// <summary>What runs under an agent keeps its backlog slot, so only a pane its own program opened may count.</summary>
    [Fact]
    public async Task APane_IsTheChildOfTheProgramThatAskedForIt_NotOfThePaneItWasOpenedFrom()
    {
        var rig = NewRig();
        int Children(string id) => rig.Handler.BacklogFactsOf(id)!.Children;

        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) }); // t1: a client that proves nobody
        await CallAsync(rig, "pane.newWindow", new { target = LeaderId(rig) }); // t2
        Assert.Equal(0, Children("p1"));

        var mate = await SplitAsync(rig); // t3: the leader's own program
        Assert.Equal(1, Children("p1"));

        // The mate respawns itself: still the leader's. The leader's respawn is the leader's own start.
        foreach (var (asker, id) in new[] { (mate, "t4"), (LeaderId(rig), "t5") })
        {
            await CallAsync(rig, "pane.respawn", new { target = mate, kill = true, caller = asker });
            Assert.Equal(id, rig.Handler.Panes.ResolveProcess(mate));
            // The replaced one counts until its own exit lands, a moment after the reply.
            for (var i = 0; i < 1000 && Children("p1") != 1; i++) await Task.Delay(10);
            Assert.Equal(1, Children("p1"));
        }
    }

    [Fact]
    public async Task ALeader_KillsAndRespawnsItsOwnTeammates_ThoughTheWindowHoldsThem()
    {
        var rig = NewRig();
        await HoldAsync(rig, "p1", rig.Window);
        var mate = await SplitAsync(rig);
        await HoldAsync(rig, "t1", rig.Window);
        var other = await SplitAsync(rig);
        await HoldAsync(rig, "t2", rig.Window);

        var respawned = await CallAsync(rig, "pane.respawn", new { target = other, kill = true, caller = LeaderId(rig) });
        Assert.Null(Reason(respawned));
        Assert.True(rig.Ptys["t2"].Killed);

        var killed = await CallAsync(rig, "pane.kill", new { target = mate, caller = LeaderId(rig) });
        Assert.Null(Reason(killed));
        Assert.True(rig.Ptys["t1"].Killed);
    }

    [Theory]
    [InlineData("pane")]
    [InlineData("process")]
    [InlineData("window")]
    [InlineData("no-caller")]
    public async Task AnotherDesktopsTerminal_IsRefused_HoweverItIsNamed(string how)
    {
        var rig = NewRig();
        var (pane, pty) = OtherTerminal(rig, rig.Window);
        var target = how switch { "process" => "p9", "window" => "@" + pane[1..], _ => pane };
        object args = how == "no-caller" ? new { target, kill = true } : new { target, kill = true, caller = LeaderId(rig) };

        Assert.Equal("other-session", Reason(await CallAsync(rig, "pane.kill", args)));
        Assert.Equal("other-session", Reason(await CallAsync(rig, "pane.respawn", args)));
        Assert.False(pty.Killed);
        Assert.Empty(rig.Spawns);
    }

    [Fact]
    public async Task AnotherSessionsPane_CannotBeJoinedIntoMine_ToBeKilledFromThere()
    {
        var rig = NewRig();
        var (pane, _) = OtherTerminal(rig, rig.Window);
        var reply = await CallAsync(rig, "pane.join", new { source = pane, target = LeaderId(rig), caller = LeaderId(rig) });
        Assert.Equal("other-session", Reason(reply));
        Assert.Single(rig.Handler.Panes.InWindow(rig.Leader));
    }

    [Fact]
    public async Task AnUnheldPaneOfAnotherSession_IsRefusedToo()
    {
        // Somebody's headless work: bctl term kill is the deliberate way to end it by id.
        var rig = NewRig();
        var mate = await SplitAsync(rig); // unheld, in p1's session
        var (stranger, _) = OtherTerminal(rig, rig.Window, "p8");
        var reply = await CallAsync(rig, "pane.kill", new { target = mate, caller = stranger });
        Assert.Equal("other-session", Reason(reply));
        Assert.False(rig.Ptys["t1"].Killed);
    }

    [Fact]
    public async Task AnotherSessionsPane_GoesWhenTheCallerNamesItsHolder_LikeProcessKill()
    {
        var rig = NewRig();
        var (pane, pty) = OtherTerminal(rig, rig.Window);
        var reply = await CallAsync(rig, "pane.kill", new { target = pane, caller = LeaderId(rig), force = rig.Window.Client.Id });
        Assert.Null(Reason(reply));
        Assert.True(pty.Killed);

        // ...and a pane the calling connection itself holds.
        var (mine, minePty) = OtherTerminal(rig, rig.Cli, "p10");
        Assert.Null(Reason(await CallAsync(rig, "pane.kill", new { target = mine, caller = LeaderId(rig) })));
        Assert.True(minePty.Killed);
    }

    [Fact]
    public async Task ATeammate_CannotEndTheSessionsLeader_ButTheLeaderCanEndItself()
    {
        var rig = NewRig();
        await HoldAsync(rig, "p1", rig.Window);
        var mate = await SplitAsync(rig);
        var refused = await CallAsync(rig, "pane.kill", new { target = LeaderId(rig), caller = mate });
        Assert.Equal("session-leader", Reason(refused));
        Assert.Equal("session-leader", Reason(await CallAsync(rig, "pane.respawn", new { target = LeaderId(rig), kill = true, caller = mate })));
        Assert.False(rig.LeaderPty.Killed);

        Assert.Null(Reason(await CallAsync(rig, "pane.kill", new { target = LeaderId(rig), caller = LeaderId(rig) })));
        Assert.True(rig.LeaderPty.Killed);
    }

    [Fact]
    public async Task ATeammateHeldByAnotherClient_IsRefused()
    {
        var rig = NewRig();
        await HoldAsync(rig, "p1", rig.Window);
        var mate = await SplitAsync(rig);
        var elsewhere = NewPeer(rig.Clients);
        await HoldAsync(rig, "t1", elsewhere);
        var reply = await CallAsync(rig, "pane.kill", new { target = mate, caller = LeaderId(rig) });
        Assert.Equal("held-elsewhere", Reason(reply));
        Assert.Equal(elsewhere.Client.Id, reply.GetProperty("error").GetProperty("data").GetProperty("holderClientId").GetString());
        Assert.False(rig.Ptys["t1"].Killed);
    }

    // ---- the user's window --------------------------------------------------------------------

    /// <summary>After a live upgrade the window attaches its terminals one by one: the leader is its again, the teammate still kept for it.</summary>
    [Fact]
    public async Task ATeammateStillKeptForTheWindowThatHoldsTheLeader_IsEndedByItsOwnSession_AndByNobodyElse()
    {
        var rig = UserWindowRig();
        await HoldAsync(rig, "p1", rig.Window);
        var mate = await SplitAsync(rig);
        Assert.True(rig.Handler.TryGetLiveProcess("t1", out var teammate));
        teammate.Pump.Release();
        teammate.Pump.KeepForWindow();
        var (stranger, _) = OtherTerminal(rig, rig.Cli, "p10");
        Assert.NotNull(Reason(await CallAsync(rig, "pane.kill", new { target = mate, caller = stranger })));
        Assert.False(rig.Ptys["t1"].Killed);

        Assert.Null(Reason(await CallAsync(rig, "pane.kill", new { target = mate, caller = LeaderId(rig) })));
        Assert.True(rig.Ptys["t1"].Killed);
    }

    /// <summary>The rig with <c>Window</c> declared the user's window, as the GUI declares itself.</summary>
    private static Rig UserWindowRig()
    {
        var rig = NewRig();
        var callers = new CallerDirectory(rig.Clients);
        rig.Window.Client.Callers = callers;
        rig.Cli.Client.Callers = callers;
        Assert.True(rig.Window.Client.TryDeclareWindow());
        return rig;
    }

    [Fact]
    public async Task ACallerClaimingAPane_WithoutItsToken_IsNoPaneAtAll()
    {
        var rig = NewRig();
        var mate = await SplitAsync(rig);
        var reply = await CallAsync(rig, "pane.kill", new { target = mate, caller = LeaderId(rig), callerToken = "forged" });
        Assert.NotNull(Reason(reply));
        Assert.False(rig.Ptys["t1"].Killed);
    }

    [Fact]
    public async Task ASessionTheUserHolds_TakesNewPanesOnlyFromItsOwnPanes()
    {
        var rig = UserWindowRig();
        await HoldAsync(rig, "p1", rig.Window);
        var refused = await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" } });
        Assert.Equal("other-session", Reason(refused));
        Assert.Empty(rig.Spawns);

        Assert.Null(Reason(await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" }, caller = LeaderId(rig) })));
        Assert.Single(rig.Spawns);
    }

    [Fact]
    public async Task APaneTheUserHolds_IsNotEndedByNamingTheWindow_AndTheRefusalNamesNoId()
    {
        var rig = UserWindowRig();
        var (pane, pty) = OtherTerminal(rig, rig.Window);
        var plain = await CallAsync(rig, "pane.kill", new { target = pane, caller = LeaderId(rig) });
        Assert.Equal("other-session", Reason(plain));
        Assert.False(plain.GetProperty("error").GetProperty("data").TryGetProperty("holderClientId", out var id)
                     && id.ValueKind == JsonValueKind.String);

        // The window's id only asks the user; with no way to ask here, the answer is no.
        var forced = await CallAsync(rig, "pane.kill", new { target = pane, caller = LeaderId(rig), force = rig.Window.Client.Id });
        Assert.Equal("user-no-answer", Reason(forced));
        Assert.False(pty.Killed);
    }

    [Fact]
    public async Task KillOthers_EndsTheRestOfTheTargetsWindow_KeepingTheLeaderAndForeignPanes_AndSaysSo()
    {
        var rig = NewRig();
        await HoldAsync(rig, "p1", rig.Window);
        var keep = await SplitAsync(rig);          // t1: the target
        var foreign = await SplitAsync(rig);       // t2: held by another client
        await HoldAsync(rig, "t2", NewPeer(rig.Clients));
        var doomed = await SplitAsync(rig);        // t3
        await HoldAsync(rig, "t3", rig.Window);
        var (stranger, strangerPty) = OtherTerminal(rig, rig.Window); // another window: never in the set

        var result = (await CallAsync(rig, "pane.kill", new { target = keep, others = true, caller = LeaderId(rig) }))
            .GetProperty("result");
        Assert.Equal([doomed], result.GetProperty("killed").EnumerateArray().Select(k => k.GetString()));
        var kept = result.GetProperty("kept").EnumerateArray()
            .ToDictionary(k => k.GetProperty("paneId").GetString()!, k => k.GetProperty("reason").GetString());
        Assert.Equal("leader", kept[LeaderId(rig)]);
        Assert.Equal("held-elsewhere", kept[foreign]);
        Assert.DoesNotContain(keep, kept.Keys);
        Assert.DoesNotContain(stranger, kept.Keys);

        Assert.True(rig.Ptys["t3"].Killed);
        Assert.False(rig.Ptys["t1"].Killed);
        Assert.False(rig.Ptys["t2"].Killed);
        Assert.False(rig.LeaderPty.Killed);
        Assert.False(strangerPty.Killed);
    }

    [Fact]
    public async Task KillOthers_SparesAPaneThatWasMovedOutMeanwhile()
    {
        var rig = NewRig();
        await SplitAsync(rig); // t1
        await SplitAsync(rig); // t2
        // As pane.break does: the new window belongs to the same session, so the caller may still end what is in it.
        rig.Ptys["t1"].OnKill = () =>
        {
            Assert.True(rig.Handler.Panes.TryGet("t2", out var was));
            var window = rig.Handler.Panes.Allocate();
            rig.Handler.Panes.Move("t2", window);
            rig.Handler.Panes.SetOpener(window, was.Window);
        };

        var result = (await CallAsync(rig, "pane.kill", new { target = LeaderId(rig), others = true, caller = LeaderId(rig) }))
            .GetProperty("result");

        Assert.True(rig.Ptys["t1"].Killed);
        Assert.False(rig.Ptys["t2"].Killed);
        Assert.Single(result.GetProperty("killed").EnumerateArray());
    }

    [Fact]
    public void Sessions_AreTheWindowsOpenedFromOneAnother()
    {
        var panes = new PaneRegistry();
        panes.Bind("lead", 1, 1);
        panes.Bind("mate", 2, 1);
        panes.Bind("win", 3, 3);
        panes.SetOpener(3, 1);       // new-window from the leader's window
        panes.Bind("other", 4, 4);   // another desktop's terminal
        Assert.True(panes.SameSession("lead", "mate"));
        Assert.True(panes.SameSession("mate", "win"));
        Assert.False(panes.SameSession("lead", "other"));
        Assert.Equal("lead", panes.SessionLeaderOf("win"));
        Assert.Equal("other", panes.SessionLeaderOf("other"));
    }

    // -- process.unplaced: what the dock's Unplaced section is answered from --------------------

    private static string[] UnplacedIds(JsonElement reply) =>
        reply.GetProperty("result").GetProperty("processes").EnumerateArray()
            .Select(p => p.GetProperty("processId").GetString()!).Order().ToArray();

    [Fact]
    public async Task Unplaced_ListsALiveTerminalNoDesktopRecords_WithItsCommandLine()
    {
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig), argv = new[] { "cat" } });

        var reply = await CallAsync(rig, "process.unplaced", new { });
        Assert.Equal(["t1"], UnplacedIds(reply));
        var row = reply.GetProperty("result").GetProperty("processes")[0];
        Assert.Equal(["-c", "cat"], row.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray());
        Assert.Equal("sm-7", row.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task Unplaced_NamesAnAgentsTerminal_AsTheWindowNamesItElsewhere()
    {
        // The dock's Unplaced list showed "claude --dangerously-skip-permissions -c" while the Desktops rail named the
        // same terminal by its project: the row carried no agent, title or project to name it by.
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        rig.Handler.ProjectOfCwd = cwd => cwd == "/work/demo" ? ("repo:/work/demo", "demo") : null;
        var agent = NewProcess("a1", "claude --dangerously-skip-permissions -c", new KillablePty());
        agent.LaunchCwd = "/work/demo";
        agent.ProcessTable = () => [];
        agent.AttachAndStartReading(null);
        rig.Handler.SeedProcessForTest(agent);

        var reply = await CallAsync(rig, "process.unplaced", new { });
        var row = reply.GetProperty("result").GetProperty("processes").EnumerateArray()
            .Single(p => p.GetProperty("processId").GetString() == "a1");
        Assert.Equal("claude", row.GetProperty("agent").GetString());
        Assert.Equal("demo", row.GetProperty("project").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Unplaced_SaysWhatEachTerminalIs_AndHowToDrawIt()
    {
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        rig.Handler.SeedProcessForTest(NewProcess("m1", "htop", new KillablePty()));
        rig.Handler.SeedProcessForTest(NewProcess("s1", "pnpm", new KillablePty(), ["dev"]));

        var rows = (await CallAsync(rig, "process.unplaced", new { })).GetProperty("result").GetProperty("processes")
            .EnumerateArray().ToDictionary(p => p.GetProperty("processId").GetString()!);
        Assert.Equal(("monitor", "mini", "htop"), Work(rows["m1"]));
        Assert.Equal(("server", "icon", "pnpm dev"), Work(rows["s1"]));
    }

    [Fact]
    public async Task Unplaced_SaysWhichTerminalIsAServices()
    {
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        var feed = NewProcess("s1", "feed", new KillablePty());
        feed.IsService = true;
        rig.Handler.SeedProcessForTest(feed);
        rig.Handler.SeedProcessForTest(NewProcess("t1", "htop", new KillablePty()));

        var rows = (await CallAsync(rig, "process.unplaced", new { })).GetProperty("result").GetProperty("processes")
            .EnumerateArray().ToDictionary(p => p.GetProperty("processId").GetString()!, p => p.GetProperty("service").GetBoolean());
        Assert.True(rows["s1"]);
        Assert.False(rows["t1"]);
    }

    /// <summary>
    /// A program started to stay on is listed with the services wherever terminals are listed, declared or not. An agent never
    /// is, however it was started, and neither is any other operation or a terminal of the user's.
    /// </summary>
    [Fact]
    public async Task AProgramThatStaysOn_IsListedWithTheServices_AndAnAgentNever()
    {
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        Seed("feed", "feed", longLived: true);
        Seed("agent", "claude", longLived: true);
        Seed("build", "make", longLived: false);
        // An agent a script runs is found among its processes. Its own word, which decides its state, does not hide it.
        Seed("wrapped", "bash", longLived: true, () => [new(1, 0, "bash", []), new(2, 1, "claude", ["claude"])], says: "working");
        Seed("unread", "bash", longLived: true, () => []);
        rig.Handler.SeedProcessForTest(NewProcess("mine", "htop", new KillablePty()));

        foreach (var method in new[] { "process.unplaced", "process.listActivity" })
        {
            var rows = (await CallAsync(rig, method, new { })).GetProperty("result").GetProperty("processes")
                .EnumerateArray().ToDictionary(p => p.GetProperty("processId").GetString()!, p => p.GetProperty("service").GetBoolean());
            Assert.True(rows["feed"], method);
            Assert.False(rows["agent"], method);
            Assert.False(rows["build"], method);
            Assert.False(rows["wrapped"], method);
            Assert.False(rows["unread"], method);
            Assert.False(rows["mine"], method);
        }

        var listed = Assert.Single(rig.Handler.UndeclaredServices());
        Assert.Equal(("feed", "running"), (listed.ProcessId, listed.State));

        // Nothing else shows it, so its failure is said; that of the others is theirs to say.
        var failed = new List<(string, int?)>();
        rig.Handler.UndeclaredFailed = (_, command, code) => failed.Add((string.Join(' ', command), code));
        foreach (var id in new[] { "feed", "agent", "build", "mine" }) rig.Handler.OnProcessExited("sm-7", id, 3);
        Assert.Equal([("feed --watch", 3)], failed);
        Seed("quiet", "feed", longLived: true);
        rig.Handler.OnProcessExited("sm-7", "quiet", 0);
        Seed("interrupted", "feed", longLived: true);
        rig.Handler.OnProcessExited("sm-7", "interrupted", 130);
        Assert.Single(failed);

        void Seed(string id, string command, bool longLived, Func<IReadOnlyList<AgentProcessDetector.ProcInfo>>? table = null, string? says = null)
        {
            var process = NewProcess(id, command, new KillablePty { Pid = 1 });
            process.ProcessTable = table ?? (() => [new(1, 0, command, [])]);
            // As with a launch under tman: what runs is not what was asked for.
            process.RelaunchSpec = BeagleTerm.SessionServer.Shutdown.OperationRelaunch.SpecOf(
                JsonSerializer.SerializeToElement(new { command, args = new[] { "--watch" }, launch = "operation", longLived }));
            if (says is not null) process.OnOscForTest($"7501;state={says}");
            rig.Handler.SeedProcessForTest(process);
        }
    }

    private static (string?, string?, string?) Work(JsonElement row) =>
        (row.GetProperty("kind").GetString(), row.GetProperty("view").GetString(), row.GetProperty("commandKey").GetString());

    [Fact]
    public async Task DescribeWork_AnswersForCommandsAndJobsThisDaemonDoesNotRun_WithTheHostsConfig()
    {
        var rig = NewRig();
        var asked = new List<string?>();
        rig.Handler.DockLinesFor = cwd =>
        {
            asked.Add(cwd);
            return [new BeagleTerm.SessionServer.Projects.DockLine(["kw", "serve"], "server", null, "t.kdl", 1)];
        };
        using var temp = TestTempDir.Create("describe-work");
        var here = temp.Path;
        var kinds = (await CallAsync(rig, "process.describeWork", new
        {
            items = new object[]
            {
                new { key = "b1", command = "pnpm eslint src --watch", cwd = here },
                new { key = "j1", command = "Backup-Database", job = true },
                new { key = "k1", command = "kw serve", cwd = "not/absolute" },
            },
        })).GetProperty("result").GetProperty("kinds");
        Assert.Equal("lint", kinds.GetProperty("b1").GetProperty("kind").GetString());
        Assert.Equal("job", kinds.GetProperty("j1").GetProperty("kind").GetString());
        Assert.Equal("server", kinds.GetProperty("k1").GetProperty("kind").GetString());
        Assert.Equal([here, null, null], asked);
    }

    [Fact]
    public async Task DescribeWork_CountsWhatAFailedRunFound_FromTheOutputSentWithIt()
    {
        var rig = NewRig();
        var result = (await CallAsync(rig, "process.describeWork", new
        {
            items = new object[]
            {
                new { key = "t1", command = "pytest", output = "\u001b[31m= 2 failed, 30 passed in 1.24s =\u001b[0m\n" },
                new { key = "t2", command = "pytest" },
            },
        })).GetProperty("result");
        Assert.Equal("test", result.GetProperty("kinds").GetProperty("t2").GetProperty("kind").GetString());
        var found = Assert.Single(result.GetProperty("findings").EnumerateObject());
        Assert.Equal(("t1", 2), (found.Name, found.Value.GetProperty("failed").GetInt32()));
    }

    [Fact]
    public async Task DescribeWork_RefusesMoreThanItsLimit()
    {
        var rig = NewRig();
        var items = Enumerable.Range(0, ProcessRpcHandler.MaxDescribed + 1).Select(i => new { key = "k" + i, command = "ls" }).ToArray();
        Assert.True((await CallAsync(rig, "process.describeWork", new { items })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Unplaced_LeavesOutWhatTheWindowSaysItShows()
    {
        // A terminal on a desktop another host owns: this daemon's rows cannot know it is shown.
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) });

        Assert.Empty(UnplacedIds(await CallAsync(rig, "process.unplaced", new { placed = new[] { "t1" } })));
    }

    [Fact]
    public async Task Unplaced_GivesANewTerminalTimeForItsWindowToRecordIt()
    {
        var rig = NewRig();
        rig.Handler.RecordedOnDesktops = () => new HashSet<string> { "p1" };
        await CallAsync(rig, "pane.split", new { target = LeaderId(rig) });

        Assert.Empty(UnplacedIds(await CallAsync(rig, "process.unplaced", new { })));
    }

    [Fact]
    public async Task Unplaced_IsAnError_WhenTheDesktopsCannotBeRead()
    {
        // "Could not read the records" must never come back as "nothing is recorded": that would list
        // every terminal on the host as shown nowhere.
        var rig = NewRig();
        rig.Handler.UnplacedGrace = TimeSpan.Zero;
        rig.Handler.RecordedOnDesktops = () => null;

        var reply = await CallAsync(rig, "process.unplaced", new { });
        Assert.True(reply.TryGetProperty("error", out _));
        Assert.False(reply.TryGetProperty("result", out _));
    }

    [Fact]
    public void UnplacedRule_ACommandsOwnTerminal_IsShownInsideItsCommand()
    {
        var now = DateTime.UtcNow;
        var old = now - TimeSpan.FromMinutes(1);
        var none = new HashSet<string>();
        Assert.False(UnplacedRule.IsPlaced("x", old, none, null, _ => false, now, TimeSpan.FromSeconds(10)));
        Assert.True(UnplacedRule.IsPlaced("x", old, none, null, id => id == "x", now, TimeSpan.FromSeconds(10)));
        Assert.True(UnplacedRule.IsPlaced("x", old, new HashSet<string> { "x" }, null, _ => false, now, TimeSpan.FromSeconds(10)));
        Assert.True(UnplacedRule.IsPlaced("x", now, none, null, _ => false, now, TimeSpan.FromSeconds(10)));
    }
}
