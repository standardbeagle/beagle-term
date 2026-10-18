using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.Acp;
using GitHub.Copilot.SDK;

namespace BeagleTerm.Copilot;

/// <summary>
/// Wraps the GitHub Copilot SDK with BeagleTerm's event system.
/// Manages a long-lived CopilotClient and per-conversation sessions.
/// </summary>
public sealed class CopilotService : IAsyncDisposable
{
    private ICopilotClient? _client;
    private readonly Func<ICopilotClient> _clientFactory;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CopilotSessionWrapper> _sessions = new();
    private int _disposed;

    /// <summary>
    /// Default production ctor — uses the real GitHub Copilot SDK.
    /// </summary>
    public CopilotService() : this(static () => new SdkCopilotClient()) { }

    /// <summary>
    /// Test seam ctor — inject a fake <see cref="ICopilotClient"/> factory so the
    /// session-lifecycle / event-translation code runs with no network or Copilot budget.
    /// </summary>
    public CopilotService(Func<ICopilotClient> clientFactory) => _clientFactory = clientFactory;

    /// <summary>Fired when a session is created and ready.</summary>
    public event Action<string>? SessionCreated;

    /// <summary>Fired when a streaming content delta arrives.</summary>
    public event Action<string, string>? DeltaReceived;

    /// <summary>Fired when a response turn is complete (idle).</summary>
    public event Action<string>? SessionIdle;

    /// <summary>Fired when a session exits or is closed.</summary>
    public event Action<string>? SessionExited;

    /// <summary>Fired when an error occurs in a session.</summary>
    public event Action<string, string>? ErrorOccurred;

    /// <summary>Fired when a tool starts executing.</summary>
    public event Action<string, string, string, string>? ToolExecutionStarted; // sessionId, toolCallId, toolName, argsJson

    /// <summary>Fired when a tool completes execution.</summary>
    public event Action<string, string, string, string>? ToolExecutionCompleted; // sessionId, toolCallId, toolName, result

    /// <summary>Fired when reasoning content delta arrives.</summary>
    public event Action<string, string>? ReasoningDeltaReceived; // sessionId, content

    /// <summary>Fired when session compaction starts.</summary>
    public event Action<string>? CompactionStarted; // sessionId

    /// <summary>Fired when session compaction completes.</summary>
    public event Action<string>? CompactionCompleted; // sessionId

    /// <summary>Fired when the agent requests user input.</summary>
    public event Action<string, string>? UserInputRequested; // sessionId, question

    /// <summary>
    /// Fired when the agent asks permission to run a tool. The SDK waits until
    /// <see cref="RespondPermission"/> answers that request id (or the session ends).
    /// </summary>
    public event Action<string, AgentPermissionPrompt>? PermissionRequested; // sessionId, prompt

    /// <summary>Fired when a permission request is decided: sessionId, requestId, decision wire name.</summary>
    public event Action<string, string, string>? PermissionResolved;

    /// <summary>
    /// Creates a new Copilot chat session. Tool permissions are asked (<see cref="PermissionRequested"/>)
    /// unless <paramref name="permissionMode"/> is the explicit <see cref="AgentPermissionMode.ApproveAll"/>.
    /// </summary>
    public async Task<string> CreateSessionAsync(
        string? initialPrompt = null,
        string? systemContext = null,
        string? model = null,
        string? sessionId = null,
        AgentPermissionMode permissionMode = AgentPermissionMode.Ask)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        // Lazily initialize the client (thread-safe)
        await EnsureClientStartedAsync().ConfigureAwait(false);

        sessionId ??= Guid.NewGuid().ToString();

        try
        {
            var systemMessage = BuildSystemMessage(systemContext);

            // Create wrapper first so OnUserInputRequest callback can capture it
            var wrapper = new CopilotSessionWrapper(sessionId);

            var session = await _client!.CreateSessionAsync(new SessionConfig
            {
                Model = model ?? "gpt-4.1",
                Streaming = true,
                SystemMessage = new SystemMessageConfig
                {
                    Content = systemMessage,
                    Mode = SystemMessageMode.Append
                },
                InfiniteSessions = new InfiniteSessionConfig { Enabled = true },
                // Asks, as the daemon's CopilotRpcHandler does: this used to approve every tool
                // call unseen. Unrestricted approval only as the explicit create-time mode.
                OnPermissionRequest = (request, invocation) => AskPermissionAsync(sessionId, wrapper, permissionMode, request),
                OnUserInputRequest = async (request, invocation) =>
                {
                    UserInputRequested?.Invoke(sessionId, request.Question ?? "");
                    var tcs = new TaskCompletionSource<UserInputResponse>();
                    Volatile.Write(ref wrapper.PendingInputRequest, tcs);
                    return await tcs.Task.ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            wrapper.Session = session;

            if (!_sessions.TryAdd(sessionId, wrapper))
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Session ID collision: {sessionId}");
            }

            // Wire up event handling
            session.On(evt =>
            {
                try
                {
                    switch (evt)
                    {
                        case AssistantMessageDeltaEvent delta:
                            DeltaReceived?.Invoke(sessionId, delta.Data.DeltaContent ?? "");
                            break;

                        case AssistantReasoningDeltaEvent reasoning:
                            ReasoningDeltaReceived?.Invoke(sessionId, reasoning.Data.DeltaContent ?? "");
                            break;

                        case ToolExecutionStartEvent toolStart:
                        {
                            var callId = toolStart.Data.ToolCallId ?? "";
                            var name = toolStart.Data.ToolName ?? "unknown";
                            if (!string.IsNullOrEmpty(callId))
                                wrapper.ToolCallIdToName[callId] = name;
                            ToolExecutionStarted?.Invoke(sessionId, callId, name, "");
                            break;
                        }

                        case ToolExecutionCompleteEvent toolDone:
                        {
                            var doneCallId = toolDone.Data.ToolCallId ?? "unknown";
                            wrapper.ToolCallIdToName.TryRemove(doneCallId, out var doneName);
                            ToolExecutionCompleted?.Invoke(sessionId,
                                doneCallId,
                                doneName ?? "unknown",
                                toolDone.Data.Result?.Content ?? "");
                            break;
                        }

                        case SessionCompactionStartEvent:
                            CompactionStarted?.Invoke(sessionId);
                            break;

                        case SessionCompactionCompleteEvent:
                            CompactionCompleted?.Invoke(sessionId);
                            break;

                        case SessionIdleEvent:
                            SessionIdle?.Invoke(sessionId);
                            break;

                        case SessionErrorEvent err:
                            // Security rule 3, as in the daemon's CopilotRpcHandler: the SDK's
                            // text is logged, and what reaches the client is allowlisted.
                            BeagleTerm.App.DiagnosticLog.Log(
                                $"[CopilotService] session {sessionId} error ({err.Data.ErrorType}): {err.Data.Message}");
                            ErrorOccurred?.Invoke(sessionId, BeagleTerm.Acp.AcpService.PublicFailureText(
                                new InvalidOperationException(err.Data.Message ?? string.Empty)));
                            break;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[CopilotService] Event handler error for session {sessionId}: {ex.Message}");
                }
            });

            SessionCreated?.Invoke(sessionId);

            // Send initial prompt if provided
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                await session.SendAsync(new MessageOptions { Prompt = initialPrompt }).ConfigureAwait(false);
            }

            return sessionId;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(sessionId, out _);
            ErrorOccurred?.Invoke(sessionId, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Sends a follow-up message to an existing session.
    /// If there's a pending user input request, resolves it instead of sending a new message.
    /// </summary>
    public async Task SendMessageAsync(string sessionId, string content)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (!_sessions.TryGetValue(sessionId, out var wrapper))
            throw new KeyNotFoundException($"Copilot session not found: {sessionId}");

        // Atomically claim any pending user input request to avoid TOCTOU race
        var tcs = Interlocked.Exchange(ref wrapper.PendingInputRequest, null);
        if (tcs != null)
        {
            tcs.SetResult(new UserInputResponse { Answer = content, WasFreeform = true });
            return;
        }

        var session = wrapper.Session ?? throw new InvalidOperationException($"Copilot session {sessionId} not yet initialized");
        await session.SendAsync(new MessageOptions { Prompt = content }).ConfigureAwait(false);
    }

    private async Task<PermissionRequestResult> AskPermissionAsync(
        string sessionId, CopilotSessionWrapper wrapper, AgentPermissionMode mode, PermissionRequest request)
    {
        if (mode == AgentPermissionMode.ApproveAll)
            return new PermissionRequestResult { Kind = PermissionRequestResultKind.Approved };

        var (prompt, decisionTask) = wrapper.Permissions.Open(request.Kind, request.ToolCallId, request.ExtensionData);
        PermissionRequested?.Invoke(sessionId, prompt);
        var decision = await decisionTask.ConfigureAwait(false);
        PermissionResolved?.Invoke(sessionId, prompt.RequestId, AgentPermissionPrompts.WireName(decision));

        if (decision == AgentPermissionDecision.Cancel && wrapper.Session is { } session)
        {
            _ = Task.Run(async () =>
            {
                try { await session.AbortAsync().ConfigureAwait(false); }
                catch (Exception ex) { Debug.WriteLine($"[CopilotService] Abort after cancelled permission failed: {ex.Message}"); }
            });
        }
        return new PermissionRequestResult
        {
            Kind = decision switch
            {
                AgentPermissionDecision.Approve => PermissionRequestResultKind.Approved,
                AgentPermissionDecision.Deny or AgentPermissionDecision.Cancel => PermissionRequestResultKind.DeniedInteractivelyByUser,
                _ => PermissionRequestResultKind.DeniedCouldNotRequestFromUser,
            }
        };
    }

    /// <summary>
    /// Answers one pending permission request. False when that request is not waiting — already
    /// answered, released, or the session is unknown — so the caller reports it rather than "ok".
    /// </summary>
    public bool RespondPermission(string sessionId, string requestId, AgentPermissionDecision decision) =>
        _sessions.TryGetValue(sessionId, out var wrapper) && wrapper.Permissions.Respond(requestId, decision);

    /// <summary>
    /// Whether this service holds the session — so a caller can tell "not mine" from "closed",
    /// which <see cref="CloseSessionAsync"/> (a no-op for an unknown id) cannot.
    /// </summary>
    public bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    /// <summary>
    /// Aborts the current response in a session.
    /// </summary>
    public async Task AbortAsync(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (!_sessions.TryGetValue(sessionId, out var wrapper))
            throw new KeyNotFoundException($"Copilot session not found: {sessionId}");

        var session = wrapper.Session ?? throw new InvalidOperationException($"Copilot session {sessionId} not yet initialized");
        // Stopping the turn refuses the tool it was waiting to run (not final: it may ask again).
        wrapper.Permissions.ReleaseAll(final: false);
        await session.AbortAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Lists available models from the Copilot service.
    /// </summary>
    public async Task<List<ModelInfo>> ListModelsAsync()
    {
        await EnsureClientStartedAsync().ConfigureAwait(false);
        return await _client!.ListModelsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the current authentication status.
    /// </summary>
    public async Task<GetAuthStatusResponse> GetAuthStatusAsync()
    {
        await EnsureClientStartedAsync().ConfigureAwait(false);
        return await _client!.GetAuthStatusAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Closes and disposes a specific session.
    /// </summary>
    public async Task CloseSessionAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var wrapper))
        {
            Interlocked.Exchange(ref wrapper.PendingInputRequest, null)?.TrySetCanceled();
            wrapper.Permissions.ReleaseAll();
            if (wrapper.Session is { } session)
            {
                try { await session.AbortAsync().ConfigureAwait(false); }
                catch { /* best-effort abort before dispose */ }

                await session.DisposeAsync().ConfigureAwait(false);
            }
            SessionExited?.Invoke(sessionId);
        }
    }

    /// <summary>
    /// Thread-safe lazy initialization of the Copilot client (real SDK or injected fake).
    /// </summary>
    private async Task EnsureClientStartedAsync()
    {
        if (_client != null) return;

        await _clientLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client != null) return; // Double-check after acquiring lock

            var client = _clientFactory();
            try
            {
                await client.StartAsync().ConfigureAwait(false);
                _client = client;
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start Copilot client. Ensure the GitHub Copilot CLI is installed and authenticated. Error: {ex.Message}", ex);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    /// <summary>
    /// Builds the system message for the Copilot session.
    /// </summary>
    private static string BuildSystemMessage(string? additionalContext)
    {
        var baseMessage = """
            You are a PowerShell expert assistant running inside BeagleTerm, a modern PowerShell terminal.
            The user is working in a PowerShell 7.5 terminal on their local machine.
            When suggesting commands, prefer PowerShell cmdlets over Unix aliases.
            When showing code, use PowerShell syntax.
            Be concise and practical. When suggesting a command, format it as a code block so the user can easily copy it.
            """;

        if (!string.IsNullOrWhiteSpace(additionalContext))
        {
            return $"{baseMessage}\n\nAdditional context:\n{additionalContext}";
        }

        return baseMessage;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Close all sessions
        var sessions = _sessions.Values.ToList();
        _sessions.Clear();

        foreach (var wrapper in sessions)
        {
            Interlocked.Exchange(ref wrapper.PendingInputRequest, null)?.TrySetCanceled();
            wrapper.Permissions.ReleaseAll();
            try
            {
                if (wrapper.Session != null)
                {
                    try { await wrapper.Session.AbortAsync().ConfigureAwait(false); }
                    catch { /* best-effort */ }

                    await wrapper.Session.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CopilotService] Error disposing session {wrapper.Id}: {ex.Message}");
            }
        }

        // Stop the client
        if (_client != null)
        {
            try
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CopilotService] Error disposing client: {ex.Message}");
            }
            _client = null;
        }

        _clientLock.Dispose();
    }

    /// <summary>
    /// Wrapper to associate a session ID with a CopilotSession.
    /// Session is assigned after creation so OnUserInputRequest can capture the wrapper.
    /// </summary>
    private sealed class CopilotSessionWrapper(string Id)
    {
        public string Id { get; } = Id;
        public ICopilotSession? Session { get; set; }
        /// <summary>Field (not property) so Interlocked.Exchange can be used for thread-safe swap.</summary>
        public TaskCompletionSource<UserInputResponse>? PendingInputRequest;
        /// <summary>Tool permission requests waiting for the user's answer.</summary>
        public AgentPermissionPrompts Permissions { get; } = new();
        /// <summary>Per-session mapping from ToolCallId to ToolName, cleaned up when session is disposed.</summary>
        public readonly ConcurrentDictionary<string, string> ToolCallIdToName = new();
    }
}
