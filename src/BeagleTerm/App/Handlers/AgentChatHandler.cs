using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// A paired phone's <c>/acp</c> chats (docs/design/web-client/DESIGN.md, "Agent chats"). Every message here is a
/// DEVICE's — the desktop page drives its chats through <c>acp:*</c> (<see cref="AcpMessageHandler"/>) — and the web
/// host's gate decides which scope may send which (<c>DeviceGate.Chats</c>). Each is routed like every other read, to
/// the daemon that owns the chat, named by the request's <c>sessionManagerId</c> (a remote host's route id), else
/// this computer's.
///
/// <list type="bullet">
/// <item><c>chat:list</c> → <c>acp.list</c>: the host's chats, as display fields only — the agent by its registered id,
/// never its command line; where it works by its project and folder (the daemon's place).</item>
/// <item><c>chat:watch {sessionId}</c> → <c>acp.watch</c>: the conversation so far, then live, as <c>chat:event
/// {watchId, chatId, event}</c> — never an attach, so the window that holds the chat keeps it. On the web host the
/// hub sends each event to the socket that holds the watch. <c>chat:unwatch {watchId}</c> ends one.</item>
/// <item><c>chat:prompt</c>, <c>chat:cancel</c>, <c>chat:answer</c>, <c>chat:setOption</c> → <c>acp.input</c>,
/// <c>acp.abort</c>, <c>acp.permissionResponse</c>, <c>acp.setConfigOption</c>, as the user's window: the daemon
/// lets a window that watches a chat act on it, whichever window holds it, so an answer from the phone counts as the
/// user's — the same standing as the phone's typing into an agent's terminal.</item>
/// <item><c>chat:start {project, agent, prompt?}</c> → <c>acp.create {project, command: agent, unheld}</c>: a new chat
/// in a project's checkout on its host; <c>chat:resume {sessionId}</c> → <c>acp.create {resumeOf, unheld}</c>: an ended
/// chat started again over its own conversation. The device names a project key, a registered agent and a chat — the
/// daemon picks the folder and the launch.</item>
/// </list>
/// </summary>
internal sealed class AgentChatHandler : IMessageHandler, IDisposable
{
    private const int MaxIdChars = 128;
    private const int MaxKeyChars = 2048;
    /// <summary>A prompt from the phone's composer (the desktop chat's own bound is the agent's).</summary>
    internal const int MaxPromptChars = 32 * 1024;
    private const int MaxValueChars = 512;
    /// <summary>An answer to an agent's question (elicitation): a small form.</summary>
    private const int MaxAnswerChars = 16 * 1024;

    /// <summary>The agents a phone may start a chat with (<c>AcpAgentRegistry</c>'s offered ids).</summary>
    internal static readonly IReadOnlySet<string> StartableAgents =
        new HashSet<string>(["agy", "opencode", "codex", "cursor", "copilot"], StringComparer.Ordinal);

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;
    private readonly EventSubscriptionTracker _tracker = new();
    private readonly ConcurrentDictionary<ISessionBridge, List<IDisposable>> _wired = new();

    /*
     * The order a phone sees: the watch's reply, THEN its events. The daemon writes them in that order, but the reply
     * completes a task whose continuation runs later while the bridge's read loop forwards the next notifications at
     * once — so the conversation could reach the page (and the web host, which routes an event by a watch it learns
     * from the reply) ahead of the reply that names its watch, and be dropped. Events for a chat whose watch is being
     * made wait here until the reply has been sent.
     */
    private readonly object _orderLock = new();
    private readonly HashSet<string> _knownWatches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string WatchId, object Payload)>> _heldByChat = new(StringComparer.Ordinal);
    /// <summary>Events held for one chat while its watch is made (the snapshot is the bulk: a whole conversation).</summary>
    internal const int MaxHeldEvents = 20_000;
    private const int MaxKnownWatches = 1024;

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public AgentChatHandler(MessageSender sender, SessionManagerBridgeResolver routes, SessionTransportRegistry registry,
        Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _defaultSessionManagerId = defaultSessionManagerId;
        _ = registry;
        _pipeline = new BridgeRequestPipeline(routes, (bridge, _) => Wire(bridge), nameof(AgentChatHandler)) { NamesUnreachable = true };
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("chat:list", HandleListAsync);
        register("chat:watch", HandleWatchAsync);
        register("chat:unwatch", HandleUnwatchAsync);
        register("chat:prompt", HandlePromptAsync);
        register("chat:cancel", HandleCancelAsync);
        register("chat:answer", HandleAnswerAsync);
        register("chat:setOption", HandleSetOptionAsync);
        register("chat:terminalRead", HandleTerminalReadAsync);
        register("chat:history", HandleHistoryAsync);
        register("chat:terminalStop", HandleTerminalStopAsync);
        register("chat:start", HandleStartAsync);
        register("chat:resume", HandleResumeAsync);
    }

    private (string? SessionManagerId, ReplyScope Scope) Begin(string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        return (sessionManagerId, ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId));
    }

    /// <summary>
    /// The chat id a request names. Not <c>sessionId</c>, which <see cref="RequestIds"/> reads as the session MANAGER a
    /// request routes to: a chat is <c>chatId</c> on this surface.
    /// </summary>
    private static string? ChatId(JsonElement payload) => Str(payload, "chatId", MaxIdChars);

    /// <summary>No cursor of a chat's record is longer.</summary>
    private const int MaxCursorChars = 160;

    private static string? Str(JsonElement el, string name, int max = MaxIdChars) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;

    private static bool True(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private async Task HandleListAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:list", payload);
        var reply = await _pipeline.SendAsync(sessionManagerId, "acp.list", Window.Params(), scope);
        if (Refused(reply, scope, "acp.list")) return;
        if (!reply.TryGetResult(out var result) || !result.TryGetProperty("sessions", out var sessions)
            || sessions.ValueKind != JsonValueKind.Array)
        {
            scope.Error(BridgeRefusals.NoResult("acp.list"));
            return;
        }
        var chats = new List<Dictionary<string, object?>>();
        foreach (var s in sessions.EnumerateArray())
        {
            if (Str(s, "sessionId") is not { } id) continue;
            chats.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["chatId"] = id,
                ["agent"] = AgentOf(Str(s, "command", 4096)),
                ["busy"] = True(s, "busy"),
                ["waiting"] = s.TryGetProperty("waiting", out var w) && w.TryGetInt32(out var n) ? n : 0,
                ["waitsOnCard"] = True(s, "waitsOnCard"),
                ["exited"] = True(s, "exited"),
                ["recovered"] = True(s, "recovered"),
                ["attached"] = True(s, "attached"),
                // How much the agent may do without asking; absent for an ended chat.
                ["permission"] = Str(s, "permission", 32),
                ["lastActivity"] = Str(s, "lastActivity", 64),
                ["place"] = PlaceOf(s),
            });
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["chats"] = chats,
            ["daemonInstanceId"] = BridgeRefusals.DaemonInstanceId(result),
        });
    }

    /// <summary>The agent a launch names, by its program's name only (never its arguments or a path).</summary>
    internal static string? AgentOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var first = command.Trim().Split([' ', '\t'], 2)[0].Trim('"', '\'');
        var name = first[(first.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot > 0 && name[dot..].ToLowerInvariant() is ".exe" or ".cmd" or ".bat" or ".js" or ".py") name = name[..dot];
        return AcpAgentRegistry.Find(name)?.Id ?? (name.Length is > 0 and <= 64 ? name : null);
    }

    /// <summary>The place a phone shows: which project and folder, and the branch — not the path.</summary>
    private static Dictionary<string, object?>? PlaceOf(JsonElement s)
    {
        if (!s.TryGetProperty("place", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["project"] = Str(p, "project", 256),
            ["projectKey"] = Str(p, "projectKey", MaxKeyChars),
            ["folder"] = Str(p, "folder", 256),
            ["branch"] = Str(p, "branch", 256),
        };
    }

    private async Task HandleWatchAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:watch", payload);
        if (ChatId(payload) is not { } chatId)
        {
            scope.Error("Missing 'chatId'", "bad-request");
            return;
        }
        lock (_orderLock) _heldByChat.TryAdd(chatId, []);
        string? watchId = null;
        try
        {
            var reply = await _pipeline.SendAsync(sessionManagerId, "acp.watch",
                Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId }), scope);
            if (Refused(reply, scope, "acp.watch")) return;
            if (!reply.TryGetResult(out var result) || Str(result, "watchId") is not { } made)
            {
                scope.Error(BridgeRefusals.NoResult("acp.watch"));
                return;
            }
            watchId = made;
            lock (_orderLock)
            {
                // Sent under the lock: an event the read loop forwards meanwhile waits for it, then follows it.
                scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["watchId"] = watchId,
                    ["chatId"] = chatId,
                    ["sessionManagerId"] = sessionManagerId,
                    ["agent"] = Str(result, "agent", 64) ?? AgentOf(Str(result, "command", 4096)),
                    ["exited"] = True(result, "exited"),
                    ["recovered"] = True(result, "recovered"),
                    ["droppedNotifications"] = result.TryGetProperty("droppedNotifications", out var d) && d.TryGetInt64(out var dn) ? dn : 0,
                });
                if (_knownWatches.Count >= MaxKnownWatches) _knownWatches.Clear();
                _knownWatches.Add(watchId);
            }
        }
        finally
        {
            // The held events go out after the reply (those of this watch), or on their own (another watch of the
            // same chat, made by another device at the same time; or none, when the watch was refused).
            List<(string WatchId, object Payload)>? held;
            lock (_orderLock)
            {
                _heldByChat.Remove(chatId, out held);
                if (held is not null)
                    foreach (var (_, p) in held) _sender.Send("chat:event", p);
            }
        }
    }

    /// <summary>Forwards a daemon's <c>acp.watchEvent</c> as <c>chat:event</c>, after its watch's reply (see above).</summary>
    private void Wire(ISessionBridge bridge)
    {
        if (_wired.ContainsKey(bridge)) return;
        var subscriptions = new List<IDisposable>();
        if (!_wired.TryAdd(bridge, subscriptions)) return;
        EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) =>
        {
            if (e.Method != "acp.watchEvent" || e.Params is not { ValueKind: JsonValueKind.Object } p) return;
            var watchId = Str(p, "watchId");
            var chatId = Str(p, "chatId");
            if (watchId is null) return;
            var payload = JsonSerializer.Deserialize<object>(p.GetRawText())!;
            lock (_orderLock)
            {
                if (!_knownWatches.Contains(watchId) && chatId is not null && _heldByChat.TryGetValue(chatId, out var held))
                {
                    if (held.Count < MaxHeldEvents) held.Add((watchId, payload));
                    return;
                }
                _sender.Send("chat:event", payload);
            }
        };
        EventHandler onClosed = (_, _) => Unwire(bridge);
        EventHandler<TransportDisconnectedEventArgs> onDisconnected = (_, _) => Unwire(bridge);
        lock (subscriptions)
        {
            subscriptions.Add(_tracker.Track(() => bridge.NotificationReceived += onNotification,
                () => bridge.NotificationReceived -= onNotification));
            subscriptions.Add(_tracker.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed));
            subscriptions.Add(_tracker.Track(() => bridge.Disconnected += onDisconnected, () => bridge.Disconnected -= onDisconnected));
        }
    }

    private void Unwire(ISessionBridge bridge)
    {
        if (!_wired.TryRemove(bridge, out var subscriptions)) return;
        List<IDisposable> all;
        lock (subscriptions) all = [.. subscriptions];
        foreach (var s in all) s.Dispose();
    }

    private async Task HandleUnwatchAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:unwatch", payload);
        if (Str(payload, "watchId") is not { } watchId)
        {
            scope.Error("Missing 'watchId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "acp.unwatch",
            new Dictionary<string, object?> { ["watchId"] = watchId }, scope);
        if (Refused(reply, scope, "acp.unwatch")) return;
        var unwatched = reply.TryGetResult(out var r) && True(r, "unwatched");
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["watchId"] = watchId, ["unwatched"] = unwatched });
    }

    private async Task HandlePromptAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:prompt", payload);
        var content = Str(payload, "content", MaxPromptChars);
        if (ChatId(payload) is not { } chatId || content is null || string.IsNullOrWhiteSpace(content))
        {
            scope.Error("Missing 'chatId' or 'content'", "bad-request");
            return;
        }
        var args = Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId, ["content"] = content });
        if (Str(payload, "promptId") is { } promptId) args["promptId"] = promptId;
        await RelayAsync(scope, sessionManagerId, "acp.input", args, chatId);
    }

    private async Task HandleCancelAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:cancel", payload);
        if (ChatId(payload) is not { } chatId)
        {
            scope.Error("Missing 'chatId'", "bad-request");
            return;
        }
        await RelayAsync(scope, sessionManagerId, "acp.abort", Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId }), chatId);
    }

    private async Task HandleAnswerAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:answer", payload);
        // The question's id is `questionId`: `requestId` is a correlation-id alias on this hop (rpc.ts sends its
        // correlation id under both names), so a question id there is overwritten before it leaves the page.
        var requestId = Str(payload, "questionId");
        if (ChatId(payload) is not { } chatId || requestId is null)
        {
            scope.Error("Missing 'chatId' or 'questionId'", "bad-request");
            return;
        }
        var args = Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId, ["requestId"] = requestId });
        if (Str(payload, "optionId") is { } optionId) args["optionId"] = optionId;
        else if (payload.TryGetProperty("answer", out var answer) && answer.ValueKind == JsonValueKind.Object)
        {
            if (answer.GetRawText().Length > MaxAnswerChars)
            {
                scope.Error("That answer is too long", "bad-request");
                return;
            }
            args["answer"] = answer.Clone();
        }
        else args["cancelled"] = true;
        await RelayAsync(scope, sessionManagerId, "acp.permissionResponse", args, chatId);
    }

    private async Task HandleSetOptionAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:setOption", payload);
        var optionId = Str(payload, "optionId");
        var value = Str(payload, "value", MaxValueChars);
        if (ChatId(payload) is not { } chatId || optionId is null || value is null)
        {
            scope.Error("Missing 'chatId', 'optionId' or 'value'", "bad-request");
            return;
        }
        await RelayAsync(scope, sessionManagerId, "acp.setConfigOption",
            Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId, ["optionId"] = optionId, ["value"] = value }), chatId);
    }

    /// <summary>
    /// A page of a chat's record in front of <c>before</c> (<c>chat.history</c>). <c>chat</c>: <c>claude</c> or <c>acp</c>.
    /// </summary>
    private async Task HandleHistoryAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:history", payload);
        var chat = Str(payload, "chat", 16);
        if (ChatId(payload) is not { } chatId || chat is not ("claude" or "acp"))
        {
            scope.Error("Missing 'chatId' or 'chat'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "chat.history",
            new Dictionary<string, object?> { ["chat"] = chat, ["id"] = chatId, ["before"] = Str(payload, "before", MaxCursorChars), ["totals"] = True(payload, "totals") }, scope);
        if (Refused(reply, scope, "chat.history")) return;
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult("chat.history"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["chatId"] = chatId, ["page"] = result.Clone() });
    }

    /// <summary>The end of the screen of one of the chat's own terminals, as text (<c>acp.terminalRead</c>).</summary>
    private async Task HandleTerminalReadAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:terminalRead", payload);
        if (TerminalArgs(payload, scope) is not { } args) return;
        var reply = await _pipeline.SendAsync(sessionManagerId, "acp.terminalRead", args, scope);
        if (Refused(reply, scope, "acp.terminalRead")) return;
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult("acp.terminalRead"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["chatId"] = args["sessionId"],
            ["terminal"] = result.Clone(),
        });
    }

    /// <summary>Stop on one of the chat's terminals: the agent reads the output and how the command ended.</summary>
    private async Task HandleTerminalStopAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:terminalStop", payload);
        if (TerminalArgs(payload, scope) is not { } args) return;
        await RelayAsync(scope, sessionManagerId, "acp.terminalKill", args, (string)args["sessionId"]!);
    }

    private Dictionary<string, object?>? TerminalArgs(JsonElement payload, ReplyScope scope)
    {
        if (ChatId(payload) is { } chatId && Str(payload, "terminalId") is { } terminalId)
            return Window.Into(new Dictionary<string, object?> { ["sessionId"] = chatId, ["terminalId"] = terminalId });
        scope.Error("Missing 'chatId' or 'terminalId'", "bad-request");
        return null;
    }

    private async Task HandleStartAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:start", payload);
        var project = Str(payload, "project", MaxKeyChars);
        var agent = Str(payload, "agent", 32);
        var prompt = payload.TryGetProperty("prompt", out var p) && p.ValueKind != JsonValueKind.Null ? Str(payload, "prompt", MaxPromptChars) : "";
        if (project is null || agent is null || !StartableAgents.Contains(agent) || prompt is null)
        {
            scope.Error("Name a project and one of the agents", "bad-request");
            return;
        }
        var chatId = Guid.NewGuid().ToString();
        var args = Window.Into(new Dictionary<string, object?>
        {
            ["sessionId"] = chatId,
            ["project"] = project,
            ["command"] = agent,
            ["unheld"] = true,
            ["correlationId"] = scope.Ids.CorrelationId,
        });
        if (prompt.Length > 0) args["initialPrompt"] = prompt;
        // No `mcp`: the user's own servers and the BeagleTerm-tools switch are preferences of the desktop page, and a
        // server is a command line, which a device never names. The daemon then offers BeagleTerm's own tools only.
        await RelayAsync(scope, sessionManagerId, "acp.create", args, chatId, started: true);
    }

    private async Task HandleResumeAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("chat:resume", payload);
        if (ChatId(payload) is not { } resumeOf)
        {
            scope.Error("Missing 'chatId'", "bad-request");
            return;
        }
        var chatId = Guid.NewGuid().ToString();
        var args = Window.Into(new Dictionary<string, object?>
        {
            ["sessionId"] = chatId,
            ["resumeOf"] = resumeOf,
            ["unheld"] = true,
            ["correlationId"] = scope.Ids.CorrelationId,
        });
        await RelayAsync(scope, sessionManagerId, "acp.create", args, chatId, started: true);
    }

    private async Task RelayAsync(ReplyScope scope, string? sessionManagerId, string rpcMethod, Dictionary<string, object?> args,
        string chatId, bool started = false)
    {
        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, args, scope);
        if (Refused(reply, scope, rpcMethod)) return;
        // A prompt sent again that the agent has: whether a turn is running comes with it.
        var already = reply.TryGetResult(out var r) && True(r, "already");
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["chatId"] = chatId,
            ["sessionManagerId"] = sessionManagerId,
            ["started"] = started ? true : null,
            ["already"] = already ? true : null,
            ["busy"] = already ? True(r, "busy") : null,
        });
    }

    /// <summary>A daemon refusal answered with its words and reason; true when answered.</summary>
    private static bool Refused(BridgeReply reply, ReplyScope scope, string rpcMethod)
    {
        if (reply.Answered) return true;
        if (!reply.IsRefused) return false;
        var refusal = reply.Refusal!;
        if (refusal.Code == JsonRpcProtocol.MethodNotFound)
        {
            scope.Error("That computer's BeagleTerm is too old to show its agent chats on a phone. Update it, then try again.", "too-old");
            return true;
        }
        var reason = BridgeRefusals.DataString(refusal, "reason") ?? BridgeRefusals.DataString(refusal, "code");
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (BridgeRefusals.DataString(refusal, "heldBy") is { } heldBy) data["heldBy"] = heldBy;
        scope.Error(refusal.Message ?? $"{rpcMethod} failed", reason, data);
        return true;
    }

    public void Dispose() => _tracker.Dispose();
}
