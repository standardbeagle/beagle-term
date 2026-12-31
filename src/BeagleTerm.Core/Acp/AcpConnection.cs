using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.Acp;

/// <summary>
/// A newline-delimited JSON-RPC 2.0 client speaking the Agent Client Protocol (ACP)
/// over a child process's stdio. ACP is bidirectional: the client (us) issues
/// <c>initialize</c>/<c>session/new</c>/<c>session/prompt</c> requests while the agent
/// streams <c>session/update</c> notifications and issues its own requests back
/// (<c>session/request_permission</c>, <c>fs/read_text_file</c>, <c>fs/write_text_file</c>).
///
/// This type owns the process lifetime, the read loop, and request/response correlation.
/// Incoming agent requests are dispatched to <see cref="OnRequest"/>; notifications to
/// <see cref="OnNotification"/>. Both run on the read-loop task — handlers should not block.
///
/// Lives in BeagleTerm.Core so both the GUI (local channel) and the SessionServer
/// (remote WSL/SSH channel) drive the same ACP client. Host-specific logging is injected.
/// </summary>
internal sealed class AcpConnection : IDisposable
{
    /// <summary>
    /// Ceiling on one line of agent stdout. The daemon's own wire (<c>ServerClient</c>) frames
    /// lines by hand for exactly this reason: <c>StreamReader.ReadLineAsync</c> accumulates a
    /// newline-less frame without limit, and an agent that echoes a large tool result as one
    /// JSON line would take the whole session server — every PTY beside it — down with an OOM.
    /// Sized above anything a legitimate <c>session/update</c> carries (a 50 MB
    /// <c>fs/read_text_file</c> reply travels the other way and is capped separately).
    /// </summary>
    internal const int MaxLineChars = 64 * 1024 * 1024;

    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly Action<string>? _logger;
    private readonly object _writeLock = new();
    private readonly EventSubscriptionTracker _subscriptions = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _nextId;
    private int _disposed;
    private int _exitRaised;
    internal Action? KillFaultHookForTest { get; set; }

    /// <summary>
    /// Applied to every line the agent writes before anything reads it (AcpLaunchEnvironment.Redact):
    /// a process token the agent prints is masked before a chat, a transcript or a log sees it.
    /// </summary>
    private Func<string, string>? _redact;
    /// <summary>Awaited before each read: whoever keeps what the agent says can take more.</summary>
    private Func<CancellationToken, ValueTask>? _room;
    /// <summary>Told of a line that was too long to take.</summary>
    private Action? _onLost;

    /// <summary>Handles an agent-initiated request. Returns the JSON-serializable result.</summary>
    public Func<string, JsonElement?, Task<object?>>? OnRequest { get; set; }

    /// <summary>Handles an agent-initiated notification (e.g. session/update).</summary>
    public Action<string, JsonElement?>? OnNotification { get; set; }

    /// <summary>
    /// Fired once, after confirmed agent process exit. Closed output alone is not proof.
    /// Subscribe through <see cref="Launch"/>'s
    /// <c>onExited</c> so the subscription exists before the read loop and post-start exit check.
    /// </summary>
    public event Action<int>? Exited;

    public int Pid
    {
        get
        {
            try { return _process.HasExited ? 0 : _process.Id; }
            catch (InvalidOperationException) { return 0; }
        }
    }

    internal bool HasExited => _process.HasExited;

    /// <summary>The code the agent ended with; null while it runs, or when it cannot be read any more.</summary>
    internal int? ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    /// <summary>
    /// UTF-8 WITHOUT a byte-order mark. <see cref="Encoding.UTF8"/> carries one, and on Linux the
    /// process's stdin writer emits it ahead of the first message: the agent's first line read
    /// <c>\uFEFF{"jsonrpc":…"initialize"…}</c>, a strict JSON parser rejected it, and the agent
    /// sat silent until the handshake gave up — every ACP agent on a WSL or SSH host ("started but
    /// sent nothing for 120 seconds"). Windows does not emit it, so local /acp never showed this.
    /// </summary>
    internal static readonly Encoding StdinEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private AcpConnection(Process process, Action<string>? logger)
    {
        _process = process;
        _stdin = process.StandardInput;
        _logger = logger;
    }

    /// <summary>
    /// Launches the agent command and starts the read loop. <paramref name="command"/> is
    /// the executable; <paramref name="args"/> its arguments.
    /// <para>
    /// <paramref name="onExited"/> is wired before the post-start exit check. Attaching it only
    /// after this method returns can miss an agent that exits immediately.
    /// </para>
    /// </summary>
    public static AcpConnection Launch(
        string command, string[] args, string? cwd, Action<string>? logger = null,
        Action<int>? onExited = null, IReadOnlyDictionary<string, string>? environment = null,
        IReadOnlyDictionary<string, string>? baseEnvironment = null, Func<string, string>? redact = null,
        Func<CancellationToken, ValueTask>? room = null, Action? onLost = null)
    {
        // Resolve against the user's shell PATH, not just the daemon's. A CLI installed by a
        // script that appends to ~/.bashrc is invisible to this process otherwise — see
        // AgentExecutableResolver. No-op when the command is already a path or already found.
        var executable = AgentExecutableResolver.Resolve(command, logger);
        if (AgentStandIns.Current.Refuse(executable) is { } refusal) throw new AcpUserFacingException(refusal);

        var startInfo = new ProcessStartInfo
        {
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program(executable),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = StdinEncoding,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        startInfo.WorkingDirectory = string.IsNullOrEmpty(cwd) ? BeagleTerm.Utilities.LaunchDirectory.ForChildren() : cwd;

        // The process environment (the host's terminal environment, or what this process inherited),
        // then the registry's variables and the agent's identity (AcpLaunchEnvironment). One builder, so
        // the order is the same whoever calls it.
        var composed = ComposeEnvironment(startInfo.Environment, baseEnvironment, environment);
        startInfo.Environment.Clear();
        foreach (var (name, value) in composed)
            startInfo.Environment[name] = value;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        // Start BEFORE constructing the connection: the ctor reads
        // process.StandardInput, which only becomes available once the process
        // has started (otherwise it throws "StandardIn has not been redirected").
        process.Start();
        var conn = new AcpConnection(process, logger) { _redact = redact, _room = room, _onLost = onLost };
        if (onExited is not null)
            conn._subscriptions.Track(() => conn.Exited += onExited, () => conn.Exited -= onExited);

        EventHandler exited = (_, _) => conn.RaiseExited();
        conn._subscriptions.Track(() => process.Exited += exited, () => process.Exited -= exited);

        // Guard the (tiny) window between Start and attaching Exited: if the
        // agent exited instantly (e.g. bad command), fail pending requests so
        // the handshake surfaces the failure instead of hanging forever.
        if (process.HasExited)
            conn.RaiseExited();

        _ = conn.ReadLoopAsync();
        _ = conn.DrainStderrAsync();
        return conn;
    }

    /// <summary>
    /// The agent's environment: <paramref name="process"/> when the host built one (it REPLACES
    /// <paramref name="inherited"/>), else what this process inherited; <c>CLAUDECODE</c> and
    /// <c>CLAUDE_CODE_ENTRYPOINT</c> cleared, so an agent such as claude-code-acp starts from inside Claude
    /// Code; then <paramref name="overlay"/> (the registry's variables, then the identity) over all of it.
    /// Names match case-insensitively on Windows, so an overlay's <c>PATH</c> replaces an inherited
    /// <c>Path</c> rather than becoming its twin.
    /// </summary>
    internal static Dictionary<string, string> ComposeEnvironment(
        IEnumerable<KeyValuePair<string, string?>> inherited,
        IReadOnlyDictionary<string, string>? process,
        IReadOnlyDictionary<string, string>? overlay)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(comparer);
        if (process is not null)
        {
            foreach (var (name, value) in process) env[name] = value;
        }
        else
        {
            foreach (var (name, value) in inherited)
                if (value is not null) env[name] = value;
        }

        env["CLAUDECODE"] = "";
        env["CLAUDE_CODE_ENTRYPOINT"] = "";

        foreach (var (name, value) in overlay ?? new Dictionary<string, string>())
            env[name] = value;
        return env;
    }

    /// <summary>
    /// Fails everything in flight and announces the exit exactly once. Reached from the
    /// process's own exit event, from the immediate post-start check, and from the read loop
    /// hitting end-of-stream — three sources, one announcement.
    /// </summary>
    private void RaiseExited()
    {
        if (Volatile.Read(ref _exitRaised) == 1) return;
        int code;
        try
        {
            if (!_process.HasExited) return;
            code = _process.ExitCode;
        }
        catch (InvalidOperationException) { return; }
        if (Interlocked.Exchange(ref _exitRaised, 1) == 1) return;

        FailAllPending(new AcpAgentGoneException($"ACP agent exited with code {code}"));
        try { Exited?.Invoke(code); }
        catch (Exception ex) { AcpLog($"exit handler error: {ex.Message}"); }
    }

    /// <summary>Sends a request and awaits the matching response.</summary>
    public async Task<JsonElement> RequestAsync(string method, object? @params, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var envelope = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params,
        };

        try
        {
            WriteMessage(envelope);
        }
        catch (Exception ex)
        {
            // The request never reached the agent, so no reply will ever match it. Without this
            // the entry sat in _pending until exit, and a caller retrying got a leak per attempt.
            _pending.TryRemove(id, out _);
            if (ex is IOException or ObjectDisposedException) throw new AcpAgentGoneException("ACP agent input closed", ex);
            throw;
        }

        using var reg = ct.CanBeCanceled
            ? ct.Register(() => { if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(ct); })
            : default;
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Sends a notification (no response expected).</summary>
    public void Notify(string method, object? @params)
    {
        WriteMessage(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params,
        });
    }

    private void WriteMessage(Dictionary<string, object?> envelope)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(AcpConnection));
        var json = JsonSerializer.Serialize(envelope);
        lock (_writeLock)
        {
            // Re-checked under the lock: Dispose closes _stdin, and a write racing it would
            // otherwise surface as an ObjectDisposedException from the stream rather than ours.
            if (Volatile.Read(ref _disposed) == 1)
                throw new ObjectDisposedException(nameof(AcpConnection));
            _stdin.Write(json);
            _stdin.Write('\n');
            _stdin.Flush();
        }
    }

    private void RespondResult(JsonElement id, object? result)
        => WriteRaw(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = JsonIdToObject(id), ["result"] = result });

    private void RespondError(JsonElement id, int code, string message)
        => WriteRaw(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonIdToObject(id),
            ["error"] = new { code, message },
        });

    /// <summary>A reply to the agent; a failure here is the agent's problem, not the caller's.</summary>
    private void WriteRaw(Dictionary<string, object?> envelope)
    {
        try { WriteMessage(envelope); }
        catch (Exception ex) { AcpLog($"reply to agent failed: {CommandLog.Fault(ex)}"); }
    }

    /// <summary>
    /// The id of the reply an oversized line begins, read from its head; null for a request or notification (it names
    /// a method) or a head that does not show one before the first nested object. Agents write the id before the
    /// result, so the head is enough.
    /// </summary>
    internal static long? ReplyIdOf(string head)
    {
        if (head.Contains("\"method\"", StringComparison.Ordinal)) return null;
        // Only an id before the body counts: an "id" inside a result belongs to something else, and failing another
        // request by it would be worse than the wait this prevents.
        var body = head.IndexOfAny("{".ToCharArray(), 1);
        var prefix = body < 0 ? head : head[..body];
        var m = System.Text.RegularExpressions.Regex.Match(prefix, "\"id\"\\s*:\\s*(\\d{1,18})");
        return m.Success && long.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>An oversized line was dropped: if it was a reply, its request fails now instead of waiting forever.</summary>
    private void FailReplyOf(StringBuilder line)
    {
        if (ReplyIdOf(line.ToString(0, Math.Min(line.Length, 4096))) is { } id && _pending.TryRemove(id, out var tcs))
            tcs.TrySetException(new IOException($"the agent's reply to request {id} is over {MaxLineChars} characters"));
    }

    private static object? JsonIdToObject(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetInt64(),
        JsonValueKind.String => id.GetString(),
        _ => null,
    };

    /// <summary>
    /// Reads bounded lines. At EOF, fails pending requests and attempts a strict stop. If stop
    /// fails, the service keeps the process handle so a later close can retry.
    /// </summary>
    private async Task ReadLoopAsync()
    {
        var reader = _process.StandardOutput;
        var buffer = new char[8192];
        var line = new StringBuilder();
        var overflowed = false;
        try
        {
            int read;
            while (true)
            {
                if (_room is { } room) await room(CancellationToken.None).ConfigureAwait(false);
                if ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) <= 0) break;
                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != '\n') continue;

                    var end = i;
                    if (end > start && buffer[end - 1] == '\r') end--;
                    if (!overflowed)
                    {
                        line.Append(buffer, start, end - start);
                        if (line.Length > 0)
                        {
                            var text = line.ToString();
                            if (_redact is { } redactLine) text = redactLine(text);
                            try { DispatchLine(text); }
                            catch (Exception ex) { AcpLog($"dispatch error: {CommandLog.Fault(ex)}"); }
                        }
                    }
                    else
                    {
                        // The rest of an oversize line, discarded up to its terminator.
                        overflowed = false;
                    }
                    line.Clear();
                    start = i + 1;
                }

                if (start >= read || overflowed) continue;
                var tail = read - start;
                if (line.Length + tail > MaxLineChars)
                {
                    AcpLog($"agent emitted a line over {MaxLineChars} chars; it was dropped");
                    line.Append(buffer, start, Math.Min(tail, 4096));
                    FailReplyOf(line);
                    _onLost?.Invoke();
                    line.Clear();
                    overflowed = true;
                    continue;
                }
                line.Append(buffer, start, tail);
            }
            AcpLog("agent closed its output");
        }
        catch (Exception ex)
        {
            AcpLog($"read loop ended: {ex.Message}");
        }

        FailAllPending(new AcpAgentGoneException("ACP agent output closed"));
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { await StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { AcpLog($"agent stop after EOF failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void DispatchLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null;
        var hasMethod = root.TryGetProperty("method", out var methodEl);

        if (hasMethod && hasId)
        {
            // Agent-initiated request — dispatch to OnRequest and reply.
            var method = methodEl.GetString() ?? "";
            JsonElement? prm = root.TryGetProperty("params", out var p) ? p.Clone() : null;
            var idClone = idEl.Clone();
            _ = HandleIncomingRequestAsync(method, prm, idClone);
        }
        else if (hasMethod)
        {
            // Notification.
            var method = methodEl.GetString() ?? "";
            JsonElement? prm = root.TryGetProperty("params", out var p) ? p.Clone() : null;
            try { OnNotification?.Invoke(method, prm); }
            catch (Exception ex) { AcpLog($"notification handler error: {CommandLog.Fault(ex)}"); }
        }
        else if (hasId)
        {
            // Response to one of our requests. We only ever send numeric ids, but an agent that
            // round-trips them as strings ("42") is answering us all the same; one that answers
            // with something else is answering a request we never made.
            if (!TryReadResponseId(idEl, out var id))
            {
                AcpLog($"ignoring response with unrecognised id {idEl.GetRawText()}");
                return;
            }
            if (_pending.TryRemove(id, out var tcs))
            {
                if (root.TryGetProperty("error", out var err))
                {
                    var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "unknown error";
                    // Typed so a caller can read the code (ACP's -32000 "auth required" is the one that
                    // matters today); the message keeps its "ACP error: " prefix for every existing reader.
                    int? code = err.ValueKind == JsonValueKind.Object
                        && err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number
                        && c.TryGetInt32(out var n) ? n : null;
                    tcs.TrySetException(new AcpRpcErrorException(code, msg));
                }
                else if (root.TryGetProperty("result", out var res))
                {
                    tcs.TrySetResult(res.Clone());
                }
                else
                {
                    tcs.TrySetResult(default);
                }
            }
        }
    }

    private static bool TryReadResponseId(JsonElement idEl, out long id)
    {
        switch (idEl.ValueKind)
        {
            case JsonValueKind.Number when idEl.TryGetInt64(out id):
                return true;
            case JsonValueKind.String when long.TryParse(idEl.GetString(), out id):
                return true;
            default:
                id = 0;
                return false;
        }
    }

    private async Task HandleIncomingRequestAsync(string method, JsonElement? prm, JsonElement id)
    {
        try
        {
            if (OnRequest is null)
            {
                RespondError(id, -32601, $"Method not handled: {method}");
                return;
            }
            var result = await OnRequest(method, prm).ConfigureAwait(false);
            RespondResult(id, result);
        }
        catch (Exception ex)
        {
            RespondError(id, -32603, ex.Message);
        }
    }

    private const int MaxStderrLineChars = 16 * 1024;

    private async Task DrainStderrAsync()
    {
        try
        {
            // Capped while reading: a newline-less stderr stream must not grow a line without bound.
            var lines = new BeagleTerm.Utilities.BoundedLineReader(_process.StandardError, MaxStderrLineChars);
            while (await lines.ReadLineAsync().ConfigureAwait(false) is { } bounded)
            {
                if (bounded.Text.Length > 0)
                {
                    var text = _redact is { } redactLine ? redactLine(bounded.Text) : bounded.Text;
                    AcpLog($"agent stderr: {text}{(bounded.Overflowed ? " [truncated]" : "")}");
                }
            }
        }
        catch { /* process ended */ }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var (id, tcs) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                tcs.TrySetException(ex);
        }
    }

    private void AcpLog(string message) => _logger?.Invoke($"[ACP] {message}");

    /// <summary>Stops the agent and proves exit before returning. Failure leaves its handle usable.</summary>
    internal async Task StopAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_process.HasExited)
        {
            KillFaultHookForTest?.Invoke();
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (_process.HasExited) { }
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("ACP agent exit could not be confirmed");
        }
        RaiseExited();
    }

    /// <summary>Best-effort process cleanup for service shutdown, not proof of a successful close.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _subscriptions.Dispose();
        FailAllPending(new AcpAgentGoneException("ACP connection closed"));
        lock (_writeLock)
        {
            try { _stdin.Dispose(); } catch { }
        }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        _process.Dispose();
    }
}
