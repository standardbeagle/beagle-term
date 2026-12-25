using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using Microsoft.Data.Sqlite;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/tile-start-race.kdl: process.spawn {startOf} from two windows, against a ProcessRpcHandler and a real session
/// manager whose programs are <see cref="FeedPty"/>s.
///
/// Bindings: first, retry = process.spawn, which parks at <c>process.spawn.claimed</c>; meanwhile = the same from the other
/// window, until the daemon counts it as waiting; later, retryLate = the same, answered; started, fails = the parked one goes
/// on, to a program that runs or a start that throws; leaves, leavesToTheOther = its connection's token is cancelled first.
/// ends = the program's output ends. upgrade = another handler over the same terminals with what the first one hands over,
/// through the manifest's JSON; upgradeFromOlder = the same with neither a list nor a file, so from the terminals alone;
/// notSaved = the parked one goes on with a file that refuses; killedWhileStarting = it goes on until its start is on disk (<c>process.spawn.recorded</c>), and
/// another handler reads the file; restart, restartCutsOff = another handler that reads the file the first one wrote.
/// Observed: how many programs were started, process.list's view of the one, and each window's reply.
/// </summary>
sealed class TileStartRaceDriver : IScenarioDriver
{
    public const string Fixture = "one-tile-in-two-windows";
    private const string Claimed = "process.spawn.claimed";
    private const string Recorded = "process.spawn.recorded";

    // A session manager builds a PowerShell host, which takes seconds once and which no scenario here uses: one for the run.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() =>
        new SessionManagerInstance("sm-statewalk-tile", "statewalk") { JobControlBash = () => null });

    private sealed class Window(Peer peer)
    {
        public Peer Peer { get; } = peer;
        public CancellationTokenSource Gone { get; set; } = new();
        public Flight? Sent { get; set; }
    }

    private readonly SeamControl _seams = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly SessionManagerInstance _manager = s_manager.Value;
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly List<FeedPty> _programs = [];
    private readonly List<ManagedProcess> _adopted = [];
    private readonly string _tile = "tile-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _root;
    private ProcessRpcHandler _daemon;
    private int _daemons;
    private string _server = "First";
    private string? _process;
    private bool _fails;

    public TileStartRaceDriver(string root)
    {
        Directory.CreateDirectory(_root = root);
        _managers[_manager.Id] = _manager;
        _daemon = Daemon("starts.db");
        foreach (var name in new[] { "one", "two" }) _windows[name] = new Window(new Peer(_clients));
        _manager.SpawnPtyAsync = (_, _) =>
        {
            if (_fails) throw new IOException("no more ptys");
            _programs.Add(new FeedPty());
            return Task.FromResult<IPtyConnection>(_programs[^1]);
        };
    }

    /// <summary>A daemon of its own instance, over the file the one before it wrote.</summary>
    private ProcessRpcHandler Daemon(string file)
    {
        var daemon = new ProcessRpcHandler(_managers, _clients);
        daemon.TileStarts.Instance = "daemon-" + ++_daemons;
        daemon.TileStarts.OpenFile = () =>
        {
            var db = new SqliteConnection($"Data Source={Path.Combine(_root, file)};Pooling=False");
            db.Open();
            return db;
        };
        return daemon;
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose()
    {
        // The manager outlives the scenario: a request still parked here must not start its program in the next one.
        _fails = true;
        _seams.Dispose();
        foreach (var w in _windows.Values)
            if (w.Sent is { } sent) ((Task)sent.Reply).ContinueWith(_ => { }, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(10));
        foreach (var process in _manager.GetAllProcesses().Concat(_adopted))
            try { process.Dispose(); } catch (Exception) { }
        foreach (var pty in _programs) pty.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Ask(string window)
    {
        var w = _windows[window];
        var daemon = _daemon;
        var gone = w.Gone = new CancellationTokenSource();
        var args = new JsonObject
        {
            ["sessionManagerId"] = _manager.Id, ["command"] = "/stubbed/deploy", ["args"] = new JsonArray("--now"), ["startOf"] = _tile,
        };
        w.Sent = Flight.Send(window, (peer, ct) => Rpc.CallAsync(daemon, peer, "process.spawn", args, ct), w.Peer, gone.Token);
    }

    /// <summary>The windows with no answer yet. Taken before the parked request goes on: its answer can be there at once.</summary>
    private List<string> Asking() => [.. _windows.Where(w => w.Value.Sent is { Outcome: null }).Select(w => w.Key)];

    private async Task<Reply> AnsweredAsync(string window)
    {
        try { await _windows[window].Sent!.Reply.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (OperationCanceledException) { }
        if (_windows[window].Sent!.Result is { } result) _process = result.GetProperty("processId").GetString();
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "first":
            case "retry":
                _seams.Arm(r.Instance!, Claimed);
                Ask(r.Instance!);
                return await _seams.UntilParkedAsync(r.Instance!, Claimed) ? Reply.Done() : Reply.Fault($"{r.Instance} never had the tile");
            case "meanwhile":
                _seams.Arm(r.Instance!, Claimed); // it takes the tile over when the other leaves
                Ask(r.Instance!);
                return await Waits.UntilAsync(() => _daemon.TileStarts.Waiting == 1) ? Reply.Done() : Reply.Fault($"{r.Instance} does not wait");
            case "later":
            case "laterLost":
            case "retryLate":
            case "retryLost":
                Ask(r.Instance!);
                return await AnsweredAsync(r.Instance!);
            case "started":
            case "fails":
            {
                _fails = r.Action == "fails";
                var asking = Asking();
                if (!_seams.Go(r.Instance!)) return Reply.Fault($"{r.Instance} was not parked");
                foreach (var name in asking) await AnsweredAsync(name);
                _fails = false;
                return Reply.Done();
            }
            case "notSaved":
            {
                var open = _daemon.TileStarts.OpenFile;
                _daemon.TileStarts.OpenFile = () => throw new SqliteException("disk full", 13);
                var asking = Asking();
                if (!_seams.Go(r.Instance!)) return Reply.Fault($"{r.Instance} was not parked");
                foreach (var name in asking) await AnsweredAsync(name);
                _daemon.TileStarts.OpenFile = open;
                return Reply.Done();
            }
            case "killedWhileStarting":
            {
                var starter = _windows.Keys.First(w => _seams.ParkedAt(w) is not null);
                _seams.Arm(starter, Recorded);
                if (!_seams.Go(starter) || !await _seams.UntilParkedAsync(starter, Recorded)) return Reply.Fault("the start was never written");
                _daemon.TileStarts.OpenFile = null;
                _process = _daemon.TileStarts.Export().Single().ProcessId;
                // What is left of the killed daemon starts nothing, and answers nobody.
                _fails = true;
                // Only what is still unanswered goes with it: a window already told keeps its answer.
                var cut = Asking();
                foreach (var name in cut) _windows[name].Gone.Cancel();
                _seams.Go(starter);
                foreach (var name in cut) await AnsweredAsync(name);
                foreach (var name in cut) _windows[name].Sent = null;
                _fails = false;
                (_daemon, _server) = (Daemon("starts.db"), "Restarted");
                _daemon.TileStarts.Load();
                return Reply.Done();
            }
            case "leaves":
            case "leavesToTheOther":
            {
                var w = _windows[r.Instance!];
                w.Gone.Cancel();
                if (!_seams.Go(r.Instance!)) return Reply.Fault($"{r.Instance} was not parked");
                await AnsweredAsync(r.Instance!);
                w.Sent = null;
                if (r.Action == "leaves") return Reply.Done();
                var other = r.Instance == "one" ? "two" : "one";
                return await _seams.UntilParkedAsync(other, Claimed) ? Reply.Done() : Reply.Fault($"{other} never took the tile over");
            }
            case "ends":
                _programs[^1].Kill();
                return await Waits.UntilAsync(() => !_daemon.HasProcess(_process!)) ? Reply.Done() : Reply.Fault("the program's end was never noticed");
            case "upgrade":
            case "upgradeFromOlder":
            {
                var older = r.Action == "upgradeFromOlder";
                var sent = JsonSerializer.Serialize(new HandoverManifest { Starts = older ? null : _daemon.TileStarts.Export() }, HandoverManifest.Json);
                var next = Daemon(older ? "older.db" : "starts.db");
                _daemon.TileStarts.OpenFile = null;
                next.TileStarts.Import(JsonSerializer.Deserialize<HandoverManifest>(sent, HandoverManifest.Json)!.Starts);
                next.TileStarts.Load();
                if (_process is { } id && _daemon.TryGetLiveProcess(id, out var running))
                {
                    next.SeedProcessForTest(Adopt(running.Model, next));
                    // As SessionServer.AdoptHandover does with every terminal: the tile's session is under the tile's id.
                    next.TileStarts.Unnamed(_tile, id, TileStarts.DigestOf(running.Model.Command, running.Model.Args));
                }
                (_daemon, _server) = (next, "Upgraded");
                return Reply.Done();
            }
            case "restart":
            case "restartCutsOff":
            {
                var gone = _daemon;
                gone.TileStarts.OpenFile = null; // what it would still note about an end, it no longer can
                if (r.Action == "restartCutsOff")
                {
                    _programs[^1].Kill();
                    if (!await Waits.UntilAsync(() => !gone.HasProcess(_process!))) return Reply.Fault("the program did not go with its server");
                }
                (_daemon, _server) = (Daemon("starts.db"), "Restarted");
                _daemon.TileStarts.Load();
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>The terminal as its successor reads it: another object over the same program.</summary>
    private ManagedProcess Adopt(ProcessModel of, ProcessRpcHandler by)
    {
        var program = new FeedPty();
        _programs[^1] = program;
        var process = new ManagedProcess(new ProcessModel
        {
            Id = of.Id, SessionManagerId = of.SessionManagerId, Kind = of.Kind, Command = of.Command, Name = of.Name,
            StartedAt = of.StartedAt, Cols = of.Cols, Rows = of.Rows,
        }, program, by.OnProcessExited, hasScreen: true) { ProcessTable = () => [] };
        process.AttachAndStartReading(null);
        _adopted.Add(process);
        return process;
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Server" => _server,
        "Command" => _programs.Count switch
        {
            0 => _windows.Keys.Any(w => _seams.ParkedAt(w) is not null) ? "Starting"
                : _daemon.TileStarts.Export().Count > 0 ? "Lost" : "Unstarted",
            1 => _process is { } id && _daemon.TryGetLiveProcess(id, out _) ? "Running"
                : _daemon.TileStarts.Export().Any(s => s.ProcessId == _process && s.Ended) ? "Ended" : "Lost",
            _ => "RanTwice",
        },
        _ => Shown(instance),
    }));

    private string Shown(string window)
    {
        if (_seams.ParkedAt(window) is not null) return "Starting";
        return _windows[window].Sent switch
        {
            null => "Open",
            { Outcome: null } => "Waiting",
            { Outcome: "" } sent => sent.Result!.Value.GetProperty("processId").GetString() != _process ? "Other(another process)"
                : sent.Result!.Value.TryGetProperty("ended", out var ended) && ended.ValueKind == JsonValueKind.Object
                    && ended.TryGetProperty("lostWith", out var with) && with.ValueKind == JsonValueKind.String ? "ShowsLost" : "Shows",
            { Outcome: "error" or "start-failed" or "not-saved" } => "Refused",
            var sent => $"Other({sent.Outcome})",
        };
    }
}
