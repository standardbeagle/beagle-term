using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Copilot;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Copilot; // FakeCopilotClient stays in its own directory/namespace

// Deliberately NOT BeagleTerm.Tests.Copilot: the fast gate excludes that namespace (it holds the
// SDK-backed suites that spawn a real CLI, e.g. MockCopilotCliTests). Every test below but the
// last runs against an in-process FakeCopilotClient with no process spawned at all, so — despite
// this class's old name — it is pure/hermetic and must run on every change. The one real-resource
// test stays a SkippableFact gated on BEAGLE_COPILOT_LIVE=1, so it costs nothing when absent.
namespace BeagleTerm.Tests.CopilotCommand;

/// <summary>
/// Hermetic integration tests for <see cref="CopilotService"/>. By DEFAULT these run
/// against an in-process <see cref="FakeCopilotClient"/> (injected via the client-factory
/// seam), so they exercise the real session-lifecycle / event-translation code with
/// NO GitHub Copilot network calls and NO org budget spent — they PASS with credentials
/// and network absent (they do not skip).
///
/// The single real-resource smoke (<see cref="RealCopilot_SendMessage_StreamsDeltaAndIdle"/>)
/// is explicitly opt-in: it only runs when BEAGLE_COPILOT_LIVE=1 is set (a real,
/// authenticated Copilot CLI must be present). Per the project rule, it is a
/// <c>[SkippableFact]</c> that reports why it is skipped — never silently skipped.
/// </summary>
public class CopilotServiceIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public CopilotServiceIntegrationTests(ITestOutputHelper output) => _output = output;

    private static (CopilotService service, FakeCopilotClient client) NewService()
    {
        var fake = new FakeCopilotClient();
        return (new CopilotService(() => fake), fake);
    }

    [Fact]
    public async Task CreateSession_FiresSessionCreatedEvent()
    {
        var (service, _) = NewService();
        await using var _ = service;

        string? createdSessionId = null;
        service.SessionCreated += id => createdSessionId = id;

        var sessionId = await service.CreateSessionAsync(systemContext: "Test context");

        Assert.NotNull(sessionId);
        Assert.Equal(sessionId, createdSessionId);
    }

    [Fact]
    public async Task SendMessage_StreamsDeltaAndFiresIdle()
    {
        var (service, _) = NewService();
        await using var _ = service;

        var deltas = new List<string>();
        string? idleSessionId = null;
        service.DeltaReceived += (_, content) => deltas.Add(content);
        service.SessionIdle += id => idleSessionId = id;

        var sessionId = await service.CreateSessionAsync();
        await service.SendMessageAsync(sessionId, "hello world");

        Assert.NotEmpty(deltas);
        Assert.Contains("hello world", string.Join("", deltas));
        Assert.Equal(sessionId, idleSessionId);
    }

    [Fact]
    public async Task InitialPrompt_StreamsDeltaAndIdle()
    {
        var (service, _) = NewService();
        await using var _ = service;

        var deltas = new List<string>();
        var idleFired = false;
        service.DeltaReceived += (_, content) => deltas.Add(content);
        service.SessionIdle += _ => idleFired = true;

        await service.CreateSessionAsync(initialPrompt: "say hi");

        Assert.Contains("say hi", string.Join("", deltas));
        Assert.True(idleFired);
    }

    [Fact]
    public async Task UserInputRequest_IsResolvedBySendMessage()
    {
        // Exercises the permission / user-input interaction path: the agent asks for
        // input (OnUserInputRequest), and the next SendMessageAsync resolves it rather
        // than issuing a fresh prompt.
        var (service, client) = NewService();
        await using var _ = service;

        var questions = new List<string>();
        service.UserInputRequested += (_, q) => questions.Add(q);

        var sessionId = await service.CreateSessionAsync();
        Assert.NotNull(client.LastSession);

        var pending = client.LastSession!.RaiseUserInputRequest("Proceed?");
        Assert.Contains("Proceed?", questions);
        Assert.False(pending.IsCompleted);

        await service.SendMessageAsync(sessionId, "yes");

        var response = await pending;
        Assert.Equal("yes", response.Answer);
        Assert.True(response.WasFreeform);
        // Answering the input request must NOT have issued a normal prompt.
        Assert.Empty(client.LastSession.SentPrompts);
    }

    /// <summary>
    /// B01: the in-GUI fallback approved every tool call unseen. It now asks, as the daemon does,
    /// and the SDK gets the user's answer to that request id.
    /// </summary>
    [Theory]
    [InlineData(BeagleTerm.Acp.AgentPermissionDecision.Approve, "approved")]
    [InlineData(BeagleTerm.Acp.AgentPermissionDecision.Deny, "denied-interactively-by-user")]
    [InlineData(BeagleTerm.Acp.AgentPermissionDecision.Cancel, "denied-interactively-by-user")]
    public async Task PermissionRequest_IsAsked_AndAnsweredByTheUsersDecision(
        BeagleTerm.Acp.AgentPermissionDecision decision, string expected)
    {
        var (service, client) = NewService();
        await using var _ = service;

        var asked = new List<(string Session, BeagleTerm.Acp.AgentPermissionPrompt Prompt)>();
        var resolved = new List<string>();
        service.PermissionRequested += (s, p) => asked.Add((s, p));
        service.PermissionResolved += (_, _, d) => resolved.Add(d);

        var sessionId = await service.CreateSessionAsync();
        var pending = client.LastSession!.RaisePermissionRequest("shell", "fullCommandText", "git push --force");

        var (askedSession, prompt) = Assert.Single(asked);
        Assert.Equal(sessionId, askedSession);
        Assert.Equal("git push --force", prompt.Detail);
        Assert.False(pending.IsCompleted, "the fallback decided a tool call without asking");

        Assert.False(service.RespondPermission(sessionId, "perm-unknown", decision));
        Assert.True(service.RespondPermission(sessionId, prompt.RequestId, decision));
        var result = await pending.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(expected, result.Kind.Value);
        Assert.Equal(BeagleTerm.Acp.AgentPermissionPrompts.WireName(decision), Assert.Single(resolved));
        Assert.False(service.RespondPermission(sessionId, prompt.RequestId, decision), "answered twice");
    }

    [Fact]
    public async Task ClosingTheSession_RefusesTheToolItWasWaitingToRun()
    {
        var (service, client) = NewService();
        await using var _ = service;

        var sessionId = await service.CreateSessionAsync();
        var pending = client.LastSession!.RaisePermissionRequest("write", "fileName", "/etc/hosts");
        await service.CloseSessionAsync(sessionId);

        var result = await pending.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("denied-no-approval-rule-and-could-not-request-from-user", result.Kind.Value);
    }

    [Fact]
    public async Task OnlyAnExplicitApproveAll_SkipsTheQuestion()
    {
        var (service, client) = NewService();
        await using var _ = service;
        var asked = 0;
        service.PermissionRequested += (_, _) => asked++;

        await service.CreateSessionAsync(permissionMode: BeagleTerm.Acp.AgentPermissionMode.ApproveAll);
        var result = await client.LastSession!.RaisePermissionRequest("shell").WaitAsync(TestTimeouts.Hang);

        Assert.Equal("approved", result.Kind.Value);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Error_FiresErrorOccurred()
    {
        var (service, client) = NewService();
        await using var _ = service;

        var errors = new List<string>();
        service.ErrorOccurred += (_, err) => errors.Add(err);

        await service.CreateSessionAsync();
        client.LastSession!.EmitError("boom");

        // Fired — with allowlisted text, not the SDK's own (security rule 3: it names whatever
        // the SDK failed on). The original goes to the diagnostic log.
        var error = Assert.Single(errors);
        Assert.DoesNotContain("boom", error);
        Assert.Equal(BeagleTerm.Acp.AcpService.PublicFailureText(new InvalidOperationException("boom")), error);
    }

    [Fact]
    public async Task ToolExecution_FiresStartAndComplete()
    {
        var (service, client) = NewService();
        await using var _ = service;

        var started = new List<(string call, string tool)>();
        var completed = new List<(string call, string tool)>();
        service.ToolExecutionStarted += (_, callId, tool, _) => started.Add((callId, tool));
        service.ToolExecutionCompleted += (_, callId, tool, _) => completed.Add((callId, tool));

        await service.CreateSessionAsync();
        client.LastSession!.EmitToolStart("call-1", "run_powershell");
        client.LastSession!.EmitToolComplete("call-1");

        Assert.Contains(started, s => s is { call: "call-1", tool: "run_powershell" });
        // ToolName is resolved from the per-session call-id map populated on start.
        Assert.Contains(completed, c => c is { call: "call-1", tool: "run_powershell" });
    }

    [Fact]
    public async Task CloseSession_FiresSessionExited_AndDisposesSession()
    {
        var (service, client) = NewService();
        await using var _ = service;

        string? exitedSessionId = null;
        service.SessionExited += id => exitedSessionId = id;

        var sessionId = await service.CreateSessionAsync();
        await service.CloseSessionAsync(sessionId);

        Assert.Equal(sessionId, exitedSessionId);
        Assert.True(client.LastSession!.Disposed);
        Assert.True(client.LastSession.Aborted);
    }

    [Fact]
    public async Task ListModels_ReturnsAtLeastOneModel()
    {
        var (service, _) = NewService();
        await using var _ = service;

        var models = await service.ListModelsAsync();

        Assert.NotEmpty(models);
    }

    [Fact]
    public async Task GetAuthStatus_ReturnsStatus()
    {
        var (service, _) = NewService();
        await using var _ = service;

        var status = await service.GetAuthStatusAsync();

        Assert.True(status.IsAuthenticated);
    }

    /// <summary>
    /// Opt-in real Copilot smoke. Requires BEAGLE_COPILOT_LIVE=1 and a real,
    /// authenticated Copilot CLI on PATH (or BEAGLE_COPILOT_PATH). Consumes real
    /// budget, so it is NEVER part of the default run — but it is a SkippableFact so
    /// it is reported (not silently dropped) per the project's testing rule.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "Live")]
    public async Task RealCopilot_SendMessage_StreamsDeltaAndIdle()
    {
        Skip.If(Environment.GetEnvironmentVariable("BEAGLE_COPILOT_LIVE") != "1",
            "Opt-in only: set BEAGLE_COPILOT_LIVE=1 with an authenticated Copilot CLI to run the real smoke.");

        await using var service = new CopilotService(); // real SDK path
        var deltas = new List<string>();
        var idle = new TaskCompletionSource();
        service.DeltaReceived += (_, content) => deltas.Add(content);
        service.SessionIdle += _ => idle.TrySetResult();
        service.ErrorOccurred += (_, err) => idle.TrySetException(new Exception($"Copilot error: {err}"));

        var sessionId = await service.CreateSessionAsync(initialPrompt: "Say exactly: HELLO_TEST_OK");
        _output.WriteLine($"Real session: {sessionId}");

        var done = await Task.WhenAny(idle.Task, Task.Delay(TestTimeouts.Hang));
        Assert.True(done == idle.Task, "Timed out waiting for SessionIdle from real Copilot");
        await idle.Task;
        Assert.NotEmpty(deltas);
    }
}
