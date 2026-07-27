using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Sdk;

/// <summary>
/// Exception thrown when a JSON-RPC request returns an error response.
/// </summary>
public sealed class JsonRpcException : Exception
{
    public int Code { get; }
    public JsonElement? ErrorData { get; }

    public JsonRpcException(int code, string message, JsonElement? data = null)
        : base(message)
    {
        Code = code;
        ErrorData = data;
    }
}

/// <summary>
/// Client for the BeagleTerm Terminal Socket Protocol.
/// Communicates over Unix domain sockets using newline-delimited JSON-RPC 2.0.
///
/// Thread-safe. Uses lock-free patterns (Interlocked, Volatile, ConcurrentDictionary)
/// with a SemaphoreSlim write lock for StreamWriter (which is not thread-safe).
/// </summary>
public sealed class TerminalClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _readLoopTask;
    private readonly CancellationTokenSource _disposeCts;

    /// <summary>
    /// Pending requests awaiting a response, keyed by request ID.
    /// </summary>
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonRpcResponse>> _pending = new();

    /// <summary>
    /// Registered notification handlers, keyed by method name.
    /// Each key maps to a bag of handlers. Uses ConcurrentDictionary of ConcurrentBag for lock-free access.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentBag<Action<JsonElement>>> _notificationHandlers = new();

    /// <summary>
    /// Atomically incrementing request ID counter.
    /// </summary>
    private long _nextId;

    /// <summary>
    /// Dispose guard: 0 = alive, 1 = disposed.
    /// </summary>
    private int _disposed;

    private TerminalClient(Socket socket)
    {
        _socket = socket;
        _disposeCts = new CancellationTokenSource();
        _stream = new NetworkStream(socket, ownsSocket: false);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
        _readLoopTask = ReadLoopAsync(_disposeCts.Token);
    }

    /// <summary>
    /// Connects to the BeagleTerm terminal socket using environment variables
    /// BEAGLE_TERMINAL_SOCKET (socket path) and BEAGLE_TERMINAL_AUTH (auth key),
    /// then authenticates.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if environment variables are not set.</exception>
    /// <exception cref="JsonRpcException">Thrown if authentication fails.</exception>
    public static async Task<TerminalClient> ConnectAsync(CancellationToken cancellationToken = default)
    {
        var socketPath = Environment.GetEnvironmentVariable("BEAGLE_TERMINAL_SOCKET");
        var authKey = Environment.GetEnvironmentVariable("BEAGLE_TERMINAL_AUTH");

        if (string.IsNullOrEmpty(socketPath))
            throw new InvalidOperationException(
                "BEAGLE_TERMINAL_SOCKET environment variable is not set. " +
                "This process must be launched from a BeagleTerm terminal session.");

        if (string.IsNullOrEmpty(authKey))
            throw new InvalidOperationException(
                "BEAGLE_TERMINAL_AUTH environment variable is not set. " +
                "This process must be launched from a BeagleTerm terminal session.");

        return await ConnectAsync(socketPath, authKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to the BeagleTerm terminal socket at the given path and authenticates
    /// with the given key.
    /// </summary>
    /// <exception cref="JsonRpcException">Thrown if authentication fails.</exception>
    public static async Task<TerminalClient> ConnectAsync(string socketPath, string authKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        ArgumentException.ThrowIfNullOrEmpty(authKey);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken)
                .ConfigureAwait(false);

            var client = new TerminalClient(socket);

            try
            {
                // Authenticate immediately
                await client.SendRequestAsync("auth", new { key = authKey }, cancellationToken)
                    .ConfigureAwait(false);
                return client;
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends a JSON-RPC request and waits for the response.
    /// </summary>
    /// <returns>The result element from the response.</returns>
    /// <exception cref="JsonRpcException">Thrown if the server returns an error response.</exception>
    /// <exception cref="ObjectDisposedException">Thrown if the client has been disposed.</exception>
    public async Task<JsonElement> SendRequestAsync(string method, object? @params = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pending.TryAdd(id, tcs))
            throw new InvalidOperationException($"Duplicate request ID {id}");

        // Register cancellation to remove the pending request and cancel the TCS
        using var ctr = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
            {
                removed.TrySetCanceled(cancellationToken);
            }
        });

        var request = new JsonRpcRequest
        {
            Id = id,
            Method = method,
            Params = @params
        };

        var line = JsonSerializer.Serialize(request, SerializeOptions);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        finally
        {
            _writeLock.Release();
        }

        var response = await tcs.Task.ConfigureAwait(false);

        if (response.Error is { } error)
        {
            throw new JsonRpcException(error.Code, error.Message, error.Data);
        }

        return response.Result ?? default;
    }

    /// <summary>
    /// Registers a handler for a JSON-RPC notification method.
    /// The handler receives the params element from the notification.
    /// Returns a disposable that unregisters the handler when disposed.
    /// </summary>
    public IDisposable OnNotification(string method, Action<JsonElement> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(handler);

        var bag = _notificationHandlers.GetOrAdd(method, static _ => new ConcurrentBag<Action<JsonElement>>());
        bag.Add(handler);

        return new NotificationRegistration(this, method, handler);
    }

    /// <summary>
    /// Background read loop that dispatches responses and notifications.
    /// Runs for the lifetime of the client connection.
    /// </summary>
    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (line is null)
                    break; // EOF

                DispatchMessage(line);
            }
        }
        finally
        {
            // Fault all pending requests on disconnect
            foreach (var (id, tcs) in _pending)
            {
                if (_pending.TryRemove(id, out _))
                {
                    tcs.TrySetException(new IOException("Connection closed"));
                }
            }
        }
    }

    /// <summary>
    /// Parses a received line and dispatches it as either a response or notification.
    /// </summary>
    private void DispatchMessage(string line)
    {
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            // If it has an "id" property, it is a response to a request we sent.
            if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number)
            {
                var id = idElement.GetInt64();

                if (_pending.TryRemove(id, out var tcs))
                {
                    var response = JsonSerializer.Deserialize<JsonRpcResponse>(root.GetRawText(), DeserializeOptions);
                    if (response is not null)
                    {
                        // Clone result/error so they survive document disposal
                        var cloned = new JsonRpcResponse
                        {
                            JsonRpc = response.JsonRpc,
                            Id = response.Id,
                            Result = response.Result?.Clone(),
                            Error = response.Error is { } err
                                ? new JsonRpcError
                                {
                                    Code = err.Code,
                                    Message = err.Message,
                                    Data = err.Data?.Clone()
                                }
                                : null
                        };
                        tcs.TrySetResult(cloned);
                    }
                    else
                    {
                        tcs.TrySetException(new JsonException("Failed to deserialize JSON-RPC response"));
                    }
                }

                return;
            }

            // If it has a "method" property but no "id", it is a notification.
            if (root.TryGetProperty("method", out var methodElement)
                && methodElement.ValueKind == JsonValueKind.String)
            {
                var method = methodElement.GetString();
                if (method is not null
                    && _notificationHandlers.TryGetValue(method, out var handlers))
                {
                    JsonElement paramsElement = default;
                    if (root.TryGetProperty("params", out var p))
                    {
                        paramsElement = p.Clone();
                    }

                    foreach (var handler in handlers)
                    {
                        try
                        {
                            handler(paramsElement);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"Notification handler for '{method}' threw: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Malformed JSON from server -- ignore the line
        }
        finally
        {
            doc?.Dispose();
        }
    }

    /// <summary>
    /// Removes a specific handler from the notification handler bag.
    /// Lock-free: rebuilds the bag without the target handler.
    /// </summary>
    internal void RemoveNotificationHandler(string method, Action<JsonElement> handler)
    {
        if (!_notificationHandlers.TryGetValue(method, out var bag))
            return;

        // ConcurrentBag does not support removal, so we swap in a new bag
        // with the target handler excluded. This is safe for the notification
        // dispatch: worst case, a concurrent dispatch sees the old or new bag.
        var remaining = new ConcurrentBag<Action<JsonElement>>();
        var removed = false;
        foreach (var h in bag)
        {
            if (!removed && ReferenceEquals(h, handler))
            {
                removed = true;
                continue;
            }
            remaining.Add(h);
        }

        // Best-effort swap. If another thread is concurrently modifying, we may
        // lose an add. For notification handlers this is acceptable: the caller
        // is explicitly unregistering and concurrent registrations are rare.
        _notificationHandlers.TryUpdate(method, remaining, bag);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Signal the read loop to stop
        await _disposeCts.CancelAsync().ConfigureAwait(false);

        // Close streams
        try { _reader.Dispose(); } catch { /* ignore */ }
        try { _writer.Dispose(); } catch { /* ignore */ }
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
        try { _socket.Shutdown(SocketShutdown.Both); } catch { /* ignore */ }
        try { _socket.Dispose(); } catch { /* ignore */ }

        // Wait for the read loop to finish
        try { await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* ignore */ }

        _disposeCts.Dispose();
        _writeLock.Dispose();
    }

    /// <summary>
    /// Disposable handle returned by <see cref="OnNotification"/> that unregisters the handler.
    /// </summary>
    private sealed class NotificationRegistration : IDisposable
    {
        private TerminalClient? _client;
        private readonly string _method;
        private readonly Action<JsonElement> _handler;

        public NotificationRegistration(TerminalClient client, string method, Action<JsonElement> handler)
        {
            _client = client;
            _method = method;
            _handler = handler;
        }

        public void Dispose()
        {
            var client = Interlocked.Exchange(ref _client, null);
            client?.RemoveNotificationHandler(_method, _handler);
        }
    }
}
