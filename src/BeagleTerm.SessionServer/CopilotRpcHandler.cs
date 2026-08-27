using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;
using GitHub.Copilot.SDK;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles the <c>copilot.*</c> RPC surface: <c>create</c>, <c>send</c>, <c>abort</c>,
/// <c>kill</c>, <c>listModels</c>, <c>authStatus</c>, and the attach trio <c>list</c> /
/// <c>attach</c> / <c>detach</c>.
///
/// <para>
/// Wraps the GitHub Copilot SDK (CopilotClient + CopilotSession) and forwards SDK events as
/// JSON-RPC notifications to the session's OWNER. Not broadcast: an earlier
/// <c>BroadcastNotification</c> sent one GUI's Copilot stream to every connected client, and
/// this docstring went on claiming that was the design long after it was fixed.
/// </para>
/// <para>
/// A disconnect releases ownership without disposing the session; what it produces meanwhile
/// buffers in <see cref="AgentSessionJournal"/> and replays on <c>copilot.attach</c>.
/// </para>
/// </summary>
internal sealed class CopilotRpcHandler : RpcHandlerBase, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private CopilotClient? _client;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SessionWrapper> _sessions = new();
    /// <summary>
    /// Ownership, transcript and detach state. Copilot events must reach only the owning client
    /// (per-connection isolation); an earlier BroadcastNotification leaked one GUI's Copilot
    /// stream to every connected client. Ownership is separate from LIFETIME: a disconnect
    /// releases the session instead of disposing it. See <see cref="AgentSessionJournal"/>.
    /// </summary>
    private readonly AgentSessionJournal _journal = new("copilot");
    private int _disposed;

    public CopilotRpcHandler(ConcurrentDictionary<string, ServerClient> clients)
    {
        _clients = clients;

        Register("copilot.create", HandleCreate);
        Register("copilot.send", HandleSend);
        Register("copilot.abort", HandleAbort);
        Register("copilot.kill", HandleKill);
        Register("copilot.listModels", HandleListModels);
        Register("copilot.authStatus", HandleAuthStatus);
        Register("copilot.list", HandleList);
        Register("copilot.attach", HandleAttach);
        Register("copilot.detach", HandleDetach);
    }

    /// <summary>
    /// Test seam: registers a session wrapper with no live SDK session so a subsequent
    /// <c>copilot.send</c> deterministically faults through the handler's catch (used by the
    /// error-disclosure sentinel tests) without starting a real Copilot client/subprocess.
    /// </summary>
    internal void SeedNullSessionForTest(string sessionId) =>
        _sessions[sessionId] = new SessionWrapper(sessionId);

    /// <summary>
    /// Test seam: registers a DETACHED journal entry holding one buffered notification — the
    /// state <c>copilot.attach</c> reclaims after the owning GUI disconnected mid-turn — without
    /// starting a real Copilot client/subprocess.
    /// </summary>
    internal void SeedDetachedJournalSessionForTest(
        string sessionId, string model, string bufferedNotification)
    {
        var entry = _journal.Register(sessionId, "departed-client", model, cwd: null);
        entry.DetachIf("departed-client");
        entry.Record(bufferedNotification);
    }

    private async Task HandleCreate(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        var correlationId = request.GetStringParam("correlationId");
        var model = request.GetStringParam("model");
        var systemPrompt = request.GetStringParam("systemPrompt");
        var initialPrompt = request.GetStringParam("initialPrompt");

        try
        {
            await EnsureClientStartedAsync();

            var wrapper = new SessionWrapper(sessionId);

            var session = await _client!.CreateSessionAsync(new SessionConfig
            {
                Model = model ?? "gpt-4.1",
                Streaming = true,
                SystemMessage = new SystemMessageConfig
                {
                    Content = BuildSystemMessage(systemPrompt),
                    Mode = SystemMessageMode.Append
                },
                InfiniteSessions = new InfiniteSessionConfig { Enabled = true },
                // The SDK requires a permission handler; auto-approve to match the
                // non-interactive OnUserInputRequest posture on the server side.
                OnPermissionRequest = (req, invocation) =>
                    Task.FromResult(new PermissionRequestResult { Kind = PermissionRequestResultKind.Approved }),
                OnUserInputRequest = async (req, invocation) =>
                {
                    SendToOwner(sessionId, "copilot.inputRequest", new
                    {
                        sessionId,
                        question = req.Question ?? ""
                    });
                    var tcs = new TaskCompletionSource<UserInputResponse>();
                    Volatile.Write(ref wrapper.PendingInputRequest, tcs);
                    return await tcs.Task.ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            wrapper.Session = session;

            if (!_sessions.TryAdd(sessionId, wrapper))
            {
                await session.DisposeAsync().ConfigureAwait(false);
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session ID collision: {sessionId}", cancellationToken);
                return;
            }

            _journal.Register(sessionId, client.Id, model ?? "gpt-4.1", cwd: null);
            WireSessionEvents(session, sessionId, wrapper);

            await client.WriteResponseAsync(request.Id, new { sessionId, correlationId },
                cancellationToken);

            SendToOwner(sessionId, "copilot.created", new { sessionId, correlationId });

            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                await session.SendAsync(new MessageOptions { Prompt = initialPrompt })
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(sessionId, out _);
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.create", ex,
                cancellationToken);
        }
    }

    private async Task HandleSend(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var content = request.GetStringParam("content");

        if (string.IsNullOrEmpty(sessionId) || content is null)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' and/or 'content' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var wrapper))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Copilot session '{sessionId}' not found", cancellationToken);
            return;
        }

        try
        {
            var tcs = Interlocked.Exchange(ref wrapper.PendingInputRequest, null);
            if (tcs != null)
            {
                tcs.SetResult(new UserInputResponse { Answer = content, WasFreeform = true });
            }
            else
            {
                var session = wrapper.Session
                    ?? throw new InvalidOperationException($"Session {sessionId} not initialized");
                await session.SendAsync(new MessageOptions { Prompt = content })
                    .ConfigureAwait(false);
            }

            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.send", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("copilot.send", ex);
        }
    }

    private async Task HandleAbort(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var wrapper) || wrapper.Session is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Copilot session '{sessionId}' not found", cancellationToken);
            return;
        }

        try
        {
            await wrapper.Session.AbortAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.abort", ex,
                cancellationToken);
        }
    }

    private async Task HandleKill(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryRemove(sessionId, out var wrapper))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Copilot session '{sessionId}' not found", cancellationToken);
            return;
        }

        try
        {
            if (wrapper.Session is { } session)
            {
                try { await session.AbortAsync().ConfigureAwait(false); }
                catch { /* best-effort abort before dispose */ }
                await session.DisposeAsync().ConfigureAwait(false);
            }

            // Send BEFORE forgetting: dropping the journal entry first would discard the exit
            // notification, which is exactly what the old owner-map ordering did.
            SendToOwner(sessionId, "copilot.exited", new { sessionId });
            _journal.Forget(sessionId);
            ServerLog.Log($"Copilot session killed: id={sessionId}");
            await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.kill", ex,
                cancellationToken);
        }
    }

    private async Task HandleListModels(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            await EnsureClientStartedAsync();
            var models = await _client!.ListModelsAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new
            {
                models = models.Select(m => new { id = m.Id, name = m.Name ?? m.Id }).ToArray()
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.listModels", ex,
                cancellationToken);
        }
    }

    private async Task HandleAuthStatus(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            await EnsureClientStartedAsync();
            var authStatus = await _client!.GetAuthStatusAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new
            {
                status = authStatus.StatusMessage ?? "unknown",
                isAuthenticated = authStatus.IsAuthenticated
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.authStatus", ex,
                cancellationToken);
        }
    }

    private void WireSessionEvents(CopilotSession session, string sessionId, SessionWrapper wrapper)
    {
        session.On(evt =>
        {
            try
            {
                switch (evt)
                {
                    case AssistantMessageDeltaEvent delta:
                        SendToOwner(sessionId, "copilot.delta", new
                        {
                            sessionId,
                            content = delta.Data.DeltaContent ?? ""
                        });
                        break;

                    case AssistantReasoningDeltaEvent reasoning:
                        SendToOwner(sessionId, "copilot.reasoning", new
                        {
                            sessionId,
                            content = reasoning.Data.DeltaContent ?? ""
                        });
                        break;

                    case ToolExecutionStartEvent toolStart:
                    {
                        var callId = toolStart.Data.ToolCallId ?? "";
                        var name = toolStart.Data.ToolName ?? "unknown";
                        if (!string.IsNullOrEmpty(callId))
                            wrapper.ToolCallIdToName[callId] = name;
                        SendToOwner(sessionId, "copilot.toolStart", new
                        {
                            sessionId,
                            toolCallId = callId,
                            toolName = name,
                            args = ""
                        });
                        break;
                    }

                    case ToolExecutionCompleteEvent toolDone:
                    {
                        var doneCallId = toolDone.Data.ToolCallId ?? "unknown";
                        wrapper.ToolCallIdToName.TryRemove(doneCallId, out var doneName);
                        SendToOwner(sessionId, "copilot.toolComplete", new
                        {
                            sessionId,
                            toolCallId = doneCallId,
                            toolName = doneName ?? "unknown",
                            result = toolDone.Data.Result?.Content ?? ""
                        });
                        break;
                    }

                    case SessionCompactionStartEvent:
                        SendToOwner(sessionId, "copilot.compactionStart", new { sessionId });
                        break;

                    case SessionCompactionCompleteEvent:
                        SendToOwner(sessionId, "copilot.compactionComplete", new { sessionId });
                        break;

                    case SessionIdleEvent:
                        SendToOwner(sessionId, "copilot.idle", new { sessionId });
                        break;

                    case SessionErrorEvent err:
                        SendToOwner(sessionId, "copilot.error", new
                        {
                            sessionId,
                            error = err.Data.Message ?? "Unknown error"
                        });
                        break;
                }
            }
            catch (Exception ex)
            {
                ServerLog.Log($"Copilot event handler error for session {sessionId}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client.
    /// A detached session keeps buffering so a reconnecting GUI is replayed the stream it missed.
    /// Never fanned out to other clients.
    /// </summary>
    private void SendToOwner(string sessionId, string method, object payload)
    {
        var notification = JsonRpcProtocol.SerializeNotification(method, payload);
        var ownerId = _journal.RecordAndResolveOwner(sessionId, notification);
        if (ownerId is not null && _clients.TryGetValue(ownerId, out var client))
            _ = client.WriteLineAsync(notification, CancellationToken.None);
    }

    /// <summary>Lists every Copilot session on this host, attached or detached.</summary>
    private async Task HandleList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessions = _journal.List().Select(s => new
        {
            sessionId = s.SessionId,
            model = s.Command,
            attached = s.Attached,
            exited = s.Exited,
            created = s.Created,
            lastActivity = s.LastActivity,
            bufferedNotifications = s.BufferedNotifications,
            droppedNotifications = s.DroppedNotifications,
        }).ToList();

        await client.WriteResponseAsync(request.Id, new { sessions }, cancellationToken);
    }

    /// <summary>
    /// Reclaims a surviving Copilot session for the calling client and replays what it missed.
    /// The response precedes the replay so the GUI has bound the sessionId first.
    /// </summary>
    private async Task HandleAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        var entry = _journal.Attach(sessionId, client.Id);
        if (entry is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Copilot session '{sessionId}' not found", cancellationToken);
            return;
        }

        var correlationId = request.GetStringParam("correlationId");
        var summary = entry.Summarize();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionId,
            correlationId,
            model = summary.Command,
            exited = summary.Exited,
            replayCount = summary.BufferedNotifications,
            droppedNotifications = summary.DroppedNotifications,
        }, cancellationToken);

        // A synthesized created, carrying THIS attach's correlation id, ahead of the replay —
        // the same ordering AcpRpcHandler.HandleAttach guarantees. The GUI binds its sessionId
        // on created and drops notifications for sessions it has not heard of, so the backlog
        // must not overtake it. The transcript's own original created is replayed too, but with
        // the previous correlation id, which the GUI ignores.
        await client.WriteLineAsync(
            JsonRpcProtocol.SerializeNotification("copilot.created", new { sessionId, correlationId }),
            cancellationToken);

        await AgentSessionAttach.ReplayAsync(entry, client, cancellationToken);
        ServerLog.Log($"Copilot session attached: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
    }

    /// <summary>Gives up ownership without disposing the session.</summary>
    private Task HandleDetach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId) && _journal.TryGet(sessionId, out var entry))
            entry.DetachIf(client.Id);

        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { sessionId, detached = true },
                cancellationToken);
    }

    /// <summary>
    /// Releases the Copilot sessions a disconnecting client owned, leaving them ALIVE — the tmux
    /// contract (<c>.claude/rules/tmux-architecture.md</c>). This used to dispose them, so a GUI
    /// reload discarded an in-flight Copilot conversation.
    /// </summary>
    public Task CleanupClient(string clientId)
    {
        var released = _journal.DetachClient(clientId);
        if (released.Count > 0)
            ServerLog.Log($"Copilot: detached {released.Count} session(s) from a disconnecting client; the sessions stay alive");
        return Task.CompletedTask;
    }

    /// <summary>Drops sessions whose agent exited longer ago than <paramref name="cutoff"/>.</summary>
    internal int PruneExitedSessions(DateTime cutoff) => _journal.PruneExited(cutoff);

    private async Task EnsureClientStartedAsync()
    {
        if (_client != null) return;

        await _clientLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client != null) return;

            var cliPath = ResolveCopilotCliPath();
            var options = cliPath != null ? new CopilotClientOptions { CliPath = cliPath } : null;
            var copilotClient = new CopilotClient(options);
            try
            {
                await copilotClient.StartAsync().ConfigureAwait(false);
                _client = copilotClient;
            }
            catch
            {
                await copilotClient.DisposeAsync().ConfigureAwait(false);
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

    private static string? ResolveCopilotCliPath()
    {
        var envPath = Environment.GetEnvironmentVariable("BEAGLE_COPILOT_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        var exeName = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string BuildSystemMessage(string? additionalContext)
    {
        const string baseMessage = """
            You are a PowerShell expert assistant running inside BeagleTerm, a modern PowerShell terminal.
            The user is working in a PowerShell 7.5 terminal on their local machine.
            When suggesting commands, prefer PowerShell cmdlets over Unix aliases.
            When showing code, use PowerShell syntax.
            Be concise and practical. When suggesting a command, format it as a code block so the user can easily copy it.
            """;

        if (!string.IsNullOrWhiteSpace(additionalContext))
            return $"{baseMessage}\n\nAdditional context:\n{additionalContext}";

        return baseMessage;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        var sessions = _sessions.Values.ToList();
        _sessions.Clear();

        foreach (var wrapper in sessions)
        {
            if (wrapper.Session is { } session)
            {
                try { await session.AbortAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }

                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }
            }
        }

        if (_client != null)
        {
            try { await _client.DisposeAsync().ConfigureAwait(false); }
            catch { /* best-effort */ }
            _client = null;
        }

        _clientLock.Dispose();
    }

    private sealed class SessionWrapper(string id)
    {
        public string Id { get; } = id;
        public CopilotSession? Session { get; set; }
        public TaskCompletionSource<UserInputResponse>? PendingInputRequest;
        public readonly ConcurrentDictionary<string, string> ToolCallIdToName = new();
    }
}
