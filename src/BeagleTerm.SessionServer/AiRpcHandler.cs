using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles the <c>ai.*</c> RPC surface: <c>create</c>, <c>input</c>, <c>close</c>, and the
/// attach trio <c>list</c> / <c>attach</c> / <c>detach</c>.
///
/// <para>
/// Also owns the <see cref="AiSessionManager"/> event wiring that turns CLI output and exit into
/// <c>ai.output</c> / <c>ai.exited</c> notifications. Those go to the session's OWNER only —
/// never broadcast to every connected client, which is what an earlier version did and how one
/// GUI's Claude output reached another.
/// </para>
/// <para>
/// A disconnect releases ownership without killing the CLI; the output raised meanwhile buffers
/// in <see cref="AgentSessionJournal"/> and replays on <c>ai.attach</c>.
/// </para>
/// </summary>
internal sealed class AiRpcHandler : RpcHandlerBase
{
    private readonly AiSessionManager _aiManager;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    /// <summary>
    /// Ownership, transcript and detach state. AI output/exit must reach ONLY the client that
    /// owns the session; broadcasting to every client leaked one GUI's Claude output to another
    /// (per-connection isolation — '每連接各有其態'). Ownership is now separate from LIFETIME:
    /// a disconnect releases the session instead of killing the CLI. See
    /// <see cref="AgentSessionJournal"/>.
    /// </summary>
    private readonly AgentSessionJournal _journal = new("ai");

    public AiRpcHandler(AiSessionManager aiManager, ConcurrentDictionary<string, ServerClient> clients)
    {
        _aiManager = aiManager;
        _clients = clients;

        _aiManager.OutputReceived += OnAiOutput;
        _aiManager.SessionExited += OnAiExited;

        Register("ai.create", HandleAiCreate);
        Register("ai.input", HandleAiInput);
        Register("ai.close", HandleAiClose);
        Register("ai.list", HandleAiList);
        Register("ai.attach", HandleAiAttach);
        Register("ai.detach", HandleAiDetach);
    }

    /// <summary>
    /// Test seam: when set, invoked inside <see cref="HandleAiCreate"/>'s try-block so a test can
    /// force a marker-bearing fault and verify the handler's generic catch scrubs it through
    /// <see cref="RpcErrorScrub"/> (used by the error-disclosure sentinel tests) without spawning a
    /// real AI subprocess. Production leaves this null (a single null-check on the create path).
    /// </summary>
    internal Action? CreateFaultHookForTest { get; set; }

    /// <summary>Test seam: record a session's owner without spawning a CLI.</summary>
    internal void RegisterOwnerForTest(string sessionId, string ownerClientId)
        => _journal.Register(sessionId, ownerClientId, command: null, cwd: null);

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
            _journal.Register(sessionId, client.Id, command, cwd);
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

        // Owner-checked like acp.input / copilot.send: typing into a CLI another window holds is
        // a mutation of that window's conversation. A detached session has no holder and stays
        // usable by anyone, which is the reattach contract (see OwnershipGuard).
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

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

        // Destructive, so owner-checked BEFORE the kill (see OwnershipGuard).
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

        // An entry with no live session behind it is a close whose transcript delete failed
        // earlier; the retry has only the forgetting left to do.
        var closed = _aiManager.Close(sessionId);
        bool forgotten;
        try
        {
            forgotten = await _journal.ForgetAsync(sessionId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _journal.MarkExited(sessionId);
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "ai.close", ex, cancellationToken);
            return;
        }
        if (!closed && !forgotten)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"AI session '{sessionId}' not found", cancellationToken);
            return;
        }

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

        // Kept, not dropped: a client that was disconnected when the CLI exited must still learn
        // of the exit on reattach. The retention sweep drops it later.
        _journal.MarkExited(sessionId);
    }

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client.
    /// A detached session keeps buffering, so a reconnecting GUI is handed the output it missed
    /// rather than an empty pane. Never fanned out to other clients.
    /// </summary>
    private void SendToOwner(string sessionId, string notification)
    {
        var ownerId = _journal.RecordAndResolveOwner(sessionId, notification);
        if (ownerId is not null && _clients.TryGetValue(ownerId, out var client))
            _ = client.WriteLineAsync(notification, CancellationToken.None);
    }

    /// <summary>Lists every AI session on this host, attached or detached.</summary>
    private async Task HandleAiList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessions = _journal.List().Select(s => new
        {
            sessionId = s.SessionId,
            command = s.Command,
            cwd = s.Cwd,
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
    /// Reclaims a surviving AI session for the calling client and replays the output it missed.
    /// The response precedes the replay so the GUI has bound the sessionId before any buffered
    /// notification arrives.
    /// </summary>
    private async Task HandleAiAttach(ServerClient client, JsonRpcRequest request,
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

        var claim = await AgentSessionAttach.ClaimAsync(
            _journal, _clients, client, request, sessionId, "ai", cancellationToken);
        if (claim.HeldBy is not null) return;
        var entry = claim.Entry;
        if (entry is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"AI session '{sessionId}' not found", cancellationToken);
            return;
        }

        var summary = entry.Summarize();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionId,
            command = summary.Command,
            cwd = summary.Cwd,
            exited = summary.Exited,
            replayCount = summary.BufferedNotifications,
            droppedNotifications = summary.DroppedNotifications,
        }, cancellationToken);

        await AgentSessionAttach.ReplayAsync(entry, client, cancellationToken);
        ServerLog.Log($"AI session attached: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
    }

    /// <summary>Gives up ownership without closing the CLI.</summary>
    private Task HandleAiDetach(ServerClient client, JsonRpcRequest request,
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
    /// Releases the AI sessions a disconnecting client owned, leaving the CLI processes RUNNING —
    /// the tmux contract (<c>.claude/rules/tmux-architecture.md</c>). This used to kill them, so a
    /// GUI reload threw away a Claude conversation mid-answer.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        var released = _journal.DetachClient(clientId);
        if (released.Count > 0)
            ServerLog.Log($"AI: detached {released.Count} session(s) from a disconnecting client; the CLIs keep running");
    }

    /// <summary>Drops sessions whose CLI exited longer ago than <paramref name="cutoff"/>.</summary>
    internal int PruneExitedSessions(DateTime cutoff) => _journal.PruneExited(cutoff);
}
