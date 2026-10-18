using System.Collections.Concurrent;
using BeagleTerm.Copilot;
using GitHub.Copilot.SDK;

namespace BeagleTerm.Tests.Copilot;

/// <summary>
/// Deterministic, in-process fake of the GitHub Copilot SDK client used by
/// <see cref="CopilotServiceIntegrationTests"/>. Speaks the SDK's own event objects
/// (<see cref="SessionEvent"/> subclasses) so it drives the *real* event-translation
/// switch inside <see cref="CopilotService"/> — no network, no Copilot CLI, no budget.
///
/// Mirrors the mock-agent pattern used elsewhere (mock-acp.js / mock-claude.sh):
/// a prompt streams one assistant delta ("Echo: &lt;text&gt;") then fires idle to end
/// the turn. The permission/user-input path is exercised via <see cref="LastSession"/>'s
/// <see cref="FakeCopilotSession.RaiseUserInputRequest"/>.
/// </summary>
internal sealed class FakeCopilotClient : ICopilotClient
{
    public int StartCount;
    public bool Disposed;
    public FakeCopilotSession? LastSession;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref StartCount);
        return Task.CompletedTask;
    }

    public Task<ICopilotSession> CreateSessionAsync(SessionConfig config, CancellationToken cancellationToken = default)
    {
        var session = new FakeCopilotSession(config);
        LastSession = session;
        return Task.FromResult<ICopilotSession>(session);
    }

    public Task<List<ModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<ModelInfo>
        {
            new() { Id = "gpt-4.1", Name = "GPT-4.1 (fake)" }
        });

    public Task<GetAuthStatusResponse> GetAuthStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new GetAuthStatusResponse
        {
            IsAuthenticated = true,
            AuthType = "fake",
            StatusMessage = "authenticated (fake)"
        });

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Deterministic fake <see cref="ICopilotSession"/>.</summary>
internal sealed class FakeCopilotSession(SessionConfig config) : ICopilotSession
{
    private SessionEventHandler? _handler;
    public bool Disposed;
    public bool Aborted;
    public readonly ConcurrentQueue<string> SentPrompts = new();

    /// <summary>The user-input handler CopilotService wired via <see cref="SessionConfig.OnUserInputRequest"/>.</summary>
    public UserInputHandler? OnUserInputRequest => config.OnUserInputRequest;

    public IDisposable On(SessionEventHandler handler)
    {
        _handler = handler;
        return new NoopDisposable();
    }

    public Task SendAsync(MessageOptions options, CancellationToken cancellationToken = default)
    {
        SentPrompts.Enqueue(options.Prompt ?? "");
        // Deterministically stream one assistant delta, then end the turn (idle) —
        // exercising CopilotService's AssistantMessageDeltaEvent + SessionIdleEvent paths.
        Emit(new AssistantMessageDeltaEvent
        {
            Data = new AssistantMessageDeltaData { MessageId = "fake-msg", DeltaContent = "Echo: " + (options.Prompt ?? "") }
        });
        Emit(new SessionIdleEvent { Data = new SessionIdleData() });
        return Task.CompletedTask;
    }

    public Task AbortAsync(CancellationToken cancellationToken = default)
    {
        Aborted = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>Feeds a raw SDK event through the wired handler (the real CopilotService switch).</summary>
    public void Emit(SessionEvent evt) => _handler?.Invoke(evt);

    public void EmitError(string message) =>
        Emit(new SessionErrorEvent { Data = new SessionErrorData { ErrorType = "fake", Message = message } });

    public void EmitToolStart(string callId, string toolName) =>
        Emit(new ToolExecutionStartEvent { Data = new ToolExecutionStartData { ToolCallId = callId, ToolName = toolName } });

    public void EmitToolComplete(string callId) =>
        Emit(new ToolExecutionCompleteEvent { Data = new ToolExecutionCompleteData { ToolCallId = callId, Success = true } });

    /// <summary>
    /// Simulates the agent asking for user input (the Copilot permission/interaction path).
    /// Returns the task CopilotService will complete when <c>SendMessageAsync</c> answers it.
    /// </summary>
    public Task<UserInputResponse> RaiseUserInputRequest(string question)
    {
        var handler = OnUserInputRequest
            ?? throw new InvalidOperationException("CopilotService did not wire OnUserInputRequest");
        return handler(new UserInputRequest { Question = question, AllowFreeform = true },
            new UserInputInvocation { SessionId = config.SessionId ?? "" });
    }

    /// <summary>
    /// Simulates the agent asking to run a tool. Returns the task CopilotService's permission
    /// callback completes once the request is decided.
    /// </summary>
    public Task<PermissionRequestResult> RaisePermissionRequest(string kind, string? detailKey = null, string? detail = null)
    {
        var handler = config.OnPermissionRequest
            ?? throw new InvalidOperationException("CopilotService did not wire OnPermissionRequest");
        var request = new PermissionRequest { Kind = kind, ToolCallId = "call-1" };
        if (detailKey is not null && detail is not null)
            request.ExtensionData = new Dictionary<string, object> { [detailKey] = detail };
        return handler(request, new PermissionInvocation { SessionId = config.SessionId ?? "" });
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
