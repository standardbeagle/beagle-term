using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/prompt-answer-race.kdl against one claude terminal of a ProcessRpcHandler. Its program is played here
/// (<see cref="FeedPty.OnTyped"/>): it draws a menu, moves its highlight on an arrow, and on Enter notes what it was asked
/// and what it heard, then takes the menu down. No agent program runs.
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
    private static readonly string[] Choices = ["Yes", "No, and tell Claude what to do differently (esc)"];

    private readonly SeamControl _seams = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _processes;
    private readonly FeedPty _pty = new();
    private readonly ManagedProcess _term;
    private readonly Dictionary<string, Peer> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Flight> _presses = new(StringComparer.Ordinal);

    private readonly Lock _program = new();
    private readonly List<(string File, string Choice)> _heard = [];
    private string? _file = First;
    private int _highlighted;
    private PromptView? _drawn;

    public PromptAnswerDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients);
        foreach (var device in (string[])["window", "phone"])
        {
            _devices[device] = new Peer(_clients);
            _devices[device].Client.TryDeclareWindow();
        }
        _term = new ManagedProcess(new ProcessModel
        {
            Id = "sw-prompt-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        _pty.OnTyped = Hears;
        _term.AttachAndStartReading(_devices["window"].Client);
        _processes.SeedProcessForTest(_term);
        _processes.SeedOwnerForTest(_term.Model.Id, _devices["window"].Client.Id);
    }

    public void Dispose()
    {
        _seams.Dispose();
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply?> StartAsync()
    {
        lock (_program) Draw();
        return await Waits.UntilAsync(() => (_drawn = Shown()) is not null) ? null : Reply.Fault("the daemon never read the question");
    }

    private PromptView? Shown() => _processes.ProjectTerminalOf(_term).Prompt;

    private void Draw() => _pty.Feed(_file is null
        ? "\u001b[2J\u001b[H* Working\r\n"
        : "\u001b[2J\u001b[H" + new string('─', 60) + "\r\n Create file\r\n " + _file + "\r\n\r\n"
          + $" Do you want to create {_file}?\r\n"
          + string.Concat(Choices.Select((c, i) => $" {(i == _highlighted ? '❯' : ' ')} {i + 1}. {c}\r\n"))
          + "\r\n Esc to cancel · Tab to amend\r\n");

    private void Hears(string keys)
    {
        lock (_program)
        {
            if (_file is null) return;
            switch (keys)
            {
                case "\u001b[A": _highlighted = Math.Max(0, _highlighted - 1); break;
                case "\u001b[B": _highlighted = Math.Min(Choices.Length - 1, _highlighted + 1); break;
                case "\r": _heard.Add((_file, Choices[_highlighted])); _file = null; break;
                default: _heard.Add((_file, "keys nobody pressed")); break;
            }
            Draw();
        }
    }

    private static int ChoiceOf(string device) => device == "window" ? 0 : 1;

    private void Press(string device)
    {
        var choice = _drawn!.Choices[ChoiceOf(device)];
        _presses[device] = Flight.Send(device, _processes, _devices[device], "process.answerPrompt", new JsonObject
        {
            ["processId"] = _term.Model.Id, ["promptId"] = _drawn.Id, ["choice"] = choice.Index, ["label"] = choice.Label,
        });
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var device = r.Instance!;
        switch (r.Action)
        {
            case "changes":
                lock (_program) { _file = Other; _highlighted = 0; Draw(); }
                return await Waits.UntilAsync(() => Shown() is { } now && now.Question.Contains(Other, StringComparison.Ordinal))
                    ? Reply.Done() : Reply.Fault("the daemon never read the other question");
            case "ends":
                _pty.Kill();
                return await Waits.UntilAsync(() => !_processes.TryGetLiveProcess(_term.Model.Id, out _)) ? Reply.Done() : Reply.Fault("the terminal never ended");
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
        lock (_program)
        {
            if (_heard.Count > 1) return "AnsweredTwice";
            if (_heard.Count == 1)
            {
                var (file, choice) = _heard[0];
                if (file != First) return "AnsweredWrong";
                var pressed = _presses.Where(p => p.Value.Outcome == "").Select(p => Choices[ChoiceOf(p.Key)]).ToList();
                return pressed is [var only] && only == choice ? "Answered" : $"Other(heard '{choice}', given: {string.Join(", ", pressed)})";
            }
            return _pty.Ended ? "Ended" : _file == Other ? "Changed" : "Open";
        }
    }
}
