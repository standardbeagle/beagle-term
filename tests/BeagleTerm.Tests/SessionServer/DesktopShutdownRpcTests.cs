using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>desktop.shutdown</c> on the daemon ends the work the desktop's rows record on this host and
/// only then forgets the rows. It used to forget the rows only, so <c>bctl desktop shutdown</c>
/// and the MCP tool left every terminal, shell and chat running with nothing pointing at it.
/// </summary>
[Collection("IntegrationServer")]
public sealed class DesktopShutdownRpcTests : IAsyncLifetime
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _sm;
    private readonly SessionStore _store;
    private readonly DesktopRpcHandler _desktops;

    public DesktopShutdownRpcTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _sm = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
        _store = TempStore.Create();
        _desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false))
        {
            WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true),
        };
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
        _store.Dispose();
    }

    private async Task<JsonElement> Call(RpcHandlerBase handler, string method, object payload)
    {
        _output.SetLength(0);
        await handler.HandleAsync(method, _client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
        var frames = Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var frame in frames.Reverse())
        {
            var root = JsonDocument.Parse(frame).RootElement;
            if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                return root.Clone();
        }
        throw new InvalidOperationException($"No reply among {frames.Length} frame(s) for {method}");
    }

    private Task<JsonElement> Desktop(string method, object payload) => Call(_desktops, method, payload);

    private async Task<string[]> DesktopIds() =>
        (await Desktop("desktop.list", new { })).GetProperty("result").GetProperty("desktops")
            .EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray();

    private async Task<JsonElement> DesktopRow(string id) =>
        (await Desktop("desktop.list", new { })).GetProperty("result").GetProperty("desktops")
            .EnumerateArray().Single(d => d.GetProperty("id").GetString() == id).Clone();

    private async Task AddProcess(string desktopId, object process)
    {
        var reply = await Desktop("desktop.addProcess", new { desktopId, process });
        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
    }

    private async Task<string> Connect(string key)
    {
        var reply = await Call(_sm, "sm.connect", new { connectionKind = "local", sessionKey = key });
        return reply.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
    }

    private static ManagedProcess AddChild(SessionManagerInstance manager, string childId, RecordingPty pty)
    {
        var model = new ProcessModel { Id = childId, SessionManagerId = manager.Id, Kind = ProcessKind.Pty,
            Command = "x", Name = childId, StartedAt = DateTime.UtcNow };
        var field = typeof(SessionManagerInstance).GetField("_processes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((ConcurrentDictionary<string, ManagedProcess>)field.GetValue(manager)!)[childId] =
            new ManagedProcess(model, pty, onExited: null);
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_StopsTheRecordedShellAndInlineTerminal_ThenForgetsTheRows()
    {
        var id = await Connect("tab-a");
        var inlinePty = new RecordingPty();
        AddChild(_managers[id], "inline-1", inlinePty);
        await Desktop("desktop.create", new { id = "d1", name = "Work" });
        await AddProcess("d1", new { id = "tab-a", name = "pwsh", type = "powershell", sourceKind = "local" });
        await Desktop("desktop.recordAttachment", new { desktopId = "d1", id = "inline-1", kind = "pty", ownerProcessId = "tab-a" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        var result = reply.GetProperty("result");
        Assert.Contains("tab-a", Strings(result.GetProperty("stopped")));
        Assert.Contains("inline-1", Strings(result.GetProperty("stopped")));
        Assert.True(inlinePty.Killed);
        Assert.False(_managers.ContainsKey(id));
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    /// <summary>
    /// The fleet incident, through the daemon: a pane on desktop B rides desktop A's tab session.
    /// Shutting B down ends B's pane; A's shell and the agent it runs are kept and reported kept,
    /// and keeping them does not hold B's rows.
    /// </summary>
    /// <summary>An inline terminal that was cut off and started again: its record names the one before until the window has written.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_EndsWhatAnInlineTerminalWasRestartedAs_UnlessAnotherDesktopShowsIt(bool shownElsewhere)
    {
        var id = await Connect("shell");
        var pty = new RecordingPty();
        AddChild(_managers[id], "again", pty);
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "shell", name = "pwsh", type = "powershell" });
        await Desktop("desktop.recordAttachment", new { desktopId = "work", id = "before", kind = "pty", ownerProcessId = "shell" });
        if (shownElsewhere) await AddProcess("main", new { id = "tile", name = "x", type = "pty", daemonProcessId = "again" });
        _desktops.WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true,
            continuedBy: p => (p == "before" ? "again" : null, false), onAnother: _desktops.IsOnAnotherDesktop);

        var reply = await Desktop("desktop.shutdown", new { id = "work" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.Equal(!shownElsewhere, pty.Killed);
        Assert.DoesNotContain("work", await DesktopIds());
    }

    /// <summary>
    /// An inline terminal is recorded by a second message from its window. A shutdown before that one ends it too, by the
    /// console it was started for; not when another desktop shows it by then.
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_EndsAnInlineTerminalNoWindowHasRecordedYet_UnlessAnotherDesktopShowsIt(bool shownElsewhere)
    {
        var id = await Connect("shell");
        var pty = new RecordingPty();
        AddChild(_managers[id], "typed", pty);
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "shell", name = "pwsh", type = "powershell" });
        if (shownElsewhere) await AddProcess("main", new { id = "tile", name = "x", type = "pty", daemonProcessId = "typed" });
        var starts = InlineStarts("typed");
        _desktops.WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true, onAnother: _desktops.IsOnAnotherDesktop, inlineOf: starts.InlineOf);

        var reply = await Desktop("desktop.shutdown", new { id = "work" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.Equal(!shownElsewhere, pty.Killed);
        Assert.Equal(!shownElsewhere, Strings(reply.GetProperty("result").GetProperty("stopped")).Contains("typed"));
        Assert.DoesNotContain("work", await DesktopIds());
    }

    /// <summary>One that is started while the rest is being stopped was not named: the rows stay, and say so.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_WithAnInlineTerminalStartedMeanwhile_KeepsTheDesktop()
    {
        var id = await Connect("shell");
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "shell", name = "pwsh", type = "powershell" });
        var starts = new TileStarts();
        var asked = 0;
        _desktops.WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true, inlineOf: console =>
        {
            if (++asked == 2)
            {
                AddChild(_managers[id], "typed", new RecordingPty());
                NoteInline(starts, "typed");
            }
            return starts.InlineOf(console);
        });
        AddChild(_managers[id], "another's", new RecordingPty()); // keeps the session, so that the stop looks again

        var reply = await Desktop("desktop.shutdown", new { id = "work" });

        Assert.True(reply.TryGetProperty("error", out var error), reply.ToString());
        Assert.True(error.GetProperty("data").GetProperty("kept").GetBoolean());
        Assert.Contains("work", await DesktopIds());
    }

    /// <summary>Once a window has recorded it, its row says whose it is: one that was taken off the desktop again is not ended with it.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_LeavesATerminalThatWasRecordedAndTakenOffTheDesktop()
    {
        var id = await Connect("shell");
        var pty = new RecordingPty();
        AddChild(_managers[id], "typed", pty);
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "shell", name = "pwsh", type = "powershell" });
        var starts = InlineStarts("typed");
        _desktops.TerminalRecorded = starts.Recorded;
        _desktops.WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true, onAnother: _desktops.IsOnAnotherDesktop, inlineOf: starts.InlineOf);
        await Desktop("desktop.recordAttachment", new { desktopId = "work", id = "typed", kind = "pty", ownerProcessId = "shell" });
        await Desktop("desktop.forgetAttachment", new { id = "typed" });

        var reply = await Desktop("desktop.shutdown", new { id = "work" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.False(pty.Killed);
        Assert.Contains("typed", Strings(reply.GetProperty("result").GetProperty("keptForOtherDesktops")));
    }

    /// <summary>A record for a desktop that is gone writes no row, so the daemon's note stays the only thing that leads to the terminal.</summary>
    [Fact]
    public async Task ATerminalIsRecorded_OnlyWhenItsDesktopIsThere()
    {
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "shell", name = "pwsh", type = "powershell" });
        var recorded = new List<string>();
        _desktops.TerminalRecorded = recorded.Add;

        await Desktop("desktop.recordAttachment", new { desktopId = "gone", id = "t1", kind = "pty", ownerProcessId = "shell" });
        await Desktop("desktop.recordAttachment", new { desktopId = "work", id = "t2", kind = "pty", ownerProcessId = "shell" });

        Assert.Equal(["t2"], recorded);
        Assert.True(_desktops.HasProcess("shell"));
        Assert.False(_desktops.HasProcess("elsewhere"));
    }

    private static TileStarts InlineStarts(string processId)
    {
        var starts = new TileStarts();
        NoteInline(starts, processId);
        return starts;
    }

    private static void NoteInline(TileStarts starts, string processId)
    {
        using var start = starts.StartingInline("shell")!;
        start.Begin(processId);
        start.Keep();
    }

    /// <summary>Its stop went well and it was started again while the next was being stopped: the rows stay, and say so.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_OfATileStartedAgainAfterItsOwnStop_KeepsTheDesktop()
    {
        var id = await Connect("elsewhere");
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "work", name = "Work" });
        await AddProcess("work", new { id = "tile", name = "x", type = "pty", daemonProcessId = "first" });
        var asked = 0;
        _desktops.WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: true, startOf: _ =>
        {
            if (++asked == 1) return ("first", false);
            if (_managers[id].GetProcess("second") is null) AddChild(_managers[id], "second", new RecordingPty());
            return ("second", false);
        });

        var reply = await Desktop("desktop.shutdown", new { id = "work" });

        Assert.Equal("changed", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Contains("work", await DesktopIds());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_LeavesAnotherDesktopsShellAndProcessesAlive()
    {
        var id = await Connect("leader");
        var agentPty = new RecordingPty();
        var panePty = new RecordingPty();
        AddChild(_managers[id], "leader-agent", agentPty);
        AddChild(_managers[id], "fleet-pane", panePty);
        await Desktop("desktop.create", new { id = "main", name = "Main" });
        await Desktop("desktop.create", new { id = "fleet", name = "Fleet" });
        await AddProcess("main", new { id = "leader", name = "pwsh", type = "powershell" });
        await AddProcess("fleet", new
        {
            id = "fleet-p", name = "pane", type = "pty", sessionKey = "leader", daemonProcessId = "fleet-pane",
        });

        var reply = await Desktop("desktop.shutdown", new { id = "fleet" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        var result = reply.GetProperty("result");
        Assert.True(panePty.Killed);
        Assert.False(agentPty.Killed);
        Assert.True(_managers.ContainsKey(id));
        Assert.False(_managers[id].ReleaseWhenIdle);
        Assert.Contains("leader-agent", Strings(result.GetProperty("keptForOtherDesktops")));
        var ids = await DesktopIds();
        Assert.DoesNotContain("fleet", ids);
        Assert.Contains("main", ids);
    }

    /// <summary>Its terminals can sit in several sessions, and one may end with another before its turn: all were closed.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_CountsEveryTerminalAsClosed_FromTheFirstOneOn()
    {
        var first = _managers[await Connect("tab-1")];
        var second = _managers[await Connect("tab-2")];
        ManagedProcess child = null!;
        bool? closed = null;
        AddChild(first, "parent", new RecordingPty { OnKill = () => closed ??= child.Closed });
        child = AddChild(second, "child", new RecordingPty());
        await Desktop("desktop.create", new { id = "d1", name = "Work" });
        await AddProcess("d1", new { id = "tab-1", name = "pwsh", type = "powershell", sourceKind = "local" });
        await AddProcess("d1", new { id = "tab-2", name = "pwsh", type = "powershell", sourceKind = "local" });
        await Desktop("desktop.recordAttachment", new { desktopId = "d1", id = "parent", kind = "pty", ownerProcessId = "tab-1" });
        await Desktop("desktop.recordAttachment", new { desktopId = "d1", id = "child", kind = "pty", ownerProcessId = "tab-2" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.True(closed);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Shutdown_WhoseStopFails_KeepsTheDesktop_AndSaysWhat()
    {
        var id = await Connect("tab-f");
        AddChild(_managers[id], "stuck", new RecordingPty { FailKill = true, HasExited = false });
        await Desktop("desktop.create", new { id = "d1" });
        await AddProcess("d1", new { id = "tab-f", name = "pwsh", type = "powershell" });
        await Desktop("desktop.recordAttachment", new { desktopId = "d1", id = "stuck", kind = "pty", ownerProcessId = "tab-f" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        var error = reply.GetProperty("error");
        Assert.Equal(DesktopRpcHandler.ShutdownIncompleteMessage, error.GetProperty("message").GetString());
        var data = error.GetProperty("data");
        Assert.Equal("work-running", data.GetProperty("reason").GetString());
        Assert.Contains(data.GetProperty("failures").EnumerateArray(), f => f.GetProperty("id").GetString() == "stuck");
        Assert.Contains("d1", await DesktopIds());
    }

    /// <summary>
    /// A browser tile is a page in the window, recorded as a desktop process so it splits, moves and
    /// docks like a terminal. A shutdown has nothing to stop for it, and must not refuse it as an
    /// unknown kind of process — that kept every desktop with a browser panel forever.
    /// </summary>
    [Fact]
    public async Task Shutdown_OfADesktopWithABrowserTile_StopsNothingForIt_AndForgetsTheRows()
    {
        await Desktop("desktop.create", new { id = "d1", name = "Web" });
        await AddProcess("d1", new { id = "browser-1", name = "localhost:5173", type = "browser", command = "http://localhost:5173/" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    /// <summary>
    /// A viewer tile (a file shown beside the terminal) is a view in the window like a browser tile: a
    /// shutdown stops nothing for it and does not refuse it as an unknown kind of process.
    /// </summary>
    [Fact]
    public async Task Shutdown_OfADesktopWithAViewerTile_StopsNothingForIt_AndForgetsTheRows()
    {
        await Desktop("desktop.create", new { id = "d1", name = "Clips" });
        await AddProcess("d1", new { id = "viewer-1", name = "take1.mp4", type = "viewer", command = "/home/u/clips/take1.mp4", sessionKey = "term-1" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    /// <summary>
    /// A recorded Copilot SDK chat (legacy: the SDK is gone) has nothing running anywhere. Its record is ended by
    /// saying so — never a failure that keeps the desktop forever — and nothing is asked to stop it.
    /// </summary>
    [Fact]
    public async Task Shutdown_OfALegacyCopilotChat_EndsItsRecordWithoutAStop()
    {
        await Desktop("desktop.create", new { id = "d1", name = "Web" });
        await AddProcess("d1", new { id = "browser-1", name = "localhost:5173", type = "browser", command = "http://localhost:5173/" });
        await Desktop("desktop.recordAttachment", new { desktopId = "d1", id = "copilot-chat", kind = "copilot", ownerProcessId = "browser-1" });

        var reply = await Desktop("desktop.shutdown", new { id = "d1" });

        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.Contains("copilot-chat", Strings(reply.GetProperty("result").GetProperty("stopped")));
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    [Fact]
    public async Task Shutdown_OfARecordOnAnotherHost_KeepsTheDesktop_UnlessTheCallerEndedIt()
    {
        await Desktop("desktop.create", new { id = "d1" });
        await AddProcess("d1", new { id = "wsl-tab", name = "pwsh", type = "powershell", sourceKind = "wsl", sourceUri = "wsl://Ubuntu" });

        var refused = await Desktop("desktop.shutdown", new { id = "d1" });
        var failure = Assert.Single(refused.GetProperty("error").GetProperty("data").GetProperty("failures").EnumerateArray());
        Assert.Equal("wsl-tab", failure.GetProperty("id").GetString());
        Assert.Contains("d1", await DesktopIds());

        // The GUI reaches that host through its bridge and says it ended it there.
        var done = await Desktop("desktop.shutdown", new { id = "d1", stopped = new[] { "wsl-tab" } });
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        Assert.Equal(new[] { "wsl-tab" }, Strings(done.GetProperty("result").GetProperty("stoppedElsewhere")));
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    /// <summary>
    /// A REMOTE daemon cannot tell its own URI from another host's, so a record of its own host left
    /// from before a restart (another daemon's instance id, nothing live) is unplaceable — unless the
    /// GUI, which owns the routing decision, says it routed that record here (<c>onOwnerHost</c>).
    /// Then not live here means gone: it is stopped by its key (found:false) and the rows go. The GUI
    /// no longer stops this host's work itself and reports it as <c>stopped</c>.
    /// </summary>
    [Fact]
    public async Task Shutdown_OnARemoteDaemon_ARecordTheCallerRoutedHere_IsThisHostsToEnd()
    {
        var remote = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false))
        {
            WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: false),
        };
        await Call(remote, "desktop.create", new { id = "r1" });
        var added = await Call(remote, "desktop.addProcess", new
        {
            desktopId = "r1",
            process = new { id = "old-tab", name = "pwsh", type = "powershell", sourceKind = "wsl", sourceUri = "wsl://Ubuntu",
                daemonInstanceId = "a-daemon-that-restarted" },
        });
        Assert.False(added.TryGetProperty("error", out _), added.ToString());

        var refused = await Call(remote, "desktop.shutdown", new { id = "r1" });
        Assert.Equal("old-tab", Assert.Single(refused.GetProperty("error").GetProperty("data").GetProperty("failures")
            .EnumerateArray()).GetProperty("id").GetString());

        var done = await Call(remote, "desktop.shutdown", new { id = "r1", onOwnerHost = new[] { "old-tab" } });
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        Assert.Equal(new[] { "old-tab" }, Strings(done.GetProperty("result").GetProperty("stopped")));
        Assert.Empty(Strings(done.GetProperty("result").GetProperty("stoppedElsewhere")));
    }

    [Fact]
    public async Task Shutdown_RejectsAMalformedOnOwnerHost()
    {
        await Desktop("desktop.create", new { id = "d1" });
        var bad = await Desktop("desktop.shutdown", new { id = "d1", onOwnerHost = "tab" });
        Assert.Contains("onOwnerHost", bad.GetProperty("error").GetProperty("message").GetString());
        Assert.Contains("d1", await DesktopIds());
    }

    [Fact]
    public async Task Shutdown_RefusesADesktopThatGainedWorkSinceTheCallerSawIt_AndStopsNothing()
    {
        await Desktop("desktop.create", new { id = "d1" });
        await AddProcess("d1", new { id = "seen", name = "pwsh", type = "powershell" });
        var expected = await DesktopRow("d1");
        // Another window adds a terminal the user never saw.
        await AddProcess("d1", new { id = "added", name = "remote", type = "powershell", sourceKind = "wsl", sourceUri = "wsl://x" });

        var refused = await Desktop("desktop.shutdown", new { id = "d1", expected });
        Assert.Equal("changed", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Contains("d1", await DesktopIds());

        // Re-read, the same request ends what is there (the local tab is gone already; the remote
        // one is ended by the caller on its host).
        var fresh = await DesktopRow("d1");
        var done = await Desktop("desktop.shutdown", new { id = "d1", expected = fresh, stopped = new[] { "added" } });
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        Assert.Contains("seen", Strings(done.GetProperty("result").GetProperty("stopped")));
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    /// <summary>
    /// The user agreed to leave one record on a host that cannot be reached. Everything else here is still
    /// ended, a record that was not named still keeps the desktop, and the reply says what was left.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Abandoned_LeavesOnlyTheNamedRecord_AndStillEndsTheRest()
    {
        var id = await Connect("tab-here");
        await Desktop("desktop.create", new { id = "d1" });
        await AddProcess("d1", new { id = "tab-here", name = "pwsh", type = "powershell", sourceKind = "local" });
        await AddProcess("d1", new { id = "far-1", name = "pwsh", type = "powershell", sourceKind = "wsl", sourceUri = "wsl://x" });
        await AddProcess("d1", new { id = "far-2", name = "pwsh", type = "powershell", sourceKind = "wsl", sourceUri = "wsl://x" });

        var refused = await Desktop("desktop.shutdown", new { id = "d1", abandoned = new[] { "far-1" } });
        Assert.Equal("far-2", Assert.Single(refused.GetProperty("error").GetProperty("data").GetProperty("failures")
            .EnumerateArray()).GetProperty("id").GetString());
        Assert.Contains("d1", await DesktopIds());

        var done = await Desktop("desktop.shutdown", new { id = "d1", abandoned = new[] { "far-1", "far-2" } });
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        Assert.Equal(["far-1", "far-2"], Strings(done.GetProperty("result").GetProperty("abandoned")));
        Assert.False(_managers.ContainsKey(id));
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    [Fact]
    public async Task Force_ForgetsRowsWithoutStopping_AndADaemonWithoutAStopperRefusesWork()
    {
        await Desktop("desktop.create", new { id = "d1" });
        await AddProcess("d1", new { id = "far", name = "pwsh", type = "powershell", sourceKind = "workspace", sourceUri = "workspace://me@h:22" });

        var bare = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
        var refused = await Call(bare, "desktop.shutdown", new { id = "d1" });
        Assert.Equal("work-running", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var forced = await Desktop("desktop.shutdown", new { id = "d1", force = true });
        Assert.True(forced.GetProperty("result").GetProperty("forced").GetBoolean());
        Assert.DoesNotContain("d1", await DesktopIds());
    }

    // ── A desktop closed before its daemon was replaced ──────────────────────────────────────────
    // Its record carries an earlier daemon's instance id and the URI a window reached this host by.

    private static OwnHostProof Proof(string? ledger = null, TranscriptStore? transcripts = null) =>
        new(ledger, transcripts, byAddress: true)
        {
            Addresses = () => [System.Net.IPAddress.Parse("192.0.2.7"), System.Net.IPAddress.Parse("2001:db8::7")],
            UserName = "me",
        };

    private async Task<JsonElement> ShutDownOnAReplacedDaemon(OwnHostProof own, string sourceUri, string? daemonInstanceId = null)
    {
        var replaced = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false))
        {
            WorkStop = new DesktopWorkStop(_sm, acp: null, localHost: false, own: own),
        };
        await Call(replaced, "desktop.create", new { id = "old", name = "Old" });
        await Call(replaced, "desktop.addProcess", new
        {
            desktopId = "old",
            process = new { id = "old-tab", name = "pwsh", type = "powershell", sourceKind = "workspace", sourceUri, daemonInstanceId },
        });
        await Call(replaced, "desktop.recordAttachment", new { desktopId = "old", id = "old-inline", kind = "pty", ownerProcessId = "old-tab" });
        await Call(replaced, "desktop.detach", new { id = "old" });
        return await Call(replaced, "desktop.shutdown", new { id = "old" });
    }

    [Theory]
    [InlineData("workspace://me@192.0.2.7")]
    [InlineData("workspace://me@192.0.2.7:22")]
    [InlineData("workspace://me@[2001:db8::7]")]
    public async Task AfterAReplacement_ARecordNamingThisHostsOwnAddress_GoesInOneStep(string uri)
    {
        var done = await ShutDownOnAReplacedDaemon(Proof(), uri, "a-daemon-that-was-replaced");
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        Assert.Equal(["old-inline", "old-tab"], Strings(done.GetProperty("result").GetProperty("stopped")));
        Assert.DoesNotContain("old", await DesktopIds());
    }

    /// <summary>
    /// A wrong yes would forget another host's work. Another address, another account, a port something else
    /// may answer on, loopback and any name are not proof, and the desktop is kept.
    /// </summary>
    [Theory]
    [InlineData("workspace://me@192.0.2.8")]
    [InlineData("workspace://other@192.0.2.7")]
    [InlineData("workspace://192.0.2.7")]
    [InlineData("workspace://me@192.0.2.7:2222")]
    [InlineData("workspace://me@127.0.0.1")]
    [InlineData("workspace://me@localhost")]
    [InlineData("ssh://me@192.0.2.7")]
    [InlineData("wsl://Ubuntu")]
    public async Task AfterAReplacement_ARecordNotProvenToBeThisHosts_IsKept(string uri)
    {
        var refused = await ShutDownOnAReplacedDaemon(Proof(), uri, "a-daemon-that-was-replaced");
        Assert.Equal("work-running", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Contains("old", await DesktopIds());
    }

    [Fact]
    public async Task AfterAReplacement_AnInstanceThisDataDirectoryRecorded_IsProof()
    {
        using var dir = TestTempDir.Create("own-host");
        var ledger = Path.Combine(dir.Path, OwnHostProof.LedgerFile);
        await File.WriteAllTextAsync(ledger, """["the-daemon-before"]""");
        var done = await ShutDownOnAReplacedDaemon(Proof(ledger), "workspace://me@devbox", "the-daemon-before");
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
        // This daemon wrote itself down for the one after it.
        Assert.Equal(["the-daemon-before", BeagleTerm.SessionServer.SessionServer.InstanceId],
            JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(ledger))!);
    }

    /// <summary>A shell whose history this data directory keeps ran here, whatever name its host was given.</summary>
    [Fact]
    public async Task AfterAReplacement_ATranscriptKeptUnderTheRecordsKey_IsProof()
    {
        using var dir = TestTempDir.Create("own-host");
        await using var transcripts = new TranscriptStore(dir.Path);
        transcripts.Begin(ConsoleProcess.TranscriptKind, SessionManagerRegistry.IndexKeyFor("old-tab", null),
            new TranscriptHeader { Kind = ConsoleProcess.TranscriptKind, Key = "old-tab", DaemonInstanceId = "the-daemon-before" });
        await transcripts.FlushAsync();
        var done = await ShutDownOnAReplacedDaemon(Proof(transcripts: transcripts), "workspace://me@devbox");
        Assert.False(done.TryGetProperty("error", out _), done.ToString());
    }

    private sealed class RecordingPty : IPtyConnection
    {
        public bool Killed { get; private set; }
        public bool FailKill { get; init; }
        public bool HasExited { get; init; } = true;
        public Action? OnKill { get; init; }
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => HasExited;
        public void Kill()
        {
            OnKill?.Invoke();
            if (FailKill) throw new IOException("Kill failed");
            Killed = true;
        }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
