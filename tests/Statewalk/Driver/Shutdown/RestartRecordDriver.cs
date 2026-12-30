using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/restart-record.kdl: one terminal of a server that goes, and the server after it, each a ProcessRpcHandler with a
/// ShutdownLedger and a RestartRecord of its own over the same two files. Every program is a <see cref="FeedPty"/>.
///
/// Bindings:
///   isACommand, isAskedFor, isAChat   the terminal is one of that kind instead (process.spawn on the first server, and RestartRecord.Write)
///   goneWithoutAWord                  the first server is not called again
///   orderlyEnd                        ShutdownLedger.Record first, with the facts ShutdownPlanner reads off the terminal
///   expire                            the clock, by 24 hours
///   restart                           the next server's place is taken by one that runs in another start of the computer
///   every way back                    process.spawn {continueOf} from the window, when it is the one the next server's answer leads
///                                     to (<see cref="WayBack"/>); any other is refused. For runItAgain on a shell its folder is gone
/// Observed: whether each file names the terminal; how many programs run in its place; and whether the window was told to start it
/// by itself (LostWorkAnswer) before it did, which is what makes it Opened and not Pressed. Played by the driver, and told as such:
/// which start of the computer it is, what kind of terminal was opened, and that the ledger once named it.
/// </summary>
sealed class RestartRecordDriver : IScenarioDriver
{
    public const string Fixture = "one-lost-terminal";
    private static readonly BootIdentity Monday = new("boot-1", null, DateTimeOffset.UnixEpoch), Tuesday = new("boot-2", null, DateTimeOffset.UnixEpoch.AddDays(1));

    // A session manager builds a PowerShell host, which takes seconds once and which no scenario here uses: one for the run.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() => new SessionManagerInstance("sm-statewalk-restart", "statewalk") { JobControlBash = () => null });

    /// <summary>One session server, as far as lost terminals reach.</summary>
    private sealed class Server
    {
        public readonly ShutdownLedger Ledger;
        public readonly RestartRecord Record;
        public readonly ProcessRpcHandler Processes;
        public readonly Peer Window;

        public Server(RestartRecordDriver driver, string instance, BootIdentity boot)
        {
            var clients = new ConcurrentDictionary<string, ServerClient>();
            Processes = new ProcessRpcHandler(new() { [s_manager.Value.Id] = s_manager.Value }, clients);
            Processes.Ledger = Ledger = new ShutdownLedger(driver.LedgerFile, instance, driver._time, boot) { AutoRestart = true };
            // As SessionServer.WireRestartRecord does.
            Processes.RestartRecord = Record = new RestartRecord(driver.RecordFile, id => Ledger.Peek(id) is { ComputerRestarted: false },
                id => Processes.TryGetLiveProcess(id, out _), instanceId: instance, boot: boot, time: driver._time);
            Window = new Peer(clients);
            Window.Client.TryDeclareWindow();
        }

        /// <summary>Its new terminal's id, or why there is none.</summary>
        public async Task<(string? Id, Reply? Refused)> SpawnAsync(string kind, string? continueOf)
        {
            var args = new JsonObject { ["sessionManagerId"] = s_manager.Value.Id, ["command"] = CommandOf(kind), ["usePty"] = kind != "Chat" };
            if (continueOf is not null) args["continueOf"] = continueOf;
            var reply = await Rpc.CallAsync(Processes, Window, "process.spawn", args);
            return Rpc.Refusal(reply) is { } no ? (null, no) : (reply.GetProperty("result").GetProperty("processId").GetString(), null);
        }
    }

    private readonly string _root;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly List<FeedPty> _programs = [];
    private readonly Server _first;
    private Server? _next;
    private string _kind = "Shell", _id = "";
    private string? _back;
    private bool _restarted, _wasInLedger, _byItself;

    public RestartRecordDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        Directory.CreateDirectory(Folder);
        s_manager.Value.SpawnPtyAsync = (_, _) => Task.FromResult(Program());
        s_manager.Value.SpawnPipesAsync = (_, _, _, _, _) => Task.FromResult(Program());
        _first = new Server(this, "first", Monday);
    }

    private string Folder => Path.Combine(_root, "folder");
    private string LedgerFile => Path.Combine(_root, ShutdownLedger.FileName);
    private string RecordFile => Path.Combine(_root, RestartRecord.FileName);

    /// <summary>The chat's program has a name of its own: a claude would be looked up in the user's folders.</summary>
    private static string CommandOf(string kind) => kind switch { "Shell" => "bash", "Chat" => "/stubbed/agent", _ => "/stubbed/make" };

    private IPtyConnection Program()
    {
        _programs.Add(new FeedPty());
        return _programs[^1];
    }

    public Task<Reply?> StartAsync() => OpenAsync("Shell");

    /// <summary>The first server's terminal, and its pass over what runs there.</summary>
    private async Task<Reply?> OpenAsync(string kind)
    {
        if (_id.Length > 0) _first.Record.Forget(_id);
        EndPrograms();
        (var id, var refused) = await _first.SpawnAsync(kind, null);
        if (id is null) return refused;
        (_id, _kind) = (id, kind);
        if (!_first.Processes.TryGetLiveProcess(id, out var terminal)) return Reply.Fault("the terminal does not run");
        var entry = RestartEntry.Of(_first.Processes.DescribeForHandover(terminal, -1, -1, screen: null), Folder, null, null, null) with { Chat = !terminal.HasScreen };
        return _first.Record.Write(new Dictionary<string, RestartEntry> { [id] = entry }) is null ? Reply.Fault("the record was not written") : null;
    }

    private void EndPrograms()
    {
        foreach (var process in s_manager.Value.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        foreach (var program in _programs) program.Dispose();
        _programs.Clear();
    }

    private Reply Lose()
    {
        EndPrograms();
        _next = new Server(this, "next", Monday);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "isACommand":
                return await OpenAsync("Command") ?? Reply.Done();
            case "isAskedFor":
                return await OpenAsync("Asked") ?? Reply.Done();
            case "isAChat":
                return await OpenAsync("Chat") ?? Reply.Done();
            case "goneWithoutAWord":
                return Lose();
            case "orderlyEnd":
                var command = CommandOf(_kind);
                _first.Ledger.Record(ShutdownPlanner.ActionReplace, [new LedgerTerminal(_id, ActivityClassifier.Idle, _kind == "Chat" ? "claude" : null, command)
                {
                    PlainShell = PlainShell.Is(command, []), Rerun = _kind == "Asked", Chat = _kind == "Chat", Resumable = _kind == "Chat",
                }]);
                _wasInLedger = true;
                return Lose();
            case "expire":
                _time.Advance(ShutdownLedger.Ttl + TimeSpan.FromMinutes(1));
                return _next!.Ledger.Peek(_id) is null ? Reply.Done() : Reply.Refused("kept", "the ledger still answers for it");
            case "restart":
                _next = new Server(this, "after-the-restart", Tuesday);
                _restarted = true;
                return Reply.Done();
            case "restartFromLedger" or "runItAgainFromLedger" or "restartFromRecord" or "reopenShell" or "reopenChat" or "resumeChat" or "runItAgain":
                if (r.Action == "runItAgain" && _kind == "Shell" && _restarted && Directory.Exists(Folder)) Directory.Delete(Folder);
                var (way, byItself) = WayBack();
                if (way != r.Action) return Reply.Refused("another-way", $"the server's answer leads to {way ?? "nothing"}");
                (_back, var refused) = await _next!.SpawnAsync(_kind, _id);
                _byItself = byItself;
                return refused ?? Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>How the terminal comes back, and whether by itself, by what the next server says of it: the answer a window gets, and which file has it.</summary>
    private (string? Way, bool ByItself) WayBack()
    {
        if (_next is null) return (null, false);
        var record = _next.Record.Peek(_id);
        if (LostWorkAnswer.For(_id, _next.Ledger, _next.Record) is not { } told)
            return (record is null ? null : record.EndedEverything ? "resumeChat" : "restartFromRecord", false);
        var answer = JsonSerializer.SerializeToElement(told);
        var restart = answer.GetProperty("restart").GetBoolean();
        if (answer.TryGetProperty("gone", out var gone) && gone.ValueKind == JsonValueKind.Object) return (restart ? "reopenShell" : "runItAgain", restart);
        return (_next.Ledger.Peek(_id)!.ComputerRestarted ? restart ? "reopenChat" : "resumeChat" : restart ? "restartFromLedger" : "runItAgainFromLedger", restart);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Ledger" => File.Exists(LedgerFile) && Names(JsonDocument.Parse(File.ReadAllText(LedgerFile)).RootElement) ? "Holds" : _wasInLedger ? "Done" : "Empty",
        "Record" => File.Exists(RecordFile) && JsonDocument.Parse(File.ReadAllText(RecordFile)).RootElement.EnumerateObject().Any(s => Names(s.Value.GetProperty("Entries"))) ? "Holds" : "Done",
        "Computer" => _restarted ? "Restarted" : "SameStart",
        "Kind" => _kind,
        "Terminal" => _next is null ? _first.Processes.TryGetLiveProcess(_id, out _) ? "Running" : "Gone"
            : (_programs.Count, _back is { } id && _next.Processes.TryGetLiveProcess(id, out _)) switch
            {
                (0, _) => "Lost",
                (1, true) => _byItself ? "Opened" : "Pressed",
                var (programs, live) => $"Other({programs} programs, listed: {live})",
            },
        _ => $"no observation for {machine}",
    }));

    private bool Names(JsonElement entries) => entries.TryGetProperty(_id, out _);

    public void Dispose()
    {
        EndPrograms();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
