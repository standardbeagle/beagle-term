using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/unheard-question.kdl: a real <see cref="ManagedProcess"/> whose program the driver plays, and one window's connection.
///
/// Bindings: attaches and attachesAnew claim the terminal as process.attach does, painted is what follows its reply; leaves is the
/// connection's end; lost breaks the connection and prints something that cannot be sent; the asks print the question; staysSilent lets the window's time for a reply pass on the terminal's clock. The window replies to a question it finds in its output, and names it by that frame.
/// Observed: who holds the terminal, how many replies the program has read, whether the window was given the question, and whether its time is over.
/// </summary>
sealed class UnheardQuestionDriver : IScenarioDriver
{
    public const string Fixture = "a-program-that-asks";
    private const string Asks = "\x1b[6n";
    private const string Reply1 = "\x1b[1;4R";

    private readonly FakeTimeProvider _time = new();
    private readonly FeedPty _pty = new();
    private readonly ManagedProcess _term;
    private readonly List<Connection> _given = []; // one for each connection of the window
    private ServerClient _window;
    private bool _painting;
    private bool _replied;
    private bool _overdue;

    public UnheardQuestionDriver()
    {
        _window = Connect();
        _term = new ManagedProcess(new ProcessModel
        {
            Id = "sw-asks-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty,
            Command = "bash", Name = "bash", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        _term.Pump.StallClock = _time;
        _term.AttachAndStartReading(null);
    }

    private ServerClient Connect()
    {
        _given.Add(new Connection());
        var window = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(Stream.Synchronized(_given[^1]), new UTF8Encoding(false)) { AutoFlush = true });
        window.TryDeclareWindow();
        return window;
    }

    public void Dispose()
    {
        try { _term.Dispose(); } catch (Exception) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "attaches":
            case "attachesAnew":
                if (!_term.TryClaim(_window, 80, 24)) return Reply.Fault("the terminal was not the window's to have");
                _painting = true;
                break;
            case "painted":
                await _term.ResumeAfterAttachAsync();
                _painting = false;
                break;
            case "leaves":
                if (!_term.DetachIf(_window)) return Reply.Fault("the window did not hold the terminal");
                _painting = false;
                break;
            case "lost":
                lock (_given[^1]) _given[^1].Broken = true;
                _pty.Feed("\r"); // leaves the cursor where the next question expects it
                if (!await Waits.UntilAsync(() => _term.AttachedClientId is null)) return Reply.Fault("the lost window still held the terminal");
                _window = Connect();
                break;
            case "askNobody":
            case "askPainting":
            case "askWindow":
                _pty.Feed("abc" + Asks + "asked");
                if (!await Waits.UntilAsync(() => _term.Preview()?.Contains("asked") == true)) return Reply.Fault("the question was not read");
                if (r.Action == "askWindow" && !await Waits.UntilAsync(() => Question() is not null))
                    return Reply.Fault("the window was not given the question");
                break;
            case "staysSilent":
                _time.Advance(TerminalQuestions.WindowReplies);
                _overdue = true;
                break;
            case "replyWritten":
            case "replyDropped":
                if (Question() is not { } seq) return Reply.Fault("the window was given no question");
                _term.WriteInput(Convert.ToBase64String(Encoding.ASCII.GetBytes(Reply1)), fromUser: true, answers: new AnswerName(seq, Reply1, 0));
                _replied = true;
                break;
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        return await Waits.UntilAsync(() => _term.AnswersUnderWay == 0) ? Reply.Done() : Reply.Fault("the daemon's reply was never written");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Window" => _term.AttachedClientId is null ? "Away" : _painting ? "Painting" : "Showing",
        "Reply" => Question() is null ? "None" : _replied ? "Handled" : _overdue ? "Overdue" : "Owes",
        _ => (_term.Preview()?.Contains("asked") == true, Regex.Count(_pty.Typed, "\x1b\\[1;4R")) switch
        {
            (false, _) => "Unasked",
            (_, 0) => "Open",
            (_, 1) => "Answered",
            _ => "TypedInto",
        },
    }));

    /// <summary>The number of the frame that gave the window the question, or null.</summary>
    private long? Question()
    {
        var sent = "";
        foreach (var given in _given)
            lock (given) sent += Encoding.UTF8.GetString(given.ToArray());
        return FrameWith(sent, Asks);
    }

    /// <summary>The number of the first output frame in what a window was sent that holds <paramref name="asks"/>, or null.</summary>
    internal static long? FrameWith(string sent, string asks)
    {
        foreach (var line in sent.Split('\n')[..^1])
        {
            using var frame = JsonDocument.Parse(line);
            if (!frame.RootElement.TryGetProperty("params", out var output) || !output.TryGetProperty("data", out var data)) continue;
            if (Encoding.UTF8.GetString(Convert.FromBase64String(data.GetString()!)).Contains(asks)) return output.GetProperty("seq").GetInt64();
        }
        return null;
    }

    /// <summary>What the window was sent. Broken, a write fails as on a socket whose peer is gone.</summary>
    private sealed class Connection : MemoryStream
    {
        public bool Broken;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Broken) throw new IOException("the connection is broken");
            base.Write(buffer, offset, count);
        }
    }
}
