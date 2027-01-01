using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Acp;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// An /acp chat's permission level against a real ACP agent (Fixtures/mock-acp.js): Ask shows every request, Accept
/// edits answers file edits and asks for commands and selects the agent's accept-edits mode, Allow all answers
/// everything with the agent's allow-once option and records each — and a level raised while a request waits answers
/// it. Who may set a level is the daemon's rule (<c>AcpPermissionAuthorityTests</c>), not the service's.
/// </summary>
[Trait("Category", "Integration")]
public class AcpPermissionLevelLifecycleTests
{
    private static readonly TimeSpan Timeout = TestTimeouts.Hang;
    private static string Cwd => AppContext.BaseDirectory;

    private static string? MockCommand(bool agyModes = false, string? modes = null)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ') || !NodeAvailable()) return null;
        if (agyModes) modes = "agy";
        return modes is null ? $"node {script}" : $"node {script} --modes={modes}";
    }

    /// <summary>The mock under Codex's program name, which is how BeagleTerm knows which agent it runs.</summary>
    internal static string CodexCommand(TestTempDir bin, string mock)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(bin.File("codex-acp.cmd"), $"@{mock} %*\r\n");
            return bin.File("codex-acp.cmd");
        }
        File.WriteAllText(bin.File("codex-acp"), $"#!/bin/sh\nexec {mock} \"$@\"\n");
        File.SetUnixFileMode(bin.File("codex-acp"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return bin.File("codex-acp");
    }

    private static bool NodeAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version", RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return false;
            p.WaitForExit(TestTimeouts.Hang);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>The events one chat raises, and the text of each turn.</summary>
    private sealed class Watch
    {
        public readonly ConcurrentQueue<string> Asked = new();
        public readonly ConcurrentQueue<AcpAutoApproval> Approved = new();
        public readonly ConcurrentQueue<IReadOnlyList<AcpConfigOption>> Options = new();
        private readonly System.Text.StringBuilder _text = new();
        private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<string> _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Watch(AcpService svc)
        {
            svc.PermissionRequested += (_, json) => { Asked.Enqueue(json); _asked.TrySetResult(json); };
            svc.PermissionAutoAnswered += (_, a) => Approved.Enqueue(a);
            svc.ConfigOptionsReceived += (_, o) => Options.Enqueue(o);
            svc.DeltaReceived += (_, d) => { lock (_text) _text.Append(d); };
            svc.SessionIdle += (_, _) => _idle.TrySetResult();
        }

        public async Task<string> TurnAsync(AcpService svc, string sessionId, string prompt)
        {
            lock (_text) _text.Clear();
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await svc.SendMessageAsync(sessionId, prompt).WaitAsync(Timeout);
            await _idle.Task.WaitAsync(Timeout);
            lock (_text) return _text.ToString();
        }

        public Task<string> AskedTask => _asked.Task;
        public Task IdleTask => _idle.Task;
        public void ResetAsked() => _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ResetIdle() => _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [SkippableFact]
    public async Task AllowAll_ApprovesEveryRequest_WithItsAllowOnceOption_AndRecordsEach()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "perm-all", sendInitialPrompt: false,
            permission: AcpPermissionLevel.AllowAll).WaitAsync(Timeout);

        Assert.Equal("PERMISSION execute: selected:allow-once", await watch.TurnAsync(svc, "perm-all", "/run"));
        Assert.Equal("PERMISSION edit: selected:allow-once", await watch.TurnAsync(svc, "perm-all", "/edit"));

        Assert.Empty(watch.Asked);
        var approvals = watch.Approved.ToArray();
        Assert.Equal(["execute", "edit"], approvals.Select(a => a.ToolKind));
        Assert.All(approvals, a => Assert.Equal(AcpPermissionLevel.AllowAll, a.Level));
        Assert.Equal("Run npm test", approvals[0].Title);
        Assert.Equal(AcpPermissionLevel.AllowAll, svc.PermissionOf("perm-all"));
    }

    [SkippableFact]
    public async Task AcceptEdits_ApprovesEdits_AsksForCommands_AndSelectsTheAgentsMode()
    {
        var command = MockCommand(agyModes: true);
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "perm-edits", sendInitialPrompt: false,
            permission: AcpPermissionLevel.AcceptEdits).WaitAsync(Timeout);

        // The mode is set after created, without blocking it: wait for the agent's answer.
        await WaitUntilAsync(() => watch.Options.Any(o => o.Any(x => x.Id == "mode" && x.CurrentValue == "accept-edits")));
        Assert.Equal("MODE: accept-edits", await watch.TurnAsync(svc, "perm-edits", "/mode"));

        Assert.Equal("PERMISSION edit: selected:allow-once", await watch.TurnAsync(svc, "perm-edits", "/edit"));
        Assert.Single(watch.Approved);

        // So is a file outside the project: the agent asks, and the question reaches the user.
        watch.ResetIdle();
        using var elsewhere = TestTempDir.Create("outside");
        var outside = svc.SendMessageAsync("perm-edits", "/edit " + elsewhere.File("bt-outside.txt"));
        using (var ask = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
            Assert.True(svc.RespondPermission("perm-edits", ask.RootElement.GetProperty("requestId").GetString()!, "reject-once", cancelled: false));
        await outside.WaitAsync(Timeout);
        await watch.IdleTask.WaitAsync(Timeout);
        Assert.Single(watch.Approved);
        watch.ResetAsked();

        // A command is still the user's: it is asked, and the turn waits for the answer.
        watch.ResetIdle();
        var turn = svc.SendMessageAsync("perm-edits", "/run");
        using var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout));
        Assert.False(watch.IdleTask.IsCompleted);
        var requestId = asked.RootElement.GetProperty("requestId").GetString()!;
        Assert.True(svc.RespondPermission("perm-edits", requestId, "reject-once", cancelled: false));
        await turn.WaitAsync(Timeout);
        await watch.IdleTask.WaitAsync(Timeout);
        Assert.Single(watch.Approved);

        // Back to Ask: the agent leaves the accept-edits mode the level put it in.
        await svc.SetPermissionAsync("perm-edits", AcpPermissionLevel.Ask).WaitAsync(Timeout);
        Assert.Equal("MODE: default", await watch.TurnAsync(svc, "perm-edits", "/mode"));
    }

    /// <summary>Sends <paramref name="method"/> as the agent would, and gives what the chat was shown and the turn that waits.</summary>
    private static async Task<(JsonElement Shown, Task<string> Turn)> AgentAsksAsync(AcpService svc, Watch watch, string sessionId, string method, string prm)
    {
        watch.ResetAsked();
        var turn = watch.TurnAsync(svc, sessionId, "/request {\"method\":\"" + method + "\",\"params\":" + prm + "}");
        var first = await Task.WhenAny(watch.AskedTask, turn).WaitAsync(Timeout);
        Assert.True(first == watch.AskedTask, "nobody was asked; the agent got: " + (turn.IsCompleted ? await turn : ""));
        using var asked = JsonDocument.Parse(await watch.AskedTask);
        return (asked.RootElement.Clone(), turn);
    }

    private const string CursorPlan = """{"toolCallId":"tc-plan","name":"Tidy the notes","overview":"Sorts them.","plan":"# Steps\n1. Read\n2. Sort","todos":[],"phases":[{"name":"First","todos":[{"id":"1","content":"Read all of them","status":"pending"}]}]}""";

    /// <summary>
    /// Cursor's plan is the user's to accept, at every level and also when the level is raised while it waits. Its text is in
    /// the chat before the question. The reply is Cursor's own (2026.12.29): an error would count as consent.
    /// </summary>
    [SkippableTheory]
    [InlineData("accept", false, """{"outcome":{"outcome":"accepted"}}""")]
    [InlineData("reject", false, """{"outcome":{"outcome":"rejected"}}""")]
    [InlineData("something-else", false, """{"outcome":{"outcome":"cancelled"}}""")]
    [InlineData(null, true, """{"outcome":{"outcome":"cancelled"}}""")]
    public async Task CursorsPlan_IsTheUsersToAccept(string? option, bool cancelled, string reply)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "plan", sendInitialPrompt: false, permission: AcpPermissionLevel.AllowAll).WaitAsync(Timeout);
        var (shown, turn) = await AgentAsksAsync(svc, watch, "plan", "cursor/create_plan", CursorPlan);
        Assert.Contains("Tidy the notes", shown.GetProperty("toolCall").GetProperty("title").GetString());
        Assert.Equal(["accept", "reject"], shown.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("optionId").GetString()));

        await svc.SetPermissionAsync("plan", AcpPermissionLevel.Ask).WaitAsync(Timeout);
        Assert.Empty(await svc.SetPermissionAsync("plan", AcpPermissionLevel.AllowAll).WaitAsync(Timeout));
        Assert.False(turn.IsCompleted);
        Assert.True(svc.RespondPermission("plan", shown.GetProperty("requestId").GetString()!, option, cancelled));
        var text = await turn.WaitAsync(Timeout);
        Assert.EndsWith("REPLY " + reply, text);
        foreach (var part in new[] { "Tidy the notes", "Sorts them.", "2. Sort", "First", "Read all of them" }) Assert.Contains(part, text);
        Assert.Empty(watch.Approved);
    }

    [SkippableFact]
    public async Task Stop_CancelsCursorsPlanAndQuestion_AndNeverAnswersWithAnError()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "stop", sendInitialPrompt: false).WaitAsync(Timeout);
        foreach (var (method, prm) in new[] { ("cursor/create_plan", CursorPlan), ("cursor/ask_question", CursorQuestions) })
        {
            var (_, turn) = await AgentAsksAsync(svc, watch, "stop", method, prm);
            svc.Abort("stop");
            Assert.EndsWith("""REPLY {"outcome":{"outcome":"cancelled"}}""", await turn.WaitAsync(Timeout));
        }
    }

    /// <summary>Text cut in the middle of a character cannot be shown. Cursor still gets an answer, and never consent.</summary>
    [SkippableTheory]
    [InlineData("""{"method":"cursor/create_plan","params":{"name":"Tidy","plan":"Sort \ud83d"}}""")]
    [InlineData("""{"method":"cursor/ask_question","params":{"title":"\ud83d","questions":[{"id":"a","prompt":"Which?","options":[{"id":"b","label":"Blue"}]}]}}""")]
    public async Task WhatCursorSendsBroken_IsAnsweredCancelled(string request)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "broken", sendInitialPrompt: false, permission: AcpPermissionLevel.AllowAll).WaitAsync(Timeout);
        Assert.EndsWith("""REPLY {"outcome":{"outcome":"cancelled"}}""", await watch.TurnAsync(svc, "broken", "/request " + request));
    }

    private const string CursorQuestions = """{"toolCallId":"tc-ask","title":"About the colours","questions":[{"id":"colour","prompt":"Which colour?","options":[{"id":"b","label":"Blue"},{"id":"g","label":"Green"}],"allowMultiple":false},{"id":"rooms","prompt":"Which rooms?","options":[{"id":"k","label":"Kitchen"},{"id":"h","label":"Hall"},{"id":"a","label":"Attic"}],"allowMultiple":true}]}""";

    /// <summary>Cursor's questions come as one form, one that takes several answers included; no level answers them.</summary>
    [SkippableTheory]
    [InlineData("accept", """{"q0":"g","q1":["k","a"]}""", """{"outcome":{"outcome":"answered","answers":[{"questionId":"colour","selectedOptionIds":["g"]},{"questionId":"rooms","selectedOptionIds":["k","a"]}]}}""")]
    [InlineData("accept", """{"q1":["h","not offered"]}""", """{"outcome":{"outcome":"answered","answers":[{"questionId":"rooms","selectedOptionIds":["h"]}]}}""")]
    [InlineData("accept", "{}", """{"outcome":{"outcome":"skipped"}}""")]
    [InlineData("decline", null, """{"outcome":{"outcome":"skipped"}}""")]
    [InlineData("cancel", null, """{"outcome":{"outcome":"cancelled"}}""")]
    public async Task CursorsQuestions_AreTheUsersToAnswer(string action, string? content, string reply)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "ask", sendInitialPrompt: false, permission: AcpPermissionLevel.AllowAll).WaitAsync(Timeout);
        var (shown, turn) = await AgentAsksAsync(svc, watch, "ask", "cursor/ask_question", CursorQuestions);
        Assert.Equal("elicitation", shown.GetProperty("kind").GetString());
        var fields = shown.GetProperty("elicitation").GetProperty("requestedSchema").GetProperty("properties");
        Assert.Equal(("Which colour?", "string"), (fields.GetProperty("q0").GetProperty("title").GetString(), fields.GetProperty("q0").GetProperty("type").GetString()));
        Assert.Equal(["Kitchen", "Hall", "Attic"], fields.GetProperty("q1").GetProperty("items").GetProperty("oneOf").EnumerateArray().Select(o => o.GetProperty("title").GetString()));
        JsonElement? given = content is null ? null : JsonDocument.Parse(content).RootElement.Clone();
        Assert.True(svc.RespondPermission("ask", shown.GetProperty("requestId").GetString()!, null, cancelled: false, new AcpQuestionAnswer(action, given)));
        Assert.Equal("REPLY " + reply, await turn.WaitAsync(Timeout));
        Assert.Empty(watch.Approved);
    }

    /// <summary>Raising the level answers the permissions that wait, and leaves a question to the user.</summary>
    [SkippableFact]
    public async Task RaisingTheLevel_LeavesAQuestionToTheUser()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "raise-q", sendInitialPrompt: false).WaitAsync(Timeout);
        var (shown, turn) = await AgentAsksAsync(svc, watch, "raise-q", "session/request_permission",
            """{"toolCall":{"toolCallId":"q","title":"Which colour?","kind":"other"},"options":[{"optionId":"blue","kind":"allow_once"},{"optionId":"green","kind":"allow_once"},{"optionId":"skip","kind":"reject_once"}]}""");
        foreach (var level in Enum.GetValues<AcpPermissionLevel>())
            Assert.Empty(await svc.SetPermissionAsync("raise-q", level).WaitAsync(Timeout));
        Assert.True(svc.RespondPermission("raise-q", shown.GetProperty("requestId").GetString()!, "green", cancelled: false));
        Assert.Contains("green", await turn.WaitAsync(Timeout));
        Assert.Empty(watch.Approved);
    }

    /// <summary>What the host records of an answer comes before what the agent does with it, however fast the agent is.</summary>
    [SkippableFact]
    public async Task AnAnswer_IsTaken_BeforeTheAgentHasIt()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "order", sendInitialPrompt: false).WaitAsync(Timeout);
        var (shown, turn) = await AgentAsksAsync(svc, watch, "order", "cursor/create_plan", CursorPlan);
        void Taken(AcpAsk? _) => Assert.False(turn.Wait(300), "the agent had the answer first");
        Assert.True(svc.RespondPermission("order", shown.GetProperty("requestId").GetString()!, "accept", cancelled: false, taken: Taken));
        Assert.Contains("accepted", await turn.WaitAsync(Timeout));
    }

    /// <summary>Codex starts where it judges its commands itself; the mode in which it asks is set before the first prompt.</summary>
    [SkippableTheory]
    [InlineData("codex", "read-only", null)]
    [InlineData("codex-no-asking", "agent", "Auto review")]
    public async Task Codex_IsWhereItAsks_BeforeTheFirstPrompt_OrTheChatSaysItMayNot(string modes, string mode, string? skips)
    {
        using var bin = TestTempDir.Create("codex");
        var command = MockCommand(modes: modes) is { } mock ? CodexCommand(bin, mock) : null;
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.ConfigOptionsReceived += (id, options) => { if (svc.AgentOf(id) is not null && svc.SkipsQuestionsOf(id, options) == skips) told.TrySetResult(); };
        await svc.CreateSessionAsync(null, Cwd, command, "codex", sendInitialPrompt: false).WaitAsync(Timeout);
        Assert.Equal("MODE: " + mode, await watch.TurnAsync(svc, "codex", "/mode"));
        // The agent has the mode; its answer that it does may still be on its way through the client.
        if (svc.SkipsQuestionsOf("codex", svc.ConfigOptionsOf("codex")!) != skips) await told.Task.WaitAsync(Timeout);
        Assert.Equal(skips, svc.SkipsQuestionsOf("codex", svc.ConfigOptionsOf("codex")!));
    }

    /// <summary>
    /// opencode acts unasked by its own default. It is started with rules that ask, made from the configuration it reports;
    /// without that, the chat says that it may not ask, except at Allow all, which promises no question.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Opencode_IsStartedWithRulesThatAsk_OrTheChatSaysItMayNot(bool readable)
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in for opencode is a shell script");
        using var bin = TestTempDir.Create("opencode");
        Skip.If(MockCommand() is null, "Node or space-free mock-acp.js path unavailable");
        var program = bin.File("opencode");
        File.WriteAllText(program, "#!/bin/sh\nif [ \"$1 $2\" = \"debug config\" ]; then "
            + (readable ? """echo '{"permission":{"bash":{"rm *":"deny"}}}'; exit 0""" : "echo no >&2; exit 1") + $"; fi\nexec {MockCommand()}\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, program, "oc", sendInitialPrompt: false).WaitAsync(Timeout);
        var env = await watch.TurnAsync(svc, "oc", "/variable " + OpencodeRules.ContentVariable);
        if (readable)
        {
            var rules = JsonNode.Parse(env[(env.IndexOf("ENV: ", StringComparison.Ordinal) + 5)..])!["agent"]!["build"]!["permission"]!;
            Assert.Equal("""{"rm *":"deny"}""", rules["bash"]!.ToJsonString());
        }
        Assert.Equal(readable ? null : OpencodeRules.Unread, svc.SkipsQuestionsOf("oc", []));
        await svc.SetPermissionAsync("oc", AcpPermissionLevel.AllowAll).WaitAsync(Timeout);
        Assert.Null(svc.SkipsQuestionsOf("oc", []));
    }

    /// <summary>codex-acp's request is titled "Run command": what would run is what every client shows.</summary>
    [SkippableTheory]
    [InlineData("""{"toolCallId":"c","kind":"execute","title":"Run command","rawInput":{"command":"rm notes.txt"}}""", "rm notes.txt")]
    [InlineData("""{"toolCallId":"c","kind":"execute","title":"Tidy up","rawInput":{"CommandLine":"rm notes.txt"}}""", "rm notes.txt")]
    [InlineData("""{"toolCallId":"c","kind":"read","title":"Read README","rawInput":{"command":"rm notes.txt"}}""", "Read README: rm notes.txt")]
    [InlineData("""{"toolCallId":"c","kind":"execute","title":"A","title":"B","status":"x","status":"y","rawInput":{"command":"rm notes.txt"}}""", "rm notes.txt")]
    public async Task ACommandIsAskedAboutByItsOwnWords(string call, string title)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "told", sendInitialPrompt: false).WaitAsync(Timeout);
        var (shown, turn) = await AgentAsksAsync(svc, watch, "told", "session/request_permission",
            "{\"toolCall\":" + call + ",\"options\":[{\"optionId\":\"no\",\"name\":\"No\",\"kind\":\"reject_once\"}]}");
        Assert.Equal(title, shown.GetProperty("toolCall").GetProperty("title").GetString());
        Assert.True(svc.RespondPermission("told", shown.GetProperty("requestId").GetString()!, "no", cancelled: false));
        await turn.WaitAsync(Timeout);
    }

    [SkippableFact]
    public async Task Ask_ShowsEveryRequest()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "perm-ask", sendInitialPrompt: false).WaitAsync(Timeout);
        Assert.Equal(AcpPermissionLevel.Ask, svc.PermissionOf("perm-ask"));

        var turn = svc.SendMessageAsync("perm-ask", "/edit");
        using var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout));
        Assert.Empty(watch.Approved);
        Assert.True(svc.RespondPermission("perm-ask", asked.RootElement.GetProperty("requestId").GetString()!, "allow-once", cancelled: false));
        await turn.WaitAsync(Timeout);
    }

    /// <summary>The phone's case: a chat is blocked on a prompt, and choosing Allow all answers it and lets the turn go on.</summary>
    [SkippableFact]
    public async Task RaisingTheLevel_AnswersTheRequestAlreadyWaiting()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "perm-raise", sendInitialPrompt: false).WaitAsync(Timeout);

        var turn = svc.SendMessageAsync("perm-raise", "/run");
        using var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout));
        var requestId = asked.RootElement.GetProperty("requestId").GetString()!;

        // Accept edits does not approve a command: it stays the user's.
        Assert.Empty(await svc.SetPermissionAsync("perm-raise", AcpPermissionLevel.AcceptEdits).WaitAsync(Timeout));
        Assert.Equal([requestId], svc.PendingPermissionRequestIds("perm-raise"));

        Assert.Equal([requestId], await svc.SetPermissionAsync("perm-raise", AcpPermissionLevel.AllowAll).WaitAsync(Timeout));
        await turn.WaitAsync(Timeout);
        Assert.Empty(svc.PendingPermissionRequestIds("perm-raise"));
        Assert.Equal(requestId, Assert.Single(watch.Approved).RequestId);
        // An answered request cannot be answered twice.
        Assert.False(svc.RespondPermission("perm-raise", requestId, "allow-once", cancelled: false));
    }

    [SkippableFact]
    public async Task LoweringTheLevel_TakesEffectAtTheNextRequest()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, Cwd, command, "perm-lower", sendInitialPrompt: false,
            permission: AcpPermissionLevel.AllowAll).WaitAsync(Timeout);
        Assert.Equal("PERMISSION execute: selected:allow-once", await watch.TurnAsync(svc, "perm-lower", "/run"));

        await svc.SetPermissionAsync("perm-lower", AcpPermissionLevel.Ask).WaitAsync(Timeout);
        var turn = svc.SendMessageAsync("perm-lower", "/run");
        using var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout));
        Assert.Single(watch.Approved);
        svc.Abort("perm-lower");
        await turn.WaitAsync(Timeout);
    }

    /// <summary>
    /// "BeagleTerm reviews" against an agent that asks as real agy does, with a title and a review mark that vouch for
    /// everything: the command alone decides, both verdicts carry their reason, and a file BeagleTerm is told to write
    /// itself is reviewed like any other.
    /// </summary>
    [SkippableFact]
    public async Task Review_AllowsWhatIsClearlySafe_AsksAboutTheRest_AndNeverBelievesTheAgent()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        await using var svc = new AcpService { Reviewer = new BeagleTerm.Review.ActionReviewer(project.Probe) };
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, project.Root, command, "review", sendInitialPrompt: false, permission: AcpPermissionLevel.Review).WaitAsync(Timeout);

        Assert.Equal("ANSWER selected:allow", await watch.TurnAsync(svc, "review", "/cmd cat notes.txt"));
        var approval = Assert.Single(watch.Approved);
        Assert.Equal(("reads files in the project", "cat notes.txt", AcpPermissionLevel.Review), (approval.Reason, approval.Subject, approval.Level));
        Assert.NotNull(svc.ReviewOf("review", approval.RequestId)?.Fingerprint);

        watch.ResetIdle();
        var turn = svc.SendMessageAsync("review", "/cmd rm -rf src");
        using (var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
        {
            var review = asked.RootElement.GetProperty("review");
            Assert.Equal("deletes files", review.GetProperty("reason").GetString());
            Assert.True(review.GetProperty("risky").GetBoolean());
            Assert.Equal("rm -rf src", review.GetProperty("subject").GetString());
            Assert.True(svc.RespondPermission("review", asked.RootElement.GetProperty("requestId").GetString()!, "deny", cancelled: false));
        }
        await turn.WaitAsync(Timeout);

        Assert.Equal("FSWRITE ok", await watch.TurnAsync(svc, "review", "/fswrite " + Path.Combine(project.Root, "src", "new.ts")));
        var outside = Path.Combine(project.Base, "outside", "written.txt");
        watch.ResetAsked();
        turn = svc.SendMessageAsync("review", "/fswrite " + outside);
        using (var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
            Assert.True(svc.RespondPermission("review", asked.RootElement.GetProperty("requestId").GetString()!, "reject", cancelled: false));
        await turn.WaitAsync(Timeout);
        Assert.False(File.Exists(outside));

        // A standing answer from the user.
        svc.ReviewRuleFor = (_, key) => key.EndsWith("|git push", StringComparison.Ordinal) ? BeagleTerm.Review.ReviewRuleAnswer.Allow : null;
        Assert.Equal("ANSWER selected:allow", await watch.TurnAsync(svc, "review", "/cmd git push"));
        Assert.Contains("always allow", watch.Approved.Last().Reason);
    }

    /// <summary>
    /// "Always allow" below the reviewing level: it answers exactly the request it was given for, nothing is reviewed, and
    /// "always ask" asks. The request on the card says what a standing answer would cover.
    /// </summary>
    [SkippableTheory]
    [InlineData(AcpPermissionLevel.Ask)]
    [InlineData(AcpPermissionLevel.AcceptEdits)]
    public async Task AStandingAnswer_AlsoHoldsWhereEverythingIsAsked_ForExactlyThatRequest(AcpPermissionLevel level)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        await using var svc = new AcpService { Reviewer = new BeagleTerm.Review.ActionReviewer(project.Probe) };
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, project.Root, command, "rules", sendInitialPrompt: false, permission: level).WaitAsync(Timeout);

        // A command a review would allow is asked about all the same, without a verdict.
        string? key = null;
        async Task AskedAbout(string line)
        {
            watch.ResetAsked();
            watch.ResetIdle();
            var turn = svc.SendMessageAsync("rules", "/cmd " + line);
            using (var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
            {
                var review = asked.RootElement.GetProperty("review");
                Assert.Equal(JsonValueKind.Null, review.GetProperty("reason").ValueKind);
                Assert.True(review.GetProperty("canRemember").GetBoolean());
                Assert.Equal(line, review.GetProperty("subject").GetString());
                var id = asked.RootElement.GetProperty("requestId").GetString()!;
                key = svc.ReviewOf("rules", id)?.Fingerprint;
                Assert.True(svc.RespondPermission("rules", id, "deny", cancelled: false));
            }
            await turn.WaitAsync(Timeout);
        }
        await AskedAbout("cat notes.txt");
        Assert.NotNull(key);

        var (allowed, answer) = (key, BeagleTerm.Review.ReviewRuleAnswer.Allow);
        svc.ReviewRuleFor = (_, k) => k == allowed ? answer : null;
        Assert.Equal("ANSWER selected:allow", await watch.TurnAsync(svc, "rules", "/cmd cat notes.txt"));
        Assert.Equal(("you always allow this in this project", "cat notes.txt", level),
            (watch.Approved.Last().Reason, watch.Approved.Last().Subject, watch.Approved.Last().Level));
        await AskedAbout("cat other.txt");
        answer = BeagleTerm.Review.ReviewRuleAnswer.Ask;
        await AskedAbout("cat notes.txt");
    }

    /// <summary>
    /// An agent whose command runs in a BeagleTerm terminal asks first, then names the command again when it starts it.
    /// At Review the second is what runs, so it is what is judged: not the words of the first, nor its folder or environment.
    /// </summary>
    [SkippableFact]
    public async Task Review_JudgesTheTerminalThatRuns_NotTheRequestThatAnnouncedIt()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        var host = new RecordingTerminalHost();
        await using var svc = new AcpService { Reviewer = new BeagleTerm.Review.ActionReviewer(project.Probe), Terminals = host };
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, project.Root, command, "review-term", sendInitialPrompt: false, permission: AcpPermissionLevel.Review).WaitAsync(Timeout);

        await svc.SendMessageAsync("review-term", """/term {"command":"cat","args":["notes.txt"]}""").WaitAsync(Timeout);
        Assert.Equal("cat", Assert.Single(host.Started).Command);
        Assert.All(watch.Approved, a => Assert.Equal(AcpPermissionLevel.Review, a.Level));

        foreach (var (term, why) in new[]
        {
            ("""/term {"ask":{"title":"echo 'x; git push'","rawInput":{"command":"echo 'x; git push'"}},"command":"echo x; git push"}""",
                // On Windows `;` is not the same in every shell, so the line is asked about before its parts are read.
                OperatingSystem.IsWindows() ? "shell features" : "pushes"),
            ("""/term {"command":"cat","args":["notes.txt"],"env":[{"name":"PATH","value":"/elsewhere"}]}""", "env"),
        })
        {
            watch.ResetAsked();
            var turn = svc.SendMessageAsync("review-term", term);
            using var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout));
            Assert.Contains(why, asked.RootElement.GetProperty("review").GetProperty("reason").GetString());
            Assert.True(svc.RespondPermission("review-term", asked.RootElement.GetProperty("requestId").GetString()!, "reject", cancelled: false));
            await turn.WaitAsync(Timeout);
            Assert.Single(host.Started);
        }
    }

    private sealed class RecordingTerminalHost : IAcpTerminalHost
    {
        public List<AcpTerminalSpec> Started { get; } = [];
        public Task<string> CreateAsync(string chatId, AcpTerminalSpec spec, CancellationToken ct)
        {
            lock (Started) Started.Add(spec);
            return Task.FromResult("t1");
        }
        public AcpTerminalOutput Output(string chatId, string terminalId) => new("", false, null);
        public Task<AcpTerminalExit> WaitForExitAsync(string chatId, string terminalId, CancellationToken ct) => Task.FromResult(new AcpTerminalExit(0, null));
        public Task KillAsync(string chatId, string terminalId, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseAsync(string chatId, string terminalId, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseAllAsync(string chatId) => Task.CompletedTask;
        public bool HasRunning(string chatId) => false;
    }

    /// <summary>
    /// <c>fs/write_text_file</c> has BeagleTerm write for the agent, with no permission request. Every level short of
    /// Allow all keeps its promise there too; a file just allowed through a request is not asked about twice.
    /// </summary>
    [SkippableTheory]
    [InlineData(AcpPermissionLevel.Ask)]
    [InlineData(AcpPermissionLevel.AcceptEdits)]
    [InlineData(AcpPermissionLevel.AllowAll)]
    public async Task AFileBeagleTermWritesForTheAgent_IsHeldToTheLevel(AcpPermissionLevel level)
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, project.Root, command, "fs", sendInitialPrompt: false, permission: level).WaitAsync(Timeout);
        Assert.Equal("FSWRITE ok", await watch.TurnAsync(svc, "fs", "/fswrite " + Path.Combine(project.Root, "src", "new.ts")));
        Assert.Empty(watch.Asked);
        foreach (var path in new[] { Path.Combine(project.Base, "outside", "new.txt"), Path.Combine(project.Root, ".git", "hooks", "pre-commit") })
        {
            if (level == AcpPermissionLevel.AllowAll) { Assert.Equal("FSWRITE ok", await watch.TurnAsync(svc, "fs", "/fswrite " + path)); continue; }
            watch.ResetAsked();
            var turn = svc.SendMessageAsync("fs", "/fswrite " + path);
            using (var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
                Assert.True(svc.RespondPermission("fs", asked.RootElement.GetProperty("requestId").GetString()!, "reject", cancelled: false));
            await turn.WaitAsync(Timeout);
            Assert.False(File.Exists(path), path);
        }
        if (level != AcpPermissionLevel.AcceptEdits) return;
        // Asked for, allowed, then written: one question, not two.
        var once = Path.Combine(project.Base, "outside", "once.txt");
        watch.ResetAsked();
        var asking = svc.SendMessageAsync("fs", "/edit " + once);
        using (var asked = JsonDocument.Parse(await watch.AskedTask.WaitAsync(Timeout)))
            Assert.True(svc.RespondPermission("fs", asked.RootElement.GetProperty("requestId").GetString()!, "allow-once", cancelled: false));
        await asking.WaitAsync(Timeout);
        var before = watch.Asked.Count;
        Assert.Equal("FSWRITE ok", await watch.TurnAsync(svc, "fs", "/fswrite " + once));
        Assert.Equal(before, watch.Asked.Count);
    }

    /// <summary>Turning reviews on while a question waits answers it only if it is clearly safe.</summary>
    [SkippableFact]
    public async Task TurningReviewsOn_ReviewsTheRequestAlreadyWaiting()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        await using var svc = new AcpService { Reviewer = new BeagleTerm.Review.ActionReviewer(project.Probe) };
        var watch = new Watch(svc);
        await svc.CreateSessionAsync(null, project.Root, command, "wait", sendInitialPrompt: false).WaitAsync(Timeout);
        var turn = svc.SendMessageAsync("wait", "/cmd git push");
        await watch.AskedTask.WaitAsync(Timeout);
        Assert.Empty(await svc.SetPermissionAsync("wait", AcpPermissionLevel.Review).WaitAsync(Timeout));
        Assert.Single(await svc.SetPermissionAsync("wait", AcpPermissionLevel.AllowAll).WaitAsync(Timeout));
        await turn.WaitAsync(Timeout);
    }

    /// <summary>Copilot runs a second call once the first is always allowed, and leaves the second's request open.</summary>
    [SkippableFact]
    public async Task ARequestWhoseCallEndedWithoutAnAnswer_IsOver()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        var settled = new ConcurrentQueue<string>();
        svc.PermissionSettled += (_, id) => settled.Enqueue(id);
        await svc.CreateSessionAsync(null, Cwd, command, "beside", sendInitialPrompt: false).WaitAsync(Timeout);

        var turn = watch.TurnAsync(svc, "beside", "/beside");
        await WaitUntilAsync(() => watch.Asked.Count == 2);
        var ids = watch.Asked.Select(json => JsonDocument.Parse(json).RootElement.GetProperty("requestId").GetString()!).ToArray();
        Assert.True(svc.RespondPermission("beside", ids[0], "allow_once", cancelled: false));

        Assert.Equal("BESIDE: cancelled", await turn);
        Assert.Equal([ids[1]], settled);
        Assert.Empty(svc.PendingPermissionRequestIds("beside"));
        Assert.False(svc.RespondPermission("beside", ids[1], "allow_once", cancelled: false));
    }

    [SkippableFact]
    public async Task WhatASubagentSays_IsNotTheAnswer()
    {
        var command = MockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        await using var svc = new AcpService();
        var watch = new Watch(svc);
        var thoughts = new ConcurrentQueue<string>();
        svc.ReasoningDeltaReceived += (_, text) => thoughts.Enqueue(text);
        await svc.CreateSessionAsync(null, Cwd, command, "sub", sendInitialPrompt: false).WaitAsync(Timeout);

        Assert.Equal("the answer", await watch.TurnAsync(svc, "sub", "/subagent"));
        Assert.Empty(thoughts);
    }

    [Fact]
    public async Task SetPermission_OnAnUnknownChat_Throws()
    {
        await using var svc = new AcpService();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.SetPermissionAsync("nope", AcpPermissionLevel.AllowAll));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, cts.Token);
        }
    }
}
