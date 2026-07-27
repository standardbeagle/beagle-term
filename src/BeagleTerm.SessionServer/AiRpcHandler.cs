using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all ai.* RPC methods: create, input, close.
/// Also owns the AiSessionManager event wiring for broadcasting
/// ai.output and ai.exited notifications to connected clients.
/// </summary>
internal sealed class AiRpcHandler : RpcHandlerBase
{
    private readonly AiSessionManager _aiManager;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    // sessionId -> owning clientId. AI output/exit must reach ONLY the client that created
    // the session; broadcasting to every client leaked one GUI's Claude/Copilot output to
    // another (per-connection isolation — '每連接各有其態').
    private readonly ConcurrentDictionary<string, string> _sessionOwners = new();

    public AiRpcHandler(AiSessionManager aiManager, ConcurrentDictionary<string, ServerClient> clients)
    {
        _aiManager = aiManager;
        _clients = clients;

        _aiManager.OutputReceived += OnAiOutput;
        _aiManager.SessionExited += OnAiExited;

        Register("ai.create", HandleAiCreate);
        Register("ai.input", HandleAiInput);
        Register("ai.close", HandleAiClose);
    }

    /// <summary>
    /// Test seam: when set, invoked inside <see cref="HandleAiCreate"/>'s try-block so a test can
    /// force a marker-bearing fault and verify the handler's generic catch scrubs it through
    /// <see cref="RpcErrorScrub"/> (used by the error-disclosure sentinel tests) without spawning a
    /// real AI subprocess. Production leaves this null (a single null-check on the create path).
    /// </summary>
    internal Action? CreateFaultHookForTest { get; set; }

    private async Task HandleAiCreate(ServerClient client, JsonRpcRequest request,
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

        var command = request.GetStringParam("command") ?? "claude";
        var cwd = request.GetStringParam("cwd")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var args = Array.Empty<string>();
        if (request.GetParam("args") is { } argsEl && argsEl.ValueKind == JsonValueKind.Array)
        {
            args = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        try
        {
            CreateFaultHookForTest?.Invoke();
            var pid = _aiManager.Create(sessionId, command, args, cwd);
            _sessionOwners[sessionId] = client.Id;
            ServerLog.Log($"AI session created: id={sessionId} command={command} pid={pid} owner={client.Id[..Math.Min(8, client.Id.Length)]}");

            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                pid,
                command,
                cwd
            }, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                ex.Message, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "ai.create", ex,
                cancellationToken);
        }
    }

    private async Task HandleAiInput(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var text = request.GetStringParam("text");

        if (string.IsNullOrEmpty(sessionId) || text is null)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' and/or 'text' parameter", cancellationToken);
            return;
        }

        try
        {
            _aiManager.Input(sessionId, text);

            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"AI session '{sessionId}' not found", cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "ai.input", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("ai.input", ex);
        }
    }

    private async Task HandleAiClose(ServerClient client, JsonRpcRequest request,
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

        var closed = _aiManager.Close(sessionId);
        if (!closed)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"AI session '{sessionId}' not found", cancellationToken);
            return;
        }

        _sessionOwners.TryRemove(sessionId, out _);
        ServerLog.Log($"AI session closed: id={sessionId}");
        await client.WriteResponseAsync(request.Id, new { sessionId, closed = true },
            cancellationToken);
    }

    private void OnAiOutput(string sessionId, string data)
    {
        var notification = JsonRpcProtocol.SerializeNotification("ai.output", new
        {
            sessionId,
            data
        });
        SendToOwner(sessionId, notification);
    }

    private void OnAiExited(string sessionId, int exitCode)
    {
        ServerLog.Log($"AI session exited: id={sessionId} exitCode={exitCode}");

        var notification = JsonRpcProtocol.SerializeNotification("ai.exited", new
        {
            sessionId,
            exitCode
        });
        SendToOwner(sessionId, notification);
        _sessionOwners.TryRemove(sessionId, out _);
    }

    /// <summary>Sends a notification only to the client that owns the AI session.</summary>
    private void SendToOwner(string sessionId, string notification)
    {
        if (_sessionOwners.TryGetValue(sessionId, out var ownerId)
            && _clients.TryGetValue(ownerId, out var client))
        {
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        }
        // No owner (already disconnected/closed): drop — never fan out to other clients.
    }

    /// <summary>
    /// Closes and unregisters every AI session owned by a disconnecting client so its
    /// subprocesses aren't orphaned and its session→owner entries don't leak.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        foreach (var (sessionId, ownerId) in _sessionOwners)
        {
            if (ownerId != clientId) continue;
            if (_sessionOwners.TryRemove(sessionId, out _))
            {
                try { _aiManager.Close(sessionId); }
                catch (Exception ex)
                {
                    ServerLog.Log($"AI CleanupClient: close {sessionId} threw: {ex.Message}");
                }
            }
        }
    }
}
