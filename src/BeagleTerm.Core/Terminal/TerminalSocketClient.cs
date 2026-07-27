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

    /// <summary>
    /// Unique identifier for this connection.
    /// </summary>
    public string ConnectionId { get; }

    /// <summary>
    /// Whether the client has successfully authenticated.
    /// </summary>
    public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

    public TerminalSocketClient(Socket socket, string? connectionId = null)
    {
        _socket = socket;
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
        try
        {
            var line = await _reader.ReadLineAsync(cancellationToken);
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
        if (Volatile.Read(ref _disposed) == 1)
            return;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), cancellationToken);
        }
        catch (IOException)
        {
            Volatile.Write(ref _disposed, 1);
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _disposed, 1);
        }
        finally
        {
            _writeLock.Release();
        }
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
}
