using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App;

/// <summary>
/// Development server that runs the backend with WebSocket transport.
/// Allows testing the frontend in a regular browser with hot-reload.
/// </summary>
public sealed class DevServer : IDisposable
{
    private readonly WebSocketTransport _transport;
    private readonly MessageRouter _router;
    private readonly SessionManager _sessionManager;
    private bool _disposed;

    public DevServer(int port = 5280)
    {
        _sessionManager = new SessionManager();
        _transport = new WebSocketTransport(port);
        _router = new MessageRouter(_transport, _sessionManager);

        _transport.HttpRequestHandler = HandleHttpRequestAsync;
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
                    : 0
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

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await _transport.StartAsync(cancellationToken);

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

        await _transport.StopAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _router.Dispose();
        _transport.Dispose();
        _sessionManager.Dispose();
    }
}
