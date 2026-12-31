using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-retry.kdl against the session server's <see cref="AcpRpcHandler"/>, with its queue, its transcript files and its
/// <see cref="ShutdownLedger"/>. Every agent is a process of its own (the unit tests' mock-acp.js). An earlier server left a chat with two
/// queued prompts, whose agent it cut off in the middle of a turn. The agents never end a turn, so what one was given stays with it.
///
/// Bindings:
///   (the start)                the window's acp.create for the old chat, held before its agent starts
///   up, up-late                that create goes on to its end
///   retry, retry-taking-back   the window's next acp.create for the old chat, held when its agent is up and has taken nothing yet
///   take                       that create goes on to its end
///   refuse                     the same create fails there
///   close                      acp.close of the first agent's chat
/// The creates are held at the handler's two hooks, which an AsyncLocal tells apart. All come from one connection: what drops is the link
/// between the page and its backend.
///
/// Observed: acp.list for the agents. For what waits, where each of three things is: the two prompts (the chats' queues), and the words to
/// go on (told in acp.created, or kept for the next agent by the ledger or, after an agent was stopped, in the handler's private table).
/// </summary>
sealed class ChatQueueRetryDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-the-server-cut-off-is-restarted";

    private const string OldChat = "old-chat", First = "first", Conversation = "sw-conversation";
    private static readonly string[] s_prompts = ["the first prompt", "the second prompt"];

    private static readonly AsyncLocal<Start?> s_start = new();
    private static readonly FieldInfo s_unfinished =
        typeof(AcpRpcHandler).GetField("_unfinishedContinuations", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("AcpRpcHandler has no _unfinishedContinuations any more: this driver looks there for the words to go on");

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly List<Start> _retries = [];
    private TranscriptStore? _store;
    private AcpRpcHandler? _handler;
    private Peer _window = null!;
    private Start _first = null!;

    /// <summary>One acp.create, held once on its way.</summary>
    private sealed class Start(string chat, bool beforeAgent)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Chat { get; } = chat;
        public Task<JsonElement> Reply { get; set; } = null!;
        public bool Failed => Reply.IsCompletedSuccessfully && Reply.Result.TryGetProperty("error", out _);

        public Task HoldAsync(bool before)
        {
            if (before != beforeAgent) return Task.CompletedTask;
            _reached.TrySetResult();
            return _go.Task;
        }

        public async Task<bool> IsHeldAsync()
        {
            await Task.WhenAny(_reached.Task, Reply).WaitAsync(Waits.Bound);
            return !Reply.IsCompleted;
        }

        public void Go() => _go.TrySetResult();
        public void Fail() => _go.TrySetException(new AcpUserFacingException("the agent cannot be started"));
    }

    public async Task<Reply?> StartAsync()
    {
        var transcripts = Path.Combine(root, "transcripts");
        await LeaveOldChatAsync(transcripts);

        // The mock agent keeps its conversations in the temp directory: the scenario's own, with the old chat's in it.
        var environment = Environment.GetEnvironmentVariables();
        foreach (var name in new[] { "TMPDIR", "TEMP", "TMP" }) environment[name] = root;
        var conversations = Directory.CreateDirectory(Path.Combine(root, "beagle-mock-acp")).FullName;
        File.WriteAllText(Path.Combine(conversations, Conversation + ".json"), """[{"prompt":"hello","reply":"Echo: hello"}]""");

        _store = new TranscriptStore(transcripts);
        _handler = new AcpRpcHandler(_clients, _store)
        {
            Ledger = CutOffMidTurn(),
            ParentEnvironmentForTest = environment,
            McpToolDirectory = root, // no bctl there, so no agent is offered BeagleTerm's tools
            McpEnvironment = _ => null,
            CreateReservedForTest = () => s_start.Value?.HoldAsync(before: true) ?? Task.CompletedTask,
            AfterCreateForTest = () => s_start.Value?.HoldAsync(before: false) ?? Task.CompletedTask,
        };
        _window = new Peer(_clients);
        if (WaitingState() is var waiting and not "OldChat") return Reply.Fault($"the old chat does not have what waits for it: {waiting}");
        _first = Ask(First, beforeAgent: true);
        return await _first.IsHeldAsync() ? null : Reply.Fault("the first agent was not asked for");
    }

    /// <summary>The earlier server's files: the chat's transcript and its queue.</summary>
    private static async Task LeaveOldChatAsync(string transcripts)
    {
        using var before = new QueueServer(transcripts);
        var journal = new AgentSessionJournal("acp", before.Files);
        journal.CommitCreate(journal.ReserveCreate(OldChat, "earlier-window", Command, null, out _)!, Conversation);
        journal.RecordAndResolveOwner(OldChat, """{"said":"hello"}""");
        foreach (var prompt in s_prompts) await before.Queue.ApplyAsync(OldChat, "add", prompt, null);
        await before.Files.FlushAsync();
    }

    private static string OldChatInLedger => LedgerKinds.ChatId(LedgerKinds.Acp, OldChat);

    private ShutdownLedger CutOffMidTurn()
    {
        var path = Path.Combine(root, ShutdownLedger.FileName);
        new ShutdownLedger(path, "earlier-server") { AutoRestart = true, ExtraNoRerun = "" }.Record(ShutdownPlanner.ActionReplace,
        [
            new LedgerTerminal(OldChatInLedger, ActivityClassifier.Working, LedgerKinds.Acp, null)
            {
                Kind = LedgerKinds.Acp,
                ConversationKey = LedgerKinds.Conversation(LedgerKinds.Acp, Conversation),
            },
        ]);
        return new ShutdownLedger(path, "this-server") { AutoRestart = true, ExtraNoRerun = "" };
    }

    private static string Command => $"node {Path.Combine(AppContext.BaseDirectory, "mock-acp.js")} --hold-turns";

    private Start Ask(string chat, bool beforeAgent)
    {
        var start = new Start(chat, beforeAgent);
        start.Reply = Task.Run(() =>
        {
            s_start.Value = start;
            return Rpc.CallAsync(_handler!, _window, "acp.create", new JsonObject
            {
                ["sessionId"] = chat, ["command"] = Command, ["cwd"] = root,
                ["resumeAgentSessionId"] = Conversation, ["adoptQueueOf"] = OldChat,
            });
        });
        return start;
    }

    public void Dispose()
    {
        foreach (var start in _retries.Prepend(_first).OfType<Start>())
        {
            start.Fail();
            try { start.Reply.Wait(Waits.Bound); } catch (AggregateException) { }
        }
        _handler?.DisposeAsync().AsTask().Wait(Waits.Bound);
        _store?.DisposeAsync().AsTask().Wait(Waits.Bound);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "up" or "up-late": return await FinishAsync(_first);
            case "retry" or "retry-taking-back":
                var retry = Ask($"retry-{_retries.Count + 1}", beforeAgent: false);
                _retries.Add(retry);
                return await retry.IsHeldAsync() ? Reply.Done() : Rpc.Refusal(await retry.Reply) ?? Reply.Fault("the create was not held");
            case "take": return await FinishAsync(_retries[^1]);
            case "refuse":
                _retries[^1].Fail();
                await _retries[^1].Reply;
                return _retries[^1].Failed ? Reply.Done() : Reply.Fault("the create did not fail");
            case "close":
                return Rpc.Refusal(await Rpc.CallAsync(_handler!, _window, "acp.close", new JsonObject { ["sessionId"] = First })) ?? Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>Lets a create run to its end, which comes after everything it takes over.</summary>
    private async Task<Reply> FinishAsync(Start start)
    {
        start.Go();
        if (Rpc.Refusal(await start.Reply) is { } refused) return refused;
        return await Waits.UntilAsync(() => Created(start.Chat) is not null) ? Reply.Done() : Reply.Refused("not-told", "the window was not told of the new chat");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => machine switch
    {
        "First" => Reply.Ok(!_first.Reply.IsCompleted ? "Asked" : _first.Failed ? "did not start" : await RunsAsync(First) ? "Up" : "Closed"),
        "Second" => Reply.Ok(_retries.Count == 0 ? "Unasked" : !_retries[^1].Reply.IsCompleted ? "Asked" : _retries[^1].Failed ? "Refused"
            : await RunsAsync(_retries[^1].Chat) ? "Up" : "stopped"),
        "Waiting" => Reply.Ok(WaitingState()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    };

    private async Task<bool> RunsAsync(string chat) =>
        (await Rpc.CallAsync(_handler!, _window, "acp.list", [])).GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetString() == chat && !s.GetProperty("exited").GetBoolean());

    private JsonElement? Created(string chat) => _window.Notices
        .Where(n => n.GetProperty("method").GetString() == "acp.created" && n.GetProperty("params").GetProperty("sessionId").GetString() == chat)
        .Select(n => (JsonElement?)n.GetProperty("params")).FirstOrDefault();

    /// <summary>The state in which all three are at one place; otherwise where each of them is.</summary>
    private string WaitingState()
    {
        string[] places = [.. s_prompts.Select(PlaceOfPrompt), PlaceOfWords()];
        return places.Distinct().Count() == 1 ? places[0] : $"prompts: {places[0]}, {places[1]}; words to go on: {places[2]}";
    }

    private IEnumerable<string> NewChats => _retries.Select(r => r.Chat).Prepend(First);

    private string PlaceOfPrompt(string prompt) => PlaceOf([.. NewChats.Prepend(OldChat)
        .Where(chat => _handler!.QueueForTest.Snapshot(chat).Items.Any(i => (string)i["text"]! == prompt))]);

    private string PlaceOfWords()
    {
        var waits = _handler!.Ledger!.Wire([OldChatInLedger]) is not null
            || ((Dictionary<string, string>)s_unfinished.GetValue(_handler)!).ContainsKey(Conversation);
        // An agent that was told and then stopped has them no more.
        var running = _handler.LiveChats().Select(c => c.ProcessId).ToHashSet();
        var told = NewChats.Where(chat => running.Contains(LedgerKinds.ChatId(LedgerKinds.Acp, chat))
            && Created(chat) is { } created && created.TryGetProperty("continued", out var words) && words.ValueKind == JsonValueKind.String);
        return PlaceOf([.. waits ? told.Prepend(OldChat) : told]);
    }

    private string PlaceOf(List<string> chats) => chats switch
    {
        [] => "Lost",
        [OldChat] => "OldChat",
        [First] => "WithFirst",
        [var chat] when _retries.Count > 0 && chat == _retries[^1].Chat => "WithSecond",
        _ => "at " + string.Join(" and ", chats),
    };
}
