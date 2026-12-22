using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/prompt-answer-race.kdl against one claude terminal of a ProcessRpcHandler, its program played by
/// <see cref="PlayedPrompt"/>.
///
/// Bindings: a press is process.answerPrompt with the id both devices were given when the fixture started, "Yes" from the
/// window (highlighted already) and "No" from the phone (one arrow away). checked sends one and waits until it stands at
/// <c>prompt.answer.checked</c>; first, second, stale and gone let it go on; late sends one with nothing armed. changes:
/// the program asks about another file. ends: the program ends.
/// Observed: what the program heard, and each device's reply.
/// </summary>
sealed class PromptAnswerDriver : IScenarioDriver
{
    public const string Fixture = "one-prompt-on-two-devices";
    private const string Point = "prompt.answer.checked";
    private const string First = "one.txt", Other = "two.txt";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _processes;
    private readonly PlayedPrompt _program;
    private readonly Dictionary<string, Peer> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Flight> _presses = new(StringComparer.Ordinal);

    private PromptView? _drawn;

    public PromptAnswerDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients);
        foreach (var device in (string[])["window", "phone"])
        {
            _devices[device] = new Peer(_clients);
            _devices[device].Client.TryDeclareWindow();
        }
        _program = new PlayedPrompt(_processes, _devices["window"]);
    }

    public void Dispose()
    {
        _seams.Dispose();
        _program.Dispose();
    }

    public async Task<Reply?> StartAsync()
    {
        _program.Ask(First);
        return await Waits.UntilAsync(() => (_drawn = _program.Shown) is not null) ? null : Reply.Fault("the daemon never read the question");
    }

    private static int ChoiceOf(string device) => device == "window" ? 0 : 1;

    private void Press(string device)
    {
        var choice = _drawn!.Choices[ChoiceOf(device)];
        _presses[device] = Flight.Send(device, _processes, _devices[device], "process.answerPrompt", new JsonObject
        {
            ["processId"] = _program.Terminal.Model.Id, ["promptId"] = _drawn.Id, ["choice"] = choice.Index, ["label"] = choice.Label,
        });
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var device = r.Instance!;
        switch (r.Action)
        {
            case "changes":
                _program.Ask(Other);
                return await Waits.UntilAsync(() => _program.Shown is { } now && now.Question.Contains(Other, StringComparison.Ordinal))
                    ? Reply.Done() : Reply.Fault("the daemon never read the other question");
            case "ends":
                _program.End();
                return await Waits.UntilAsync(() => !_processes.TryGetLiveProcess(_program.Terminal.Model.Id, out _)) ? Reply.Done() : Reply.Fault("the terminal never ended");
            case "checked":
                _seams.Arm(device, Point);
                Press(device);
                return await _seams.UntilParkedAsync(device, Point) ? Reply.Done() : Reply.Fault($"{device} never stood before the lock");
            case "first":
            case "second":
            case "stale":
            case "gone":
                if (!_seams.Go(device)) return Reply.Fault($"{device} was not parked");
                await _presses[device].Reply.WaitAsync(Bound);
                return Reply.Done();
            case "late":
                Press(device);
                await _presses[device].Reply.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine == "Press" ? PressState(instance) : QuestionState()));

    private string PressState(string device) => !_presses.TryGetValue(device, out var sent) ? "Unsent"
        : _seams.ParkedAt(device) is not null ? "Checked"
        : sent.Outcome switch
        {
            "" => "Given",
            "answered" or "changed" or "exited" => "Refused",
            var other => $"Other({other ?? "unanswered"})",
        };

    private string QuestionState()
    {
        var heard = _program.Heard;
        if (heard.Count > 1) return "AnsweredTwice";
        if (heard.Count == 0) return _program.Ended ? "Ended" : _program.Asking == Other ? "Changed" : "Open";
        var (file, choice) = heard[0];
        if (file != First) return "AnsweredWrong";
        var pressed = _presses.Where(p => p.Value.Outcome == "").Select(p => PlayedPrompt.Choices[ChoiceOf(p.Key)]).ToList();
        return pressed is [var only] && only == choice ? "Answered" : $"Other(heard '{choice}', given: {string.Join(", ", pressed)})";
    }
}
