using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Network;

namespace BeagleTerm.App;

/// <summary>
/// Development server that runs the backend with WebSocket transport.
/// Allows testing the frontend in a regular browser with hot-reload.
/// </summary>
public sealed class DevServer : IDisposable, IAsyncDisposable
{
    private readonly WebSocketTransport _transport;
    private readonly MessageRouter _router;
    private readonly SessionManager _sessionManager;
    private readonly DevServerToken _token;
    private bool _disposed;

    /// <param name="port">The port to listen on, or 0 to choose a free one: the "listening on" line says which.</param>
    public DevServer(int port = 5280)
    {
        _sessionManager = new SessionManager();
        _transport = new WebSocketTransport(port);
        _token = DevServerToken.New(p => DevServerToken.FileFor(p, Environment.GetEnvironmentVariable, BeagleTerm.Utilities.PathSettings.Current),
            chosen: Environment.GetEnvironmentVariable(DevServerToken.FileVariable) is { Length: > 0 });
        _transport.RequiredToken = _token;
        _router = new MessageRouter(_transport, _sessionManager);

        _transport.HttpRequestHandler = HandleHttpRequestAsync;
    }

    // The local daemon's own session-manager counts. The degradation the E2E runner restarts the
    // backend for is managers accumulating IN THE DAEMON, which none of this process's numbers
    // show; recorded per batch, these are the evidence for whether that restart is still needed.
    // Null when the daemon does not answer within 2s — a liveness answer must not wait on it.
    private async Task<object?> LocalDaemonCountsAsync(CancellationToken cancellationToken)
    {
        if (_router.Services.LocalBridgeManager.CurrentBridge is not { } bridge)
            return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var response = await bridge.SendRequestAsync("health", null, cts.Token);
            return response.Result is { } r ? DaemonCounts(r) : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The part of the daemon's <c>health</c> answer the E2E runner journals per batch.
    ///
    /// <para>
    /// The manager counts alone cannot say whether the between-batch restart is still needed:
    /// every spec's <c>closeAllSessions</c> disconnects every manager, so a count read after a
    /// batch is the LAST spec's leftovers, never the batch's growth. What accumulated when the
    /// restart was introduced was runspaces, so <c>liveHosts</c> (every PowerShell host the daemon
    /// process holds, the spare included) and the daemon's own memory are carried too — a host
    /// that outlives its manager shows here and nowhere else. A field an older daemon does not
    /// send stays null.
    /// </para>
    /// </summary>
    internal static object DaemonCounts(JsonElement health)
    {
        static JsonElement? Child(JsonElement? e, string name)
            => e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null;
        static long? Number(JsonElement? e, string name)
            => Child(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : null;
        static long? Mb(long? bytes) => bytes / (1024 * 1024);

        var memory = Child(health, "memory");
        var resources = Child(health, "resources");
        return new
        {
            sessionManagers = Number(health, "sessionManagers"),
            detachedSessionManagers = Number(health, "detachedSessionManagers"),
            liveHosts = Number(memory, "liveHosts"),
            workingSetMb = Mb(Number(memory, "workingSetBytes")),
            heapMb = Mb(Number(memory, "heapSizeBytes")),
            trackedExecutions = Number(resources, "trackedExecutions"),
            operations = Number(resources, "operations"),
            fileWatches = Number(resources, "fileWatches"),
            eventSubscriptions = Number(Child(health, "events"), "subscriptions"),
        };
    }

    private async Task<bool> HandleHttpRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        // Session-file proxy (serves files from local or remote sessions)
        if (await _router.ViewFileServer.HandleSessionFileRequestAsync(
                context, _router.SessionContextManager, cancellationToken))
            return true;

        var path = context.Request.Url?.AbsolutePath ?? "";

        if (path == "/health/session-capacity")
        {
            var bridgeReady = await _router.Services.LocalBridgeManager.TryInitializeAsync(cancellationToken);
            var payload = JsonSerializer.Serialize(new
            {
                status = bridgeReady ? "ok" : "degraded",
                localBridgeAvailable = _router.Services.LocalBridgeManager.IsAvailable,
                sessions = _router.SessionContextManager.ListSessions().Count,
                jobs = _sessionManager.JobManager.GetJobs().Count,
                processHandleCount = Environment.ProcessId > 0
                    ? System.Diagnostics.Process.GetCurrentProcess().HandleCount
                    : 0,
                daemon = await LocalDaemonCountsAsync(cancellationToken)
            });
            var body = Encoding.UTF8.GetBytes(payload);
            context.Response.StatusCode = bridgeReady ? 200 : 503;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            context.Response.Headers.Add("Access-Control-Allow-Origin", "*");
            await context.Response.OutputStream.WriteAsync(body, cancellationToken);
            context.Response.Close();
            return true;
        }

        // Route: /plugins/{pluginName}/{assetPath...}
        if (!path.StartsWith("/plugins/", StringComparison.Ordinal))
            return false;

        var remaining = path["/plugins/".Length..];
        var slashIndex = remaining.IndexOf('/');
        if (slashIndex < 0)
        {
            context.Response.StatusCode = 400;
            context.Response.Close();
            return true;
        }

        var pluginName = remaining[..slashIndex];
        var assetPath = remaining[(slashIndex + 1)..];

        if (string.IsNullOrEmpty(pluginName) || string.IsNullOrEmpty(assetPath))
        {
            context.Response.StatusCode = 400;
            context.Response.Close();
            return true;
        }

        var asset = _router.PluginService.GetPluginAsset(pluginName, assetPath);
        if (asset is null)
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
            return true;
        }

        var (content, contentType) = asset.Value;
        context.Response.StatusCode = 200;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = content.Length;
        context.Response.Headers.Add("Access-Control-Allow-Origin", "*");
        await context.Response.OutputStream.WriteAsync(content, cancellationToken);
        context.Response.Close();
        return true;
    }

    /// <summary>Takes the port, and only then writes the token: a backend that loses the port leaves the serving one's alone.</summary>
    internal static async Task ListenAsync(WebSocketTransport transport, DevServerToken token, CancellationToken cancellationToken)
    {
        await transport.StartAsync(cancellationToken);
        token.Publish(transport.Port);
    }

    /// <summary>One sentence for the person who named a port that could not be bound: the port and, where it is known, who has it.</summary>
    internal static async Task<string> CannotListenAsync(int port, HttpListenerException failure)
    {
        // Linux, macOS, and Windows' three: a socket has it, another HttpListener serves it, a program holds it alone.
        if (failure.ErrorCode is not (98 or 48 or 10048 or 183 or 32))
            return $"The dev server could not listen on port {port}: {failure.Message}";
        return await HolderOfAsync(port) is { } holder
            ? $"Port {port} is already in use by {holder}, so the dev server did not start."
            : $"Port {port} is already in use, so the dev server did not start.";
    }

    /// <summary>The program listening on <paramref name="port"/>; null where the list of listeners can't be read or doesn't name it.</summary>
    private static async Task<string?> HolderOfAsync(int port)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var listeners = await new NetworkService().GetTcpListenersAsync(limit.Token);
            return listeners.FirstOrDefault(l => l.Port == port && l.ProcessId is not null && CoversLoopback(l.Address)) is { } holder
                ? $"{holder.ProcessName ?? "a program"} (process {holder.ProcessId})"
                : null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DevServer] who holds port {port} could not be read: {ex.Message}"); // Windows has no ss
            return null;
        }
    }

    private static bool CoversLoopback(string address) =>
        address == "*" || (IPAddress.TryParse(address, out var ip)
            && (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await ListenAsync(_transport, _token, cancellationToken);
        // The path, never the token.
        Console.WriteLine($"[DevServer] clients need {DevServerToken.HeaderName}: the token is in {_token.FilePath}");

        Console.WriteLine();
        Console.WriteLine("Dev server running. Usage:");
        Console.WriteLine("  1. Start frontend: cd src/BeagleTerm.Frontend && pnpm dev");
        Console.WriteLine("  2. Open http://localhost:5273 in your browser");
        Console.WriteLine();
        Console.WriteLine("Press Ctrl+C to stop.");

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        _token.Dispose(); // before the port is free for another backend (DevServerToken.Dispose)
        await _transport.StopAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _token.Dispose();
        _router.Dispose();
        _transport.Dispose();
        _sessionManager.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return _router.DisposeAsync();
    }
}
