using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.FirstTask;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/first-task-question.kdl against <see cref="FirstTaskRpcHandler"/> over its file in a temp directory: commands through
/// <see cref="SmRpcHandler"/> on a real runspace, and terminals with no program behind them (<see cref="FeedPty"/>).
///
/// Bindings:
///   startsCommand, stopsCommand      sm.exec, sm.cancel, as the window sends them; the command does what a file tells it
///   startsTerminal / agentStarts     what process.spawn does with the request: the handler's WatchFor, asked for by the window or
///                                    with a terminal's token, and called back by the new terminal's exit
///   commandPrints, terminalPrints    each prints
///   commandFails, commandFinishes*   the command reports an error, or not, and its sm.complete is recorded
///   terminalEnds*, agentsEnds        the terminal's program ends, and its exit is reported
///   answers                          the window has its answer, and says so from then on
///   restarts                         what runs is let go of, and another handler reads the same file
/// Observed: firstTask.get {window, unanswered}, as the window asks it.
/// </summary>
sealed class FirstTaskDriver : IScenarioDriver
{
    public const string Fixture = "first-task-question";

    // Its PowerShell host takes seconds to build, and no scenario leaves anything in it.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() => new SessionManagerInstance("sm-first-task", "statewalk"));

    private sealed record Terminal(FeedPty Pty, ManagedProcess Process);

    private readonly string _directory, _file;
    private readonly string _agentsTerminal = "sw-first-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _agentsToken;
    private readonly SmRpcHandler _commands;
    private readonly SessionManagerInstance _manager = s_manager.Value;
    private FirstTaskRpcHandler _handler;
    private Peer _window;
    private Terminal? _persons, _agents;
    private string? _command;
    private int _commandsRun;
    private bool _agentEnded, _answered;

    public FirstTaskDriver(string directory)
    {
        Directory.CreateDirectory(_directory = directory);
        _file = Path.Combine(directory, "first-task");
        _agentsToken = ProcessTokens.Issue(_agentsTerminal);
        (_handler, _window) = Daemon();
        var registry = new SessionManagerRegistry();
        registry.TryPublish(_manager, SessionManagerRegistry.IndexKeyFor("first-task", null), "statewalk");
        _commands = new SmRpcHandler(registry) { PersonsTask = (client, request) => _handler.WatchFor(client, request) };
    }

    private (FirstTaskRpcHandler, Peer) Daemon() => (new FirstTaskRpcHandler(new FirstTaskRecord(_file), (_, _, _) => true, (_, _) => { }), new Peer());

    public void Dispose()
    {
        ProcessTokens.Revoke(_agentsTerminal);
        EndAsync().Wait(TimeSpan.FromSeconds(10));
    }

    private async Task EndAsync()
    {
        if (_command is not null) await StopCommandAsync();
        foreach (var t in new[] { _persons, _agents })
            try { t?.Process.Dispose(); } catch (Exception) { }
        (_persons, _agents) = (null, null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "startsCommand":
                await AskAsync(); // the window has declared itself, as it has before anybody can type in it
                return await StartCommandAsync();
            case "startsTerminal":
                await AskAsync();
                _persons = Start(_window.Client, null);
                return Reply.Done();
            case "agentStarts":
                _agents = Start(new Peer().Client, _agentsToken);
                return Reply.Done();
            case "commandPrints":
                return await TellCommandAsync("print", () => _manager.Console.GetHistory()
                    .Any(e => e.ExecutionId == _command && e.Kind == HistoryEntryKind.Output));
            case "commandFails":
                return await TellCommandAsync("fail", Completed, ends: true);
            case "commandFinishes" or "commandFinishesAnswered":
                return await TellCommandAsync("finish", Completed, ends: true) is { Result: not "done" } fault ? fault : await SavedAsync();
            case "stopsCommand":
                return await StopCommandAsync() ? Reply.Done() : Reply.Fault("the command did not stop");
            case "terminalPrints":
                _persons!.Pty.Feed("$ ");
                return await Waits.UntilAsync(() => _persons.Process.LastOutputAt is not null) ? Reply.Done() : Reply.Fault("the terminal printed nothing");
            case "terminalEnds" or "terminalEndsAnswered":
                await EndAsync(_persons!);
                return await SavedAsync();
            case "agentsEnds":
                await EndAsync(_agents!);
                _agentEnded = true;
                return Reply.Done();
            case "answers":
                _answered = true;
                return Reply.Done();
            case "restarts":
                await EndAsync();
                (_handler, _window) = Daemon();
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>Saved before the server can be started again.</summary>
    private async Task<Reply> SavedAsync() =>
        await Waits.UntilAsync(() => File.Exists(_file)) ? Reply.Done() : Reply.Fault("the first task was not saved");

    private string Word(string word) => Path.Combine(_directory, $"{_commandsRun}-{word}");

    /// <summary>A command that waits for the scenario's word, which is a file's name.</summary>
    private async Task<Reply> StartCommandAsync()
    {
        _commandsRun++;
        var line = $"while ($true) {{ if (Test-Path '{Word("print")}') {{ Remove-Item '{Word("print")}'; Write-Host 'hello' }}; "
            + $"if (Test-Path '{Word("fail")}') {{ Write-Error 'no'; break }}; if (Test-Path '{Word("finish")}') {{ break }}; Start-Sleep -Milliseconds 2 }}";
        var said = await Rpc.CallAsync(_commands, _window, "sm.exec", new JsonObject { ["sessionId"] = _manager.Id, ["command"] = line, ["bashMode"] = false });
        if (Rpc.Refusal(said) is { } refused) return Reply.Fault($"sm.exec: {refused.Message}");
        _command = said.GetProperty("result").GetProperty("executionId").GetString();
        return Reply.Done();
    }

    private async Task<Reply> TellCommandAsync(string word, Func<bool> done, bool ends = false)
    {
        await File.WriteAllTextAsync(Word(word), "");
        if (!await Waits.UntilAsync(done)) return Reply.Fault($"the command did not {word}");
        if (ends) _command = null;
        return Reply.Done();
    }

    private bool Completed() => _command is not { } id || _manager.Console.CompletionOf(id) is not null;

    private async Task<bool> StopCommandAsync()
    {
        await Rpc.CallAsync(_commands, _window, "sm.cancel", new JsonObject { ["sessionId"] = _manager.Id, ["executionId"] = _command });
        if (!await Waits.UntilAsync(Completed)) return false;
        _command = null;
        return true;
    }

    private Terminal Start(ServerClient client, string? token)
    {
        var args = new JsonObject { ["command"] = "sh" };
        if (token is not null) (args[ProcessTokens.Param], args["window"]) = (token, true);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.spawn", args))!;
        client.TryDeclareWindow(request); // an agent's program that says it is the window is not
        var pty = new FeedPty();
        var process = new ManagedProcess(new ProcessModel
        {
            Id = "sw-task-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "sh", Name = "sh",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        process.AttachAndStartReading(null);
        if (_handler.WatchFor(client, request) is { } done) process.WhenEnded(done);
        return new(pty, process);
    }

    private static async Task EndAsync(Terminal terminal)
    {
        terminal.Pty.Finish("bye\r\n");
        await terminal.Process.ExitSettled.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private async Task<JsonElement> AskAsync() => (await Rpc.CallAsync(_handler, _window, FirstTaskRpcHandler.Get,
        new JsonObject { ["window"] = true, ["unanswered"] = !_answered })).GetProperty("result");

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Question": return Reply.Ok((await AskAsync()).GetProperty("mayAsk").GetBoolean() ? "Shown" : "Hidden");
            case "PersonsTask":
                return Reply.Ok((await AskAsync()).GetProperty("happened").GetBoolean() ? "Done"
                    : _command is not null ? "CommandRuns" : _persons is not null ? "TerminalRuns" : "NotStarted");
            case "AgentsTask": return Reply.Ok(_agentEnded ? "Ended" : _agents is null ? "NotStarted" : "Running");
            case "Answer": return Reply.Ok(_answered ? "Given" : "None");
            case "Server": return Reply.Ok("Up");
            default: return Reply.Unsupported($"no observation for {machine}");
        }
    }
}
