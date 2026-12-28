using System.Text;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/late-reply.kdl: a real <see cref="ManagedProcess"/> whose program the driver plays, and the window that holds it.
///
/// Bindings: asks prints the question; timeOver lets the window's time pass on the terminal's clock; the window replies to the
/// question it finds in its output, and names it by that frame. Observed: what the program has read, and by the same clock whether
/// it still waits.
/// </summary>
sealed class LateReplyDriver : IScenarioDriver
{
    public const string Fixture = "a-program-that-asks-for-a-colour";
    private const string Asks = "\x1b]11;?\x1b\\";
    private const string Colour = "\x1b]11;rgb:1e1e/1e1e/1e1e\x1b\\";

    private readonly FakeTimeProvider _time = new();
    private readonly FeedPty _pty = new();
    private readonly MemoryStream _given = new();
    private readonly ManagedProcess _term;
    private DateTimeOffset? _askedAt;
    private bool _repliedLate;

    public LateReplyDriver()
    {
        var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Synchronized(_given), new UTF8Encoding(false)) { AutoFlush = true });
        window.TryDeclareWindow();
        _term = new ManagedProcess(new ProcessModel
        {
            Id = "sw-late-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty,
            Command = "bash", Name = "bash", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        _term.Pump.StallClock = _time;
        _term.AttachAndStartReading(window);
    }

    public void Dispose()
    {
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "asks":
                _askedAt = _time.GetUtcNow();
                _pty.Feed(Asks);
                return await Waits.UntilAsync(() => Question() is not null) ? Reply.Done() : Reply.Fault("the window was not given the question");
            case "timeOver":
                _time.Advance(TerminalQuestions.WindowReplies);
                return Reply.Done();
            case "replyInTime":
            case "replyLate":
                if (Question() is not { } seq) return Reply.Fault("the window was given no question");
                _term.WriteInput(Convert.ToBase64String(Encoding.ASCII.GetBytes(Colour)), fromUser: true, answers: new AnswerName(seq, Colour, 0));
                _repliedLate = r.Action == "replyLate";
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var read = _pty.Typed.Contains(Colour);
        var over = _askedAt is { } at && _time.GetUtcNow() - at >= TerminalQuestions.WindowReplies;
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Late" => _repliedLate ? "Came" : "None",
            _ => (_askedAt is not null, read, over) switch
            {
                (false, _, _) => "Unasked",
                (_, true, true) => "TypedInto",
                (_, true, false) => "Answered",
                (_, false, true) => "GoneOn",
                _ => "Open",
            },
        }));
    }

    private long? Question()
    {
        byte[] sent;
        lock (_given) sent = _given.ToArray();
        return UnheardQuestionDriver.FrameWith(Encoding.UTF8.GetString(sent), Asks);
    }
}
