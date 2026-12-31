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
    // 50 MiB of base64 is 66.67 MiB; leave space for the JSON envelope.
    internal const int MaxIncomingMessageBytes = 72 * 1024 * 1024;
    internal static readonly TimeSpan IncomingSilenceTimeout = TimeSpan.FromSeconds(30);
    // Created by StartAsync, never by the constructor: on Linux the managed HttpListener's
    // Close() walks its prefixes through HttpEndPointManager, which BINDS each endpoint in order
    // to remove the prefix from it — even for a listener that was never started. A transport
    // that was only constructed and disposed (the receive-loop tests, a DevServer that failed
    // before Start) therefore bound 127.0.0.1:5280 for a moment and threw "Address already in
    // use" from Dispose whenever anything else held that port.
    private HttpListener? _listener;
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

    /// <summary>
    /// The dev server's token (<see cref="DevServerToken"/>): when set, a WebSocket upgrade and every HTTP route but
    /// the health answers must carry it in <see cref="DevServerToken.HeaderName"/>, or get 401.
    /// </summary>
    internal DevServerToken? RequiredToken { get; set; }

    private bool Authorized(HttpListenerRequest request) =>
        RequiredToken is not { } token || token.Matches(request.Headers[DevServerToken.HeaderName]);

    /// <summary>The port it listens on. Asked for as 0, the one <see cref="StartAsync"/> chose; 0 until then.</summary>
    public int Port { get; private set; }

    /// <summary>Picks the port to try next when none was asked for. A test hands back one that is taken.</summary>
    internal Func<int> ChoosePort { get; init; } = LoopbackListener.FreePort;

    /// <param name="port">The port to listen on, or 0 to choose a free one.</param>
    public WebSocketTransport(int port = 5280)
    {
        Port = port;
    }

    // Also the explicit IPv4 loopback, so that Node.js WebSocket clients (which resolve "localhost" to ::1 on systems
    // where IPv6 is preferred) can connect via ws://127.0.0.1:{port}. HttpListener only accepts requests whose Host
    // header matches a registered prefix, so both are needed.
    private static readonly string[] Hosts = ["localhost", "127.0.0.1"];

    /// <exception cref="HttpListenerException">The port asked for could not be bound.</exception>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Port == 0) (_listener, Port) = LoopbackListener.StartOnFreePort(ChoosePort, Hosts);
        else _listener = LoopbackListener.Start(Port, Hosts);
        _started = true;

        Console.WriteLine($"WebSocket dev server listening on ws://localhost:{Port}");
        Console.WriteLine("Connect your frontend dev server to this endpoint.");

        _ = AcceptClientsAsync(_cts.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptClientsAsync(CancellationToken cancellationToken)
    {
        var listener = _listener!;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var context = await listener.GetContextAsync();

                if (context.Request.IsWebSocketRequest)
                {
                    _ = HandleWebSocketAsync(context, cancellationToken);
                }
                else
                {
                    TrackHttp(context, cancellationToken);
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

    internal const int MaxConcurrentHttpRequests = 32;
    private readonly ConcurrentDictionary<Task, byte> _httpInFlight = new();
    private int _httpCount;

    /// <summary>
    /// Run an HTTP request off the accept loop, so one slow handler (asset serving, a stalled
    /// client) cannot delay every later accept. Concurrency is bounded; beyond the cap the
    /// request is answered 503 inline rather than queued. In-flight tasks are tracked for shutdown.
    /// </summary>
    private void TrackHttp(HttpListenerContext context, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _httpCount) > MaxConcurrentHttpRequests)
        {
            Interlocked.Decrement(ref _httpCount);
            try { context.Response.StatusCode = 503; context.Response.Close(); } catch { }
            return;
        }

        var task = Task.Run(async () =>
        {
            try { await HandleHttpAsync(context, cancellationToken); }
            catch (Exception ex)
            {
                Console.WriteLine($"Error handling HTTP request: {ex.GetType().Name}: {ex.Message}");
                try { context.Response.Abort(); } catch { }
            }
            finally { Interlocked.Decrement(ref _httpCount); }
        });
        _httpInFlight[task] = 0;
        _ = task.ContinueWith(t => _httpInFlight.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task HandleHttpAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        if (!DevServerToken.IsOpenPath(context.Request.Url?.AbsolutePath ?? "") && !Authorized(context.Request))
        {
            context.Response.StatusCode = 401;
            context.Response.Close();
            return;
        }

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

            // pid: which backend answered. A restart (scripts/run-e2e.ps1 Restart-Backend) waits for
            // a DIFFERENT pid, because "/health went down, then came up" cannot tell the replacement
            // from the old process still answering, and the old one is what a 200 alone proves.
            var body = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"ws\":\"ws://localhost:" + Port + "\",\"pid\":" + Environment.ProcessId + "}");
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body, cancellationToken);
            context.Response.Close();
        }
    }

    /// <summary>
    /// The frontend's own dev-server port (see <c>.claude/rules/port-configuration.md</c>).
    /// Vite is pinned to this with <c>strictPort: true</c>, so it is the correct default rather
    /// than a guess.
    /// </summary>
    internal const int DefaultFrontendOriginPort = 5273;

    /// <summary>
    /// Escape hatch for a frontend dev server running on a non-default port (e.g. a alternate
    /// Playwright/CI setup). A comma-separated list of extra ports to accept alongside
    /// <see cref="DefaultFrontendOriginPort"/>. Never widen the check to "any localhost port"
    /// instead of using this — that is exactly the hole this method exists to close.
    /// </summary>
    internal const string AllowedOriginPortEnvVar = "BEAGLE_FRONTEND_PORT";

    /// <summary>
    /// Reject WebSocket upgrades (and HTTP requests) that carry a cross-origin <c>Origin</c> header.
    /// Browsers always send <c>Origin</c> on WS upgrades and cannot forge it, so a loopback allowlist
    /// scoped to the configured frontend port(s) stops a malicious public web page — or any other
    /// local web page — from opening <c>ws://127.0.0.1:{port}/</c> and driving
    /// <c>terminal:execute</c> / <c>pty:create</c> (arbitrary code execution on the host). Accepting
    /// every localhost port, not just the frontend's, would defeat the purpose of checking Origin
    /// at all: any page served from any local dev server could still drive the backend.
    /// A missing/empty Origin is allowed for non-browser local clients (node ws, Playwright direct).
    /// </summary>
    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true; // non-browser client; browsers always send Origin

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host;
        var isLoopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1"
            || host == "[::1]";

        return isLoopbackHost && AllowedOriginPorts().Contains(uri.Port);
    }

    private static IReadOnlySet<int> AllowedOriginPorts()
    {
        var ports = new HashSet<int> { DefaultFrontendOriginPort };
        var configured = Environment.GetEnvironmentVariable(AllowedOriginPortEnvVar);
        if (string.IsNullOrWhiteSpace(configured))
            return ports;

        foreach (var part in configured.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), out var port))
                ports.Add(port);
        }

        return ports;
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

        // After the Origin check: a browser page is refused for where it comes from; anything else must prove it
        // was given the token (a missing Origin no longer suffices: any local process sends none).
        if (!Authorized(context.Request))
        {
            Console.WriteLine("[WebSocketTransport] Rejected a WS upgrade without the dev token");
            context.Response.StatusCode = 401;
            context.Response.Close();
            return;
        }

        try
        {
            wsContext = await context.AcceptWebSocketAsync(null);
            var ws = wsContext.WebSocket;
            _clients[clientId] = new ClientState(ws, cancellationToken);

            Console.WriteLine($"Client connected: {clientId}");

            await ReceiveMessagesAsync(ws, cancellationToken);
        }
        catch (WebSocketException ex)
        {
            Console.WriteLine($"WebSocket error for {clientId}: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
        }
        catch (Exception ex)
        {
            // This handler runs fire-and-forget per connection: anything that escapes it is an
            // unobserved task exception, not an error anyone can act on. One client's socket
            // failing is that client's disconnect.
            DiagnosticLog.Log($"[WebSocketTransport] client {clientId} ended on {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (_clients.TryRemove(clientId, out var state))
                state.Dispose();
            Console.WriteLine($"Client disconnected: {clientId}");
        }
    }

    internal async Task ReceiveMessagesAsync(WebSocket ws, CancellationToken cancellationToken,
        int maxMessageBytes = MaxIncomingMessageBytes, TimeSpan? silenceTimeout = null)
    {
        var buffer = new byte[4096];
        var chars = new char[4097]; // Includes a code point carried over from the previous receive.
        var decoder = new UTF8Encoding(false, true).GetDecoder();
        var messageBuilder = new StringBuilder();
        var messageBytes = 0;
        var receivingMessage = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", deadline.Token);
                    }
                    catch (InvalidOperationException)
                    {
                        // A close frame is a send, and the writer task has one outstanding — the
                        // socket allows only one. The peer is leaving either way; drop the socket
                        // rather than let this escape a loop nothing awaits.
                        ws.Abort();
                    }
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text || result.Count > maxMessageBytes - messageBytes)
                {
                    ws.Abort();
                    return;
                }

                messageBytes += result.Count;
                var count = decoder.GetChars(buffer, 0, result.Count, chars, 0, result.EndOfMessage);
                messageBuilder.Append(chars, 0, count);
                // Empty continuation frames are not progress. Idle sockets hold no partial message.
                if (!receivingMessage || result.Count > 0)
                    deadline.CancelAfter(silenceTimeout ?? IncomingSilenceTimeout);
                receivingMessage = true;
                if (result.EndOfMessage)
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    MessageReceived?.Invoke(messageBuilder.ToString());
                    messageBuilder.Clear();
                    messageBytes = 0;
                    receivingMessage = false;
                    decoder.Reset();
                }
            }
        }
        catch (Exception ex) when (ex is DecoderFallbackException or OperationCanceledException or WebSocketException)
        {
            ws.Abort();
        }
    }

    /// <summary>
    /// Send a message to all connected WebSocket clients. Non-blocking: enqueues onto each
    /// client's bounded outbound channel and returns immediately. A client whose buffer is
    /// full (slow / half-open) is reaped rather than blocking the caller.
    /// </summary>
    public void Send(string message)
    {
        // Encoded once for every client, not once per client in each writer — and not at all when
        // nobody is connected. The array is shared and never written after this line.
        byte[]? utf8 = null;
        foreach (var (clientId, state) in _clients)
        {
            if (state.Socket.State != WebSocketState.Open)
                continue;

            utf8 ??= Encoding.UTF8.GetBytes(message);
            if (!state.TryEnqueue(utf8))
            {
                // Outbound buffer overflowed (wedged client) or the writer completed — reap it so
                // it stops accumulating and the receive loop unblocks. Dispose joins the writer task
                // (up to 2s); do it off this thread so reaping one (or several) wedged clients can't
                // stall the broadcast to the healthy ones — Send must stay non-blocking.
                if (_clients.TryRemove(clientId, out var removed))
                {
                    DiagnosticLog.Log($"[WebSocketTransport] client {clientId} refused a frame (buffer full or writer ended; {removed.QueuedBytes} bytes queued); disconnecting it");
                    _ = Task.Run(removed.Dispose);
                }
            }
        }
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _started = false;

        _cts?.Cancel();

        await Task.WhenAll(_clients.Values.Select(c => CloseBoundedAsync(c.Socket)));

        // In-flight HTTP handlers observe the cancelled token; give them a moment, then move on.
        try { await Task.WhenAll(_httpInFlight.Keys).WaitAsync(CloseTimeout); } catch { }

        // Dispose all client state (releases SemaphoreSlim instances)
        foreach (var (_, state) in _clients)
            state.Dispose();
        _clients.Clear();

        try { _listener?.Stop(); } catch (ObjectDisposedException) { }
    }

    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Closing handshake with a deadline: a peer that never answers the close frame would
    /// otherwise hold shutdown forever. On expiry or fault the socket is aborted, which also
    /// unblocks the client's single writer task (its send throws and it exits).
    /// </summary>
    internal static async Task CloseBoundedAsync(WebSocket socket, TimeSpan? timeout = null)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(timeout ?? CloseTimeout);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server shutting down", cts.Token);
            }
        }
        catch
        {
            // Deadline or close error during shutdown: fall through to abort.
        }
        finally
        {
            if (socket.State is not (WebSocketState.Closed or WebSocketState.Aborted))
                try { socket.Abort(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopAsync().GetAwaiter().GetResult();
        _cts?.Dispose();
        // On Linux the managed HttpListener removes each prefix through HttpEndPointManager, which
        // BINDS the endpoint to do it. StopAsync's Stop() already removed them and released the
        // port, so this Close() binds again - and throws "Address already in use" when something
        // took the freed port in between (another test, another checkout's gate). Removing a prefix
        // that is already gone has nothing left to undo, so that failure is not a failed dispose.
        try { _listener?.Close(); }
        catch (ObjectDisposedException) { }
        catch (HttpListenerException) { }
    }

    /// <summary>
    /// Per-client state: the WebSocket plus a bounded outbound channel drained by a single
    /// async writer task (the only caller of SendAsync). Send() enqueues without blocking.
    /// </summary>
    internal sealed class ClientState : IDisposable
    {
        private const int OutboundCapacity = 2048;

        /// <summary>
        /// The most UTF-8 bytes held for one client. The message cap alone allowed 2048 frames of
        /// any size. Judged on the backlog, not the newcomer, as <see cref="SerialMessagePump"/>
        /// does: a client whose queue already holds this much is wedged and is reaped by the same
        /// policy as one past the message cap, while a single large frame behind a short backlog
        /// (a <c>file:read</c> near the 50 MB cap) still goes through.
        /// </summary>
        internal const long DefaultMaxOutboundBytes = 32L * 1024 * 1024;

        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

        public WebSocket Socket { get; }
        private readonly Channel<byte[]> _outbound;
        private readonly CancellationTokenSource _cts;
        private readonly Task _writerTask;
        private readonly TimeSpan _writerJoinTimeout;
        private readonly long _maxOutboundBytes;
        private long _queuedBytes;
        private int _disposed;

        public ClientState(WebSocket socket, CancellationToken serverToken, TimeSpan? writerJoinTimeout = null,
            long maxOutboundBytes = DefaultMaxOutboundBytes)
        {
            Socket = socket;
            _writerJoinTimeout = writerJoinTimeout ?? TimeSpan.FromSeconds(2);
            _maxOutboundBytes = Math.Max(1, maxOutboundBytes);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(OutboundCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait, // unreached: we enqueue via TryWrite
            });
            _writerTask = Task.Run(() => WriterLoopAsync(_cts.Token));
        }

        /// <summary>Bytes queued and not yet handed to the socket (diagnostics and tests).</summary>
        internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);

        /// <summary>Non-blocking enqueue. Returns false if the buffer is full or closed.</summary>
        public bool TryEnqueue(string message) => TryEnqueue(Encoding.UTF8.GetBytes(message));

        /// <summary>
        /// Non-blocking enqueue of an already-encoded frame, shared across clients and never
        /// written to again. False if the buffer is full (by messages, or by bytes already queued)
        /// or closed.
        /// </summary>
        public bool TryEnqueue(byte[] utf8)
        {
            var before = Interlocked.Add(ref _queuedBytes, utf8.Length) - utf8.Length;
            if (before >= _maxOutboundBytes || !_outbound.Writer.TryWrite(utf8))
            {
                Interlocked.Add(ref _queuedBytes, -utf8.Length);
                return false;
            }
            return true;
        }

        private async Task WriterLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var bytes in _outbound.Reader.ReadAllAsync(ct))
                {
                    Interlocked.Add(ref _queuedBytes, -bytes.Length);
                    if (Socket.State != WebSocketState.Open)
                        break;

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
            try { _writerTask.Wait(_writerJoinTimeout); } catch { }
            // Only a finished writer may lose its token source. One still inside a send that
            // ignores cancellation (a wedged socket) goes on to link a new timeout source from
            // this one, which throws ObjectDisposedException outside its try — an unobserved
            // faulted task. Dispose when it ends instead.
            if (_writerTask.IsCompleted) _cts.Dispose();
            else _writerTask.ContinueWith(static (_, cts) => ((CancellationTokenSource)cts!).Dispose(), _cts,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Test seam: the single writer task.</summary>
        internal Task WriterTask => _writerTask;
    }
}
