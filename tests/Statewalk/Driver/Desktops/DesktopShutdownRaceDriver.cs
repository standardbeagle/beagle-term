using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/desktop-shutdown-race.kdl: desktop.shutdown against terminals that start, on a DesktopRpcHandler over a temp
/// desktops.db, a ProcessRpcHandler and an SmRpcHandler that share one real session manager, whose programs are
/// <see cref="FeedPty"/>s.
///
/// Bindings: shutdown = desktop.shutdown on its own task, which parks at <c>session.stop.read</c>; forgets, keeps = it goes
/// on, and is answered; ask = process.spawn {startOf: tile}, which parks at <c>process.spawn.claimed</c>; start = it goes on
/// to the fake terminal's start, which holds it (<c>terminal.spawn</c>); opens = that returns; recorded = desktop.updateProcess with the process id;
/// exits = the program ends; tooLate = the parked request goes on, and is refused; split, splitOpens = the same start for a
/// tile that is on another desktop; type, startInline, inlineOpens, inlineTooLate = the same start for the tab's console
/// (process.spawn {ownerProcessId}), which parks at <c>process.spawn.inline</c>; inlineRecorded = desktop.recordAttachment.
/// The tab, the tile and the guest are in one session, the tab's. Observed: desktop.list, and which programs run.
/// </summary>
sealed class DesktopShutdownRaceDriver : IScenarioDriver
{
    public const string Fixture = "a-desktop-with-a-tab-and-a-tile";
    private const string Read = "session.stop.read";
    private const string Claimed = "process.spawn.claimed";
    private const string InlineAsked = "process.spawn.inline";
    private const string Spawning = "terminal.spawn";

    // A session manager builds a PowerShell host, which takes seconds and which no scenario here uses: one serves until a
    // shutdown stops it.
    private static SessionManagerInstance? s_manager;

    /// <summary>One terminal's request to start, and its program once it runs.</summary>
    private sealed class Start
    {
        public required Flight Flight { get; init; }
        public FeedPty? Program { get; set; }
        public string? ProcessId => Flight.Result is { } r ? r.GetProperty("processId").GetString() : null;
    }

    private readonly SeamControl _seams = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly SessionManagerRegistry _registry = new();
    private readonly SessionManagerInstance _manager;
    private readonly SessionStore _store;
    private readonly DesktopRpcHandler _desktops;
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _user;
    private readonly Peer _window;
    private readonly string _root;
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, Start> _starts = new(StringComparer.Ordinal);
    private readonly List<Start> _all = [];
    private readonly List<FeedPty> _programs = [];
    private Flight? _shutdown;
    private bool _fails;
    private int _sent;

    private string Desktop => "demo-" + _tag;
    private string Tab => "tab-" + _tag;
    private string Tile => "tile-" + _tag;
    private string Guest => "guest-" + _tag;

    public DesktopShutdownRaceDriver(string root)
    {
        Directory.CreateDirectory(_root = root);
        if (s_manager is not { IsStopping: false })
            s_manager = new SessionManagerInstance("sm-statewalk-" + _tag, "statewalk") { JobControlBash = () => null };
        _manager = s_manager;
        _manager.IndexKey = SessionManagerRegistry.IndexKeyFor(Tab, null);
        _manager.ReleaseWhenIdle = false;
        _registry.TryPublish(_manager, _manager.IndexKey, "statewalk");

        _store = new SessionStore(Path.Combine(root, "desktops.db"));
        _desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
        _processes = new ProcessRpcHandler(_registry.Managers, _clients);
        _processes.TileStarts.RowProcess = _desktops.DaemonProcessOfTile;
        _processes.TileStarts.HasConsole = _desktops.HasProcess;
        _desktops.TerminalRecorded = _processes.TileStarts.Recorded;
        _desktops.WorkStop = new DesktopWorkStop(new SmRpcHandler(_registry), acp: null, localHost: true, startOf: _processes.TileStarts.Of,
            tileOf: id => _desktops.TileOfDaemonProcess(id) ?? _processes.TileStarts.TileOf(id),
            onAnother: _desktops.IsOnAnotherDesktop, inlineOf: _processes.TileStarts.InlineOf);
        _user = new Peer(_clients);
        _window = new Peer(_clients);

        _manager.SpawnPtyAsync = (_, _) =>
        {
            var actor = SeamControl.Actor;
            _seams.Reach(Spawning);
            if (_fails) throw new IOException("no more ptys");
            var program = new FeedPty();
            _programs.Add(program);
            _all.Single(s => s.Flight.Actor == actor).Program = program;
            return Task.FromResult<IPtyConnection>(program);
        };
    }

    public async Task<Reply?> StartAsync()
    {
        foreach (var (desktop, tile) in new[] { (Desktop, Tile), ("other-" + _tag, Guest) })
        {
            var made = await Rpc.CallAsync(_desktops, _window, "desktop.create", new JsonObject { ["id"] = desktop, ["name"] = desktop });
            if (Rpc.Refusal(made) is { } refused) return Reply.Fault($"desktop.create: {refused.Message}");
            var added = await Rpc.CallAsync(_desktops, _window, "desktop.addProcess", new JsonObject
            {
                ["desktopId"] = desktop,
                ["process"] = new JsonObject
                {
                    ["id"] = tile, ["name"] = "deploy", ["type"] = "pty", ["command"] = "/stubbed/deploy",
                    ["sourceKind"] = "local", ["sessionKey"] = Tab,
                },
            });
            if (Rpc.Refusal(added) is { } notAdded) return Reply.Fault($"desktop.addProcess: {notAdded.Message}");
        }
        var tab = await Rpc.CallAsync(_desktops, _window, "desktop.addProcess", new JsonObject
        {
            ["desktopId"] = Desktop,
            ["process"] = new JsonObject { ["id"] = Tab, ["name"] = "pwsh", ["type"] = "powershell", ["sourceKind"] = "local" },
        });
        if (Rpc.Refusal(tab) is { } noTab) return Reply.Fault($"desktop.addProcess: {noTab.Message}");
        return null;
    }

    public void Dispose()
    {
        // The manager can outlive the scenario: a request still parked here must not start its program in the next one.
        _fails = true;
        _seams.Dispose();
        foreach (var task in _all.Select(s => (Task)s.Flight.Reply).Append(_shutdown?.Reply ?? Task.CompletedTask))
            if (!task.ContinueWith(_ => { }, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(10)))
                Console.Error.WriteLine("desktop-shutdown-race: a request outlived its scenario");
        foreach (var process in _manager.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        foreach (var program in _programs) program.Dispose();
        _store.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Asks for a terminal, for a tile (<c>startOf</c>) or for the tab's console (<c>ownerProcessId</c>), and holds it before anything starts.</summary>
    private async Task<Reply> AskAsync(string who, string names, string id)
    {
        var actor = $"{who}-{++_sent}";
        var asked = names == "startOf" ? Claimed : InlineAsked;
        _seams.Arm(actor, asked, Spawning);
        var args = new JsonObject
        {
            ["sessionManagerId"] = _manager.Id, ["command"] = "/stubbed/deploy", [names] = id,
        };
        if (_starts.TryGetValue(who, out var before) && before.ProcessId is { } replaced) args["replaces"] = replaced;
        var start = new Start { Flight = Flight.Send(actor, _processes, _window, "process.spawn", args) };
        _all.Add(start);
        _starts[who] = start;
        await Waits.UntilAsync(() => start.Flight.Reply.IsCompleted || _seams.ParkedAt(actor) == asked);
        return _seams.ParkedAt(actor) == asked ? Reply.Done()
            : Reply.Fault($"{who}: its start was never held: {start.Flight.Outcome switch { null => "not answered", "" => "answered as already started", var refused => refused }}");
    }

    private async Task<Reply> BeginAsync(string who)
    {
        var actor = _starts[who].Flight.Actor;
        if (!_seams.Go(actor)) return Reply.Fault($"{who} was not asked for");
        return await _seams.UntilParkedAsync(actor, Spawning) ? Reply.Done() : Reply.Fault($"{who}: its program was never started: {_starts[who].Flight.Outcome}");
    }

    private async Task<Reply> OpenAsync(string who)
    {
        var flight = _starts[who].Flight;
        if (!_seams.Go(flight.Actor)) return Reply.Fault($"{who} was not starting");
        try { await flight.Reply.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { return Reply.Fault($"{who}: its start was not answered"); }
        return flight.Outcome == "" ? Reply.Done() : Reply.Fault($"{who}: its start was refused: {flight.Outcome}");
    }

    private async Task<Reply> TooLateAsync(string who)
    {
        var flight = _starts[who].Flight;
        if (!_seams.Go(flight.Actor)) return Reply.Fault($"{who} was not asked for");
        return await Waits.UntilAsync(() => flight.Reply.IsCompleted || _seams.ParkedAt(flight.Actor) is not null)
            ? Reply.Done() : Reply.Fault("the late start was neither refused nor begun");
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "shutdown":
            {
                var gone = await RowAsync() is null;
                var actor = $"shutdown-{++_sent}";
                _seams.Arm(actor, Read);
                var flight = Flight.Send(actor, _desktops, _user, "desktop.shutdown", new JsonObject { ["id"] = Desktop });
                if (!await Waits.UntilAsync(() => flight.Reply.IsCompleted || _seams.ParkedAt(actor) is not null))
                    return Reply.Fault("the shutdown neither looked at the session nor was answered");
                if (gone && flight.Outcome == "") return Reply.Done();
                if (flight.Outcome is { } answered)
                    return answered.Length > 0 ? Reply.Refused(answered, null) : Reply.Fault("the shutdown never looked at the session");
                _shutdown = flight;
                // The daemon counts a program it has ended as over once it has read the end of its output, a moment later. Asked
                // to start the tile again before that, it answers with the one that is ending.
                return await Waits.UntilAsync(() => !_starts.Values.Any(IsEnding)) ? Reply.Done()
                    : Reply.Fault("the end of a program the shutdown ended was never noticed");
            }
            case "forgets" or "keeps":
                if (_shutdown is null || !_seams.Go(_shutdown.Actor)) return Reply.Fault("no shutdown was under way");
                // The tile and the tab each ask for the session to be stopped: one that was kept is looked at again, and nothing
                // happens between the two looks.
                while (true)
                {
                    if (!await Waits.UntilAsync(() => _shutdown.Reply.IsCompleted || _seams.ParkedAt(_shutdown.Actor) is not null))
                        return Reply.Fault("the shutdown was not answered");
                    if (_shutdown.Reply.IsCompleted) return Reply.Done();
                    _seams.Go(_shutdown.Actor);
                }
            case "ask":
                return await AskAsync("tile", "startOf", Tile);
            case "start":
                return await BeginAsync("tile");
            case "opens":
                return await OpenAsync("tile");
            case "tooLate":
                return await TooLateAsync("tile");
            case "type":
                return await AskAsync("inline", "ownerProcessId", Tab);
            case "startInline":
                return await BeginAsync("inline");
            case "inlineOpens":
                return await OpenAsync("inline");
            case "inlineTooLate":
                return await TooLateAsync("inline");
            case "inlineRecorded":
            {
                var frame = await Rpc.CallAsync(_desktops, _window, "desktop.recordAttachment", new JsonObject
                {
                    ["desktopId"] = Desktop, ["id"] = _starts["inline"].ProcessId, ["kind"] = "pty", ["ownerProcessId"] = Tab,
                });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "recorded":
            {
                var frame = await Rpc.CallAsync(_desktops, _window, "desktop.updateProcess", new JsonObject
                {
                    ["processId"] = Tile, ["daemonProcessId"] = _starts["tile"].ProcessId, ["daemonInstanceId"] = SessionServer.SessionServer.InstanceId,
                    ["sessionKey"] = Tab,
                });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "exits":
            {
                var start = _starts["tile"];
                start.Program!.Kill();
                return await Waits.UntilAsync(() => !_processes.HasProcess(start.ProcessId!)) ? Reply.Done() : Reply.Fault("the program's end was never noticed");
            }
            case "split":
            {
                var asked = await AskAsync("guest", "startOf", Guest);
                return asked.Result == "done" ? await BeginAsync("guest") : asked;
            }
            case "splitOpens":
                return await OpenAsync("guest");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Guest") return Reply.Ok(Shown("guest", "Absent", null) switch { "Unsaid" => "Running", "Ended" => "Killed", var s => s });
        var row = await RowAsync();
        var there = row is not null;
        if (machine == "Tile")
            return Reply.Ok(Shown("tile", "Unstarted", row?.GetProperty("processes").EnumerateArray().Single(p => p.GetProperty("id").GetString() == Tile)
                is { } tile && tile.TryGetProperty("daemonProcessId", out var id) ? id.GetString() : null));
        if (machine == "Inline")
            return Reply.Ok(Shown("inline", "Unstarted", row is { } r && r.TryGetProperty("attachments", out var records) && records.ValueKind == JsonValueKind.Array
                ? records.EnumerateArray().Select(a => a.GetProperty("id").GetString()).FirstOrDefault() : null));
        if (_shutdown is { Outcome: null }) return Reply.Ok(there ? "Ending" : "Ending(its rows are gone)");
        return Reply.Ok(there switch
        {
            false => "Gone",
            true when _shutdown?.Outcome is null or "work-running" or "changed" => "Open",
            true => $"Open(its shutdown answered '{_shutdown!.Outcome}')",
        });
    }

    private bool IsEnding(Start start) =>
        start is { Program.Ended: true, ProcessId: { } id } && _processes.TryGetLiveProcess(id, out _);

    /// <summary>The desktop as desktop.list has it, or null when it is gone. A refused list throws.</summary>
    private async Task<JsonElement?> RowAsync()
    {
        var frame = await Rpc.CallAsync(_desktops, _window, "desktop.list", new JsonObject());
        if (Rpc.Refusal(frame) is { } refused) throw new InvalidOperationException($"desktop.list refused: {refused.Code}");
        foreach (var desktop in frame.GetProperty("result").GetProperty("desktops").EnumerateArray())
            if (desktop.GetProperty("id").GetString() == Desktop) return desktop;
        return null;
    }

    private string Shown(string who, string none, string? named)
    {
        if (!_starts.TryGetValue(who, out var start)) return none;
        switch (_seams.ParkedAt(start.Flight.Actor))
        {
            case Claimed or InlineAsked: return "Asked";
            case Spawning: return "Starting";
        }
        if (start.Program is not { Ended: false }) return "Ended";
        return named == start.ProcessId ? "Running" : "Unsaid";
    }
}
