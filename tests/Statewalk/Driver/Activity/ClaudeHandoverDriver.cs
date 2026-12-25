using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/claude-handover.kdl against a ProcessRpcHandler and a real session manager whose programs are
/// <see cref="FeedPty"/>s. The chat's CLI, once killed, holds back its last words and the end of its output
/// (<see cref="FeedPty.HoldsItsEnd"/>): the daemon sees the program gone and its exit not yet reported for as long as the
/// scenario stays there. The terminal's start parks in this driver's spawn (<c>terminal.spawn</c>).
///
/// Bindings:
///   begin            process.handover {to: terminal} from the window that holds the chat, on its own task
///   report           the old CLI's last words, then the end of its output
///   giveUp           the test clock passes HandoverExitTimeout
///   open             the parked spawn returns a terminal that runs
///   openFails        ...or throws
///   openEndsAtOnce   ...or returns a terminal whose output is already at its end
///   terminalExits    the terminal's program ends
///   back             process.handover {to: chat}
/// Observed: process.transcript of the old chat and, once that says it is over, process.attach; the handover's wire state
/// and the request's answer; and, once back, the new chat's replay.
/// </summary>
sealed class ClaudeHandoverDriver : IScenarioDriver
{
    public const string Fixture = "claude-chat";

    private const string Program = "/stubbed/claude";
    private const string Session = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string LastWords = "{\"type\":\"assistant\",\"said\":\"the last words\"}\n";
    private const string SpawnPoint = "terminal.spawn";

    // A session manager builds a PowerShell host, which takes seconds once and which no scenario here uses: one for the run.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() =>
        new SessionManagerInstance("sm-statewalk-handover", "statewalk") { JobControlBash = () => null });

    private readonly SeamControl _seams = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly SessionManagerInstance _manager = s_manager.Value;
    private readonly TranscriptStore _store;
    private readonly ProcessRpcHandler _handler;
    private readonly Peer _window;
    private readonly FeedPty _cli = new() { HoldsItsEnd = true };
    private readonly FeedPty _terminal = new();
    private readonly List<FeedPty> _others = [];
    private string _chat = "";
    private string _opens = "open";
    private string? _returned;
    private Flight? _begin;
    private int _sent;

    public ClaudeHandoverDriver(string directory)
    {
        _store = new TranscriptStore(directory);
        _manager.Transcripts = _store;
        var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
        managers[_manager.Id] = _manager;
        _handler = new ProcessRpcHandler(managers, _clients, _store) { ActivityClock = _time };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();

        var chats = 0;
        _manager.SpawnPipesAsync = (_, _, _, _, _) =>
        {
            if (chats++ == 0) return Task.FromResult<IPtyConnection>(_cli);
            _others.Add(new FeedPty());
            return Task.FromResult<IPtyConnection>(_others[^1]);
        };
        _manager.SpawnPtyAsync = (_, _) =>
        {
            _seams.Reach(SpawnPoint);
            if (_opens == "openFails") throw new IOException("no terminal today");
            if (_opens == "openEndsAtOnce") _terminal.Kill();
            return Task.FromResult<IPtyConnection>(_terminal);
        };
    }

    public async Task<Reply?> StartAsync()
    {
        var spawned = await Rpc.CallAsync(_handler, _window, "process.spawn", new JsonObject
        {
            ["sessionManagerId"] = _manager.Id, ["command"] = Program, ["usePty"] = false,
            ["args"] = new JsonArray("--input-format", "stream-json", "--output-format", "stream-json"),
        });
        if (Rpc.Refusal(spawned) is { } refused) return Reply.Fault($"process.spawn: {refused.Message}");
        _chat = spawned.GetProperty("result").GetProperty("processId").GetString()!;
        _cli.Feed($"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Session}\"}}\n");
        return await Waits.UntilAsync(() => _handler.ClaudeConversationForTest(_chat) == Session)
            ? null : Reply.Fault("the chat's conversation was never known");
    }

    public void Dispose()
    {
        // The manager outlives the scenario: a handover still waiting here would start its terminal through the NEXT
        // scenario's spawn and take the end of that one's output. It is let go to a spawn that fails, and waited for.
        _opens = "openFails";
        _seams.Dispose();
        _cli.Dispose();
        if (_begin is { } begin && !((Task)begin.Reply).ContinueWith(_ => { }, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(10)))
            Console.Error.WriteLine("claude-handover: a handover outlived its scenario");
        _terminal.Dispose();
        foreach (var pty in _others) pty.Dispose();
        foreach (var process in _manager.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        _manager.Transcripts = null;
        _store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    private static JsonObject To(string where, string chat) => new() { ["processId"] = chat, ["to"] = where };

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "begin":
            {
                var actor = "handover" + ++_sent;
                _seams.Arm(actor, SpawnPoint);
                var flight = Flight.Send(actor, _handler, _window, "process.handover", To("terminal", _chat));
                // Refused, or under way: the chat's CLI ended and the handover on record. The first request of a run on a busy
                // machine takes longer than Settle to get there, and what is read before that is the state it started from.
                var busy = _begin is { Reply.IsCompleted: false };
                if (!await Waits.UntilAsync(() => flight.Reply.IsCompleted || (!busy && _cli.Ended && Wire("state") == "stopping")))
                {
                    _begin = flight; // Dispose waits for it
                    return Reply.Fault("the handover neither began nor was refused");
                }
                await _seams.SettleAsync(actor, flight.Reply);
                if (flight.Outcome is { Length: > 0 } code) return Reply.Refused(code, null);
                _begin = flight;
                return Reply.Done();
            }
            case "report":
                _cli.Finish(LastWords);
                if (!await Waits.UntilAsync(() => _manager.GetProcess(_chat)!.ExitSettled.IsCompleted)) return Reply.Fault("the chat's exit was never reported");
                // A handover that waited for this goes on to its terminal's start, however long that takes.
                return _begin is not { } waiting
                    || await Waits.UntilAsync(() => waiting.Reply.IsCompleted || _seams.ParkedAt(waiting.Actor) is not null)
                    ? Reply.Done() : Reply.Fault("the handover did not go on after the chat's exit");
            case "giveUp":
                // Again until it lands: the wait may not have started its timer when the first one passes.
                return await Waits.UntilAsync(() =>
                {
                    _time.Advance(_handler.HandoverExitTimeout);
                    return _begin!.Reply.IsCompleted;
                }) ? Reply.Done() : Reply.Fault("the handover was not answered");
            case "open" or "openFails" or "openEndsAtOnce":
                _opens = r.Action;
                if (_begin is null || !_seams.Go(_begin.Actor)) return Reply.Fault("no terminal was being started");
                try { await _begin.Reply.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException) { return Reply.Fault("the handover was not answered"); }
                return Reply.Done();
            case "terminalExits":
                _terminal.Kill();
                return await Waits.UntilAsync(() => Wire("state") != "terminal") ? Reply.Done() : Reply.Fault("the terminal's exit was never told");
            case "back":
            {
                var frame = await Rpc.CallAsync(_handler, _window, "process.handover", To("chat", _chat));
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _returned = frame.GetProperty("result").GetProperty("chatProcessId").GetString();
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private string? Wire(string field) =>
        _handler.TerminalHandoversForTest.WireOf(_chat) is { } wire && wire.TryGetValue(field, out var value) ? value as string : null;

    public async Task<Reply> ObserveAsync(string machine, string instance) =>
        Reply.Ok(machine == "Chat" ? await ChatAsync() : await HandoverAsync());

    private async Task<string> ChatAsync()
    {
        var read = await Rpc.CallAsync(_handler, _window, "process.transcript", new JsonObject { ["processId"] = _chat });
        if (Rpc.Refusal(read) is { } refused)
            return refused.Message?.Contains("is live on this session server") == true ? _cli.Ended ? "Draining" : "Running"
                : $"Refused({refused.Message})";
        var attach = await Rpc.CallAsync(_handler, _window, "process.attach", new JsonObject { ["processId"] = _chat });
        if (Rpc.Refusal(attach) is null) return "Split(its transcript is over and it can be attached)";
        var result = read.GetProperty("result");
        if (!result.GetProperty("found").GetBoolean()) return "Reported(no transcript)";
        return Said(result.GetProperty("chunks").EnumerateArray().Select(c => c.GetString()!)).EndsWith(LastWords, StringComparison.Ordinal)
            ? "Reported" : "Reported(without its last words)";
    }

    private static string Said(IEnumerable<string> chunks) =>
        string.Concat(chunks.Select(c => Encoding.UTF8.GetString(Convert.FromBase64String(c))));

    private async Task<string> HandoverAsync()
    {
        var answer = _begin?.Outcome;
        switch (Wire("state"))
        {
            case "stopping":
                return answer is not null ? $"Stopping(answered {answer})" : _seams.ParkedAt(_begin!.Actor) == SpawnPoint ? "Opening" : "Stopping";
            case "terminal":
                return answer == "" ? "InTerminal" : $"InTerminal(answered {answer ?? "nothing"})";
            case "terminal-exited":
                return "TerminalExited";
            case null when _returned is not null:
                var replay = await _store.LoadAsync(ManagedProcess.TranscriptKind, _returned);
                return Said(replay?.Lines ?? []).Contains(LastWords, StringComparison.Ordinal) ? "Back" : "Back(without the last words)";
            case null:
                return answer switch { null => "None", ProcessRpcHandler.HandoverRefusals.StopTimedOut => "GivenUp", _ => $"None(answered {answer})" };
            case var other:
                return other;
        }
    }
}
