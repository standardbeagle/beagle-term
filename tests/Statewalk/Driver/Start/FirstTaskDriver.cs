using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Telemetry;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.FirstTask;
using BeagleTerm.Telemetry;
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
///   closes, allows, declines         telemetry:close, telemetry:decide, as the card and Settings send them
///   windowRestarts                   another <see cref="TelemetryService"/> and handler read the same files
///   restarts, restartsAndForgets     what runs is let go of, and another handler reads the same file
/// Observed: telemetry:status, whose askNow is firstTask.get's word; the decision in state.json; and firstTask.get's happened.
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
    private bool _agentEnded;
    private readonly string _answers;
    private AppWindow _app;

    public FirstTaskDriver(string directory)
    {
        Directory.CreateDirectory(_directory = directory);
        _file = Path.Combine(directory, "first-task");
        _answers = Path.Combine(directory, "telemetry");
        _agentsToken = ProcessTokens.Issue(_agentsTerminal);
        (_handler, _window) = Daemon();
        _app = new AppWindow(_answers, MayAskAsync);
        var registry = new SessionManagerRegistry();
        registry.TryPublish(_manager, SessionManagerRegistry.IndexKeyFor("first-task", null), "statewalk");
        Detach("statewalk");
        _commands = new SmRpcHandler(registry) { PersonsTask = (client, request) => _handler.WatchFor(client, request) };
    }

    private (FirstTaskRpcHandler, Peer) Daemon() => (new FirstTaskRpcHandler(new FirstTaskRecord(_file), (_, _, _) => true, (_, _) => { }), new Peer());

    public void Dispose()
    {
        ProcessTokens.Revoke(_agentsTerminal);
        _app.Dispose();
        EndAsync().Wait(TimeSpan.FromSeconds(10));
    }

    private async Task EndAsync()
    {
        if (_command is not null) await StopCommandAsync();
        foreach (var t in new[] { _persons, _agents })
            try { t?.Process.Dispose(); } catch (Exception) { }
        (_persons, _agents) = (null, null);
        Detach(_window.Client.Id);
    }

    /// <summary>A connection that ended holds the session no longer, so the next window can run commands in it.</summary>
    private void Detach(string client) => _manager.MarkDisconnectedIf(client);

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
            case "commandFinishes" or "commandFinishesNotAsked":
                return await TellCommandAsync("finish", Completed, ends: true) is { Result: not "done" } fault ? fault : await ToldAsync();
            case "stopsCommand":
                return await StopCommandAsync() ? Reply.Done() : Reply.Fault("the command did not stop");
            case "terminalPrints":
                _persons!.Pty.Feed("$ ");
                return await Waits.UntilAsync(() => _persons.Process.LastOutputAt is not null) ? Reply.Done() : Reply.Fault("the terminal printed nothing");
            case "terminalEnds" or "terminalEndsNotAsked":
                await EndAsync(_persons!);
                return await ToldAsync();
            case "agentsEnds":
                await EndAsync(_agents!);
                _agentEnded = true;
                return Reply.Done();
            case "closes":
                return await _app.AskAsync("telemetry:close") is null ? Reply.Fault("the X was refused") : Reply.Done();
            case "allows" or "declines":
                return await _app.AskAsync("telemetry:decide", new { allow = r.Action == "allows" }) is null ? Reply.Fault("the answer was refused") : Reply.Done();
            case "windowRestarts":
                _app.Dispose();
                _app = new AppWindow(_answers, MayAskAsync);
                return Reply.Done();
            case "restarts" or "restartsAndForgets":
                await EndAsync();
                (_handler, _window) = Daemon();
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>The window is told, and says its status again, for which it asks whether the question may show.</summary>
    private async Task<Reply> ToldAsync()
    {
        if (!await Waits.UntilAsync(() => _handler.Record.Happened)) return Reply.Fault("the first task was not noted");
        await StatusAsync();
        return Reply.Done();
    }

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

    private async Task<JsonElement> AskAsync(bool open = false) => (await Rpc.CallAsync(_handler, _window, FirstTaskRpcHandler.Get,
        new JsonObject { ["window"] = true, ["open"] = open })).GetProperty("result");

    /// <summary>What the window's router does with the question.</summary>
    private async Task<bool> MayAskAsync(FirstTaskQuestion question, CancellationToken ct) => (await AskAsync(question.Open)).GetProperty("mayAsk").GetBoolean();

    private async Task<JsonElement> StatusAsync() => await _app.AskAsync("telemetry:status") ?? throw new InvalidOperationException("the window has no status");

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Question": return Reply.Ok((await StatusAsync()).GetProperty("askNow").GetBoolean() ? "Shown" : "Hidden");
            case "PersonsTask":
                return Reply.Ok((await AskAsync()).GetProperty("happened").GetBoolean() ? "Done"
                    : _command is not null ? "CommandRuns" : _persons is not null ? "TerminalRuns" : "NotStarted");
            case "AgentsTask": return Reply.Ok(_agentEnded ? "Ended" : _agents is null ? "NotStarted" : "Running");
            case "Answer":
                return Reply.Ok(new TelemetryStore(_answers).LoadState().Decision switch
                {
                    null => "None",
                    TelemetryState.Closed => "Closed",
                    TelemetryState.Allowed => "Allowed",
                    TelemetryState.Declined => "Declined",
                    var other => $"Other({other})",
                });
            case "File": return Reply.Ok(File.Exists(_file) ? "Kept" : "None");
            case "Statistics": return Reply.Ok((await StatusAsync()).GetProperty("mode").GetString() == "on" ? "On" : "Off");
            case "Server" or "Window": return Reply.Ok("Up");
            default: return Reply.Unsupported($"no observation for {machine}");
        }
    }

    /// <summary>The window's half: its handler and service over the files they keep the answer in, and a page that hears the replies.</summary>
    private sealed class AppWindow : IMessageTransport, IDisposable
    {
        private readonly Dictionary<string, Func<JsonElement, Task>> _requests = new(StringComparer.Ordinal);
        private readonly TelemetryService _service;
        private readonly TelemetryMessageHandler _handler;
        private readonly Dictionary<string, JsonElement> _replies = [];
        private int _asked;

        public AppWindow(string directory, Func<FirstTaskQuestion, CancellationToken, Task<bool>> mayAsk)
        {
            // As an installed release would have it; nothing here ticks, so nothing is ever sent.
            _service = new TelemetryService(new TelemetryEnvironment { Available = true, VersionStamped = true },
                new AppFacts("1.4.2", "stable", "installer", "windows", "windows-11", "x64"), new TelemetryStore(directory), new NoNetwork());
            _service.Initialize();
            _handler = new TelemetryMessageHandler(new MessageSender(this, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                () => _service, null, null, mayAsk);
            _handler.Register(_requests.Add);
        }

        /// <summary>What the request is answered; null when it is refused.</summary>
        public async Task<JsonElement?> AskAsync(string type, object? payload = null)
        {
            var id = $"c{++_asked}";
            var request = payload is null ? new JsonObject() : JsonSerializer.SerializeToNode(payload)!.AsObject();
            request["correlationId"] = id;
            await _requests[type](JsonSerializer.SerializeToElement(request)).WaitAsync(TimeSpan.FromSeconds(10));
            lock (_replies) return _replies.Remove(id, out var reply) ? reply : null;
        }

        public event Action<string>? MessageReceived { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public void Send(string message)
        {
            var said = JsonDocument.Parse(message).RootElement;
            if (!said.GetProperty("type").GetString()!.EndsWith(":result", StringComparison.Ordinal)) return;
            var payload = said.GetProperty("payload");
            lock (_replies) _replies[payload.GetProperty("correlationId").GetString()!] = payload;
        }

        public void Dispose()
        {
            _handler.Dispose();
            _service.Dispose();
        }

        private sealed class NoNetwork : ITelemetryTransport
        {
            public Task<int?> PostAsync(Uri url, string json, CancellationToken ct) => throw new InvalidOperationException("statistics were sent");
            public Task<int?> DeleteAsync(Uri url, CancellationToken ct) => throw new InvalidOperationException("statistics were sent");
        }
    }
}
