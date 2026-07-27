using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;

namespace BeagleTerm.Terminal;

/// <summary>
/// Per-PTY-session Unix domain socket server exposing a JSON-RPC 2.0 API.
/// Child processes connect to interact with the terminal: background tasks, events, iframe output.
/// </summary>
public sealed class TerminalSocket : IAsyncDisposable
{
    private readonly string _sessionId;
    private readonly ConcurrentDictionary<string, TerminalSocketClient> _clients = new();
    private readonly TerminalEventHub _eventHub;

    private Socket? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;
    private int _disposed;

    /// <summary>
    /// The filesystem path of the Unix domain socket.
    /// </summary>
    public string SocketPath { get; }

    /// <summary>
    /// The authentication key that child processes must provide.
    /// </summary>
    public string AuthKey { get; }

    // Events raised by client requests, forwarded up to PtySessionManager / MessageRouter
    public event EventHandler<IframeRequestEventArgs>? IframeRequested;
    public event EventHandler<IframeReleaseEventArgs>? IframeReleased;
    public event EventHandler<IframePostMessageEventArgs>? IframePostMessageReceived;
    public event EventHandler<BackgroundStartRequestEventArgs>? BackgroundStartRequested;

    public TerminalSocket(string sessionId)
    {
        _sessionId = sessionId;
        _eventHub = new TerminalEventHub(_clients);
        AuthKey = TerminalSocketAuth.GenerateKey();
        SocketPath = Utilities.SocketPathBuilder.Build(sessionId);
    }

    /// <summary>
    /// Starts listening for connections on the Unix domain socket.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Ensure socket directory exists with 0700 permissions
        var dir = Path.GetDirectoryName(SocketPath)!;
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Remove stale socket file
        if (File.Exists(SocketPath))
        {
            File.Delete(SocketPath);
        }

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        _listener.Listen(5);

        // Set socket file permissions to 0600
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(SocketPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        _acceptCts = new CancellationTokenSource();
        _acceptTask = AcceptLoopAsync(_acceptCts.Token);

        await Task.CompletedTask;
    }

    /// <summary>
    /// Delivers a postMessage from the iframe to connected socket clients.
    /// </summary>
    public async Task DeliverIframeMessage(object data, CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task>();

        foreach (var (_, client) in _clients)
        {
            if (!client.IsAuthenticated)
                continue;

            tasks.Add(client.WriteNotificationAsync("iframe.message", new { data }, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var clientSocket = await _listener!.AcceptAsync(cancellationToken);
                var client = new TerminalSocketClient(clientSocket);

                if (_clients.TryAdd(client.ConnectionId, client))
                {
                    // Fire-and-forget client handler (matching PtySession.ReadOutputAsync pattern)
                    _ = HandleClientAsync(client, cancellationToken).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"Terminal socket client {client.ConnectionId} error: {t.Exception?.InnerException?.Message}");
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    await client.DisposeAsync();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Terminal socket accept error for session {_sessionId}: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TerminalSocketClient client, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var request = await client.ReadRequestAsync(cancellationToken);
                if (request is null)
                    break; // EOF or error

                await DispatchRequestAsync(client, request, cancellationToken);
            }
        }
        finally
        {
            _clients.TryRemove(client.ConnectionId, out _);
            await client.DisposeAsync();
        }
    }

    private async Task DispatchRequestAsync(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        // Auth-first: reject all methods except "auth" before authentication
        if (!client.IsAuthenticated && request.Method != "auth")
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthRequired,
                    "Authentication required. Call 'auth' first.", cancellationToken);
            }
            return;
        }

        switch (request.Method)
        {
            case "auth":
                await HandleAuth(client, request, cancellationToken);
                break;

            case "session.info":
                await HandleSessionInfo(client, request, cancellationToken);
                break;

            case "background.start":
                await HandleBackgroundStart(client, request, cancellationToken);
                break;

            case "event.publish":
                await HandleEventPublish(client, request, cancellationToken);
                break;

            case "event.subscribe":
                await HandleEventSubscribe(client, request, cancellationToken);
                break;

            case "event.unsubscribe":
                await HandleEventUnsubscribe(client, request, cancellationToken);
                break;

            case "iframe.request":
                await HandleIframeRequest(client, request, cancellationToken);
                break;

            case "iframe.release":
                await HandleIframeRelease(client, request, cancellationToken);
                break;

            case "iframe.postMessage":
                await HandleIframePostMessage(client, request, cancellationToken);
                break;

            default:
                if (!request.IsNotification)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.MethodNotFound,
                        $"Method '{request.Method}' not found", cancellationToken);
                }
                break;
        }
    }

    private async Task HandleAuth(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var key = request.GetStringParam("key");

        if (key is null || !TerminalSocketAuth.ValidateKey(AuthKey, key))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthFailed,
                    "Authentication failed", cancellationToken);
            }
            return;
        }

        client.SetAuthenticated();

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { authenticated = true }, cancellationToken);
        }
    }

    private async Task HandleSessionInfo(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId = _sessionId,
                socketPath = SocketPath,
                connectedClients = _clients.Count
            }, cancellationToken);
        }
    }

    private async Task HandleBackgroundStart(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command");
        if (string.IsNullOrEmpty(command))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'command' parameter", cancellationToken);
            }
            return;
        }

        var requestId = Guid.NewGuid().ToString("N");
        var argsElement = request.GetParam("args");
        var args = Array.Empty<string>();
        if (argsElement is { } a && a.ValueKind == JsonValueKind.Array)
        {
            args = a.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
        }

        var cwd = request.GetStringParam("cwd");

        BackgroundStartRequested?.Invoke(this,
            new BackgroundStartRequestEventArgs(_sessionId, requestId, command, args, cwd));

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { requestId }, cancellationToken);
        }
    }

    private async Task HandleEventPublish(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var topic = request.GetStringParam("topic");
        if (string.IsNullOrEmpty(topic))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'topic' parameter", cancellationToken);
            }
            return;
        }

        var dataElement = request.GetParam("data");
        object? data = dataElement.HasValue ? dataElement.Value : null;

        await _eventHub.PublishAsync(topic, data, excludeConnectionId: client.ConnectionId,
            cancellationToken: cancellationToken);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { published = true }, cancellationToken);
        }
    }

    private async Task HandleEventSubscribe(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var topic = request.GetStringParam("topic");
        if (string.IsNullOrEmpty(topic))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'topic' parameter", cancellationToken);
            }
            return;
        }

        client.Subscribe(topic);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { subscribed = topic }, cancellationToken);
        }
    }

    private async Task HandleEventUnsubscribe(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var topic = request.GetStringParam("topic");
        if (string.IsNullOrEmpty(topic))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'topic' parameter", cancellationToken);
            }
            return;
        }

        client.Unsubscribe(topic);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { unsubscribed = topic }, cancellationToken);
        }
    }

    private async Task HandleIframeRequest(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var mode = request.GetStringParam("mode");
        if (mode != "srcdoc" && mode != "src")
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Parameter 'mode' must be 'srcdoc' or 'src'", cancellationToken);
            }
            return;
        }

        string? content = null;
        string? url = null;

        if (mode == "srcdoc")
        {
            content = request.GetStringParam("content");
            if (string.IsNullOrEmpty(content))
            {
                if (!request.IsNotification)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                        "Parameter 'content' is required for srcdoc mode", cancellationToken);
                }
                return;
            }
        }
        else // src
        {
            url = request.GetStringParam("url");
            if (string.IsNullOrEmpty(url) || !IsLocalhostUrl(url))
            {
                if (!request.IsNotification)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                        "Parameter 'url' must be a localhost HTTP(S) URL", cancellationToken);
                }
                return;
            }
        }

        var title = request.GetStringParam("title");

        IframeRequested?.Invoke(this,
            new IframeRequestEventArgs(_sessionId, client.ConnectionId, mode, content, url, title));

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { requested = true }, cancellationToken);
        }
    }

    private async Task HandleIframeRelease(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        IframeReleased?.Invoke(this, new IframeReleaseEventArgs(_sessionId, client.ConnectionId));

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { released = true }, cancellationToken);
        }
    }

    private async Task HandleIframePostMessage(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var dataElement = request.GetParam("data");
        if (!dataElement.HasValue)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'data' parameter", cancellationToken);
            }
            return;
        }

        IframePostMessageReceived?.Invoke(this,
            new IframePostMessageEventArgs(_sessionId, client.ConnectionId, dataElement.Value.Clone()));

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { sent = true }, cancellationToken);
        }
    }

    /// <summary>
    /// Validates that a URL is a localhost HTTP(S) URL.
    /// Only localhost/127.0.0.1/::1 are allowed.
    /// </summary>
    public static bool IsLocalhostUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != "http" && uri.Scheme != "https")
            return false;

        var host = uri.Host;
        return host == "localhost"
            || host == "127.0.0.1"
            || host == "::1"
            || host == "[::1]";
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Cancel accept loop
        _acceptCts?.Cancel();

        // Disconnect all clients
        var disconnectTasks = new List<ValueTask>();
        foreach (var (_, client) in _clients)
        {
            disconnectTasks.Add(client.DisposeAsync());
        }
        foreach (var t in disconnectTasks)
        {
            try { await t; } catch { /* ignore */ }
        }
        _clients.Clear();

        // Close the listener
        try { _listener?.Close(); } catch { /* ignore */ }
        try { _listener?.Dispose(); } catch { /* ignore */ }

        // Wait for accept task
        if (_acceptTask != null)
        {
            try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* ignore */ }
        }

        _acceptCts?.Dispose();

        // Delete socket file
        try
        {
            if (File.Exists(SocketPath))
                File.Delete(SocketPath);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
