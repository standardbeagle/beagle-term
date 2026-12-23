using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/needs-you-until-answered.kdl against two terminals of a ProcessRpcHandler that ask the same question in the
/// two ways a program can: a claude whose Notification hook says needs-input (a lifecycle report, AgentLifecycle), and
/// a shell whose <c>bctl activity report needs-input</c> does (ManagedProcess.ReportActivity). Keys reach both through
/// process.input from the window that holds them. Bindings:
///   arrow        Down, then a focus-in and a cursor report, which nobody pressed
///   redraw       the program draws its choice one line down
///   answer(Again) "y"
///   askAgain     both programs report needs-input again
///   typeAhead(Again) "y" while both are stopped
///   suspend      both read as stopped by job control (ManagedProcess.StoppedProbe)
///   resume       both read as running again, and draw themselves again
///   ctrlC        Ctrl-C, which must not reach either
/// Observed: process.listActivity's state from the window. The two must agree: NeedsYou, Quiet, or Split (a fault).
/// Output is stamped by the machine's clock as it is read, so the test clock is kept at or ahead of it.
/// </summary>
sealed class QuestionAskedDriver : IScenarioDriver
{
    public const string Fixture = "a-question-on-two-terminals";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    // The question was asked a minute ago: what is printed now is past the grace a report has for its own repaint.
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddMinutes(-1));
    private readonly ProcessRpcHandler _processes;
    private readonly Peer _window;
    private readonly Peer _self;
    private readonly (FeedPty Pty, ManagedProcess Term, string Token) _claude, _shell;
    private string _question = "Asked", _arrow = "Unpressed", _job = "Running";

    public QuestionAskedDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients) { ActivityClock = _time };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _self = new Peer(_clients);
        _claude = Terminal("claude", 1);
        _shell = Terminal("bash", 2);
    }

    private (FeedPty, ManagedProcess, string) Terminal(string command, int pid)
    {
        var pty = new FeedPty(pid);
        var id = $"sw-ask-{command}-{Guid.NewGuid():N}"[..20];
        var term = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null, hasScreen: true)
        {
            ProcessTable = () => [], StatusClock = _time,
            UnderJobParent = true, StoppedProbe = _ => _job == "Stopped", ResumeSignal = _ => true,
        };
        term.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(term);
        _processes.SeedOwnerForTest(id, _window.Client.Id);
        return (pty, term, ProcessTokens.Issue(id));
    }

    public async Task<Reply?> StartAsync() =>
        await AskAsync() is { } refused ? Reply.Fault($"the fixture's question was refused: {refused.Code}") : null;

    public void Dispose()
    {
        foreach (var t in new[] { _claude, _shell })
        {
            ProcessTokens.Revoke(t.Term.Model.Id);
            try { t.Term.Dispose(); } catch (Exception) { }
        }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        // Five seconds ahead of the machine, so what is printed next is not read as older than the key before it.
        var next = DateTimeOffset.UtcNow.AddSeconds(5);
        _time.SetUtcNow(next > _time.GetUtcNow() ? next : _time.GetUtcNow().AddMilliseconds(10));
        switch (r.Action)
        {
            case "arrow":
                foreach (var keys in new[] { "\u001b[B", "\u001b[I", "\u001b[4;3R" })
                    if (await TypeAsync(keys) is { } refused) return refused;
                _arrow = "Pressed";
                return Reply.Done();
            case "redraw":
                if (await DrawAsync("  staging\r\n> production\r\n") is { } undrawn) return undrawn;
                _arrow = "Redrawn";
                return Reply.Done();
            case "answer" or "answerAgain":
                if (await TypeAsync("y") is { } no) return no;
                _question = r.Action == "answer" ? "Answered" : "AnsweredAgain";
                return Reply.Done();
            case "typeAhead" or "typeAheadAgain":
                if (await TypeAsync("y") is { } held) return held;
                _question = r.Action == "typeAhead" ? "Typed" : "TypedAgain";
                return Reply.Done();
            case "askAgain":
                if (await AskAsync() is { } not) return not;
                _question = "AskedAgain";
                return Reply.Done();
            case "suspend":
                _job = "Stopped";
                foreach (var t in new[] { _claude, _shell }) t.Term.RefreshSuspended();
                return Reply.Done();
            case "resume":
                _job = "Continued";
                foreach (var t in new[] { _claude, _shell }) t.Term.RefreshSuspended();
                _question = _question switch { "Typed" => "Answered", "TypedAgain" => "AnsweredAgain", var q => q };
                return await DrawAsync("Which host?\r\n> staging\r\n  production\r\n") is { } blank ? blank : Reply.Done();
            case "ctrlC":
                var got = new[] { _claude.Pty.Typed, _shell.Pty.Typed };
                if (await TypeAsync("\u0003") is { } unheard) return unheard;
                return got.SequenceEqual([_claude.Pty.Typed, _shell.Pty.Typed])
                    ? Reply.Done() : Reply.Fault("a stopped program was sent the Ctrl-C");
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply?> DrawAsync(string lines)
    {
        foreach (var t in new[] { _claude, _shell })
        {
            var before = t.Term.LastOutputAt;
            t.Pty.Feed(lines);
            for (var until = DateTime.UtcNow.AddSeconds(20); t.Term.LastOutputAt == before; await Task.Delay(1))
                if (DateTime.UtcNow > until) return Reply.Fault("what the program drew was never read");
        }
        return null;
    }

    private async Task<Reply?> AskAsync()
    {
        var hook = new JsonObject
        {
            ["processId"] = _claude.Term.Model.Id, ["callerToken"] = _claude.Token, ["hook"] = ClaudeHookScope.Agent,
            ["event"] = "Notification", ["state"] = ActivityClassifier.NeedsInput, ["lifecycle"] = "hook:Notification",
            ["evidence"] = "Claude needs your permission to use Bash",
        };
        var report = new JsonObject
        {
            ["processId"] = _shell.Term.Model.Id, ["callerToken"] = _shell.Token,
            ["state"] = ActivityClassifier.NeedsInput, ["evidence"] = "Which host?",
        };
        return Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", hook))
            ?? Rpc.Refusal(await Rpc.CallAsync(_processes, _self, "process.reportActivity", report));
    }

    private async Task<Reply?> TypeAsync(string keys)
    {
        foreach (var t in new[] { _claude, _shell })
        {
            var frame = await Rpc.CallAsync(_processes, _window, "process.input", new JsonObject
            {
                ["processId"] = t.Term.Model.Id, ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)),
            });
            if (Rpc.Refusal(frame) is { } refused) return refused;
        }
        return null;
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Question": return Reply.Ok(_question);
            case "Arrow": return Reply.Ok(_arrow);
            case "Job": return Reply.Ok(_job);
        }
        var frame = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.listActivity refused: {refused.Code}");
        var asking = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
            .Count(p => p.GetProperty("state").GetString() == ActivityClassifier.NeedsInput);
        return Reply.Ok(asking switch { 2 => "NeedsYou", 0 => "Quiet", _ => "Split" });
    }
}
