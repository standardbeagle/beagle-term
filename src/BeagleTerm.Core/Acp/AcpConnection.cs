using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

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
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _nextId;
    private int _disposed;
    private int _exitRaised;

    /// <summary>Handles an agent-initiated request. Returns the JSON-serializable result.</summary>
    public Func<string, JsonElement?, Task<object?>>? OnRequest { get; set; }

    /// <summary>Handles an agent-initiated notification (e.g. session/update).</summary>
    public Action<string, JsonElement?>? OnNotification { get; set; }

    /// <summary>
    /// Fired once, when the agent process exits (or its output closes, which is treated the
    /// same — see <see cref="ReadLoopAsync"/>). Subscribe through <see cref="Launch"/>'s
    /// <c>onExited</c> so the subscription exists BEFORE the process starts; an agent that dies
    /// on its first instruction fires this before <c>Launch</c> returns.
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
    /// <paramref name="onExited"/> is wired before the process starts. It used to be attached by
    /// the caller after this returned, which left a window in which an agent that exited
    /// instantly (bad command, missing runtime) raised <see cref="Exited"/> to nobody: the
    /// session stayed registered, and the handshake that followed hung on a request no process
    /// would ever answer.
    /// </para>
    /// </summary>
    public static AcpConnection Launch(
        string command, string[] args, string? cwd, Action<string>? logger = null,
        Action<int>? onExited = null)
    {
        // Resolve against the user's shell PATH, not just the daemon's. A CLI installed by a
        // script that appends to ~/.bashrc is invisible to this process otherwise — see
        // AgentExecutableResolver. No-op when the command is already a path or already found.
        var executable = AgentExecutableResolver.Resolve(command, logger);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        if (!string.IsNullOrEmpty(cwd))
            startInfo.WorkingDirectory = cwd;

        // Allow spawning agents (e.g. claude-code-acp) from inside Claude Code.
        startInfo.Environment["CLAUDECODE"] = "";
        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "";

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        // Start BEFORE constructing the connection: the ctor reads
        // process.StandardInput, which only becomes available once the process
        // has started (otherwise it throws "StandardIn has not been redirected").
        process.Start();
        var conn = new AcpConnection(process, logger);
        if (onExited is not null) conn.Exited += onExited;

        process.Exited += (_, _) => conn.RaiseExited();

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
    /// Fails everything in flight and announces the exit exactly once. Reached from the
    /// process's own exit event, from the immediate post-start check, and from the read loop
    /// hitting end-of-stream — three sources, one announcement.
    /// </summary>
    private void RaiseExited()
    {
        if (Interlocked.Exchange(ref _exitRaised, 1) == 1) return;

        var code = -1;
        try { if (_process.HasExited) code = _process.ExitCode; } catch { }
        FailAllPending(new IOException($"ACP agent exited with code {code}"));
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
        catch
        {
            // The request never reached the agent, so no reply will ever match it. Without this
            // the entry sat in _pending until exit, and a caller retrying got a leak per attempt.
            _pending.TryRemove(id, out _);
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
        catch (Exception ex) { AcpLog($"reply to agent failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    private static object? JsonIdToObject(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetInt64(),
        JsonValueKind.String => id.GetString(),
        _ => null,
    };

    /// <summary>
    /// Reads stdout line by line with a bounded accumulator, then treats end-of-stream as an
    /// exit. An agent that closes its stdout without exiting (a wrapper whose child inherited
    /// the pipe, a crashed event loop with a live process) is as gone as one that exited; the
    /// pending requests are failed and the process reaped so its session is released rather
    /// than left waiting on an answer nothing will write.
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
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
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
                            try { DispatchLine(text); }
                            catch (Exception ex) { AcpLog($"dispatch error: {ex.Message}"); }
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

        // End of stream. If the process is still around, it can no longer talk to us; reap it so
        // the exit path runs and the session is released, instead of holding a dead pipe open.
        if (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
        }
        RaiseExited();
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
            catch (Exception ex) { AcpLog($"notification handler error: {ex.Message}"); }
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
                    tcs.TrySetException(new InvalidOperationException($"ACP error: {msg}"));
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

    private async Task DrainStderrAsync()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (line.Length > 0) AcpLog($"agent stderr: {line}");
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        FailAllPending(new ObjectDisposedException(nameof(AcpConnection)));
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
