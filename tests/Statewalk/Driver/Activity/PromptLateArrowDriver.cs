using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/prompt-late-arrow.kdl against one claude terminal of a ProcessRpcHandler on a test clock, its program played by
/// <see cref="PlayedPrompt"/>. When the walk starts the program is busy, and the window's press of "No" was refused because the
/// highlight did not move: its arrow still waits for the program.
///
/// Bindings: reads, the program reads its keys; asksAgain, it drops them, works for a while and asks in the same words. refused
/// and given press "Yes" on the question the window shows now.
/// Observed: the daemon's record of the arrow with the program's highlight, the reply, and what the program heard.
/// </summary>
sealed class PromptLateArrowDriver : IScenarioDriver
{
    public const string Fixture = "an-arrow-the-program-has-not-read";
    private const string File = "one.txt";
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly PlayedPrompt _program;
    private bool _askedAgain;
    private string? _reply;
    private bool _pressed;

    public PromptLateArrowDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _program = new PlayedPrompt(_processes, _window);
        _program.Terminal.StatusClock = _time;
    }

    public void Dispose() => _program.Dispose();

    public async Task<Reply?> StartAsync()
    {
        _program.Ask(File);
        if (!await RunUntilAsync(() => _program.Shown is not null)) return Reply.Fault("the daemon never read the question");
        _program.Stall();
        return await PressAsync(1) is "not-moved" ? null : Reply.Fault("the first press was not refused for a highlight that stood still");
    }

    /// <summary>Lets the clock run in small steps until <paramref name="done"/>; it stands still
    /// again once that holds, and while the daemon has yet to read what the program drew: a slow machine uses up none of it.</summary>
    private Task<bool> RunUntilAsync(Func<bool> done) => Waits.UntilAsync(() =>
    {
        if (done()) return true;
        if (_program.DrawnIsRead) _time.Advance(Step);
        return false;
    });

    private async Task<string?> PressAsync(int choice)
    {
        if (_program.Shown is not { } prompt) return "no buttons";
        var pressed = prompt.Choices[choice];
        var sent = Flight.Send("window", _processes, _window, "process.answerPrompt", new JsonObject
        {
            ["processId"] = _program.Terminal.Model.Id, ["promptId"] = prompt.Id, ["choice"] = pressed.Index, ["label"] = pressed.Label,
        });
        await RunUntilAsync(() => sent.Reply.IsCompleted);
        return sent.Outcome;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "reads":
                _program.ReadsItsKeys();
                return await RunUntilAsync(() => _program.Terminal.UnseenArrow is null)
                    ? Reply.Done() : Reply.Fault("the daemon never saw the highlight move");
            case "asksAgain":
                _program.DropsItsKeys();
                if (!await RunUntilAsync(() => _program.Terminal.UnseenArrow is null)) return Reply.Fault("the daemon never forgot the arrow");
                _askedAgain = true;
                _program.Ask(File);
                return await RunUntilAsync(() => _program.Shown is not null) ? Reply.Done() : Reply.Fault("the daemon never read the question again");
            case "refused":
            case "given":
                _pressed = true;
                _reply = await PressAsync(0);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Arrow" => _program.Terminal.UnseenArrow is not null ? "Unread" : _askedAgain ? "Forgotten" : "Read",
        _ => PressState(),
    }));

    private string PressState()
    {
        var heard = _program.Heard;
        if (heard.Any(h => h.Choice != PlayedPrompt.Choices[0])) return "ChoseAnother";
        if (!_pressed) return heard.Count == 0 ? "Unsent" : "Other(an answer nobody pressed)";
        return (_reply, heard.Count) switch
        {
            ("not-moved", 0) => "Refused",
            ("", 1) => "Given",
            var (reply, count) => $"Other({reply ?? "unanswered"}, heard {count})",
        };
    }
}
