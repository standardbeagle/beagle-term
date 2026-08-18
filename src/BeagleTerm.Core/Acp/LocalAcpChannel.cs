using BeagleTerm.Sessions;

namespace BeagleTerm.Acp;

/// <summary>
/// <see cref="IAcpChannel"/> over an <see cref="AcpService"/> running in this process.
/// <para>
/// Used for a local session, and also INSIDE the session server on a remote host — there the
/// agent is local to the server even though it is remote to the GUI. That reuse is the point
/// of the seam: one implementation of the protocol, wrapped differently depending on which
/// side of the bridge is speaking.
/// </para>
/// <para>
/// This type only adapts: it translates the service's many typed events into the uniform
/// <see cref="AcpChannelEvent"/> stream, and resolves the cwd for the machine it runs on.
/// Protocol logic stays in <see cref="AcpService"/>.
/// </para>
/// </summary>
public sealed class LocalAcpChannel : IAcpChannel, IDisposable
{
    private readonly AcpService _service;
    private readonly Func<SessionScope, CancellationToken, Task<string?>>? _resolveCwd;
    private readonly BeagleTerm.Utilities.EventSubscriptionTracker _tracker = new();
    private int _disposed;

    public event Action<AcpChannelEvent>? Event;

    /// <param name="service">Owns the agent processes and the ACP protocol.</param>
    /// <param name="resolveCwd">
    /// Turns a <see cref="SessionScope"/> into a directory ON THIS HOST. This is the channel's
    /// one job beyond adapting events: only the host running the agent can say where a session
    /// is. Returning null means the session could not be resolved, and the request fails rather
    /// than starting the agent in an arbitrary directory.
    /// <para>
    /// Optional only so tests can construct a channel that never creates a session. A null
    /// resolver with a real request is a configuration error, not a cue to guess.
    /// </para>
    /// </param>
    public LocalAcpChannel(
        AcpService service, Func<SessionScope, CancellationToken, Task<string?>>? resolveCwd = null)
    {
        _service = service;
        _resolveCwd = resolveCwd;

        // Through the tracker, not bare `+=`: AcpService outlives this channel (the handler
        // rebuilds channels on reconnect), so an unpaired subscription would double-forward
        // every event thereafter. See .claude/rules/event-subscriptions.md.
        _tracker.Track(() => _service.SessionCreated += OnSessionCreated,
                       () => _service.SessionCreated -= OnSessionCreated);
        _tracker.Track(() => _service.DeltaReceived += OnDelta,
                       () => _service.DeltaReceived -= OnDelta);
        _tracker.Track(() => _service.ReasoningDeltaReceived += OnReasoning,
                       () => _service.ReasoningDeltaReceived -= OnReasoning);
        _tracker.Track(() => _service.SessionIdle += OnIdle,
                       () => _service.SessionIdle -= OnIdle);
        _tracker.Track(() => _service.ErrorOccurred += OnError,
                       () => _service.ErrorOccurred -= OnError);
        _tracker.Track(() => _service.ToolExecutionStarted += OnToolStart,
                       () => _service.ToolExecutionStarted -= OnToolStart);
        _tracker.Track(() => _service.ToolExecutionCompleted += OnToolComplete,
                       () => _service.ToolExecutionCompleted -= OnToolComplete);
        _tracker.Track(() => _service.PermissionRequested += OnPermission,
                       () => _service.PermissionRequested -= OnPermission);
        _tracker.Track(() => _service.SessionExited += OnExited,
                       () => _service.SessionExited -= OnExited);
        _tracker.Track(() => _service.ConfigOptionsReceived += OnConfigOptions,
                       () => _service.ConfigOptionsReceived -= OnConfigOptions);
        _tracker.Track(() => _service.SessionUpdateReceived += OnSessionUpdate,
                       () => _service.SessionUpdateReceived -= OnSessionUpdate);
    }

    /// <summary>
    /// Correlation ids are held here rather than passed through <see cref="AcpService"/>:
    /// they are a GUI-binding concern, and the service should not carry transport bookkeeping.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _correlationIds = new();

    public async Task CreateSessionAsync(AcpCreateRequest request, CancellationToken ct = default)
    {
        if (request.CorrelationId is { } cid)
            _correlationIds[request.SessionId] = cid;

        // One resolution, no fallback chain. An agent started in the wrong directory answers
        // confidently about the wrong project, so "could not resolve" must surface as an error
        // the user sees rather than as this process's own cwd.
        var cwd = (_resolveCwd is null
                ? null
                : await _resolveCwd(request.Scope, ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException(
                $"Cannot start an ACP agent: session '{request.Scope.SessionId}' has no resolvable working directory.");

        try
        {
            await _service.CreateSessionAsync(
                request.InitialPrompt, cwd, request.Command, request.SessionId, ct: ct)
                .ConfigureAwait(false);
        }
        catch
        {
            _correlationIds.TryRemove(request.SessionId, out _);
            throw;
        }
    }

    public Task SendMessageAsync(string sessionId, string content, CancellationToken ct = default)
        => _service.SendMessageAsync(sessionId, content);

    public Task CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        _correlationIds.TryRemove(sessionId, out _);
        _service.CloseSession(sessionId);
        return Task.CompletedTask;
    }

    public Task AbortAsync(string sessionId, CancellationToken ct = default)
    {
        _service.Abort(sessionId);
        return Task.CompletedTask;
    }

    public Task RespondPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled,
        CancellationToken ct = default)
    {
        _service.RespondPermission(sessionId, requestId, optionId, cancelled);
        return Task.CompletedTask;
    }

    public Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
        => _service.SetConfigOptionAsync(sessionId, optionId, value, ct);

    private string? Correlation(string sessionId)
        => _correlationIds.TryGetValue(sessionId, out var c) ? c : null;

    private void Emit(string type, object payload) => Event?.Invoke(new AcpChannelEvent(type, payload));

    private void OnSessionCreated(string sessionId)
    {
        // Consume the correlation id: it binds exactly one acp:created to one open chat.
        _correlationIds.TryRemove(sessionId, out var correlationId);
        Emit("acp:created", new { sessionId, correlationId });
    }

    private void OnDelta(string sessionId, string content)
        => Emit("acp:delta", new { sessionId, content });

    private void OnReasoning(string sessionId, string content)
        => Emit("acp:reasoning", new { sessionId, content });

    private void OnIdle(string sessionId) => Emit("acp:idle", new { sessionId });

    private void OnError(string sessionId, string error)
        => Emit("acp:error", new { sessionId, correlationId = Correlation(sessionId), error });

    // Field names are the frontend's, not the service's: AcpChat reads `toolName` and
    // `result`. Renaming them here would silently blank the tool display — the payload still
    // arrives, the property is just undefined, so nothing errors and nothing shows.
    private void OnToolStart(string sessionId, string toolCallId, string title, string argsJson)
        => Emit("acp:toolStart", new { sessionId, toolCallId, toolName = title, args = argsJson });

    private void OnToolComplete(string sessionId, string toolCallId, string title, string status)
        => Emit("acp:toolComplete", new { sessionId, toolCallId, toolName = title, result = status });

    private void OnPermission(string sessionId, string requestJson)
        => Emit("acp:permissionRequest", new { sessionId, request = requestJson });

    private void OnExited(string sessionId) => Emit("acp:exited", new { sessionId });

    private void OnConfigOptions(string sessionId, IReadOnlyList<AcpConfigOption> options)
        => Emit("acp:configOptions", new { sessionId, options });

    /// <summary>
    /// Every session update, raw. The renderer needs the parts the typed events never carried —
    /// a tool call's status and streamed content, the plan, the agent's commands and mode.
    /// </summary>
    private void OnSessionUpdate(string sessionId, string kind, System.Text.Json.JsonElement update)
        => Emit("acp:update", new { sessionId, kind, update });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _tracker.Dispose();
        _correlationIds.Clear();
    }
}
