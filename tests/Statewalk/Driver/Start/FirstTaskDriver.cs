using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.FirstTask;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/first-task-question.kdl against <see cref="FirstTaskRpcHandler"/> over its file in a temp directory, and terminals
/// with no program behind them (<see cref="FeedPty"/>).
///
/// Bindings:
///   starts / agentStarts             what process.spawn does with the request: the handler's WatchFor, asked for by the window or
///                                    with a terminal's token, and called back by the new terminal's output
///   prints* / agentsPrints           the terminal prints
///   answers                          the window has its answer, and says so from then on
///   restarts                         another handler over the same file
/// Observed: firstTask.get {window, unanswered}, as the window asks it.
/// </summary>
sealed class FirstTaskDriver : IScenarioDriver
{
    public const string Fixture = "first-task-question";

    private sealed record Terminal(FeedPty Pty, ManagedProcess Process);

    private readonly string _file;
    private readonly string _agentsTerminal = "sw-first-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _agentsToken;
    private FirstTaskRpcHandler _handler;
    private Peer _window;
    private Terminal? _persons, _agents;
    private bool _agentPrinted, _answered;

    public FirstTaskDriver(string directory)
    {
        _file = Path.Combine(directory, "first-task");
        _agentsToken = ProcessTokens.Issue(_agentsTerminal);
        (_handler, _window) = Daemon();
    }

    private (FirstTaskRpcHandler, Peer) Daemon() => (new FirstTaskRpcHandler(new FirstTaskRecord(_file), (_, _) => { }), new Peer());

    public void Dispose()
    {
        ProcessTokens.Revoke(_agentsTerminal);
        End();
    }

    private void End()
    {
        foreach (var t in new[] { _persons, _agents })
            try { t?.Process.Dispose(); } catch (Exception) { }
        (_persons, _agents) = (null, null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "starts":
                await AskAsync(); // the window has declared itself, as it has before anybody can type in it
                _persons = Start(_window.Client, null);
                return Reply.Done();
            case "agentStarts":
                _agents = Start(new Peer().Client, _agentsToken);
                return Reply.Done();
            case "prints" or "printsAnswered":
                await PrintAsync(_persons!);
                // Saved before the server can be started again.
                return await Waits.UntilAsync(() => File.Exists(_file)) ? Reply.Done() : Reply.Fault("the first task was not saved");
            case "agentsPrints":
                await PrintAsync(_agents!);
                _agentPrinted = true;
                return Reply.Done();
            case "answers":
                _answered = true;
                return Reply.Done();
            case "restarts":
                End();
                (_handler, _window) = Daemon();
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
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
        if (_handler.WatchFor(client, request) is { } printed) process.WhenPrinted(printed);
        return new(pty, process);
    }

    private static async Task PrintAsync(Terminal terminal)
    {
        terminal.Pty.Feed("hello\r\n");
        if (!await Waits.UntilAsync(() => terminal.Process.LastOutputAt is not null)) throw new TimeoutException("the terminal printed nothing");
    }

    private async Task<JsonElement> AskAsync() => (await Rpc.CallAsync(_handler, _window, FirstTaskRpcHandler.Get,
        new JsonObject { ["window"] = true, ["unanswered"] = !_answered })).GetProperty("result");

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Question": return Reply.Ok((await AskAsync()).GetProperty("mayAsk").GetBoolean() ? "Shown" : "Hidden");
            case "PersonsTask": return Reply.Ok((await AskAsync()).GetProperty("happened").GetBoolean() ? "Printed" : _persons is null ? "NotStarted" : "Running");
            case "AgentsTask": return Reply.Ok(_agentPrinted ? "Printed" : _agents is null ? "NotStarted" : "Running");
            case "Answer": return Reply.Ok(_answered ? "Given" : "None");
            case "Server": return Reply.Ok("Up");
            default: return Reply.Unsupported($"no observation for {machine}");
        }
    }
}
