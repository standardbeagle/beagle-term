using System.Collections.Concurrent;
using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// Manages Agent Client Protocol (ACP) chat sessions against a configurable agent
/// command (e.g. <c>gemini --experimental-acp</c> or <c>claude-code-acp</c>). Mirrors
/// the event surface of the Copilot service so the frontend <c>AiChat.svelte</c> shell
/// can render it like Claude/Copilot.
///
/// Lives in BeagleTerm.Core so it runs both in-GUI (local channel) and inside the
/// SessionServer (remote WSL/SSH channel via <c>AcpRpcHandler</c>). The agent always runs
/// on whichever host owns the service instance, so remote sessions execute on the remote.
/// </summary>
public sealed class AcpService : IAsyncDisposable
{
    /// <summary>Default agent command when neither the request nor BEAGLE_ACP_COMMAND overrides it.</summary>
    /// <summary>
    /// What bare <c>/acp</c> launches. Named WITHOUT activation arguments so the flags come from
    /// <see cref="AcpAgentRegistry"/> — one place decides how a given CLI is put into ACP mode,
    /// and the default cannot drift from what <c>/acp opencode</c> does.
    /// </summary>
    public const string DefaultAgentCommand = "opencode";

    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new();
    private readonly Action<string>? _logger;
    private int _disposed;

    public AcpService(Action<string>? logger = null)
    {
        _logger = logger;
    }

    public event Action<string>? SessionCreated;                       // sessionId
    public event Action<string, string>? DeltaReceived;                // sessionId, content
    public event Action<string, string>? ReasoningDeltaReceived;       // sessionId, content
    public event Action<string>? SessionIdle;                          // sessionId
    public event Action<string, string>? ErrorOccurred;               // sessionId, error
    public event Action<string, string, string, string>? ToolExecutionStarted;   // sessionId, toolCallId, title, argsJson
    public event Action<string, string, string, string>? ToolExecutionCompleted; // sessionId, toolCallId, title, status
    public event Action<string, string>? PermissionRequested;          // sessionId, requestJson
    public event Action<string>? SessionExited;                        // sessionId
    /// <summary>Agent settings reported at session/new, or changed later. (sessionId, options)</summary>
    public event Action<string, IReadOnlyList<AcpConfigOption>>? ConfigOptionsReceived;

    /// <summary>
    /// EVERY <c>session/update</c> notification, forwarded raw. (sessionId, sessionUpdate kind, update)
    ///
    /// <para>
    /// The typed events above name one concept each, which means a protocol variant nobody wrote a
    /// case for is silently dropped — and three of them were: <c>plan</c>,
    /// <c>available_commands_update</c> and <c>current_mode_update</c>, along with every
    /// non-terminal <c>tool_call_update</c>. That is exactly the information a user needs while an
    /// agent is working, so its absence showed up as a spinner with nothing behind it.
    /// </para>
    /// <para>
    /// Forwarding the raw update makes new variants cost nothing here or in either channel: the
    /// channel layer already carries (type, payload) pairs rather than one event per concept, so
    /// the renderer is the only place that needs to learn a new shape.
    /// </para>
    /// </summary>
    public event Action<string, string, JsonElement>? SessionUpdateReceived;

    /// <summary>
    /// Resolve the agent executable + args from an explicit override, env var, or default.
    /// <para>
    /// A bare command name (<c>/acp opencode</c>) picks up its ACP activation arguments from
    /// <see cref="AcpAgentRegistry"/>, because a CLI that is not asked for ACP mode starts its
    /// normal interactive interface and never speaks the protocol. Arguments supplied by the
    /// caller are authoritative: if any are present the spec is used verbatim, so an explicit
    /// invocation can always override or bypass the registry.
    /// </para>
    /// </summary>
    public static (string command, string[] args) ResolveAgentCommand(string? overrideSpec)
    {
        var spec = !string.IsNullOrWhiteSpace(overrideSpec)
            ? overrideSpec!
            : Environment.GetEnvironmentVariable("BEAGLE_ACP_COMMAND") is { Length: > 0 } env
                ? env
                : DefaultAgentCommand;

        var parts = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new InvalidOperationException("Empty ACP agent command");

        var command = parts[0];
        var args = parts[1..];

        // Only fill in activation args when the caller gave none — never append to an explicit
        // invocation, which would turn `/acp opencode acp` into `opencode acp acp`.
        if (args.Length == 0)
            args = AcpAgentRegistry.GetActivationArgs(command);

        return (command, args);
    }

    /// <summary>
    /// Launches the agent and performs the ACP handshake. When <paramref name="sendInitialPrompt"/>
    /// is true the initial prompt is sent automatically (local channel); the remote RPC handler
    /// sets it false so it can order the <c>acp.created</c> notification before any prompt output.
    /// </summary>
    public async Task<string> CreateSessionAsync(
        string? initialPrompt, string? cwd, string? command, string sessionId,
        bool sendInitialPrompt = true, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var (cmd, args) = ResolveAgentCommand(command);

        // No fallback. This was the last of the four places that could invent a directory for an
        // agent (see SessionScope), and the only one whose answer was this PROCESS's cwd — for a
        // daemon launched by wsl.exe that is a Windows-mapped path like /mnt/c/Windows, and the
        // agent would load the wrong project's config while looking like it worked. Both channels
        // resolve the cwd from the session before they get here; this refuses the rest.
        if (string.IsNullOrEmpty(cwd))
        {
            throw new ArgumentException(
                "An ACP agent needs the working directory of the session it runs in; " +
                "none was supplied.", nameof(cwd));
        }

        var workdir = cwd!;
        var conn = AcpConnection.Launch(cmd, args, workdir, _logger);
        var session = new AcpSession(sessionId, conn, workdir);

        conn.OnNotification = (method, prm) => HandleNotification(session, method, prm);
        conn.OnRequest = (method, prm) => HandleRequestAsync(session, method, prm);
        conn.Exited += exitCode =>
        {
            if (_sessions.TryRemove(sessionId, out var exited))
            {
                // The agent is gone, so nothing will ever answer these — and nothing will ever
                // read the answer either. Released so the awaiting handlers unwind instead of
                // being held by a session that no longer exists.
                ReleasePendingPermissions(exited, "the agent exited");
                SessionExited?.Invoke(sessionId);
            }
        };

        if (!_sessions.TryAdd(sessionId, session))
        {
            conn.Dispose();
            throw new InvalidOperationException($"ACP session ID collision: {sessionId}");
        }

        try
        {
            var initRes = await conn.RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientCapabilities = new { fs = new { readTextFile = true, writeTextFile = true } }
            }, ct).ConfigureAwait(false);

            // The agent lists how it can be authenticated. An agent that needs a login it has not
            // had fails at session/new with a message about its own internals, so the list is kept
            // to turn that into something the user can act on. opencode, for instance, answers
            // with "Run `opencode auth login` in the terminal", which is the entire fix.
            session.AuthMethods = ParseAuthMethods(initRes);

            JsonElement newRes;
            try
            {
                newRes = await conn.RequestAsync("session/new", new
                {
                    cwd = workdir,
                    mcpServers = Array.Empty<object>()
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (session.AuthMethods.Count > 0)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} — this agent reports it needs authentication: " +
                    string.Join("; ", session.AuthMethods.Select(m =>
                        string.IsNullOrWhiteSpace(m.Description) ? m.Name : m.Description)), ex);
            }

            session.AcpSessionId = newRes.TryGetProperty("sessionId", out var sidEl)
                ? sidEl.GetString()
                : null;

            if (session.AcpSessionId is null)
                throw new InvalidOperationException("session/new returned no sessionId");

            // The agent's configuration arrives HERE, in the session/new result — there is no
            // config file for this app to read. opencode reports `model` (drawn from the
            // user's own credentials), `mode` and `effort`, with the resolved value in
            // currentValue. Dropping this response is why /acp had no model picker and always
            // ran whatever default the agent chose.
            session.ConfigOptions = ParseConfigOptions(newRes);
        }
        catch
        {
            _sessions.TryRemove(sessionId, out _);
            conn.Dispose();
            throw;
        }

        SessionCreated?.Invoke(sessionId);

        // After created, so the GUI has bound its sessionId before the options land.
        if (session.ConfigOptions.Count > 0)
            ConfigOptionsReceived?.Invoke(sessionId, session.ConfigOptions);

        if (sendInitialPrompt && !string.IsNullOrEmpty(initialPrompt))
            _ = SendMessageAsync(sessionId, initialPrompt!);

        return sessionId;
    }

    public async Task SendMessageAsync(string sessionId, string content)
    {
        if (!_sessions.TryGetValue(sessionId, out var s) || s.AcpSessionId is null)
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        try
        {
            await s.Connection.RequestAsync("session/prompt", new
            {
                sessionId = s.AcpSessionId,
                prompt = new[] { new { type = "text", text = content } }
            }).ConfigureAwait(false);

            // session/prompt resolves when the turn ends.
            SessionIdle?.Invoke(sessionId);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(sessionId, ex.Message);
        }
    }

    public void Abort(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var s)) return;

        // Abort is the user saying "stop waiting", and an unanswered permission request is the
        // one thing that can make a turn wait indefinitely — so it has to be released here or
        // the button does not do what it says. The agent gets an error reply for the request it
        // is blocked on, which is what lets it act on the cancel it is about to receive.
        ReleasePendingPermissions(s, "the turn was aborted");

        if (s.AcpSessionId is not null)
            s.Connection.Notify("session/cancel", new { sessionId = s.AcpSessionId });
    }

    /// <summary>
    /// Changes one of the agent's negotiated settings (model, mode, effort ...).
    /// <para>
    /// The option is identified by <c>configId</c> — NOT <c>optionId</c>, which is what the
    /// option calls itself in the <c>session/new</c> result. Sending the wrong name fails with
    /// a bare "Invalid params" that names no field, so this asymmetry is worth stating: the
    /// key is <c>id</c> when the agent reports an option and <c>configId</c> when you set it.
    /// </para>
    /// <para>
    /// The reply carries the full updated option set, so it is applied directly rather than
    /// waiting for the <c>config_option_update</c> notification — the agent may or may not
    /// also send one, and the UI should not sit on a stale value in the meantime. Either way
    /// the agent remains the source of truth: what it reports back is what took effect, which
    /// need not be what was asked for.
    /// </para>
    /// </summary>
    public async Task SetConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s) || s.AcpSessionId is null)
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        var result = await s.Connection.RequestAsync("session/set_config_option", new
        {
            sessionId = s.AcpSessionId,
            configId = optionId,
            value
        }, ct).ConfigureAwait(false);

        var updated = ParseConfigOptions(result);
        if (updated.Count > 0)
        {
            s.ConfigOptions = updated;
            ConfigOptionsReceived?.Invoke(sessionId, updated);
        }
    }

    public void RespondPermission(string sessionId, string requestId, string? optionId, bool cancelled)
    {
        if (!_sessions.TryGetValue(sessionId, out var s)) return;
        if (!s.PendingPermissions.TryRemove(requestId, out var tcs)) return;

        object outcome = cancelled || optionId is null
            ? new { outcome = "cancelled" }
            : new { outcome = "selected", optionId };
        tcs.TrySetResult(new { outcome });
    }

    public bool CloseSession(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var s)) return false;
        ReleasePendingPermissions(s, "the session was closed");
        s.Connection.Dispose();
        return true;
    }

    /// <summary>
    /// Fails every permission request this session is still waiting on.
    ///
    /// <para>
    /// A permission request is the agent asking US a question and blocking on the answer. The
    /// task returned by <see cref="HandlePermissionRequestAsync"/> is what eventually replies to
    /// it, and nothing else ever completes that task — so if the answer never arrives, the agent
    /// waits forever and the UI shows a tool call that never finishes. Closing the session did
    /// not release it either, which is the part that made it unrecoverable: there was no action
    /// available to the user that would end the wait.
    /// </para>
    /// <para>
    /// Failing the task makes <c>AcpConnection</c> send a JSON-RPC error back, which is the reply
    /// the agent is blocked on. Compare <c>CredentialPromptService</c>, the other blocking prompt
    /// in this codebase: it bounds its wait and cleans up in a finally, and this did neither.
    /// </para>
    /// </summary>
    private static void ReleasePendingPermissions(AcpSession session, string reason)
    {
        foreach (var requestId in session.PendingPermissions.Keys.ToList())
        {
            if (session.PendingPermissions.TryRemove(requestId, out var pending))
                pending.TrySetException(new OperationCanceledException($"Permission request abandoned: {reason}."));
        }
    }

    /// <summary>Whether a session with the given id exists (used by remote owner cleanup).</summary>
    public bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    /// <summary>
    /// Every live session on this host: (sessionId, cwd). The service does not track which client
    /// owns one — that is the caller's bookkeeping — so this is deliberately just what exists.
    /// </summary>
    public IReadOnlyList<(string SessionId, string Cwd)> ListSessions()
    {
        var list = new List<(string, string)>(_sessions.Count);
        foreach (var (id, session) in _sessions)
            list.Add((id, session.Cwd));
        return list;
    }

    /// <summary>
    /// Authenticates with the agent using one of the methods it advertised at initialize.
    /// Only useful for methods the agent can complete without a terminal of its own; the rest
    /// describe a command the user runs, which is why the description is surfaced verbatim.
    /// </summary>
    public async Task AuthenticateAsync(string sessionId, string methodId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var s))
            throw new KeyNotFoundException($"ACP session '{sessionId}' not found");

        await s.Connection.RequestAsync("authenticate", new { methodId }, ct).ConfigureAwait(false);
    }

    /// <summary>Auth methods from the initialize result; empty when the agent needs none.</summary>
    private static IReadOnlyList<AcpAuthMethod> ParseAuthMethods(JsonElement initResult)
    {
        if (!initResult.TryGetProperty("authMethods", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var methods = new List<AcpAuthMethod>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetString(el, "id");
            if (string.IsNullOrEmpty(id)) continue;
            methods.Add(new AcpAuthMethod
            {
                Id = id!,
                Name = GetString(el, "name") ?? id!,
                Description = GetString(el, "description")
            });
        }
        return methods;
    }

    /// <summary>
    /// Reads the <c>configOptions</c> array from a session/new result or a config_option_update
    /// notification. Unknown shapes yield an empty list rather than throwing: a malformed or
    /// absent block must not take down an otherwise working session — agents that report no
    /// options at all are legitimate.
    /// </summary>
    private static IReadOnlyList<AcpConfigOption> ParseConfigOptions(JsonElement source)
    {
        if (!source.TryGetProperty("configOptions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<AcpConfigOption>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (!el.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id) continue;

            var choices = new List<AcpConfigOptionChoice>();
            if (el.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optArr.EnumerateArray())
                {
                    if (opt.ValueKind != JsonValueKind.Object) continue;
                    if (!opt.TryGetProperty("value", out var vEl) || vEl.GetString() is not { } v) continue;
                    choices.Add(new AcpConfigOptionChoice
                    {
                        Value = v,
                        Name = opt.TryGetProperty("name", out var nEl) ? nEl.GetString() : null
                    });
                }
            }

            result.Add(new AcpConfigOption
            {
                Id = id,
                Name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null,
                Category = el.TryGetProperty("category", out var catEl) ? catEl.GetString() : null,
                Type = el.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null,
                CurrentValue = el.TryGetProperty("currentValue", out var curEl) ? curEl.GetString() : null,
                Options = choices
            });
        }

        return result;
    }

    private void HandleNotification(AcpSession session, string method, JsonElement? prm)
    {
        if (method != "session/update" || prm is not { } p)
            return;
        if (!p.TryGetProperty("update", out var update) || !update.TryGetProperty("sessionUpdate", out var kindEl))
            return;

        var kind = kindEl.GetString() ?? "";

        // Raised for EVERY variant, before the typed handling below, so a kind with no case here
        // still reaches the client. Cloned because the caller's JsonDocument is disposed on return.
        SessionUpdateReceived?.Invoke(session.Id, kind, update.Clone());

        switch (kind)
        {
            case "agent_message_chunk":
                DeltaReceived?.Invoke(session.Id, ExtractText(update));
                break;
            case "config_option_update":
            {
                // The agent reports the change it actually applied — it stays authoritative,
                // so re-read rather than assuming our requested value took effect.
                var options = ParseConfigOptions(update);
                if (options.Count > 0)
                {
                    session.ConfigOptions = options;
                    ConfigOptionsReceived?.Invoke(session.Id, options);
                }
                break;
            }
            case "agent_thought_chunk":
                ReasoningDeltaReceived?.Invoke(session.Id, ExtractText(update));
                break;
            case "tool_call":
            {
                var toolCallId = GetString(update, "toolCallId") ?? "";
                var title = GetString(update, "title") ?? GetString(update, "kind") ?? "tool";
                var argsJson = update.TryGetProperty("rawInput", out var ri) ? ri.GetRawText() : "{}";
                ToolExecutionStarted?.Invoke(session.Id, toolCallId, title, argsJson);
                break;
            }
            case "tool_call_update":
            {
                var status = GetString(update, "status");
                if (status is "completed" or "failed")
                {
                    var toolCallId = GetString(update, "toolCallId") ?? "";
                    var title = GetString(update, "title") ?? "tool";
                    ToolExecutionCompleted?.Invoke(session.Id, toolCallId, title, status);
                }
                break;
            }
        }
    }

    private async Task<object?> HandleRequestAsync(AcpSession session, string method, JsonElement? prm)
    {
        switch (method)
        {
            case "session/request_permission":
                return await HandlePermissionRequestAsync(session, prm).ConfigureAwait(false);

            case "fs/read_text_file":
            {
                var path = ResolvePath(session, GetString(prm, "path"));
                var content = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                return new { content };
            }

            case "fs/write_text_file":
            {
                var path = ResolvePath(session, GetString(prm, "path"));
                var content = GetString(prm, "content") ?? "";
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(path, content).ConfigureAwait(false);
                return null;
            }

            default:
                throw new NotSupportedException($"Unhandled ACP request: {method}");
        }
    }

    private Task<object?> HandlePermissionRequestAsync(AcpSession session, JsonElement? prm)
    {
        var requestId = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PendingPermissions[requestId] = tcs;

        var optionsJson = prm is { } p && p.TryGetProperty("options", out var opts) ? opts.GetRawText() : "[]";
        var toolCallJson = prm is { } p2 && p2.TryGetProperty("toolCall", out var tc) ? tc.GetRawText() : "null";

        // Forward to the frontend as opaque JSON so the dialog can render options + tool.
        var payload = $"{{\"requestId\":{JsonSerializer.Serialize(requestId)},\"options\":{optionsJson},\"toolCall\":{toolCallJson}}}";
        PermissionRequested?.Invoke(session.Id, payload);

        return tcs.Task;
    }

    private static string ResolvePath(AcpSession session, string? path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("Missing path");
        return Path.IsPathRooted(path) ? path : Path.Combine(session.Cwd, path);
    }

    private static string ExtractText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var t))
                return t.GetString() ?? "";
            if (content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? "";
        }
        return "";
    }

    private static string? GetString(JsonElement? el, string prop)
        => el is { } e && e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        foreach (var (_, session) in _sessions)
            session.Connection.Dispose();
        _sessions.Clear();
        await Task.CompletedTask;
    }

    private sealed class AcpSession
    {
        public string Id { get; }
        public AcpConnection Connection { get; }
        public string Cwd { get; }
        public string? AcpSessionId { get; set; }
        /// <summary>Agent settings as last reported by the agent (session/new, then updates).</summary>
        public IReadOnlyList<AcpConfigOption> ConfigOptions { get; set; } = [];
        /// <summary>What the agent said at initialize about how to authenticate.</summary>
        public IReadOnlyList<AcpAuthMethod> AuthMethods { get; set; } = [];
        public ConcurrentDictionary<string, TaskCompletionSource<object?>> PendingPermissions { get; } = new();

        public AcpSession(string id, AcpConnection connection, string cwd)
        {
            Id = id;
            Connection = connection;
            Cwd = cwd;
        }
    }
}
