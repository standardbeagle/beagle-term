using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Bridges frontend acp:* messages to ACP agent sessions. Routes by sessionManagerId:
/// a non-"local" channel runs the agent on the remote host via the session bridge
/// (acp.* RPC → AcpRpcHandler on the SessionServer), so /acp behaves like Claude/Copilot
/// across local/WSL/SSH. Local sessions use the in-GUI <see cref="AcpService"/>.
/// Mirrors <see cref="AiChatMessageHandler"/>'s correlationId discipline.
/// </summary>
internal sealed class AcpMessageHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly AcpService _acpService;
    private readonly SessionContextManager _contextManager;

    private readonly ConcurrentDictionary<string, string> _correlationIds = new();
    private readonly ConcurrentDictionary<string, BridgeSessionContext> _remoteSessions = new();
    private readonly ConcurrentDictionary<BridgeSessionContext, EventHandler<WorkspaceNotificationEventArgs>> _wiredContexts = new();
    private readonly EventSubscriptionTracker _tracker = new();

    /// <summary>Remote SessionServer acp.* notifications -> frontend acp:* message types.</summary>
    private static readonly IReadOnlyDictionary<string, string> AcpNotificationMap =
        new Dictionary<string, string>
        {
            ["acp.created"] = "acp:created",
            ["acp.delta"] = "acp:delta",
            ["acp.reasoning"] = "acp:reasoning",
            ["acp.idle"] = "acp:idle",
            ["acp.error"] = "acp:error",
            ["acp.exited"] = "acp:exited",
            ["acp.toolStart"] = "acp:toolStart",
            ["acp.toolComplete"] = "acp:toolComplete",
            ["acp.permissionRequest"] = "acp:permissionRequest",
        };

    public AcpMessageHandler(
        MessageSender sender, SessionManager sessionManager, AcpService acpService,
        SessionContextManager contextManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _acpService = acpService;
        _contextManager = contextManager;

        _tracker.Track(
            () => _acpService.SessionCreated += OnLocalSessionCreated,
            () => _acpService.SessionCreated -= OnLocalSessionCreated);
    }

    private void OnLocalSessionCreated(string sessionId)
    {
        try
        {
            _correlationIds.TryRemove(sessionId, out var correlationId);
            _sender.Send("acp:created", new { sessionId, correlationId });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Failed to send acp:created: {ex.Message}");
        }
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("acp:create", HandleCreateAsync);
        register("acp:input", HandleInputAsync);
        register("acp:close", HandleCloseAsync);
        register("acp:abort", HandleAbortAsync);
        register("acp:permissionResponse", HandlePermissionResponseAsync);
    }

    private BridgeSessionContext? ResolveRemoteContext(string? sessionManagerId)
    {
        if (string.IsNullOrEmpty(sessionManagerId))
            return null;
        if (_contextManager.TryGetContext(sessionManagerId) is not BridgeSessionContext ctx)
            return null;
        return ctx.ConnectionKey == "local" ? null : ctx;
    }

    private async Task HandleCreateAsync(JsonElement payload)
    {
        var initialPrompt = payload.TryGetProperty("initialPrompt", out var p) ? p.GetString() : null;
        var command = payload.TryGetProperty("command", out var c) ? c.GetString() : null;
        var correlationId = payload.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null;
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var sm) ? sm.GetString() : null;

        var sessionId = Guid.NewGuid().ToString();
        var remote = ResolveRemoteContext(sessionManagerId);

        if (remote is not null)
        {
            try
            {
                EnsureAcpForwarding(remote);
                _remoteSessions[sessionId] = remote;

                string? cwd = null;
                try { cwd = remote.GetCurrentDirectory(); } catch { /* non-critical */ }

                await remote.CreateAcpSessionAsync(sessionId, correlationId, command, cwd, initialPrompt);
            }
            catch (Exception ex)
            {
                _remoteSessions.TryRemove(sessionId, out _);
                _sender.Send("acp:error", new { sessionId, correlationId, error = $"Failed to start remote ACP agent: {ex.Message}" });
            }
            return;
        }

        // Local channel: in-GUI AcpService.
        string? localCwd = null;
        try
        {
            var psSession = _sessionManager.GetOrCreateDefaultSession();
            localCwd = psSession?.GetCurrentDirectory() ?? Directory.GetCurrentDirectory();
        }
        catch { /* non-critical */ }

        if (correlationId != null)
            _correlationIds[sessionId] = correlationId;

        try
        {
            await _acpService.CreateSessionAsync(initialPrompt, localCwd, command, sessionId);
        }
        catch (Exception ex)
        {
            _correlationIds.TryRemove(sessionId, out _);
            _sender.Send("acp:error", new { sessionId, correlationId, error = $"Failed to start ACP agent: {ex.Message}" });
        }
    }

    /// <summary>Subscribe acp.* notification forwarding on a remote bridge context once (tracked).</summary>
    private void EnsureAcpForwarding(BridgeSessionContext ctx)
    {
        if (_wiredContexts.ContainsKey(ctx))
            return;

        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (!AcpNotificationMap.TryGetValue(e.Method, out var frontendType))
                return;
            if (e.Params is not { } p)
                return;
            try { _sender.Send(frontendType, JsonSerializer.Deserialize<object>(p.GetRawText())!); }
            catch (Exception ex) { DiagnosticLog.Log($"Failed to forward {e.Method}: {ex.Message}"); }
        };

        if (_wiredContexts.TryAdd(ctx, handler))
        {
            _tracker.Track(
                () => ctx.SubscribeNotifications(handler),
                () => ctx.UnsubscribeNotifications(handler));
        }
    }

    private async Task HandleInputAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var content = payload.GetProperty("content").GetString() ?? "";

        try
        {
            if (_remoteSessions.TryGetValue(sessionId, out var ctx))
                await ctx.SendAcpMessageAsync(sessionId, content);
            else
                await _acpService.SendMessageAsync(sessionId, content);
        }
        catch (Exception ex) { _sender.SendError($"Failed to send to ACP session {sessionId}: {ex.Message}"); }
    }

    private async Task HandleCloseAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        try
        {
            if (_remoteSessions.TryRemove(sessionId, out var ctx))
                await ctx.CloseAcpSessionAsync(sessionId);
            else
                _acpService.CloseSession(sessionId);
        }
        catch (Exception ex) { DiagnosticLog.Log($"acp:close failed for {sessionId}: {ex.Message}"); }
    }

    private async Task HandleAbortAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        try
        {
            if (_remoteSessions.TryGetValue(sessionId, out var ctx))
                await ctx.AbortAcpSessionAsync(sessionId);
            else
                _acpService.Abort(sessionId);
        }
        catch (Exception ex) { DiagnosticLog.Log($"acp:abort failed for {sessionId}: {ex.Message}"); }
    }

    private async Task HandlePermissionResponseAsync(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var requestId = payload.GetProperty("requestId").GetString()!;
        var optionId = payload.TryGetProperty("optionId", out var o) ? o.GetString() : null;
        var cancelled = payload.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True;

        try
        {
            if (_remoteSessions.TryGetValue(sessionId, out var ctx))
                await ctx.RespondAcpPermissionAsync(sessionId, requestId, optionId, cancelled);
            else
                _acpService.RespondPermission(sessionId, requestId, optionId, cancelled);
        }
        catch (Exception ex) { DiagnosticLog.Log($"acp:permissionResponse failed for {sessionId}: {ex.Message}"); }
    }

    public void Dispose()
    {
        _tracker.Dispose();
    }
}
