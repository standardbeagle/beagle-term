using System.Text;
using System.Text.Json;
using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The <c>/claude</c> half of the prompt queue (design §6.1, D2b): what the adapter reads out of the stream-json
/// protocol, and how those facts drain or pause the queue — against a fake pipe that records what the daemon writes
/// to the CLI's stdin and plays the turn tracking's announcements back. No process, no daemon.
/// </summary>
public sealed class ClaudeChatQueueAgentTests : IDisposable
{
    private const string Chat = "proc-1";

    private readonly FakeTimeProvider _time = new();
    private readonly FakePipe _pipe = new();
    private readonly List<(string ChatId, ChatQueueSnapshot Queue, ChatQueueItem? Sent)> _published = [];
    private readonly ClaudeChatQueueAgent _agent;
    private readonly ChatQueueService _queue;

    public ClaudeChatQueueAgentTests()
    {
        _agent = new ClaudeChatQueueAgent(_pipe, _time);
        _queue = new ChatQueueService(_agent, null, (id, q, sent) => { lock (_published) _published.Add((id, q, sent)); }, _time);
        _agent.Queue = _queue;
        _pipe.Agent = _agent;
    }

    public void Dispose()
    {
        _queue.Dispose();
        _agent.Dispose();
    }

    /// <summary>
    /// A /claude chat's stdin and its turn count, as <see cref="ManagedProcess"/> keeps them: a write with turnStart
    /// begins a turn; <see cref="Result"/> ends it the way a <c>result</c> line does, and announces it.
    /// </summary>
    private sealed class FakePipe : IClaudeChatProcesses
    {
        public ClaudeChatQueueAgent Agent = null!;
        public readonly List<string> Lines = [];
        public bool Live = true;
        public bool FailWrites;
        private long _version, _turn, _completed;
        private AgentTurnLastOutcome? _last;

        private AgentTurnSnapshot Snap() => new(_version, _turn, _completed, false, false, _last);

        public AgentTurnSnapshot? TurnsOf(string processId) => Live ? Snap() : null;

        /// <summary>The prompts kept in the chat's record.</summary>
        public readonly List<string> Recorded = [];

        public void RecordPrompt(string processId, string text) { lock (Lines) Recorded.Add(text); }

        public void Write(string processId, byte[] bytes, bool turnStart)
        {
            if (FailWrites) throw new IOException("broken pipe");
            lock (Lines) Lines.Add(Encoding.UTF8.GetString(bytes));
            if (turnStart) Begin();
        }

        /// <summary>A turn the window started (its own process.input turnStart).</summary>
        public void Begin()
        {
            _turn++;
            _version++;
            Agent.OnTurnAnnounced(Chat, new AgentTurnAnnouncement(AgentTurnKinds.Began, Snap()));
        }

        public void Result(string outcome)
        {
            _completed = _turn;
            _last = new AgentTurnLastOutcome(_completed, outcome, false);
            _version++;
            Agent.OnTurnAnnounced(Chat, new AgentTurnAnnouncement(AgentTurnKinds.Ended, Snap()));
        }

        public List<JsonElement> Json() { lock (Lines) return Lines.Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList(); }
        public List<string> Prompts() => Json().Where(j => j.GetProperty("type").GetString() == "user")
            .Select(j => j.GetProperty("message").GetProperty("content").GetString()!).ToList();
        public int Interrupts() => Json().Count(j => j.GetProperty("type").GetString() == "control_request"
            && j.GetProperty("request").GetProperty("subtype").GetString() == "interrupt");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(5);
        }
    }

    private ChatQueueSnapshot Q => _queue.Snapshot(Chat);

    private static byte[] Line(string json) => Encoding.UTF8.GetBytes(json + "\n");

    // ---- the stream-json facts ----------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"type":"system","subtype":"init","session_id":"abc","model":"m"}""", "Init", "abc")]
    [InlineData("""{"type":"control_request","request_id":"r1","request":{"subtype":"can_use_tool","tool_name":"Write","input":{}}}""", "PermissionAsked", "r1")]
    [InlineData("""{"type":"control_cancel_request","request_id":"r1"}""", "PermissionWithdrawn", "r1")]
    [InlineData("""{"type":"control_response","response":{"subtype":"success","request_id":"r2","response":{"behavior":"allow"}}}""", "Answered", "r2")]
    [InlineData("""{"type":"control_request","request_id":"i1","request":{"subtype":"interrupt"}}""", "Interrupt", "i1")]
    public void Facts_AreReadFromTheRecordsOwnFields(string line, string kind, string id)
    {
        var fact = ClaudeStreamFacts.Read(Encoding.UTF8.GetBytes(line));
        Assert.Equal(new ClaudeFact(Enum.Parse<ClaudeFactKind>(kind), id), fact);
    }

    [Theory]
    [InlineData("""{"type":"user","message":{"content":[{"type":"tool_result","content":{"type":"control_request","request_id":"x","request":{"subtype":"can_use_tool"}}}]}}""")]
    [InlineData("""{"type":"system","subtype":"init"}""")]
    [InlineData("""{"type":"control_request","request_id":"r1",""")]
    [InlineData("not json \"control_")]
    [InlineData("")]
    public void Lines_ThatOnlyMentionTheWords_StateNoFact(string line)
        => Assert.Null(ClaudeStreamFacts.Read(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void AnAssistantLine_StatesOnlyWhatWasSaid_WhateverWordsItUses()
        => Assert.Equal(new ClaudeFact(ClaudeFactKind.Said, "\"control_request\" \"init\""), ClaudeStreamFacts.Read(
            Encoding.UTF8.GetBytes("""{"type":"assistant","message":{"content":[{"type":"text","text":"\"control_request\" \"init\""}]}}""")));

    [Fact]
    public void AToolCall_StatesOnlyThatClaudeDoesSomething_WhateverWordsItUses()
        => Assert.Equal(new ClaudeFact(ClaudeFactKind.Acted, null), ClaudeStreamFacts.Read(
            Encoding.UTF8.GetBytes("""{"type":"assistant","message":{"content":[{"type":"tool_use","input":{"text":"\"control_request\" \"init\""}}]}}""")));

    // ---- a message Claude refused --------------------------------------------------------------------------

    private void FromClaude(string json) => new ClaudeStreamWatcher(f => _agent.OnOutputFact(Chat, f)).Feed(Line(json));

    /// <summary>As the daemon hears it: the write is looked at, and once it is let through the prompt is taken.</summary>
    private void Types(byte[] line, bool duringTurn = false)
    {
        _agent.OnClientInput(Chat, line);
        _agent.OnClientPrompt(Chat, line, duringTurn);
    }

    /// <summary>What another client's refused write, or a message sent during the turn, says is not what Claude refused.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageThatDidNotStartTheTurn_NeverTakesTheRefusedOnesPlace(bool letThrough)
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"fix the login"}}"""));
        _pipe.Begin();
        var other = Line("""{"type":"user","message":{"role":"user","content":"something else"}}""");
        if (letThrough) Types(other, duringTurn: true);
        else _agent.OnClientInput(Chat, other);
        FromClaude("""{"type":"assistant","message":{"model":"<synthetic>","role":"assistant","content":[{"type":"text","text":"Not logged in · Please run /login"}]},"error":"authentication_failed"}""");
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => Q.Refusal is not null, "the refusal");
        Assert.Equal(["fix the login"], Q.Items.Select(i => i["text"]));
    }

    /// <summary>The user types, the window sends it, and Claude refuses it: the lines are Claude Code 2.1's.</summary>
    [Fact]
    public async Task AMessageRefusedForWantOfASignIn_IsTheQueuesAgain_AndGoesOnceSignedIn()
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"fix the login"}}"""));
        _pipe.Begin();
        FromClaude("""{"type":"assistant","message":{"model":"<synthetic>","role":"assistant","content":[{"type":"text","text":"Not logged in · Please run /login"}]},"parent_tool_use_id":null,"error":"authentication_failed"}""");
        FromClaude("""{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""");
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => Q.Refusal is not null, "the refusal");
        Assert.Equal("signed-out", Q.Refusal!["why"]);
        Assert.Empty(_pipe.Prompts());

        await _queue.OnSignedInAsync(_ => true);
        Assert.Equal(["fix the login"], _pipe.Prompts());
        FromClaude("""{"type":"assistant","message":{"content":[{"type":"text","text":"Fixed."}]}}""");
        _pipe.Result(AgentTurnOutcomes.Done);
        Assert.Null(Q.Refusal);
        Assert.Empty(Q.Items);
    }

    /// <summary>Claude Code answers a command it does not have by itself, signed out or not.</summary>
    [Theory]
    [InlineData("<synthetic>", false)]
    [InlineData("claude-haiku-5-5", true)]
    public async Task OnlyAnAnswerOfTheModel_ShowsThatClaudeTakesMessagesAgain(string model, bool goes)
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"refused"}}"""));
        _pipe.Begin();
        FromClaude("""{"type":"assistant","message":{"model":"<synthetic>","role":"assistant","content":[{"type":"text","text":"Not logged in · Please run /login"}]},"error":"authentication_failed"}""");
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => Q.Refusal is not null, "the refusal");
        Types(Line("""{"type":"user","message":{"role":"user","content":"/login"}}"""));
        _pipe.Begin();
        FromClaude("""{"type":"assistant","message":{"model":"MODEL","role":"assistant","content":[{"type":"text","text":"/login isn't available in this environment."}]}}""".Replace("MODEL", model));
        _pipe.Result(AgentTurnOutcomes.Done);
        await _queue.ApplyAsync(Chat, "add", "typed later", null); // behind what the turn's end does
        Assert.Equal(goes, Q.Refusal is null);
        Assert.Equal(goes ? ["refused"] : [], _pipe.Prompts());
    }

    [Fact]
    public async Task AUsedUpLimit_SaysWhenItEnds()
    {
        var end = _time.GetUtcNow() + TimeSpan.FromHours(2);
        Types(Line("""{"type":"user","message":{"role":"user","content":"go on"}}"""));
        _pipe.Begin();
        FromClaude("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":""" + end.ToUnixTimeSeconds() + ""","rateLimitType":"five_hour"}}""");
        FromClaude("""{"type":"assistant","message":{"content":[{"type":"text","text":"You've hit your limit"}]},"error":"rate_limit"}""");
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => Q.Refusal is not null, "the refusal");
        Assert.Equal("limit", Q.Refusal!["why"]);
        Assert.Equal(end.ToUnixTimeSeconds() * 1000, Q.Refusal["until"]);
    }

    [Fact]
    public async Task ATurnTheUserStopped_IsNoRefusal()
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"go on"}}"""));
        _pipe.Begin();
        FromClaude("""{"type":"assistant","message":{"content":[{"type":"text","text":"Please run /login"}]},"error":"authentication_failed"}""");
        _agent.OnClientInput(Chat, ClaudeChatQueueAgent.InterruptRequest());
        _pipe.Result(AgentTurnOutcomes.Failed);
        await _queue.ApplyAsync(Chat, "add", "next", null);
        Assert.Null(Q.Refusal);
        Assert.DoesNotContain("go on", Q.Items.Select(i => i["text"]));
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"success","is_error":false,"result":"All done."}""", "All done.")]
    [InlineData("""{"type":"result","subtype":"error_during_execution","is_error":true}""", null)]
    public void AResultLine_StatesTheTurnsLastMessage(string line, string? message)
        => Assert.Equal(new ClaudeFact(ClaudeFactKind.Result, message), ClaudeStreamFacts.Read(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void Watcher_AssemblesLinesAcrossChunks_AndSkipsAHalfLineWhenStartedMidStream()
    {
        var facts = new List<ClaudeFact>();
        var watcher = new ClaudeStreamWatcher(facts.Add);
        var bytes = Line("""{"type":"system","subtype":"init","session_id":"s1"}""")
            .Concat(Line("""{"type":"control_request","request_id":"r9","request":{"subtype":"can_use_tool"}}""")).ToArray();
        foreach (var b in bytes) watcher.Feed([b]);
        Assert.Equal([new ClaudeFact(ClaudeFactKind.Init, "s1"), new ClaudeFact(ClaudeFactKind.PermissionAsked, "r9")], facts);

        var mid = new List<ClaudeFact>();
        var adopted = new ClaudeStreamWatcher(mid.Add, startMidStream: true);
        adopted.Feed(Encoding.UTF8.GetBytes("""est_id":"zz","request":{"subtype":"can_use_tool"}}""" + "\n"));
        adopted.Feed(Line("""{"type":"control_cancel_request","request_id":"r9"}"""));
        Assert.Equal([new ClaudeFact(ClaudeFactKind.PermissionWithdrawn, "r9")], mid);
    }

    [Fact]
    public void Watcher_GoesOnInTheNextServer_AndSkipsTheLineItLostItsPlaceIn()
    {
        var facts = new List<ClaudeFact>();
        var line = Line("""{"type":"control_cancel_request","request_id":"r1"}""");
        var before = new ClaudeStreamWatcher(facts.Add);
        before.Feed(line.AsSpan(..20));
        var held = before.ExportForHandover();
        var after = new ClaudeStreamWatcher(facts.Add, startMidStream: true);
        after.RestoreFromHandover(held.Tail, held.Discarding);
        after.Feed(line.AsSpan(20..));
        Assert.Equal([new ClaudeFact(ClaudeFactKind.PermissionWithdrawn, "r1")], facts);

        after.Feed(line.AsSpan(..20));
        after.LosePlace();
        after.Feed(line.AsSpan(20..));
        Assert.Single(facts);
        after.Feed(line);
        Assert.Equal(2, facts.Count);
    }

    [Fact]
    public void Watcher_SkipsAnOverlongLineWhole_AndReadsTheNextOne()
    {
        var facts = new List<ClaudeFact>();
        var watcher = new ClaudeStreamWatcher(facts.Add);
        watcher.Feed(Encoding.UTF8.GetBytes("{\"type\":\"control_cancel_request\",\"request_id\":\"" + new string('x', ClaudeStreamWatcher.MaxLineBytes)));
        watcher.Feed(Encoding.UTF8.GetBytes("\"}\n"));
        watcher.Feed(Line("""{"type":"control_cancel_request","request_id":"ok"}"""));
        Assert.Equal([new ClaudeFact(ClaudeFactKind.PermissionWithdrawn, "ok")], facts);
    }

    [Fact]
    public void Input_FactsAreReadFromWholeLinesOnly()
    {
        var input = Line("""{"type":"control_response","response":{"subtype":"success","request_id":"r1"}}""")
            .Concat(Line("""{"type":"control_request","request_id":"i","request":{"subtype":"interrupt"}}"""))
            .Concat(Encoding.UTF8.GetBytes("""{"type":"user","message":{"role":"user","content":"hi"}}""")).ToArray();
        Assert.Equal([ClaudeFactKind.Answered, ClaudeFactKind.Interrupt, ClaudeFactKind.Prompt], ClaudeStreamFacts.ReadInput(input).Select(f => f.Kind));
        // Cut off inside the last line: that line says nothing.
        Assert.Equal([ClaudeFactKind.Answered, ClaudeFactKind.Interrupt], ClaudeStreamFacts.ReadInput(input.AsSpan(..^3)).Select(f => f.Kind));
    }

    [Fact]
    public void WhatWasSaidLast_IsKeptForTheJudge_UntilTheCliIsGone()
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"fix the login"}}"""));
        Types(Line("""{"type":"user","message":{"content":[{"type":"image","source":{"data":"x"}},{"type":"text","text":"and the logout"}]}}"""));
        Types(Line("""{"type":"user","message":{"role":"user","content":"/compact"}}"""));
        var watcher = new ClaudeStreamWatcher(f => _agent.OnOutputFact(Chat, f));
        watcher.Feed(Line("""{"type":"assistant","parent_tool_use_id":null,"message":{"content":[{"type":"text","text":"Fixed both."},{"type":"tool_use","id":"t","input":{"text":"no"}}]}}"""));
        watcher.Feed(Line("""{"type":"assistant","parent_tool_use_id":"t1","message":{"content":[{"type":"text","text":"a subagent"}]}}"""));
        watcher.Feed(Line("""{"type":"user","message":{"content":[{"type":"text","text":"a tool result"}]}}"""));

        var recent = _agent.RecentOf(Chat);
        Assert.Equal(["fix the login", "and the logout"], recent.Messages);
        Assert.Equal("Fixed both.", recent.Answer);
        _agent.OnExited(Chat);
        Assert.Empty(_agent.RecentOf(Chat).Messages);
    }

    [Fact]
    public void TheDaemonsOwnLines_AreTheCliProtocol()
    {
        var user = JsonDocument.Parse(ClaudeChatQueueAgent.UserMessage("say \"hi\"\nand <go>")).RootElement;
        Assert.Equal("user", user.GetProperty("type").GetString());
        Assert.Equal("user", user.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("say \"hi\"\nand <go>", user.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal((byte)'\n', ClaudeChatQueueAgent.UserMessage("x")[^1]);
        Assert.Single(ClaudeChatQueueAgent.UserMessage("a\nb"), b => b == (byte)'\n');

        var interrupt = ClaudeChatQueueAgent.InterruptRequest();
        Assert.Equal(new ClaudeFact(ClaudeFactKind.Interrupt, JsonDocument.Parse(interrupt).RootElement.GetProperty("request_id").GetString()),
            ClaudeStreamFacts.Read(interrupt.AsSpan(0, interrupt.Length - 1)));
    }

    [Fact]
    public void ChangedSettings_AreAskedForAgain_OnlyWhenTheCliAgreedToThem()
    {
        _agent.Started(Chat);
        var settings = _agent.SettingsOf(Chat)!;
        void Ask(string id, string request) =>
            _agent.OnClientInput(Chat, Line($$"""{"type":"control_request","request_id":"{{id}}","request":{{request}}}"""));
        void Says(string json) => _agent.OnOutputFact(Chat, ClaudeStreamFacts.Read(Encoding.UTF8.GetBytes(json))!.Value);

        Ask("a", """{"subtype":"set_model","model":"opus"}""");
        Assert.Empty(settings.Requests());
        Says("""{"type":"control_response","response":{"subtype":"success","request_id":"a","response":{"model":"m"}}}""");
        Ask("b", """{"subtype":"set_model","model":"nope"}""");
        Says("""{"type":"control_response","response":{"subtype":"error","request_id":"b","error":"unknown model"}}""");
        Ask("c", """{"subtype":"apply_flag_settings","settings":{"effortLevel":"high"}}""");
        Says("""{"type":"control_response","response":{"subtype":"success","request_id":"c"}}""");
        Says("""{"type":"system","subtype":"init","session_id":"s","permissionMode":"plan"}""");
        Says("""{"type":"system","subtype":"status","permissionMode":"acceptEdits"}""");

        var lines = Encoding.UTF8.GetString(ClaudeChatQueueAgent.StartAgainRequests(settings)).TrimEnd('\n').Split('\n')
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("request").GetRawText()).ToList();
        Assert.Equal(
        [
            """{"subtype":"initialize"}""",
            """{"subtype":"set_model","model":"opus"}""",
            """{"subtype":"apply_flag_settings","settings":{"effortLevel":"high"}}""",
            """{"subtype":"set_permission_mode","mode":"acceptEdits"}""",
        ], lines);
    }

    // ---- drain and pause ----------------------------------------------------------------------------------

    [Fact]
    public async Task AQueuedPrompt_IsWrittenByTheDaemon_AfterTheTurnEndsDone()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next one", null);
        await _queue.ApplyAsync(Chat, "add", "after that", null);
        Assert.Empty(_pipe.Prompts());

        _pipe.Result(AgentTurnOutcomes.Done);
        await Until(() => _pipe.Prompts().Count == 1, "the first queued prompt");
        Assert.Equal(["next one"], _pipe.Prompts());
        Assert.Equal(["next one"], _pipe.Recorded);
        Assert.Contains(_published, p => p.Sent?.Text == "next one");

        _pipe.Result(AgentTurnOutcomes.Done);
        await Until(() => _pipe.Prompts().Count == 2, "the second queued prompt");
        Assert.Empty(Q.Items);
    }

    [Fact]
    public void ATypedPrompt_IsNotRecordedHere_ItsWriteDoesThat()
    {
        Types(Line("""{"type":"user","message":{"role":"user","content":"typed"}}"""));
        Assert.Equal(["typed"], _agent.RecentOf(Chat).Messages);
        Assert.Empty(_pipe.Recorded);
    }

    [Fact]
    public async Task AFailedTurn_PausesTheQueue()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next", null);
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => Q.Paused == ChatQueuePauses.Failed, "the pause");
        Assert.Empty(_pipe.Prompts());
    }

    [Fact]
    public async Task InterruptAndSend_WritesTheInterrupt_AndSendsOnlyOnceTheTurnEnds_EvenWhenTheResultSaysError()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "later", null);
        await _queue.ApplyAsync(Chat, "interrupt", "now", null);
        Assert.Equal(1, _pipe.Interrupts());
        Assert.Empty(_pipe.Prompts());

        // The CLI reports an interrupted turn as an error result; the daemon asked for that end, so it is a cancel.
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Until(() => _pipe.Prompts().Count == 1, "the interrupting prompt");
        Assert.Equal(["now"], _pipe.Prompts());
        Assert.Null(Q.Paused);
        Assert.Equal(["later"], Q.Items.Select(i => (string)i["text"]!));
    }

    [Fact]
    public async Task InterruptAndSend_PausesWhenTheTurnDoesNotEndInTime()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "interrupt", "now", null);
        _time.Advance(_queue.InterruptTimeout + TimeSpan.FromSeconds(1));
        await Until(() => Q.Paused == ChatQueuePauses.InterruptTimedOut, "the interrupt timeout");
        Assert.Empty(_pipe.Prompts());
    }

    [Fact]
    public async Task StopFromTheWindow_PausesTheQueue_AndItsTurnEndIsACancel()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next", null);
        _agent.OnClientInput(Chat, Line("""{"type":"control_request","request_id":"w1","request":{"subtype":"interrupt"}}"""));
        await Until(() => Q.Paused == ChatQueuePauses.Stopped, "the Stop pause");
        _pipe.Result(AgentTurnOutcomes.Failed);
        await Task.Delay(50);
        Assert.Equal(ChatQueuePauses.Stopped, Q.Paused);
        Assert.Empty(_pipe.Prompts());
    }

    [Fact]
    public async Task APermissionPrompt_PausesOnlyIfItIsStillOpenAfterTheGrace()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next", null);

        // Answered at once (the window's auto-approve): no pause.
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.PermissionAsked, "r1"));
        Assert.True(_agent.HasPendingQuestion(Chat));
        _agent.OnClientInput(Chat, Line("""{"type":"control_response","response":{"subtype":"success","request_id":"r1"}}"""));
        Assert.False(_agent.HasPendingQuestion(Chat));
        _time.Advance(_agent.PermissionGrace + TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.Null(Q.Paused);

        // Left for the user: the queue pauses.
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.PermissionAsked, "r2"));
        _time.Advance(_agent.PermissionGrace + TimeSpan.FromSeconds(1));
        await Until(() => Q.Paused == ChatQueuePauses.Permission, "the permission pause");

        // A turn that ended took its prompt with it.
        _pipe.Result(AgentTurnOutcomes.Done);
        await Until(() => !_agent.HasPendingQuestion(Chat), "the prompt to clear");
        Assert.Empty(_pipe.Prompts());
    }

    [Fact]
    public async Task AWithdrawnPrompt_DoesNotPause()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next", null);
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.PermissionAsked, "r1"));
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.PermissionWithdrawn, "r1"));
        _time.Advance(_agent.PermissionGrace + TimeSpan.FromSeconds(1));
        _pipe.Result(AgentTurnOutcomes.Done);
        await Until(() => _pipe.Prompts().Count == 1, "the drain");
    }

    [Fact]
    public async Task TheCliExiting_PausesTheQueue_AndAPromptIsNotWrittenToAChatThatIsGone()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "next", null);
        _pipe.Live = false;
        _agent.OnExited(Chat);
        await Until(() => Q.Paused == ChatQueuePauses.Exited, "the exit pause");
        Assert.Throws<KeyNotFoundException>(() => _agent.StartTurn(Chat, "x", () => { }));
    }

    [Fact]
    public void StartTurn_RefusesWhileATurnRuns_BeforeAnythingIsAccepted()
    {
        _pipe.Begin();
        var accepted = false;
        Assert.Throws<InvalidOperationException>(() => _agent.StartTurn(Chat, "x", () => accepted = true));
        Assert.False(accepted);
    }

    [Fact]
    public async Task ARestart_DrainsTheAdoptedQueue_WhenTheInitProvesTheResume()
    {
        // The old chat's queue, left by its exit.
        _pipe.Begin();
        await _queue.ApplyAsync("old", "add", "carry on", null);
        await _queue.OnAgentExitedAsync("old");

        _agent.ExpectAdoption(Chat, "old", "conv-1");
        _pipe.Result(AgentTurnOutcomes.Done); // the new chat is idle
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.Init, "CONV-1"));
        await Until(() => _pipe.Prompts().Count == 1, "the adopted prompt");
        Assert.Equal(["carry on"], _pipe.Prompts());
        Assert.Empty(_queue.Snapshot("old").Items);
    }

    /// <summary>The real CLI sends no init before its first prompt, and here the queue holds the first prompt.</summary>
    [Theory]
    [InlineData("conv-1", null)]
    [InlineData(null, ChatQueuePauses.FreshSession)]
    public async Task ARestart_TakesTheQueue_OnTheClisFirstControlAnswer_WithoutAnInit(string? resume, string? paused)
    {
        _pipe.Begin();
        await _queue.ApplyAsync("old", "add", "carry on", null);
        await _queue.OnAgentExitedAsync("old");
        _pipe.Result(AgentTurnOutcomes.Done);

        _agent.ExpectAdoption(Chat, "old", resume);
        _agent.OnOutputFact(Chat, ClaudeStreamFacts.Read(
            """{"type":"control_response","response":{"subtype":"success","request_id":"init-1","response":{}}}"""u8)!.Value);
        await Until(() => _queue.Snapshot("old").Items.Count == 0 && (paused is null ? _pipe.Prompts().Count == 1 : Q.Paused == paused),
            "the adopted queue");
        Assert.Equal(paused is null ? ["carry on"] : [], _pipe.Prompts());

        // The init that follows the first prompt changes nothing: the queue was taken once.
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.Init, "conv-1"));
        Assert.False(_agent.AdoptionPendingFor("old"));
    }

    [Fact]
    public async Task ARestart_PausesTheAdoptedQueue_WhenTheCliStartedAFreshConversation()
    {
        _pipe.Begin();
        await _queue.ApplyAsync("old", "add", "carry on", null);
        await _queue.OnAgentExitedAsync("old");
        _pipe.Result(AgentTurnOutcomes.Done);

        _agent.ExpectAdoption(Chat, "old", "conv-1");
        _agent.OnOutputFact(Chat, new ClaudeFact(ClaudeFactKind.Init, "something-else"));
        await Until(() => Q.Paused == ChatQueuePauses.FreshSession, "the fresh-conversation pause");
        Assert.Empty(_pipe.Prompts());
    }

    [Fact]
    public async Task AWriteThatFailsAfterAcceptance_CountsAsDelivered_NeverResentByItself()
    {
        _pipe.Begin();
        await _queue.ApplyAsync(Chat, "add", "once", null);
        _pipe.FailWrites = true;
        _pipe.Result(AgentTurnOutcomes.Done);
        await Until(() => Q.Items.Count == 0, "the item to leave the queue");
        Assert.Contains(_published, p => p.Sent?.Text == "once");
    }
}
