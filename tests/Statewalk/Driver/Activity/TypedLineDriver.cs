using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/typed-line.kdl against process.input at a terminal whose shell is the driver: it draws the prompt, reads when the model
/// says, and the write of the Enter returns when the model says, so a program can start before process.input has returned. Or an
/// agent presses Enter there, and the driver looks at what the window was told before it got the next output. The kernel's answers (what is unread, who is in front with
/// which line mode) are the driver's. Observed: whether the window would show a letter typed now, from what it was told last.
/// </summary>
sealed class TypedLineDriver : IScenarioDriver
{
    public const string Fixture = "a-line-the-shell-reads-at-once";

    private const string Prompt = "ada@quarry:~$ ";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly ShellTty AtItsLine = new(true, "bash", OwnForeground: true);

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly FeedPty _pty = new();
    private readonly ManagedProcess _term;
    private readonly ManualResetEventSlim _writeMayReturn = new(true), _written = new();
    private volatile int _unread;
    private volatile ShellTty _tty = AtItsLine;
    private string _line = "AtPrompt", _write = "None", _shows = "";
    private JsonElement? _heard;
    private Task<JsonElement>? _enter;
    private int _seq;

    public TypedLineDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients);
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _term = new ManagedProcess(new ProcessModel
        {
            Id = "sw-typed-line", SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true)
        {
            // Its clock stands still: the watch looks when the driver says so.
            StatusClock = new FakeTimeProvider(), ProcessTable = () => [],
            ShellTtyReader = _ => _tty, UnreadReader = () => _unread, ForegroundReader = () => _tty.OwnForeground ? 100 : 200,
        };
        _pty.OnTyped = keys =>
        {
            _unread += keys.Length;
            _written.Set();
            _writeMayReturn.Wait(Bound);
        };
        _term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(_term);
        _processes.SeedOwnerForTest(_term.Id, _window.Client.Id);
    }

    public async Task<Reply?> StartAsync()
    {
        if (await DrawAsync(Prompt) is { } undrawn) return undrawn;
        var answer = await TypeAsync("x");
        if (Rpc.Refusal(answer) is { } refused) return Reply.Fault($"the fixture's x was refused: {refused.Code}");
        Heard(answer);
        _unread = 0;
        if (await DrawAsync("x") is { } unseen) return unseen;
        await LookAsync();
        return _shows == "shown" ? null : Reply.Fault($"typing at the prompt shows as {_shows}");
    }

    public void Dispose()
    {
        _writeMayReturn.Set();
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "pressEnter":
                _written.Reset();
                _writeMayReturn.Reset();
                _enter = Task.Run(() => TypeAsync("\r"));
                if (!await Task.Run(() => _written.Wait(Bound))) return Reply.Fault("the Enter was never written");
                (_line, _write) = ("Sent", "UnderWay");
                break;
            case "anotherPressesEnter":
                if (_term.WriteInput(Convert.ToBase64String("\r"u8)) is { } no) return Reply.Fault($"the other Enter was refused: {no}");
                _line = "SentByAnother";
                return Reply.Done();
            case "readsAnothers":
                // Nobody looks for the window here: what it was told before it got this output is what it has.
                _unread = 0;
                var had = _window.Told("process.output");
                _pty.Feed("\r\n");
                for (var until = DateTime.UtcNow + Bound; Same(_window.Told("process.output"), had); await Task.Delay(1))
                    if (DateTime.UtcNow > until) return Reply.Fault("the window never got what the shell drew");
                _line = "Read";
                Hear();
                return Reply.Done();
            case "reads" or "readsEarly":
                _unread = 0;
                if (await DrawAsync("\r\n") is { } unread) return unread;
                _line = "Read";
                break;
            case "startsProgram":
                _tty = AtItsLine with { OwnForeground = false };
                _line = "ProgramRuns";
                break;
            case "drawsPrompt":
                _tty = AtItsLine;
                if (await DrawAsync(Prompt) is { } undrawn) return undrawn;
                _line = "PromptAgain";
                break;
            case "writeReturns":
                _writeMayReturn.Set();
                var answer = await _enter!;
                if (Rpc.Refusal(answer) is { } refused) return refused;
                Heard(answer);
                _write = "Returned";
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        await LookAsync();
        return Reply.Done();
    }

    private void Heard(JsonElement answer) => _shows = answer.GetProperty("result").GetProperty("typed").GetProperty("shows").GetString()!;

    /// <summary>The watch looks, and the window hears of it if there is news.</summary>
    private async Task LookAsync()
    {
        await _term.TypedEcho.LookAsync(drew: false);
        Hear();
    }

    private static bool Same(JsonElement? a, JsonElement? b) => a is { } x && b is { } y ? JsonElement.DeepEquals(x, y) : a is null && b is null;

    private void Hear()
    {
        if (_window.Told(TypedEchoWatch.Method) is not { } told || Same(_heard, told)) return;
        _heard = told;
        _shows = told.GetProperty("params").GetProperty("shows").GetString()!;
    }

    private async Task<Reply?> DrawAsync(string text)
    {
        var before = _term.LastOutputAt;
        _pty.Feed(text);
        for (var until = DateTime.UtcNow + Bound; _term.LastOutputAt == before; await Task.Delay(1))
            if (DateTime.UtcNow > until) return Reply.Fault("what the shell drew was never read");
        return null;
    }

    private Task<JsonElement> TypeAsync(string keys) => Rpc.CallAsync(_processes, _window, "process.input", new JsonObject
    {
        ["processId"] = _term.Id, ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), ["typist"] = "block-1",
        ["typed"] = new JsonObject { ["run"] = 1, ["seq"] = ++_seq, ["again"] = false },
    });

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Line" => Reply.Ok(_line),
        "Write" => Reply.Ok(_write),
        "Letters" => Reply.Ok(_shows is "shown" or "box" ? "MayShow" : "Counted"),
        _ => Reply.Unsupported($"no machine {machine}"),
    });
}
