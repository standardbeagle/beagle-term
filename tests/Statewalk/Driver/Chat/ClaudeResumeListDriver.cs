using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/claude-resume-list.kdl against a ProcessRpcHandler and a real session manager whose Claude CLIs are
/// <see cref="FeedPty"/>s. The conversation is a file as Claude Code writes it, in a projects folder of the scenario's own,
/// and it worked in a folder inside the project the asking chat is in.
///
/// Bindings:
///   openedElsewhere  process.spawn of claude --resume with the conversation
///   closedElsewhere  process.kill of the chat that has it
///   removed          the conversation's folder is deleted
///   pick, pickGone, pickMoved, pickOpen   process.claudeResume, without a folder
///   madeAgain        the folder is made again
///   choose, chooseTooLate   process.claudeResume {folder: project}
///   answers          the CLI answers initialize
///   ends             the CLI ends without a word
///   staysSilent      the test clock passes ThreadWakeTimeout
///   namesAnother     the CLI's init message names another conversation
/// Observed: how many CLIs run the conversation and the state the resume list gives it; the folder the daemon has for it, and whether it is on disk; the folder the
/// resume's CLI was started in, against what was asked; and the request's answer.
/// </summary>
sealed class ClaudeResumeListDriver : IScenarioDriver
{
    public const string Fixture = "a-closed-conversation";

    private const string Program = "/stubbed/claude";
    private const string Conversation = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string Another = "7c9e6679-7425-40de-944b-e07fc1f90ae7";

    // One for the run, as in ClaudeHandoverDriver: it takes seconds to build and no scenario here uses its shell.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() =>
        new SessionManagerInstance("sm-statewalk-resume", "statewalk") { JobControlBash = () => null });

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly SessionManagerInstance _manager = s_manager.Value;
    private readonly TranscriptStore _store;
    private readonly ProcessRpcHandler _handler;
    private readonly Peer _window;
    private readonly string _project;
    private readonly string _folder;
    /// <summary>Every CLI that was started, and the folder it was started in.</summary>
    private readonly ConcurrentQueue<(FeedPty Cli, string? Cwd)> _started = new();
    private Task<JsonElement>? _resume;
    private bool _chose;
    /// <summary>It went on in the folder the user chose: from then on that is its own.</summary>
    private bool _moved;
    private (FeedPty Cli, string? Cwd)? _own;
    /// <summary>The chat that has the conversation, or had it last.</summary>
    private string? _elsewhere;
    /// <summary>Whether the chat the last resume was answered with had the conversation then: it may be closed since.</summary>
    private bool _shownHasIt;
    /// <summary>Whether an <c>elsewhere</c> answer named the chat that had the conversation then.</summary>
    private bool _elsewhereIsRight;

    public ClaudeResumeListDriver(string directory)
    {
        _store = new TranscriptStore(Path.Combine(directory, "transcripts"));
        _manager.Transcripts = _store;
        _project = Path.Combine(directory, "app");
        _folder = Path.Combine(_project, "part");
        Directory.CreateDirectory(_folder);
        var projects = Path.Combine(directory, "projects");
        var kept = Directory.CreateDirectory(Path.Combine(projects, ClaudeSessionDirectory.Encode(_folder))).FullName;
        File.WriteAllText(Path.Combine(kept, Conversation + ".jsonl"), JsonSerializer.Serialize(new
        {
            type = "user", isSidechain = false, sessionId = Conversation, cwd = _folder, message = new { role = "user", content = "hello" },
        }) + "\n");

        var managers = new ConcurrentDictionary<string, SessionManagerInstance>();
        managers[_manager.Id] = _manager;
        _handler = new ProcessRpcHandler(managers, _clients, _store) { ActivityClock = _time, ClaudeProjectsRoot = () => projects };
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _manager.SpawnPipesAsync = (_, _, cwd, _, _) =>
        {
            var cli = new FeedPty();
            _started.Enqueue((cli, cwd));
            return Task.FromResult<IPtyConnection>(cli);
        };
    }

    public void Dispose()
    {
        // The manager outlives the scenario: a resume still waiting is let go by the end of its CLI, and waited for.
        foreach (var (cli, _) in _started) cli.Dispose();
        if (_resume is { } waiting && !((Task)waiting).ContinueWith(_ => { }, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(10)))
            Console.Error.WriteLine("claude-resume-list: a resume outlived its scenario");
        foreach (var process in _manager.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        _manager.Transcripts = null;
        _store.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "openedElsewhere":
            {
                var frame = await Rpc.CallAsync(_handler, _window, "process.spawn", new JsonObject
                {
                    ["sessionManagerId"] = _manager.Id, ["command"] = Program, ["usePty"] = false, ["cwd"] = _project,
                    ["args"] = new JsonArray("--input-format", "stream-json", "--output-format", "stream-json", "--resume", Conversation),
                });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _elsewhere = frame.GetProperty("result").GetProperty("processId").GetString();
                return Reply.Done();
            }
            case "closedElsewhere":
            {
                var frame = await Rpc.CallAsync(_handler, _window, "process.kill", new JsonObject { ["processId"] = _elsewhere });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                return await Waits.UntilAsync(() => Holder() is null) ? Reply.Done() : Reply.Fault("the closed chat still has the conversation");
            }
            case "removed":
                Directory.Delete(_folder, recursive: true);
                return Reply.Done();
            case "pick" or "pickGone" or "pickMoved" or "pickOpen":
                return await ResumeAsync(null);
            case "madeAgain":
                Directory.CreateDirectory(_folder);
                return Reply.Done();
            case "choose" or "chooseTooLate":
                return await ResumeAsync("project");
            case "answers":
                // The daemon's own first request to it, answered as the CLI does.
                if (!await Waits.UntilAsync(() => _own!.Value.Cli.Typed.Contains("\"request_id\"", StringComparison.Ordinal)))
                    return Reply.Fault("the new CLI was never spoken to");
                using (var asked = JsonDocument.Parse(_own!.Value.Cli.Typed.Split('\n')[0]))
                    _own.Value.Cli.Feed(JsonSerializer.Serialize(new
                    {
                        type = "control_response",
                        response = new { subtype = "success", request_id = asked.RootElement.GetProperty("request_id").GetString(), response = new { } },
                    }) + "\n");
                return await AnsweredAsync();
            case "ends":
                _own!.Value.Cli.Kill();
                return await AnsweredAsync();
            case "namesAnother":
                _own!.Value.Cli.Feed($"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Another}\"}}\n");
                return await AnsweredAsync();
            case "staysSilent":
                // Again until it lands: the wait may not have started its timer when the first one passes.
                return await Waits.UntilAsync(() =>
                {
                    _time.Advance(_handler.ThreadWakeTimeout);
                    return _resume!.IsCompleted;
                }) ? Reply.Done() : Reply.Fault("the request was not answered");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>Sends the request, and returns when it is answered or its CLI has been spoken to.</summary>
    private async Task<Reply> ResumeAsync(string? folder)
    {
        var before = _started.Count;
        var asked = Rpc.CallAsync(_handler, _window, "process.claudeResume", new JsonObject
        {
            ["sessionManagerId"] = _manager.Id, ["sessionId"] = Conversation, ["command"] = Program, ["cwd"] = _project,
            ["args"] = new JsonArray("--input-format", "stream-json", "--output-format", "stream-json"),
            ["folder"] = folder,
        });
        if (_resume is { IsCompleted: false })
        {
            // Asked twice: the second is told of the first, and starts nothing.
            var twice = (await asked).GetProperty("result");
            return twice.GetProperty("status").GetString() == "elsewhere" && twice.GetProperty("state").GetString() == "starting" && _started.Count == before
                ? Reply.Refused("being-resumed", "it is being resumed already") : Reply.Fault($"asked twice: {twice}");
        }
        _resume = asked;
        var holder = Holder()?.ProcessId;
        if (!await Waits.UntilAsync(() => _resume.IsCompleted || (_started.Count > before && _started.Last().Cli.Typed.Length > 0)))
            return Reply.Fault("the request was neither answered nor started a CLI");
        if (_started.Count > before) (_own, _chose) = (_started.Last(), folder is not null || _moved);
        // Compared now: the chat it names may be closed, and another opened, by the time somebody looks.
        else _elsewhereIsRight = holder is not null && _resume.Result.TryGetProperty("result", out var told)
            && told.TryGetProperty("processId", out var named) && named.GetString() == holder;
        return Reply.Done();
    }

    private async Task<Reply> AnsweredAsync()
    {
        if (!await Waits.UntilAsync(() => _resume!.IsCompleted)) return Reply.Fault("the request was not answered");
        if (_resume!.Result.TryGetProperty("result", out var result) && result.TryGetProperty("chatProcessId", out var chat))
        {
            _elsewhere = chat.GetString();
            _shownHasIt = Holder()?.ProcessId == _elsewhere;
            _moved |= _chose && _own!.Value.Cwd == _project;
        }
        return Reply.Done();
    }

    private ClaudeConversationHolder? Holder() => _handler.Conversations.HolderOf(Conversation);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Conversation" => ConversationState(),
        "Folder" => _handler.Conversations.Find(Conversation)?.Cwd == _project ? "Moved" : Directory.Exists(_folder) ? "There" : "Gone",
        "Start" => StartState(),
        _ => RequestState(),
    }));

    private string ConversationState()
    {
        var running = _started.Count(s => !s.Cli.Ended);
        return (running, Holder()?.State) switch
        {
            ( > 1, _) => "Twice",
            (1, "starting") => "Starting",
            (1, "open") => "Open",
            (0, null) => "Closed",
            var (count, state) => $"{count} CLIs, listed as {state ?? "closed"}",
        };
    }

    private string StartState() => _own is not { } own || own.Cli.Ended ? "None"
        : own.Cwd == _folder ? "Own"
        : _chose && own.Cwd == _project ? "Chosen" : $"Guessed({own.Cwd})";

    private string RequestState()
    {
        if (_resume is not { } asked) return "None";
        if (!asked.IsCompleted) return "Starting";
        if (Rpc.Refusal(asked.Result) is { } refused) return refused.Code == "not-resumed" ? "Refused" : $"Refused({refused.Code}: {refused.Message})";
        var result = asked.Result.GetProperty("result");
        return result.GetProperty("status").GetString() switch
        {
            "folder-gone" => result.GetProperty("cwd").GetString() == _folder && result.GetProperty("project").GetString() == _project
                ? "AskedWhere" : $"AskedWhere({result})",
            "elsewhere" => _elsewhereIsRight ? "Elsewhere" : $"Elsewhere({result})",
            "resumed" => result.GetProperty("sessionId").GetString() == Conversation && _shownHasIt
                ? "Shown" : "ShownFresh",
            var other => other ?? "nothing",
        };
    }
}
