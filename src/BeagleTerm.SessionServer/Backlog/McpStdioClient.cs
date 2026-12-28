using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What one MCP <c>tools/call</c> answered.</summary>
/// <param name="IsError">The tool refused (<c>isError</c>), or the server answered with a JSON-RPC error.</param>
/// <param name="Structured">The tool's <c>structuredContent</c>, when it sent one.</param>
/// <param name="Text">The text content, joined; a refusal's message.</param>
internal sealed record McpToolResult(bool IsError, JsonElement? Structured, string Text)
{
    /// <summary>The answer as JSON: what the tool sent as structured content, or its text when that is a JSON value. Null: neither.</summary>
    public JsonElement? Body
    {
        get
        {
            if (Structured is { } sent) return sent;
            if (Text.AsSpan().TrimStart() is not ['{' or '[', ..]) return null;
            try
            {
                using var doc = JsonDocument.Parse(Text);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>What a refusal says to a person: the message of <c>{"problem":{"code","path","message"}}</c>, else the text as sent.</summary>
    public string Reason =>
        IsError && Body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("problem", out var p) && p.ValueKind == JsonValueKind.Object
        && p.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } said ? said : Text;

    /// <summary>
    /// A refusal's code: the leading <c>snake_case</c> word of its text (<c>lease_held: …</c>, <c>lease_lost</c>), or the
    /// <c>problem.code</c> or <c>error</c> field of a JSON body (<c>{"problem":{"code":"leased",…}}</c>,
    /// <c>{"error":"invalid_request",…}</c>). Empty when there is none.
    /// </summary>
    public string Code
    {
        get
        {
            var t = Text.TrimStart();
            if (t.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(t);
                    if (doc.RootElement.TryGetProperty("problem", out var p) && p.ValueKind == JsonValueKind.Object
                        && p.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) return e.GetString() ?? "";
                }
                catch (JsonException) { }
                return "";
            }
            var n = 0;
            while (n < t.Length && (char.IsAsciiLetterLower(t[n]) || char.IsAsciiDigit(t[n]) || t[n] == '_')) n++;
            return n > 0 && (n == t.Length || t[n] == ':' || char.IsWhiteSpace(t[n])) ? t[..n] : "";
        }
    }
}

/// <summary>Calls one MCP server's tools. The seam the adapters are tested through.</summary>
internal interface IMcpToolCaller
{
    /// <summary>Throws <see cref="SourceUnreachableException"/> when the server cannot be started or asked.</summary>
    Task<McpToolResult> CallToolAsync(string name, object arguments, CancellationToken ct);
}

/// <summary>
/// A client for an MCP server that speaks newline-delimited JSON-RPC on its stdin/stdout, kept running for as long as the
/// daemon needs it: one long-lived <b>session</b>, because a source such as worktrack ties its leases to the MCP session
/// that took them and lets them go when that session ends. Started lazily on the first call, started again on the next
/// call after it died.
///
/// <list type="bullet">
/// <item>One reader task owns stdout and hands each response to the call waiting for its id, so a call that times out
/// leaves the session alive (its late answer is dropped), rather than killing it and every lease with it.</item>
/// <item>Frames are bounded (<see cref="MaxFrameChars"/>): a newline-less stream cannot grow until the daemon runs out of
/// memory. A frame past the bound ends the session.</item>
/// <item>The server's own requests are answered: <c>ping</c> with an empty result, anything else "method not found".</item>
/// </list>
/// </summary>
internal sealed class McpStdioClient : IMcpToolCaller, IDisposable
{
    internal const int MaxFrameChars = 8 * 1024 * 1024;
    private const string ProtocolVersion = "2025-06-18";

    /// <summary>How long one request may go unanswered, unless the caller says otherwise.</summary>
    internal static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<CancellationToken, Task<Connection>> _connect;
    private readonly string _serverName;
    private readonly TimeSpan _callTimeout;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private Connection? _connection;
    private int _disposed;

    /// <summary>One running server: its streams, its process (null in tests), and the calls waiting on it.</summary>
    internal sealed class Connection(Stream toServer, Stream fromServer, Process? process) : IDisposable
    {
        public readonly StreamWriter Writer = new(toServer, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        public readonly StreamReader Reader = new(fromServer, new UTF8Encoding(false));
        public readonly Process? Process = process;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> Pending = new();
        public long NextId;
        public volatile bool Dead;
        public string? DeathReason;

        public void Dispose()
        {
            Dead = true;
            try { Writer.Dispose(); } catch (Exception) { /* the server may already be gone */ }
            try { Reader.Dispose(); } catch (Exception) { }
            if (Process is { } p)
            {
                try
                {
                    if (!p.HasExited && !p.WaitForExit(2000)) p.Kill(entireProcessTree: true);
                }
                catch (Exception) { /* exited meanwhile */ }
                p.Dispose();
            }
            foreach (var t in Pending.Values) t.TrySetException(new SourceUnreachableException(DeathReason ?? "the session ended"));
        }
    }

    /// <param name="startInfo">How to start the server; its streams are redirected here.</param>
    /// <param name="serverName">Its name in messages ("worktrack").</param>
    public McpStdioClient(Func<ProcessStartInfo> startInfo, string serverName, TimeSpan? callTimeout = null)
        : this(_ => Task.FromResult(Launch(startInfo(), serverName)), serverName, callTimeout)
    {
    }

    /// <summary>Test seam: a connection made by the caller (in-memory streams), and the clock the call limit runs on.</summary>
    internal McpStdioClient(Func<CancellationToken, Task<Connection>> connect, string serverName, TimeSpan? callTimeout = null,
        TimeProvider? time = null)
    {
        _connect = connect;
        _serverName = serverName;
        _callTimeout = callTimeout ?? DefaultCallTimeout;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Whether a session is up now (it may still die before the next call).</summary>
    internal bool IsConnected => _connection is { Dead: false };

    private static Connection Launch(ProcessStartInfo psi, string serverName)
    {
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        // Home, where it ran when the daemon did: the daemon's own directory is / (LaunchDirectory.ForDaemon).
        if (string.IsNullOrEmpty(psi.WorkingDirectory)) psi.WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren();
        psi.StandardOutputEncoding = new UTF8Encoding(false);
        psi.StandardErrorEncoding = new UTF8Encoding(false);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new SourceUnreachableException($"{serverName} could not be started");
        }
        catch (Exception ex) when (ex is not SourceUnreachableException)
        {
            throw new SourceUnreachableException($"{serverName} could not be started ({psi.FileName} is not installed here, or not runnable)", ex);
        }
        // Its log lines: read and dropped, so a full stderr pipe never stalls it. The last few go to the daemon log on exit.
        _ = Task.Run(async () =>
        {
            var tail = await StderrTailAsync(process.StandardError).ConfigureAwait(false);
            ServerLog.Log($"backlog: {serverName} MCP server ended{(tail.Count > 0 ? ": " + string.Join(" | ", tail) : "")}");
        });
        return new Connection(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, process);
    }

    /// <summary>The last <see cref="StderrTailLines"/> lines of <paramref name="stderr"/>, each cut to <see cref="StderrLineChars"/>.</summary>
    internal const int StderrTailLines = 5;
    internal const int StderrLineChars = 300;

    /// <summary>
    /// Reads <paramref name="stderr"/> to its end in fixed chunks and keeps its last lines, each cut short. Never a whole
    /// line at a time: a server that writes without newlines would grow one string until the daemon ran out of memory.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> StderrTailAsync(TextReader stderr)
    {
        var tail = new Queue<string>();
        var line = new StringBuilder(StderrLineChars);
        void EndLine()
        {
            if (tail.Count == StderrTailLines) tail.Dequeue();
            tail.Enqueue(line.ToString());
            line.Clear();
        }
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await stderr.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buffer[i];
                    if (c == '\n') EndLine();
                    else if (c != '\r' && line.Length < StderrLineChars) line.Append(c);
                }
            }
        }
        catch (Exception) { /* the process is gone */ }
        if (line.Length > 0) EndLine();
        return [.. tail];
    }

    public async Task<McpToolResult> CallToolAsync(string name, object arguments, CancellationToken ct)
    {
        var connection = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        var result = await RequestAsync(connection, "tools/call", new { name, arguments }, ct).ConfigureAwait(false);
        return ToolResult(result);
    }

    private static McpToolResult ToolResult(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
        {
            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "error";
            return new McpToolResult(true, null, message);
        }
        if (!response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            return new McpToolResult(true, null, "no result");
        var text = new StringBuilder();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var c in content.EnumerateArray())
                if (c.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    text.Append(text.Length > 0 ? "\n" : "").Append(t.GetString());
        var isError = result.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
        JsonElement? structured = result.TryGetProperty("structuredContent", out var s) && s.ValueKind == JsonValueKind.Object ? s.Clone() : null;
        return new McpToolResult(isError, structured, text.ToString());
    }

    private async Task<Connection> EnsureConnectedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(McpStdioClient));
        if (_connection is { Dead: false } live) return live;
        await _starting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is { Dead: false } again) return again;
            _connection?.Dispose();
            _connection = null;
            var connection = await _connect(ct).ConfigureAwait(false);
            _ = Task.Run(() => ReadLoopAsync(connection));
            try
            {
                await RequestAsync(connection, "initialize", new
                {
                    protocolVersion = ProtocolVersion,
                    capabilities = new { },
                    clientInfo = new { name = "beagleterm-backlog", version = "1" },
                }, ct).ConfigureAwait(false);
                await WriteAsync(connection, JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }), ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                connection.DeathReason = $"{_serverName} did not start its MCP session; the session server's log has what it said";
                connection.Dispose();
                throw;
            }
            _connection = connection;
            return connection;
        }
        finally { _starting.Release(); }
    }

    private async Task<JsonElement> RequestAsync(Connection connection, string method, object @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref connection.NextId);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = waiter;
        try
        {
            await WriteAsync(connection, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params }), ct).ConfigureAwait(false);
            return await waiter.Task.WaitAsync(_callTimeout, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The session stays: its late answer is dropped when it comes.
            throw new SourceUnreachableException($"{_serverName} did not answer {method} in {(int)_callTimeout.TotalSeconds}s");
        }
        finally { connection.Pending.TryRemove(id, out _); }
    }

    private async Task WriteAsync(Connection connection, string line, CancellationToken ct)
    {
        if (connection.Dead) throw new SourceUnreachableException(connection.DeathReason ?? $"the {_serverName} session ended");
        await connection.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try { await connection.Writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            connection.DeathReason = $"the {_serverName} session ended";
            connection.Dead = true;
            throw new SourceUnreachableException(connection.DeathReason, ex);
        }
        finally { connection.WriteLock.Release(); }
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        try
        {
            var frames = new FrameReader(connection.Reader);
            while (!connection.Dead)
            {
                var line = await frames.ReadAsync().ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                JsonElement frame;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    frame = doc.RootElement.Clone();
                }
                catch (JsonException) { continue; /* a stray log line on stdout */ }
                if (frame.ValueKind != JsonValueKind.Object) continue;
                var hasId = frame.TryGetProperty("id", out var idEl);
                if (frame.TryGetProperty("method", out var method))
                {
                    // A request of the server's own (ping, roots/list, …); notifications need nothing.
                    if (hasId) await AnswerServerRequestAsync(connection, idEl, method.GetString()).ConfigureAwait(false);
                    continue;
                }
                if (hasId && idEl.TryGetInt64(out var id) && connection.Pending.TryRemove(id, out var waiter))
                    waiter.TrySetResult(frame);
            }
            connection.DeathReason ??= $"the {_serverName} session ended";
        }
        catch (InvalidDataException)
        {
            connection.DeathReason = $"{_serverName} sent a frame over {MaxFrameChars} characters";
            ServerLog.Log($"backlog: {connection.DeathReason}; ending its session");
        }
        catch (Exception ex)
        {
            connection.DeathReason ??= $"the {_serverName} session ended ({ex.GetType().Name})";
        }
        connection.Dispose();
    }

    private async Task AnswerServerRequestAsync(Connection connection, JsonElement id, string? method)
    {
        var reply = method == "ping"
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { } })
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
        try { await WriteAsync(connection, reply, CancellationToken.None).ConfigureAwait(false); }
        catch (SourceUnreachableException) { /* the loop sees the end */ }
    }

    /// <summary>
    /// Newline-delimited frames off a reader, buffered, each bounded by <paramref name="maxChars"/>: past it
    /// <see cref="InvalidDataException"/> is thrown before more is held.
    /// </summary>
    internal sealed class FrameReader(TextReader reader, int maxChars = MaxFrameChars)
    {
        private readonly char[] _buffer = new char[8192];
        private int _start;
        private int _end;

        /// <summary>One line without its terminator; null at the end of the stream.</summary>
        public async Task<string?> ReadAsync()
        {
            StringBuilder? sb = null;
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await reader.ReadAsync(_buffer.AsMemory()).ConfigureAwait(false);
                    if (_end == 0) return sb is { Length: > 0 } ? sb.ToString() : null;
                }
                var nl = Array.IndexOf(_buffer, '\n', _start, _end - _start);
                var take = (nl < 0 ? _end : nl) - _start;
                if ((sb?.Length ?? 0) + take > maxChars) throw new InvalidDataException("frame too long");
                (sb ??= new StringBuilder()).Append(_buffer, _start, take);
                if (nl < 0)
                {
                    _start = _end;
                    continue;
                }
                _start = nl + 1;
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _connection?.Dispose();
        _connection = null;
    }
}
