using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/prompt-asked-again.kdl against one claude terminal of a ProcessRpcHandler on a test clock, its program played by
/// <see cref="PlayedPrompt"/>. When the walk starts the window has answered the question, and the program still shows it.
///
/// Bindings: leaves, the screen shows no question any more; returns, it shows the same one again within the second, and the
/// clock then runs on well past it; settles, the clock runs until the question has been away long enough; asks, the program
/// asks in the same words. looks, a window reads the terminal. refused and given press "Yes": with the id the window was
/// drawn first, or with the one it shows now. upgrades, a second ProcessRpcHandler takes the terminal over.
/// Observed: what the program heard and shows, the reply, and whether the daemon still holds the first answer against the
/// question. That last one is read from its record, because reading the terminal as a window would be a look.
/// </summary>
sealed class PromptAskedAgainDriver : IScenarioDriver
{
    public const string Fixture = "an-answered-prompt-still-up";
    private const string File = "one.txt";
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly PlayedPrompt _program;
    private PromptView? _first;
    private AnsweredPrompt? _answer;
    private bool _asked, _looked, _upgraded;
    private string _press = "Unsent";

    public PromptAskedAgainDriver()
    {
        _processes = NewDaemon();
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _program = new PlayedPrompt(_processes, _window) { StaysUp = true };
        _program.Terminal.StatusClock = _time;
    }

    private ProcessRpcHandler NewDaemon() => new(new(), _clients) { ActivityClock = _time };

    /// <summary>The daemon that has the terminal holds the first answer against its words.</summary>
    private bool IsHeld => _answer is { Left: false };

    public void Dispose() => _program.Dispose();

    public async Task<Reply?> StartAsync()
    {
        _program.Ask(File);
        if (!await RunUntilAsync(() => (_first = _program.Shown) is not null)) return Reply.Fault("the daemon never read the question");
        if (await PressAsync(_first!) is not "") return Reply.Fault("the first answer was refused");
        return (_answer = _program.Terminal.AnsweredPrompt) is not null ? null : Reply.Fault("the daemon kept no record of the answer");
    }

    /// <summary>Lets the clock run in small steps until <paramref name="done"/>; it stands still again once that holds.</summary>
    private Task<bool> RunUntilAsync(Func<bool> done) => Waits.UntilAsync(() =>
    {
        if (done()) return true;
        _time.Advance(Step);
        return false;
    });

    private bool NeedsYou() =>
        _program.Terminal.CurrentActivity(_time.GetUtcNow().UtcDateTime)?.State == ActivityClassifier.NeedsInput;

    private async Task<string?> PressAsync(PromptView prompt)
    {
        var yes = prompt.Choices[0];
        var sent = Flight.Send("window", _processes, _window, "process.answerPrompt", new JsonObject
        {
            ["processId"] = _program.Terminal.Model.Id, ["promptId"] = prompt.Id, ["choice"] = yes.Index, ["label"] = yes.Label,
        });
        await RunUntilAsync(() => sent.Reply.IsCompleted);
        return sent.Outcome;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "leaves":
                _program.Work();
                return await Waits.UntilAsync(() => !_program.OnScreen) && await RunUntilAsync(() => _answer!.AwaySince != 0)
                    ? Reply.Done() : Reply.Fault("the daemon never saw the question leave");
            case "returns":
                _program.Ask(File);
                if (!await Waits.UntilAsync(() => _program.OnScreen) || !await RunUntilAsync(() => _answer!.AwaySince == 0))
                    return Reply.Fault("the daemon never saw the question come back");
                var until = _time.GetUtcNow() + 3 * ProcessRpcHandler.PromptAwayFor;
                await RunUntilAsync(() => _time.GetUtcNow() >= until);
                return await RunUntilAsync(NeedsYou) ? Reply.Done() : Reply.Fault("the terminal does not say that it waits on the user");
            case "settles":
                return await RunUntilAsync(() => _answer!.Left) ? Reply.Done() : Reply.Fault("the daemon never forgot the answered question");
            case "asks":
                _asked = true;
                _program.Ask(File);
                return await Waits.UntilAsync(() => _program.OnScreen) && await RunUntilAsync(NeedsYou)
                    ? Reply.Done() : Reply.Fault("the daemon never read the question again");
            case "upgrades":
                var next = NewDaemon();
                if (!await _program.MoveToAsync(next, _window, _time)) return Reply.Fault("the terminal could not be handed over");
                _processes = next;
                if (IsHeld) _answer = _program.Terminal.AnsweredPrompt;
                _upgraded = true;
                if (_program.Asking is not null && !await RunUntilAsync(NeedsYou))
                    return Reply.Fault("the next daemon does not say that the terminal waits on the user");
                return Reply.Done();
            case "looks":
                _looked = true;
                _ = _program.Shown;
                return Reply.Done();
            case "refused":
                _press = await PressAsync(_first!) switch { "answered" => "Refused", var other => $"Other({other ?? "unanswered"})" };
                return Reply.Done();
            case "given":
                if (_program.Shown is not { } now) return Reply.Fault("the question asked again has no buttons");
                if (now.Id == _first!.Id) return Reply.Fault("the question asked again has the first one's id");
                _press = await PressAsync(now) switch { "" => "Given", var other => $"Other({other ?? "unanswered"})" };
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Screen" => ScreenState(),
        "Answer" => IsHeld ? "Held" : "Forgotten",
        "Daemon" => _upgraded ? "Next" : "First",
        "Look" => _looked ? "Looked" : "Away",
        _ => _press,
    }));

    private string ScreenState()
    {
        var heard = _program.Heard.Count;
        if (heard > (_press == "Given" ? 2 : 1)) return "Other(an answer was heard twice)";
        if (_program.Asking is null) return IsHeld ? "Gone" : "Back";
        // A look at a question that stands there is no evidence of anything, so it may be made here.
        var offered = _program.Shown is not null;
        if (!_asked) return offered ? "Other(an answered question is offered again)" : "Standing";
        if (heard == 2) return offered ? "Other(an answered question is offered again)" : "AnsweredToo";
        return offered ? "AskedAgain" : "Other(a new question is not offered)";
    }
}
