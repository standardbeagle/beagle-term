using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// PTY transport that proxies a single remote session through a shared
/// ISessionBridge's JSON-RPC channel. Used for both SSH-based workspace
/// connections and WSL Process-based connections. Multiple instances can share
/// one bridge, each filtering notifications by sessionId.
/// </summary>
public sealed class WorkspacePtyTransport : IPtyTransport
{
    private readonly TransportConfig _config;
    private readonly ISessionBridgeManager _manager;
    private readonly string _transportKind;
    private readonly Pipe _outputPipe = new(new PipeOptions(pauseWriterThreshold: 65536, resumeWriterThreshold: 32768));
    private readonly object _writeLock = new();

    private ISessionBridge? _connection;
    private string? _sessionId;
    private string? _connectionKey;
    private Stream? _readerStream;
    private int _pid = -1;
    private int _lastCols;
    private int _lastRows;
    private volatile int _disposed;
    private int _pipeCompleted;
    private int _processExitedRaised;
    private TaskCompletionSource<int>? _exitTcs;

    public int Pid => _pid;

    /// <summary>Fires ProcessExited at most once — HandleExited, the reattach exited-while-gone
    /// path, and FinalizeDisconnect could otherwise each raise it, duplicating exit events.</summary>
    private void RaiseProcessExitedOnce(int exitCode)
    {
        if (Interlocked.Exchange(ref _processExitedRaised, 1) == 0)
            ProcessExited?.Invoke(this, exitCode);
    }

    public Stream ReaderStream => _readerStream
        ?? throw new InvalidOperationException("Transport not started");

    public Stream WriterStream => _writeStream
        ?? throw new InvalidOperationException("Transport not started");

    public string TransportKind => _transportKind;

    public string Host => _connection?.Host ?? BuildHostDisplay();

    public event EventHandler<int>? ProcessExited;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    private WorkspaceWriteStream? _writeStream;

    /// <summary>
    /// Creates a workspace PTY transport backed by the given manager and config.
    /// </summary>
    /// <param name="manager">Bridge manager that provides shared connections.</param>
    /// <param name="config">Transport configuration (WorkspaceTransportConfig or WslTransportConfig).</param>
    /// <param name="transportKind">Transport kind identifier ("workspace" or "wsl").</param>
    internal WorkspacePtyTransport(ISessionBridgeManager manager, TransportConfig config,
        string transportKind)
    {
        _manager = manager;
        _config = config;
        _transportKind = transportKind;
    }

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        _exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastCols = options.Cols;
        _lastRows = options.Rows;

        _connection = await _manager.GetOrCreateBridgeAsync(_config, ct);
        _connection.NotificationReceived += OnNotification;
        _connection.Disconnected += OnDisconnected;

        _connectionKey = BuildConnectionKey();
        _manager.BridgeReconnected += OnManagerReconnected;

        var isAttach = options.RemoteSessionId is not null;
        var rpcMethod = isAttach ? "session.attach" : "session.create";

        var response = isAttach
            ? await _connection.SendRequestAsync("session.attach", new
            {
                sessionId = options.RemoteSessionId,
                cols = options.Cols,
                rows = options.Rows
            }, ct)
            : await _connection.SendRequestAsync("session.create",
                BuildCreateParams(options), ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"{rpcMethod} failed: {response.Error!.Message} (code {response.Error.Code})");

        var result = response.Result!.Value;
        _sessionId = result.GetProperty("sessionId").GetString()
            ?? throw new InvalidOperationException($"{rpcMethod} response missing sessionId");

        if (result.TryGetProperty("pid", out var pidElement) && pidElement.ValueKind == JsonValueKind.Number)
            _pid = pidElement.GetInt32();

        _writeStream = new WorkspaceWriteStream(_connection, _sessionId);
        _readerStream = _outputPipe.Reader.AsStream();
    }

    // Serialize resize notifications so concurrent fire-and-forget sends apply in call
    // order (last-write-wins). Without this, two SendNotificationAsync calls could
    // interleave on the wire and leave the remote TTY at a stale size after a rapid drag.
    // Mirrors DockerPtyTransport's ordered-apply approach.
    private readonly SemaphoreSlim _resizeLock = new(1, 1);

    public void Resize(int cols, int rows)
    {
        if (_connection is { } connection && _sessionId is { } sessionId)
        {
            _lastCols = cols;
            _lastRows = rows;
            _ = ResizeAsync(connection, sessionId, cols, rows);
            return;
        }

        throw new InvalidOperationException("Transport not started");
    }

    private async Task ResizeAsync(ISessionBridge connection, string sessionId, int cols, int rows)
    {
        await _resizeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await connection.SendNotificationAsync("session.resize", new
            {
                sessionId,
                cols,
                rows
            }).ConfigureAwait(false);
        }
        catch
        {
            // Best effort — reattach replays the cached _lastCols/_lastRows.
        }
        finally
        {
            _resizeLock.Release();
        }
    }

    public void Kill()
    {
        if (_connection is null || _sessionId is null) return;

        _ = _connection.SendRequestAsync("session.close", new { sessionId = _sessionId });
    }

    public bool WaitForExit(int timeoutMs)
    {
        if (_exitTcs is null) return true;
        return _exitTcs.Task.Wait(timeoutMs);
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;

        // Filter by sessionId
        if (!p.TryGetProperty("sessionId", out var sidElement) ||
            sidElement.GetString() != _sessionId)
            return;

        switch (e.Method)
        {
            case "output":
                _outputCount++;
                if (_outputCount == 1)
                    DiagnosticLog.Log($"First output notification for session {_sessionId}");
                HandleOutput(p);
                break;
            case "session.exited":
                DiagnosticLog.Log($"session.exited for {_sessionId}, exitCode={p}");
                HandleExited(p);
                break;
        }
    }
    private int _outputCount;

    private void HandleOutput(JsonElement p)
    {
        if (!p.TryGetProperty("data", out var dataElement)) return;

        byte[] bytes;
        if (dataElement.ValueKind == JsonValueKind.String)
        {
            var str = dataElement.GetString();
            if (str is null) return;

            // Try base64 first, fall back to UTF-8 text
            try
            {
                bytes = Convert.FromBase64String(str);
            }
            catch (FormatException)
            {
                bytes = Encoding.UTF8.GetBytes(str);
            }
        }
        else
        {
            return;
        }

        lock (_writeLock)
        {
            if (Volatile.Read(ref _pipeCompleted) == 1) return;
            var writer = _outputPipe.Writer;
            var memory = writer.GetMemory(bytes.Length);
            bytes.CopyTo(memory);
            writer.Advance(bytes.Length);
            var flushTask = writer.FlushAsync();
            if (!flushTask.IsCompleted)
                flushTask.AsTask().ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private void HandleExited(JsonElement p)
    {
        var exitCode = 0;
        if (p.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number)
            exitCode = ec.GetInt32();

        _exitTcs?.TrySetResult(exitCode);
        CompletePipeWriter();
        RaiseProcessExitedOnce(exitCode);
    }

    private void OnDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (_connection is not null)
        {
            _connection.NotificationReceived -= OnNotification;
            _connection.Disconnected -= OnDisconnected;
        }

        _manager.BridgeReconnectFailed += OnManagerReconnectFailed;
        Disconnected?.Invoke(this, e);
    }

    private void OnManagerReconnected(object? sender, SessionBridgeReconnectedEventArgs e)
    {
        if (e.Key != _connectionKey || _sessionId is null) return;
        if (_disposed == 1) return;

        _ = ReattachSessionAsync(e.NewBridge);
    }

    private async Task ReattachSessionAsync(ISessionBridge newBridge)
    {
        try
        {
            var response = await newBridge.SendRequestAsync("session.attach", new
            {
                sessionId = _sessionId,
                cols = _lastCols,
                rows = _lastRows
            });

            if (response.IsError)
            {
                Console.Error.WriteLine(
                    $"[WorkspacePtyTransport] Session re-attach failed for {_sessionId}: " +
                    $"{response.Error!.Message}");
                FinalizeDisconnect();
                return;
            }

            _connection = newBridge;
            _connection.NotificationReceived += OnNotification;
            _connection.Disconnected += OnDisconnected;
            _writeStream = new WorkspaceWriteStream(_connection, _sessionId!);

            _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;

            // Check if the session exited while we were disconnected
            var result = response.Result!.Value;
            if (result.TryGetProperty("alive", out var aliveEl) && aliveEl.ValueKind == JsonValueKind.False)
            {
                var exitCode = 0;
                if (result.TryGetProperty("exitCode", out var ecEl) && ecEl.ValueKind == JsonValueKind.Number)
                    exitCode = ecEl.GetInt32();

                DiagnosticLog.Log(
                    $"[WorkspacePtyTransport] Session {_sessionId} exited while disconnected (exitCode={exitCode})");

                _exitTcs?.TrySetResult(exitCode);
                CompletePipeWriter();
                RaiseProcessExitedOnce(exitCode);
                return;
            }

            Console.Error.WriteLine(
                $"[WorkspacePtyTransport] Session {_sessionId} re-attached after reconnect");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[WorkspacePtyTransport] Session re-attach exception for {_sessionId}: {ex.Message}");
            FinalizeDisconnect();
        }
    }

    private void OnManagerReconnectFailed(object? sender, SessionBridgeReconnectFailedEventArgs e)
    {
        if (e.Key != _connectionKey) return;
        FinalizeDisconnect();
    }

    private void FinalizeDisconnect()
    {
        _manager.BridgeReconnected -= OnManagerReconnected;
        _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;

        _exitTcs?.TrySetException(
            new IOException("Session connection lost and reconnect failed"));
        CompletePipeWriter();
        RaiseProcessExitedOnce(-1);
    }

    private void CompletePipeWriter()
    {
        // Complete under _writeLock so it can't interleave with HandleOutput's
        // GetMemory/Advance/Flush — completing the writer mid-write throws
        // "writing is not allowed after the writer was completed". HandleOutput checks
        // _pipeCompleted under the same lock, so after this it bails out cleanly.
        lock (_writeLock)
        {
            if (Interlocked.Exchange(ref _pipeCompleted, 1) == 0)
                _outputPipe.Writer.Complete();
        }
    }

    /// <summary>
    /// Builds session.create params, omitting empty command/cwd so the remote
    /// daemon uses its own defaults (avoids sending Windows paths to WSL).
    /// </summary>
    private static Dictionary<string, object?> BuildCreateParams(TransportStartOptions options)
    {
        var p = new Dictionary<string, object?>
        {
            ["cols"] = options.Cols,
            ["rows"] = options.Rows
        };

        if (!string.IsNullOrEmpty(options.Command))
            p["command"] = options.Command;
        if (options.Args.Length > 0)
            p["args"] = options.Args;
        if (!string.IsNullOrEmpty(options.Cwd))
            p["cwd"] = options.Cwd;
        if (options.Environment.Count > 0)
            p["env"] = options.Environment;

        return p;
    }

    private string BuildHostDisplay() => _config switch
    {
        WorkspaceTransportConfig ws => ws.Username is not null
            ? $"{ws.Username}@{ws.Hostname}" : ws.Hostname,
        WslTransportConfig wsl => wsl.Distro is not null ? $"WSL:{wsl.Distro}" : "WSL",
        _ => "remote"
    };

    private string BuildConnectionKey() => _config switch
    {
        WorkspaceTransportConfig ws =>
            $"{ws.Username ?? Environment.UserName}@{ws.Hostname}:{ws.Port}",
        WslTransportConfig wsl => wsl.Distro ?? "default",
        _ => "unknown"
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _manager.BridgeReconnected -= OnManagerReconnected;
        _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;

        if (_connection is not null)
        {
            _connection.NotificationReceived -= OnNotification;
            _connection.Disconnected -= OnDisconnected;

            // Detach so the remote session persists beyond this transport's lifetime
            if (_sessionId is not null)
            {
                _ = _connection.SendNotificationAsync("session.detach", new { sessionId = _sessionId });
            }
        }

        _exitTcs?.TrySetCanceled();
        CompletePipeWriter();
        _outputPipe.Reader.Complete();
        _writeStream?.Dispose();
    }
}

/// <summary>
/// Write-only stream that forwards Write calls to a session bridge
/// as session.input JSON-RPC notifications.
/// </summary>
internal sealed class WorkspaceWriteStream : Stream
{
    private readonly ISessionBridge _connection;
    private readonly string _sessionId;
    private volatile bool _disposed;

    public WorkspaceWriteStream(ISessionBridge connection, string sessionId)
    {
        _connection = connection;
        _sessionId = sessionId;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer, offset, count);
        _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }).GetAwaiter().GetResult();
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer, offset, count);
        await _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }, ct);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer.Span);
        await _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }, ct);
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}
