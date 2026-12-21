using System.Collections.Concurrent;
using System.Net.Sockets;

namespace BeagleTerm.Terminal;

/// <summary>
/// Handles a single connected client on the terminal Unix domain socket.
/// Uses lock-free patterns matching PtySession conventions, with a SemaphoreSlim
/// write lock for StreamWriter (which is not thread-safe).
/// </summary>
public sealed class TerminalSocketClient : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _subscribedTopics = new();

    private int _authenticated; // 0 = no, 1 = yes (lock-free via Volatile)
    private int _disposed;
    private int _faulted; // a write failed: stop writing and release the socket, but Dispose must still run

    /// <summary>Longest accepted request line once authenticated (chars).</summary>
    public const int MaxLineChars = 1024 * 1024;

    /// <summary>Longest accepted line before authentication: only an auth request fits here.</summary>
    public const int MaxUnauthenticatedLineChars = 16 * 1024;

    /// <summary>
    /// How long one write may take before the client is dropped. A client that stops reading fills its socket
    /// buffer, and a write without a deadline then waited for as long as it stalled, holding every event fan-out
    /// that included it.
    /// </summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long an unauthenticated client may stay silent before it is dropped.</summary>
    public static readonly TimeSpan UnauthenticatedSilenceTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Unique identifier for this connection.
    /// </summary>
    public string ConnectionId { get; }

    /// <summary>
    /// Whether the client has successfully authenticated.
    /// </summary>
    public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

    private readonly TimeSpan _unauthenticatedSilence;
    private readonly TimeSpan _writeTimeout;

    /// <summary>Where a dropped client is reported. This assembly has no logger; the GUI passes <c>DiagnosticLog.Log</c>.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Whether a write failed and the connection is being ended.</summary>
    internal bool IsFaulted => Volatile.Read(ref _faulted) == 1;

    public TerminalSocketClient(Socket socket, string? connectionId = null, TimeSpan? unauthenticatedSilence = null,
        TimeSpan? writeTimeout = null)
    {
        _socket = socket;
        _unauthenticatedSilence = unauthenticatedSilence ?? UnauthenticatedSilenceTimeout;
        _writeTimeout = writeTimeout ?? WriteTimeout;
        ConnectionId = connectionId ?? Guid.NewGuid().ToString("N");
        _stream = new NetworkStream(socket, ownsSocket: false);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
    }

    /// <summary>
    /// Marks the client as authenticated.
    /// </summary>
    public void SetAuthenticated()
    {
        Volatile.Write(ref _authenticated, 1);
    }

    /// <summary>
    /// Subscribe to a topic for event delivery.
    /// </summary>
    public void Subscribe(string topic) => _subscribedTopics.TryAdd(topic, 0);

    /// <summary>
    /// Unsubscribe from a topic.
    /// </summary>
    public void Unsubscribe(string topic) => _subscribedTopics.TryRemove(topic, out _);

    /// <summary>
    /// Check if the client is subscribed to a topic.
    /// </summary>
    public bool IsSubscribedTo(string topic) => _subscribedTopics.ContainsKey(topic);

    /// <summary>
    /// Gets all subscribed topics.
    /// </summary>
    public IReadOnlyCollection<string> SubscribedTopics => _subscribedTopics.Keys.ToArray();

    /// <summary>
    /// Reads a single newline-delimited JSON-RPC request.
    /// Returns null on EOF or cancellation.
    /// </summary>
    public async Task<JsonRpcRequest?> ReadRequestAsync(CancellationToken cancellationToken = default)
    {
        // Silence before auth is bounded: an idle connection must not hold a handler forever.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!IsAuthenticated)
            deadline.CancelAfter(_unauthenticatedSilence);

        try
        {
            string? line;
            try { line = await ReadBoundedLineAsync(deadline.Token); }
            catch (LineTooLongException tooLong)
            {
                // Said before the connection ends: a bare close reads as the terminal going away.
                await WriteErrorAsync(null, JsonRpcProtocol.InvalidRequest,
                    $"Request too large: a line is at most {tooLong.Limit} chars{(IsAuthenticated ? "" : " before authentication")}",
                    new { reason = "too-large", limit = tooLong.Limit }, CancellationToken.None);
                return null;
            }
            if (line is null)
                return null;

            return JsonRpcProtocol.TryParseRequest(line);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Frames a line by hand so a newline-less stream cannot grow the accumulation without bound
    /// (<c>StreamReader.ReadLineAsync</c> has no limit). An over-long line throws <see cref="LineTooLongException"/>:
    /// the caller answers it and ends the connection.
    /// </summary>
    private async Task<string?> ReadBoundedLineAsync(CancellationToken cancellationToken)
    {
        var limit = IsAuthenticated ? MaxLineChars : MaxUnauthenticatedLineChars;
        var sb = new System.Text.StringBuilder();
        var one = new char[1];
        while (true)
        {
            var n = await _reader.ReadAsync(one.AsMemory(), cancellationToken);
            if (n == 0)
                return sb.Length == 0 ? null : sb.ToString();

            if (one[0] == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r')
                    sb.Length--;
                return sb.ToString();
            }

            if (sb.Length >= limit)
                throw new LineTooLongException(limit);
            sb.Append(one[0]);
        }
    }
    /// <summary>
    /// Writes a JSON-RPC response to the client.
    /// </summary>
    public async Task WriteResponseAsync(object? id, object? result, CancellationToken cancellationToken = default)
    {
        var json = JsonRpcProtocol.SerializeResponse(id, result);
        await WriteLineAsync(json, cancellationToken);
    }

    /// <summary>
    /// Writes a JSON-RPC error response to the client.
    /// </summary>
    public async Task WriteErrorAsync(object? id, int code, string message, CancellationToken cancellationToken = default)
    {
        var json = JsonRpcProtocol.SerializeErrorResponse(id, code, message);
        await WriteLineAsync(json, cancellationToken);
    }

    /// <summary>Writes a JSON-RPC error response carrying <c>error.data</c>.</summary>
    public async Task WriteErrorAsync(object? id, int code, string message, object? data, CancellationToken cancellationToken)
    {
        var json = JsonRpcProtocol.SerializeErrorResponse(id, code, message, data);
        await WriteLineAsync(json, cancellationToken);
    }

    /// <summary>
    /// Writes a JSON-RPC notification to the client.
    /// </summary>
    public async Task WriteNotificationAsync(string method, object? @params = null, CancellationToken cancellationToken = default)
    {
        var json = JsonRpcProtocol.SerializeNotification(method, @params);
        await WriteLineAsync(json, cancellationToken);
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _faulted) == 1)
            return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _faulted) == 1) return;
            // The caller's token waits for the lock only: once bytes are on the wire, a cancel would leave half a
            // line there. The deadline does end a write, and the connection with it, since the line is then torn.
            using var deadline = new CancellationTokenSource(_writeTimeout);
            await _writer.WriteLineAsync(line.AsMemory(), deadline.Token);
        }
        catch (OperationCanceledException)
        {
            Log?.Invoke($"terminal socket {ConnectionId}: a write outlasted {_writeTimeout.TotalSeconds:0.#}s; the client is dropped");
            Fault();
        }
        catch (IOException)
        {
            Fault();
        }
        catch (ObjectDisposedException)
        {
            Fault();
        }
        finally
        {
            try { _writeLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// A failed write ends the connection but is NOT disposal: DisposeAsync must still release
    /// the stream, socket and semaphore. Shutting the socket down unblocks the pending read so the
    /// owner's read loop exits and disposes.
    /// </summary>
    private void Fault()
    {
        Volatile.Write(ref _faulted, 1);
        try { _socket.Shutdown(SocketShutdown.Both); } catch { /* ignore */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        try { _reader.Dispose(); } catch { /* ignore */ }
        try { _writer.Dispose(); } catch { /* ignore */ }
        try { await _stream.DisposeAsync(); } catch { /* ignore */ }
        try { _socket.Shutdown(SocketShutdown.Both); } catch { /* ignore */ }
        try { _socket.Dispose(); } catch { /* ignore */ }
        _writeLock.Dispose();
    }

    /// <summary>A request line longer than the connection's limit.</summary>
    internal sealed class LineTooLongException(int limit) : Exception($"a line is over {limit} chars")
    {
        public int Limit { get; } = limit;
    }
}
