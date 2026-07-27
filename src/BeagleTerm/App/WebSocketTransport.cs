using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace BeagleTerm.App;

/// <summary>
/// Message transport using WebSocket for browser dev mode.
/// Allows testing the frontend in a regular browser while connected to the real backend.
///
/// THREAD SAFETY: Send() is a non-blocking enqueue onto a bounded per-client channel.
/// One async writer task per client drains the channel and is the sole caller of
/// WebSocket.SendAsync (the CLR API allows at most one outstanding send per instance).
/// This avoids the earlier design where Send blocked the calling thread-pool thread under
/// a per-client semaphore: a slow/half-open client could wedge every Send for that client,
/// exhausting the thread pool and stalling all clients. The writer applies a send timeout
/// and reaps a client whose outbound buffer overflows or whose send wedges.
/// </summary>
public sealed class WebSocketTransport : IMessageTransport, IDisposable
{
    private readonly int _port;
    private readonly HttpListener _listener;
    private readonly ConcurrentDictionary<string, ClientState> _clients = new();
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private bool _started;

    public event Action<string>? MessageReceived;

    /// <summary>
    /// Optional handler for non-WebSocket HTTP requests.
    /// Returns true if the request was handled, false to fall through to the default response.
    /// </summary>
    public Func<HttpListenerContext, CancellationToken, Task<bool>>? HttpRequestHandler { get; set; }

    public WebSocketTransport(int port = 5280)
    {
        _port = port;
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        // Also bind to the explicit IPv4 loopback so that Node.js WebSocket clients
        // (which resolve "localhost" to ::1 on systems where IPv6 is preferred) can
        // connect via ws://127.0.0.1:{port}.  HttpListener only accepts requests
        // whose Host header matches a registered prefix, so both are needed.
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener.Start();
        _started = true;

        Console.WriteLine($"WebSocket dev server listening on ws://localhost:{_port}");
        Console.WriteLine("Connect your frontend dev server to this endpoint.");

        _ = AcceptClientsAsync(_cts.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptClientsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();

                if (context.Request.IsWebSocketRequest)
                {
                    _ = HandleWebSocketAsync(context, cancellationToken);
                }
                else
                {
                    // Try custom HTTP handler first (e.g., plugin asset serving)
                    var handled = false;
                    if (HttpRequestHandler is not null)
                    {
                        handled = await HttpRequestHandler(context, cancellationToken);
                    }

                    if (!handled)
                    {
                        // Serve CORS preflight and basic info
                        context.Response.StatusCode = 200;
                        context.Response.Headers.Add("Access-Control-Allow-Origin", "*");
                        context.Response.Headers.Add("Access-Control-Allow-Methods", "GET, OPTIONS");
                        context.Response.Headers.Add("Access-Control-Allow-Headers", "*");

                        var body = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"ws\":\"ws://localhost:" + _port + "\"}");
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = body.Length;
                        await context.Response.OutputStream.WriteAsync(body, cancellationToken);
                        context.Response.Close();
                    }
                }
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break; // Listener disposed during shutdown
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error accepting client: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"[WebSocketTransport] Accept loop exited (cancelled={cancellationToken.IsCancellationRequested})");
    }

    /// <summary>
    /// Reject WebSocket upgrades (and HTTP requests) that carry a cross-origin <c>Origin</c> header.
    /// Browsers always send <c>Origin</c> on WS upgrades and cannot forge it, so a loopback-only
    /// allowlist stops a malicious public web page from opening <c>ws://127.0.0.1:{port}/</c> and
    /// driving <c>terminal:execute</c> / <c>pty:create</c> (arbitrary code execution on the host).
    /// A missing/empty Origin is allowed for non-browser local clients (node ws, Playwright direct).
    /// </summary>
    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true; // non-browser client; browsers always send Origin

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1"
            || host == "[::1]";
    }

    private async Task HandleWebSocketAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var clientId = Guid.NewGuid().ToString();
        WebSocketContext? wsContext = null;

        var origin = context.Request.Headers["Origin"];
        if (!IsAllowedOrigin(origin))
        {
            Console.WriteLine($"[WebSocketTransport] Rejected cross-origin WS upgrade from Origin='{origin}'");
            context.Response.StatusCode = 403;
            context.Response.Close();
            return;
        }

        try
        {
            wsContext = await context.AcceptWebSocketAsync(null);
            var ws = wsContext.WebSocket;
            _clients[clientId] = new ClientState(ws, cancellationToken);

            Console.WriteLine($"Client connected: {clientId}");

            var buffer = new byte[4096];
            var messageBuilder = new StringBuilder();

            while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellationToken);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    messageBuilder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

                    if (result.EndOfMessage)
                    {
                        var message = messageBuilder.ToString();
                        messageBuilder.Clear();
                        MessageReceived?.Invoke(message);
                    }
                }
            }
        }
        catch (WebSocketException ex)
        {
            Console.WriteLine($"WebSocket error for {clientId}: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        finally
        {
            if (_clients.TryRemove(clientId, out var state))
                state.Dispose();
            Console.WriteLine($"Client disconnected: {clientId}");
        }
    }

    /// <summary>
    /// Send a message to all connected WebSocket clients. Non-blocking: enqueues onto each
    /// client's bounded outbound channel and returns immediately. A client whose buffer is
    /// full (slow / half-open) is reaped rather than blocking the caller.
    /// </summary>
    public void Send(string message)
    {
        foreach (var (clientId, state) in _clients)
        {
            if (state.Socket.State != WebSocketState.Open)
                continue;

            if (!state.TryEnqueue(message))
            {
                // Outbound buffer overflowed (wedged client) or the writer completed — reap it so
                // it stops accumulating and the receive loop unblocks. Dispose joins the writer task
                // (up to 2s); do it off this thread so reaping one (or several) wedged clients can't
                // stall the broadcast to the healthy ones — Send must stay non-blocking.
                if (_clients.TryRemove(clientId, out var removed))
                    _ = Task.Run(removed.Dispose);
            }
        }
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _started = false;

        _cts?.Cancel();

        foreach (var (_, state) in _clients)
        {
            try
            {
                if (state.Socket.State == WebSocketState.Open)
                {
                    await state.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure,
                        "Server shutting down", CancellationToken.None);
                }
            }
            catch
            {
                // Ignore close errors during shutdown
            }
        }

        // Dispose all client state (releases SemaphoreSlim instances)
        foreach (var (_, state) in _clients)
            state.Dispose();
        _clients.Clear();

        try { _listener.Stop(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopAsync().GetAwaiter().GetResult();
        _cts?.Dispose();
        try { _listener.Close(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Per-client state: the WebSocket plus a bounded outbound channel drained by a single
    /// async writer task (the only caller of SendAsync). Send() enqueues without blocking.
    /// </summary>
    private sealed class ClientState : IDisposable
    {
        private const int OutboundCapacity = 2048;
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

        public WebSocket Socket { get; }
        private readonly Channel<string> _outbound;
        private readonly CancellationTokenSource _cts;
        private readonly Task _writerTask;
        private int _disposed;

        public ClientState(WebSocket socket, CancellationToken serverToken)
        {
            Socket = socket;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            _outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(OutboundCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait, // unreached: we enqueue via TryWrite
            });
            _writerTask = Task.Run(() => WriterLoopAsync(_cts.Token));
        }

        /// <summary>Non-blocking enqueue. Returns false if the buffer is full or closed.</summary>
        public bool TryEnqueue(string message) => _outbound.Writer.TryWrite(message);

        private async Task WriterLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var message in _outbound.Reader.ReadAllAsync(ct))
                {
                    if (Socket.State != WebSocketState.Open)
                        break;

                    var bytes = Encoding.UTF8.GetBytes(message);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(SendTimeout);
                    try
                    {
                        await Socket.SendAsync(new ArraySegment<byte>(bytes),
                            WebSocketMessageType.Text, true, timeoutCts.Token);
                    }
                    catch when (ct.IsCancellationRequested)
                    {
                        break; // server shutdown / client disposed
                    }
                    catch
                    {
                        // Send timed out (wedged client) or socket faulted — stop draining.
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutdown.
            }
            finally
            {
                _outbound.Writer.TryComplete();
                // Abort so the receive loop's ReceiveAsync throws and the client is reaped.
                try { Socket.Abort(); } catch { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            _cts.Cancel();
            _outbound.Writer.TryComplete();
            try { _writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
