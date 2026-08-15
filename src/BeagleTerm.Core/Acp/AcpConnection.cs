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
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly Action<string>? _logger;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _nextId;
    private int _disposed;

    /// <summary>Handles an agent-initiated request. Returns the JSON-serializable result.</summary>
    public Func<string, JsonElement?, Task<object?>>? OnRequest { get; set; }

    /// <summary>Handles an agent-initiated notification (e.g. session/update).</summary>
    public Action<string, JsonElement?>? OnNotification { get; set; }

    /// <summary>Fired when the agent process exits.</summary>
    public event Action<int>? Exited;

    public int Pid => _process.HasExited ? 0 : _process.Id;

    private AcpConnection(Process process, Action<string>? logger)
    {
        _process = process;
        _stdin = process.StandardInput;
        _logger = logger;
    }

    /// <summary>
    /// Launches the agent command and starts the read loop. <paramref name="command"/> is
    /// the executable; <paramref name="args"/> its arguments.
    /// </summary>
    public static AcpConnection Launch(string command, string[] args, string? cwd, Action<string>? logger = null)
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

        process.Exited += (_, _) =>
        {
            var code = -1;
            try { code = process.ExitCode; } catch { }
            conn.FailAllPending(new IOException($"ACP agent exited with code {code}"));
            conn.Exited?.Invoke(code);
        };

        // Guard the (tiny) window between Start and attaching Exited: if the
        // agent exited instantly (e.g. bad command), fail pending requests so
        // the handshake surfaces the failure instead of hanging forever.
        if (process.HasExited)
        {
            var code = -1;
            try { code = process.ExitCode; } catch { }
            conn.FailAllPending(new IOException($"ACP agent exited with code {code}"));
            conn.Exited?.Invoke(code);
        }

        _ = conn.ReadLoopAsync();
        _ = conn.DrainStderrAsync();
        return conn;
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
        WriteMessage(envelope);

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
        if (Volatile.Read(ref _disposed) == 1) return;
        var json = JsonSerializer.Serialize(envelope);
        lock (_writeLock)
        {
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

    private void WriteRaw(Dictionary<string, object?> envelope)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        var json = JsonSerializer.Serialize(envelope);
        lock (_writeLock)
        {
            _stdin.Write(json);
            _stdin.Write('\n');
            _stdin.Flush();
        }
    }

    private static object? JsonIdToObject(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetInt64(),
        JsonValueKind.String => id.GetString(),
        _ => null,
    };

    private async Task ReadLoopAsync()
    {
        var reader = _process.StandardOutput;
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (line.Length == 0) continue;
                try { DispatchLine(line); }
                catch (Exception ex) { AcpLog($"dispatch error: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            AcpLog($"read loop ended: {ex.Message}");
        }
    }

    private void DispatchLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;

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
            // Response to one of our requests.
            var id = idEl.GetInt64();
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
        try { _stdin.Dispose(); } catch { }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        _process.Dispose();
    }
}
