using System.Diagnostics;
using System.Reflection;
using BeagleTerm.Acp;
using BeagleTerm.Agents;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// End-to-end lifecycle tests for <see cref="AcpService"/> driven against a mock
/// ACP agent (Fixtures/mock-acp.js) that speaks real ACP JSON-RPC over stdio.
/// This exercises the handshake (initialize + session/new), prompt streaming
/// (agent_message_chunk -> DeltaReceived), turn completion (SessionIdle) and
/// process exit (SessionExited) — the paths ResolveAgentCommand parse tests
/// cannot reach. Gated on Node being available (SkippableFact).
/// </summary>
[Trait("Category", "Integration")]
public class AcpServiceLifecycleTests
{
    private readonly ITestOutputHelper _output;
    public AcpServiceLifecycleTests(ITestOutputHelper output) => _output = output;
    // Every await is bounded: the ACP handshake (initialize/session/new) and
    // prompt use no internal timeout, so a stalled agent must surface as a test
    // TimeoutException rather than hanging the whole test run.
    private static readonly TimeSpan Timeout = TestTimeouts.Hang;

    /// <summary>
    /// Every one of these used to pass <c>cwd: null</c> and let the service substitute the test
    /// process's own directory. The service now refuses that — a caller names the directory its
    /// agent runs in — so the tests name one too, which is also what makes them independent of
    /// wherever the runner happens to have been started.
    /// </summary>
    private static string Cwd => AppContext.BaseDirectory;

    private static string MockAcpScript =>
        Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));

    /// <summary>
    /// The command spec AcpService splits on spaces, so the script path must not
    /// contain a space. Returns null (skip) when Node is missing or the path has
    /// a space we cannot pass through ResolveAgentCommand's whitespace split.
    /// </summary>
    private static string? ResolveMockCommand()
    {
        var script = MockAcpScript;
        if (!File.Exists(script) || script.Contains(' ')) return null;
        if (!NodeAvailable()) return null;
        return $"node {script}";
    }

    private static bool NodeAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return false;
            p.WaitForExit(5000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [SkippableFact]
    public async Task CreateSession_CompletesHandshake_AndFiresSessionCreated()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var created = new TaskCompletionSource();
        svc.SessionCreated += _ => created.TrySetResult();

        var returned = await svc.CreateSessionAsync(
            initialPrompt: null, cwd: Cwd, command: command, sessionId: "acp-1",
            sendInitialPrompt: false).WaitAsync(Timeout);

        Assert.Equal("acp-1", returned);
        await created.Task.WaitAsync(Timeout);
        Assert.True(svc.HasSession("acp-1"));
    }

    /// <summary>
    /// A binary that starts and never speaks ACP used to leave the create pending for the life of
    /// the daemon, with the process running. The handshake is bounded on silence, the process is
    /// stopped, and the failure is one the user can read.
    /// </summary>
    [Fact]
    public async Task CreateSession_AgentThatNeverAnswers_FailsTheHandshakeAndStopsTheProcess()
    {
        // Runs for 30s and never answers a request; its output (if any) is not JSON-RPC.
        var silent = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1" : "sleep 30";
        await using var svc = new AcpService { HandshakeSilenceTimeout = TimeSpan.FromMilliseconds(500) };

        var ex = await Assert.ThrowsAsync<AcpUserFacingException>(() => svc.CreateSessionAsync(
            initialPrompt: null, cwd: Cwd, command: silent, sessionId: "acp-silent",
            sendInitialPrompt: false).WaitAsync(Timeout));

        Assert.Contains("handshake", ex.Message);
        Assert.False(svc.HasSession("acp-silent"));
    }

    /// <summary>
    /// A chat closed while its agent's terminal is still starting: the close released the chat's
    /// terminals before this one existed, so the create itself must, or the command runs on unowned.
    /// </summary>
    [SkippableFact]
    public async Task ATerminalThatFinishesStartingAfterItsChatClosed_IsReleased()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        var host = new SlowTerminalHost();
        await using var svc = new AcpService { Terminals = host };
        svc.PermissionRequested += (sid, json) =>
            svc.RespondPermission(sid, System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("requestId").GetString()!,
                "allow-once", false);
        await svc.CreateSessionAsync(null, Cwd, command, "acp-term-late", sendInitialPrompt: false).WaitAsync(Timeout);
        var turn = svc.StartTurn("acp-term-late", """/term {"command":"anything"}""");
        await host.Starting.Task.WaitAsync(Timeout);

        await svc.CloseSessionAsync("acp-term-late").WaitAsync(Timeout);
        await host.ReleasedBeforeStart.Task.WaitAsync(Timeout);
        host.Start.TrySetResult();

        await host.ReleasedAfterStart.Task.WaitAsync(Timeout);
        try { await turn.WaitAsync(Timeout); } catch (Exception ex) when (ex is not TimeoutException) { /* the turn died with its agent */ }
    }

    /// <summary>A host whose terminal starts only when the test says so, and that reports its releases.</summary>
    private sealed class SlowTerminalHost : IAcpTerminalHost
    {
        private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Starting { get; } = New();
        public TaskCompletionSource Start { get; } = New();
        public TaskCompletionSource ReleasedBeforeStart { get; } = New();
        public TaskCompletionSource ReleasedAfterStart { get; } = New();

        public async Task<string> CreateAsync(string chatId, AcpTerminalSpec spec, CancellationToken ct)
        {
            Starting.TrySetResult();
            await Start.Task.WaitAsync(Timeout, ct);
            return "late";
        }

        public Task ReleaseAllAsync(string chatId)
        {
            (Start.Task.IsCompleted ? ReleasedAfterStart : ReleasedBeforeStart).TrySetResult();
            return Task.CompletedTask;
        }

        public AcpTerminalOutput Output(string chatId, string terminalId) => new("", false, null);
        public Task<AcpTerminalExit> WaitForExitAsync(string chatId, string terminalId, CancellationToken ct) => Task.FromResult(new AcpTerminalExit(0, null));
        public Task KillAsync(string chatId, string terminalId, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseAsync(string chatId, string terminalId, CancellationToken ct) => Task.CompletedTask;
        public bool HasRunning(string chatId) => false;
    }

    [SkippableFact]
    public async Task SendMessage_StreamsDelta_AndFiresIdle()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var deltas = new List<(string sessionId, string content)>();
        svc.DeltaReceived += (sid, content) => deltas.Add((sid, content));
        var idle = new TaskCompletionSource();
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-2", sendInitialPrompt: false).WaitAsync(Timeout);
        await svc.SendMessageAsync("acp-2", "hello world").WaitAsync(Timeout);

        await idle.Task.WaitAsync(Timeout);
        Assert.NotEmpty(deltas);
        Assert.Equal("acp-2", deltas[0].sessionId);
        Assert.Contains("hello world", deltas[0].content);
    }

    /// <summary>
    /// An agent that ends in the middle of a turn did not fail it, nor was it stopped when "Send now" had asked it to cancel: the prompt
    /// queue goes on after a restart for the one, and not for the others.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnWhoseAgentEnds_EndsAsExited(bool interrupted)
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var ended = new TaskCompletionSource<AgentTurnSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.SessionIdle += (_, state) => ended.TrySetResult(state);

        await svc.CreateSessionAsync(null, Cwd, command, "acp-die", sendInitialPrompt: false).WaitAsync(Timeout);
        _ = svc.StartTurn("acp-die", interrupted ? "/die-on-cancel" : "/die");
        if (interrupted) svc.Abort("acp-die");

        Assert.Equal(AgentTurnOutcomes.Exited, (await ended.Task.WaitAsync(Timeout)).LastOutcome?.Outcome);
    }

    /// <summary>
    /// Idle means "the turn is over", so whoever hears it must find the session free. It was raised
    /// before the in-flight flag cleared: a prompt sent on idle failed "still answering the
    /// previous prompt", and the daemon's acp.attached read busy=true for a turn that had ended —
    /// a reattached chat stuck on its spinner.
    /// </summary>
    [SkippableFact]
    public async Task Idle_IsRaisedOnlyOnceTheTurnIsNoLongerInFlight()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var observed = new TaskCompletionSource<(bool InFlight, Exception? NextTurn)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idles = 0;
        svc.SessionIdle += (sid, _state) =>
        {
            if (Interlocked.Increment(ref idles) == 2) { secondIdle.TrySetResult(); return; }
            var inFlight = svc.IsTurnInFlight(sid);
            Exception? next = null;
            try { _ = svc.StartTurn(sid, "next"); }
            catch (Exception ex) { next = ex; }
            observed.TrySetResult((inFlight, next));
        };

        await svc.CreateSessionAsync(null, Cwd, command, "acp-idle", sendInitialPrompt: false).WaitAsync(Timeout);
        await svc.StartTurn("acp-idle", "first").WaitAsync(Timeout);

        var (inFlight, nextTurn) = await observed.Task.WaitAsync(Timeout);
        Assert.False(inFlight, "idle was raised while the turn still counted as in flight");
        Assert.Null(nextTurn);
        await secondIdle.Task.WaitAsync(Timeout);
    }

    [SkippableFact]
    public async Task SendMessage_UnknownSession_ThrowsKeyNotFound()
    {
        // No agent process needed — the guard throws before any RPC. Still gate
        // on Node so the suite stays consistent about what "ACP tests" require.
        Skip.If(!NodeAvailable(), "Node unavailable");

        await using var svc = new AcpService();
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => svc.SendMessageAsync("no-such-session", "hi"));
    }

    [SkippableFact]
    public async Task CreateSession_DuplicateId_Throws()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        await svc.CreateSessionAsync(null, Cwd, command, "dup", sendInitialPrompt: false).WaitAsync(Timeout);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => svc.CreateSessionAsync(null, Cwd, command, "dup", sendInitialPrompt: false).WaitAsync(Timeout));
    }

    [SkippableFact]
    public async Task CloseSession_RemovesSession()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        await svc.CreateSessionAsync(null, Cwd, command, "acp-close", sendInitialPrompt: false).WaitAsync(Timeout);
        Assert.True(svc.HasSession("acp-close"));

        Assert.True(await svc.CloseSessionAsync("acp-close").WaitAsync(Timeout));
        Assert.False(svc.HasSession("acp-close"));
        Assert.False(await svc.CloseSessionAsync("acp-close").WaitAsync(Timeout)); // second close is a no-op
    }

    [SkippableTheory]
    [InlineData("kill")]
    [InlineData("cancel")]
    [InlineData("eof")]
    public async Task StrictClose_FailureRetainsAgent_UntilConfirmedExit(string failure)
    {
        var command = ResolveMockCommand();
        var startupBudget = Timeout;
        if (failure == "eof" && OperatingSystem.IsWindows())
        {
            // pwsh cold start plus Add-Type's in-process C# compile runs before the fixture reads
            // its first line; the hang bound covers it on a loaded CI runner too.
            startupBudget = TestTimeouts.Hang;
            var fixture = Path.Combine(Path.GetDirectoryName(MockAcpScript)!, "mock-acp-eof.ps1");
            command = $"pwsh -NoProfile -File \"{fixture}\"";
        }
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");
        var elapsed = Stopwatch.StartNew();
        await using var svc = new AcpService(message => _output.WriteLine($"+{elapsed.ElapsedMilliseconds}ms {message}"));
        await svc.CreateSessionAsync(null, Cwd, command, "strict", sendInitialPrompt: false).WaitAsync(startupBudget);
        var sessions = (System.Collections.IDictionary)typeof(AcpService)
            .GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;
        var session = sessions["strict"]!;
        var connection = (AcpConnection)session.GetType().GetProperty("Connection")!.GetValue(session)!;
        using var process = Process.GetProcessById(connection.Pid);
        using var ct = new CancellationTokenSource();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (failure == "cancel") ct.Cancel();
        else connection.KillFaultHookForTest = () =>
        {
            attempted.TrySetResult();
            throw new System.ComponentModel.Win32Exception("kill denied");
        };

        if (failure == "eof")
        {
            await Assert.ThrowsAsync<AcpAgentGoneException>(() => connection.RequestAsync("test/close-output", null).WaitAsync(Timeout));
            await attempted.Task.WaitAsync(Timeout);
        }
        else if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.CloseSessionAsync("strict", ct.Token));
        else
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => svc.CloseSessionAsync("strict"));
        Assert.True(svc.HasSession("strict"));
        Assert.False(process.HasExited);

        connection.KillFaultHookForTest = null;
        Assert.True(await svc.CloseSessionAsync("strict").WaitAsync(Timeout));
        Assert.True(process.HasExited);
        Assert.False(svc.HasSession("strict"));
    }

    /// <summary>
    /// Aborting a turn must release a permission request the agent is blocked on.
    ///
    /// <para>
    /// A permission request is the agent asking the client a question and waiting on the reply.
    /// Nothing but the reply ever completed that wait — not abort, not close, not the agent
    /// exiting — so a request that went unanswered (the dialog never rendered, or the user
    /// dismissed the chat) left the turn unfinished with no action available that would end it.
    /// The visible symptom is a tool call that spins forever.
    /// </para>
    /// </summary>
    [SkippableFact]
    public async Task Abort_ReleasesAPermissionRequestTheAgentIsBlockedOn()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var requested = new TaskCompletionSource();
        var idle = new TaskCompletionSource();
        svc.PermissionRequested += (_, _) => requested.TrySetResult();
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-perm", sendInitialPrompt: false).WaitAsync(Timeout);

        // Not awaited: SendMessageAsync completes when the TURN does, and this turn cannot end
        // until the permission is answered — awaiting it here would deadlock the test on the very
        // condition under test. The production path fires it the same way.
        var turn = svc.SendMessageAsync("acp-perm", "/permission");

        // The agent is now blocked: it has asked, and nobody has answered.
        await requested.Task.WaitAsync(Timeout);
        Assert.False(idle.Task.IsCompleted, "turn ended before the permission was answered");

        // Deliberately never respond — this is the abandoned case. Abort is the user's way out.
        svc.Abort("acp-perm");

        await idle.Task.WaitAsync(Timeout);
        await turn.WaitAsync(Timeout);
    }

    /// <summary>
    /// An agent's question mid-turn (elicitation/create) reaches the client as a pending prompt
    /// and the user's answer goes back as the protocol's accept with the form content.
    /// </summary>
    [SkippableFact]
    public async Task AgentQuestion_IsAskedAndTheAnswerReachesTheAgent()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var asked = new TaskCompletionSource<string>();
        var idle = new TaskCompletionSource();
        var deltas = new List<string>();
        svc.PermissionRequested += (_, json) => asked.TrySetResult(json);
        svc.DeltaReceived += (_, content) => { lock (deltas) deltas.Add(content); };
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-q", sendInitialPrompt: false).WaitAsync(Timeout);
        var turn = svc.SendMessageAsync("acp-q", "/question");

        using var request = System.Text.Json.JsonDocument.Parse(await asked.Task.WaitAsync(Timeout));
        Assert.Equal("elicitation", request.RootElement.GetProperty("kind").GetString());
        var requestId = request.RootElement.GetProperty("requestId").GetString()!;
        Assert.Equal(new[] { requestId }, svc.PendingPermissionRequestIds("acp-q"));

        var content = System.Text.Json.JsonDocument.Parse("{\"color\":\"Blue\"}").RootElement;
        Assert.True(svc.RespondPermission("acp-q", requestId, null, cancelled: false, new AcpQuestionAnswer("accept", content)));

        await idle.Task.WaitAsync(Timeout);
        await turn.WaitAsync(Timeout);
        lock (deltas)
            Assert.Contains(deltas, d => d.Contains("""QUESTION: {"action":"accept","content":{"color":"Blue"}}""", StringComparison.Ordinal));
    }

    /// <summary>Stop answers an open question "cancel", so the agent's turn can end.</summary>
    [SkippableFact]
    public async Task Abort_AnswersAnOpenQuestionCancel()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var asked = new TaskCompletionSource();
        var idle = new TaskCompletionSource();
        var deltas = new List<string>();
        svc.PermissionRequested += (_, _) => asked.TrySetResult();
        svc.DeltaReceived += (_, content) => { lock (deltas) deltas.Add(content); };
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-qc", sendInitialPrompt: false).WaitAsync(Timeout);
        var turn = svc.SendMessageAsync("acp-qc", "/question");
        await asked.Task.WaitAsync(Timeout);

        svc.Abort("acp-qc");

        await idle.Task.WaitAsync(Timeout);
        await turn.WaitAsync(Timeout);
        lock (deltas)
            Assert.Contains(deltas, d => d.Contains("""QUESTION: {"action":"cancel"}""", StringComparison.Ordinal));
    }

    /// <summary>
    /// Declining a question sends the protocol's bare decline — no content, and not wrapped in a
    /// permission outcome.
    /// </summary>
    [SkippableFact]
    public async Task AgentQuestion_Declined_ReachesTheAgentAsDecline()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var asked = new TaskCompletionSource<string>();
        var idle = new TaskCompletionSource();
        var deltas = new List<string>();
        svc.PermissionRequested += (_, json) => asked.TrySetResult(json);
        svc.DeltaReceived += (_, content) => { lock (deltas) deltas.Add(content); };
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        await svc.CreateSessionAsync(null, Cwd, command, "acp-qd", sendInitialPrompt: false).WaitAsync(Timeout);
        var turn = svc.SendMessageAsync("acp-qd", "/question");

        using var request = System.Text.Json.JsonDocument.Parse(await asked.Task.WaitAsync(Timeout));
        var requestId = request.RootElement.GetProperty("requestId").GetString()!;
        var content = System.Text.Json.JsonDocument.Parse("{\"color\":\"Blue\"}").RootElement;
        Assert.True(svc.RespondPermission("acp-qd", requestId, null, cancelled: false, new AcpQuestionAnswer("decline", content)));

        await idle.Task.WaitAsync(Timeout);
        await turn.WaitAsync(Timeout);
        lock (deltas)
            Assert.Contains(deltas, d => d.Contains("""QUESTION: {"action":"decline"}""", StringComparison.Ordinal));
    }

    /// <summary>
    /// A turn's token counts are in its session/prompt result; they reach the client as a
    /// <c>_turn_usage</c> update, before the idle that ends the turn.
    /// </summary>
    [SkippableFact]
    public async Task TurnUsage_IsForwardedBeforeTheIdle()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var order = new List<string>();
        string? usage = null;
        var idle = new TaskCompletionSource();
        svc.SessionUpdateReceived += (_, kind, update) =>
        {
            if (kind != AcpService.TurnUsageKind) return;
            lock (order) order.Add("usage");
            usage = update.GetRawText();
        };
        svc.SessionIdle += (_, _) => { lock (order) order.Add("idle"); idle.TrySetResult(); };

        await svc.CreateSessionAsync(null, Cwd, command, "acp-usage", sendInitialPrompt: false).WaitAsync(Timeout);
        await svc.SendMessageAsync("acp-usage", "hello").WaitAsync(Timeout);
        await idle.Task.WaitAsync(Timeout);

        lock (order) Assert.Equal(new[] { "usage", "idle" }, order);
        Assert.Contains("\"outputTokens\":2", usage);
    }

    [SkippableFact]
    public async Task InitialPrompt_IsDelivered_WhenRequested()
    {
        var command = ResolveMockCommand();
        Skip.If(command is null, "Node or space-free mock-acp.js path unavailable");

        await using var svc = new AcpService();
        var idle = new TaskCompletionSource();
        var deltas = new List<string>();
        svc.DeltaReceived += (_, content) => deltas.Add(content);
        svc.SessionIdle += (_, _) => idle.TrySetResult();

        // sendInitialPrompt: true fires SendMessageAsync fire-and-forget.
        await svc.CreateSessionAsync("greetings", Cwd, command, "acp-init", sendInitialPrompt: true).WaitAsync(Timeout);

        await idle.Task.WaitAsync(Timeout);
        Assert.Contains(deltas, d => d.Contains("greetings"));
    }
}
