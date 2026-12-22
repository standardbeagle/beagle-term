using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Forwards the frontend <c>filetree:*</c> messages through the active session's
/// <see cref="ISessionBridge"/> to the SessionServer's <c>filetree.*</c> capability RPCs.
///
/// This is a thin GUI forwarder only — all enumeration, stat, and watch logic lives on the
/// server (single-source-of-truth). The bridge abstracts local / WSL / SSH, so there is no
/// connection-kind branching here (uniform-behaviour rule). Server <c>filetree.event</c>
/// notifications are mapped to the frontend <c>filetree:event</c> message by
/// <see cref="BridgeNotificationRouter"/> (wired in <see cref="SmHandler"/>).
///
/// Every result echoes the request's <c>correlationId</c> and <c>sessionManagerId</c> so the
/// frontend store can match responses without null===null ambiguity (correlation-ids rule).
/// </summary>
internal sealed class FileTreeMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;

    /// <summary>
    /// A shell's session has a context. A terminal tile's has none (only <c>createSession</c> registers one), but its
    /// session manager is on a known host, and that host lists the folder the terminal is in.
    /// </summary>
    public FileTreeMessageHandler(MessageSender sender, SessionContextManager sessionContextManager,
        SessionManagerBridgeResolver routes)
        : this(sender, async id =>
            await SessionContextResolution.ResolveBridgeAsync(sessionContextManager, id).ConfigureAwait(false)
            ?? (id is null ? null : await routes.TryKnownBridgeAsync(id).ConfigureAwait(false))) { }

    internal FileTreeMessageHandler(MessageSender sender,
        Func<string?, Task<ISessionBridge?>> resolveBridge)
    {
        _sender = sender;
        _resolveBridge = resolveBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("filetree:list", p => Answered("filetree:listResult", p, HandleList));
        register("filetree:stat", p => Answered("filetree:statResult", p, HandleStat));
        register("filetree:watch", p => Answered("filetree:watchResult", p, HandleWatch));
        register("filetree:unwatch", p => Answered("filetree:unwatchResult", p, HandleUnwatch));
    }

    /// <summary>
    /// Answers on the request's own result event when the handler throws — no local session yet,
    /// an unknown session, a bridge that died mid-call. The dispatcher's catch-all answers on the
    /// generic <c>error</c>, which the file tree does not subscribe to, so the caller waited out
    /// its whole silence deadline for a failure that had already happened.
    /// </summary>
    private async Task Answered(string eventName, JsonElement payload, Func<JsonElement, Task> handler)
    {
        try
        {
            await handler(payload);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileTreeMessageHandler] {eventName} failed: {ex}");
            var ids = RequestIds.From(payload);
            SendError(eventName, ids.CorrelationId, ids.RoutingSessionId, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleList(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId;
        var correlationId = ids.CorrelationId;
        var path = JsonPayload.String(payload, "path");
        var depth = payload.TryGetProperty("depth", out var depthEl)
            && depthEl.ValueKind == JsonValueKind.Number
                ? depthEl.GetInt32() : 1;

        if (string.IsNullOrEmpty(path))
        {
            SendError("filetree:listResult", correlationId, sessionManagerId,
                "Missing 'path' parameter");
            return;
        }

        var bridge = await _resolveBridge(sessionManagerId);
        if (bridge is null)
        {
            SendError("filetree:listResult", correlationId, sessionManagerId,
                "No session bridge available");
            return;
        }

        var outcome = await new FileTreeProxy(bridge).ListAsync(path, depth);
        if (outcome.Result is not { } result)
        {
            SendError("filetree:listResult", correlationId, sessionManagerId, outcome.Error!);
            return;
        }
        _sender.Send("filetree:listResult", new
        {
            correlationId, sessionManagerId, path, depth,
            entries = result.Entries, truncated = result.Truncated, error = (string?)null
        });
    }

    private async Task HandleStat(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId;
        var correlationId = ids.CorrelationId;
        var path = JsonPayload.String(payload, "path");

        if (string.IsNullOrEmpty(path))
        {
            SendError("filetree:statResult", correlationId, sessionManagerId,
                "Missing 'path' parameter");
            return;
        }

        var bridge = await _resolveBridge(sessionManagerId);
        if (bridge is null)
        {
            SendError("filetree:statResult", correlationId, sessionManagerId,
                "No session bridge available");
            return;
        }

        var outcome = await new FileTreeProxy(bridge).StatAsync(path);
        if (outcome.Result is not { } result)
        {
            SendError("filetree:statResult", correlationId, sessionManagerId, outcome.Error!);
            return;
        }
        _sender.Send("filetree:statResult", new
        {
            correlationId, sessionManagerId, path, entry = result.Entry, found = result.Found,
            error = (string?)null
        });
    }

    private async Task HandleWatch(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId;
        var correlationId = ids.CorrelationId;
        var path = JsonPayload.String(payload, "path");

        if (string.IsNullOrEmpty(path))
        {
            SendError("filetree:watchResult", correlationId, sessionManagerId,
                "Missing 'path' parameter");
            return;
        }

        var bridge = await _resolveBridge(sessionManagerId);
        if (bridge is null)
        {
            SendError("filetree:watchResult", correlationId, sessionManagerId,
                "No session bridge available");
            return;
        }

        var outcome = await new FileTreeProxy(bridge).WatchAsync(path, sessionManagerId);
        if (outcome.Result is not { } result)
        {
            SendError("filetree:watchResult", correlationId, sessionManagerId, outcome.Error!);
            return;
        }
        _sender.Send("filetree:watchResult", new
            { correlationId, sessionManagerId, path, watching = result.Watching });
    }

    private async Task HandleUnwatch(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId;
        var correlationId = ids.CorrelationId;
        var path = JsonPayload.String(payload, "path");

        if (string.IsNullOrEmpty(path))
        {
            SendError("filetree:unwatchResult", correlationId, sessionManagerId,
                "Missing 'path' parameter");
            return;
        }

        var bridge = await _resolveBridge(sessionManagerId);
        if (bridge is null)
        {
            SendError("filetree:unwatchResult", correlationId, sessionManagerId,
                "No session bridge available");
            return;
        }

        var outcome = await new FileTreeProxy(bridge).UnwatchAsync(path, sessionManagerId);
        if (outcome.Result is not { } result)
        {
            SendError("filetree:unwatchResult", correlationId, sessionManagerId, outcome.Error!);
            return;
        }
        _sender.Send("filetree:unwatchResult", new
            { correlationId, sessionManagerId, path, watching = result.Watching });
    }

    private void SendError(string eventName, string? correlationId, string? sessionManagerId,
        string error) => _sender.Send(eventName, new { correlationId, sessionManagerId, error });
}
