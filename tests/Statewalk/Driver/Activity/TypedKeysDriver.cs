using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/typed-once.kdl against process.input at a terminal whose program notes what it is given. A copy of a key is the
/// request sent once more (<c>again</c>), which is all the session server ever sees of a lost answer. An upgrade or a crash is
/// the next handler with its own terminal, over the record the last one hands over, or without one. A reconnect is another client
/// of the same handler; the driver sets which program is in front.
/// Observed: what the programs were given, all of them together.
/// </summary>
sealed class TypedKeysDriver : IScenarioDriver
{
    public const string Fixture = "two-keys-nobody-answered";

    private const int Meant = 100, Other = 200;
    private readonly List<(FeedPty Pty, ManagedProcess Term)> _terminals = [];
    private ProcessRpcHandler _processes = null!;
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private Peer _window = null!;
    private int _front = Meant;
    private HandedTypedKeys? _described;
    private bool _recordLost, _reconnected, _givenUp, _misdirected, _ended;
    private readonly HashSet<char> _held = [];
    private readonly Dictionary<char, int> _copies = [];

    public TypedKeysDriver() => TakeOver(null);

    private ManagedProcess Term => _terminals[^1].Term;

    private void TakeOver(Action<ManagedProcess>? restore)
    {
        _clients.Clear();
        _processes = new ProcessRpcHandler(new(), _clients);
        Connect();
        var pty = new FeedPty { SupportsCancellableRead = true };
        var term = new ManagedProcess(new ProcessModel
        {
            Id = "sw-typed", SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null, hasScreen: true) { ForegroundReader = () => _front };
        restore?.Invoke(term);
        term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(term);
        _processes.SeedOwnerForTest(term.Id, _window.Client.Id);
        _terminals.Add((pty, term));
    }

    private void Connect()
    {
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose()
    {
        foreach (var (_, term) in _terminals)
            try { term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "sendA" or "sendAAgain": return await SendAsync('a', null);
            case "sendB" or "sendBAgain": return await SendAsync('b', null);
            case "sendAWhileDescribed": return await SendAsync('a', "upgrading");
            case "sendAElsewhere": return await SendAsync('a', "typed-elsewhere");
            case "sendAUnknown": return await SendAsync('a', "typed-unknown");
            // After a crash the run that was given up may be forgotten with the rest: refused all the same, as unknown.
            case "sendAClosed": return await SendAsync('a', "typed-closed", _recordLost ? "typed-unknown" : null);
            case "sendBEarly": return await SendAsync('b', "typed-gap");
            case "sendAEnded": return await SendAsync('a', "process-exited");
            case "sendBEnded": return await SendAsync('b', "process-exited");
            case "ends":
                _terminals[^1].Pty.Finish("\r\n");
                if (!SpinWait.SpinUntil(() => Term.Model.State == ProcessModelState.Exited, TimeSpan.FromSeconds(30)))
                    return Reply.Fault("the terminal did not end");
                _ended = true;
                return Reply.Done();
            case "comesToFront":
                _front = Other;
                return Reply.Done();
            case "describe":
                if (!await Term.FreezeAsync(TimeSpan.FromSeconds(30))) return Reply.Fault("the terminal did not freeze");
                // As the manifest carries it: written and read back.
                _described = JsonSerializer.Deserialize<HandedTypedKeys>(
                    JsonSerializer.Serialize(Term.TypedKeys.ForHandover(), HandoverManifest.Json), HandoverManifest.Json);
                return Reply.Done();
            case "callOff":
                await Term.ThawAsync();
                _described = null;
                return Reply.Done();
            case "upgrade":
                var record = _described;
                _described = null;
                TakeOver(t => t.TypedKeys.Restore(record));
                return Reply.Done();
            case "crash":
                TakeOver(t => t.TypedKeys.Restore(null));
                _recordLost = true;
                return Reply.Done();
            case "reconnect":
                // As the session server does when a connection ends, and then the window's process.attach.
                var old = _window.Client;
                _clients.TryRemove(old.Id, out _);
                _processes.CleanupClient(old.Id);
                _processes.DetachClientProcesses(old);
                Connect();
                if (_window.Client.Id == old.Id) return Reply.Fault("the new client has the old id");
                if (!Term.TryClaim(_window.Client, null, null)) return Reply.Fault("the terminal is still held by the old client");
                _processes.SeedOwnerForTest(Term.Id, _window.Client.Id);
                _reconnected = true;
                return Reply.Done();
            case "giveUp":
                _givenUp = true;
                return Rpc.Refusal(await TypeAsync('n', run: 2, seq: 1, again: false)) ?? Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply> SendAsync(char key, string? refusal, string? orRefusal = null)
    {
        // The first copy the session server hears of may be the second the window sent; after a crash it always is.
        var copies = _copies[key] = _copies.GetValueOrDefault(key) + 1;
        var had = Count(key);
        var frame = await TypeAsync(key, run: 1, seq: key == 'a' ? 1 : 2, again: copies > 1 || _recordLost);
        if (_front == Other && Count(key) > had) _misdirected = true;
        var code = frame.TryGetProperty("error", out var error) && error.TryGetProperty("data", out var data)
            && (data.TryGetProperty("code", out var c) || data.TryGetProperty("reason", out c)) ? c.GetString() : null;
        // The session server's word that it keeps the key for the window (InputRefusalCodes.ProcessExited).
        if (code == "process-exited") _held.Add(key);
        if (refusal is null) return Rpc.Refusal(frame) ?? Reply.Done();
        return code is not null && (code == refusal || code == orRefusal) ? Reply.Done() : Reply.Fault($"expected {refusal}, got {code ?? "an answer"}");
    }

    private Task<JsonElement> TypeAsync(char key, int run, int seq, bool again) =>
        Rpc.CallAsync(_processes, _window, "process.input", new JsonObject
        {
            ["processId"] = Term.Id, ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes([key])), ["typist"] = "block-1",
            ["typed"] = new JsonObject { ["run"] = run, ["seq"] = seq, ["again"] = again, ["place"] = run == 1 && !_ended ? $"{Meant}.runs" : null },
        });

    private int Count(char key) => _terminals.Sum(t => t.Pty.Typed.Count(c => c == key));

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "First" => Reply.Ok(_misdirected ? "Misdirected" : _held.Contains('a') ? "Held" : Count('a') switch { 0 => "NotTyped", 1 => "Typed", _ => "Twice" }),
        "Second" => _held.Contains('b') ? Reply.Ok("Held") : Count('b') switch { 0 => Reply.Ok("NotTyped"), 1 => Reply.Ok("Typed"), _ => Reply.Fault("b was typed twice") },
        "Program" => Reply.Ok(_ended ? "Ended" : "Running"),
        "Front" => Reply.Ok(_front == Meant ? "Meant" : "Other"),
        "Record" => Reply.Ok(_recordLost ? "Lost" : _described is not null ? "Described" : "Kept"),
        "Client" => Reply.Ok(_reconnected ? "Another" : "First"),
        "Run" => Reply.Ok(_givenUp ? "GivenUp" : "Open"),
        _ => Reply.Unsupported($"no machine {machine}"),
    });
}
