using System.Net;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Provides a session-aware HTTP proxy endpoint for serving files from local or remote sessions.
/// Integrates with the existing HttpListener via the WebSocketTransport's HttpRequestHandler chain.
/// </summary>
internal sealed class ViewFileServer
{
    /// <summary>
    /// Handle an HTTP request for a session file proxy.
    /// Expected URL: /session-file?path=<path>&amp;session=<id>
    /// Every session (local included) is a bridge context and is served through the bridge's
    /// file.serve RPC; an unknown session id is an error, never a local read.
    /// </summary>
    public async Task<bool> HandleSessionFileRequestAsync(
        HttpListenerContext context,
        SessionContextManager sessionContextManager,
        CancellationToken cancellationToken)
    {
        var requestPath = context.Request.Url?.AbsolutePath ?? "";
        if (!requestPath.Equals("/session-file", StringComparison.Ordinal))
            return false;

        // Reject cross-origin requests: this endpoint reads local/remote session files (up to
        // 50 MB) and must never be reachable from an arbitrary web page. Browsers always send
        // Origin on cross-origin fetches and cannot forge it; a loopback-only allowlist (plus
        // dropping the CORS wildcard below) prevents cross-origin exfiltration of e.g. ~/.ssh keys.
        var origin = context.Request.Headers["Origin"];
        if (!WebSocketTransport.IsAllowedOrigin(origin))
        {
            await WriteErrorResponseAsync(context, 403, "Cross-origin requests are not permitted");
            return true;
        }

        var query = context.Request.QueryString;
        var filePath = query["path"];
        var sessionId = query["session"];

        if (string.IsNullOrEmpty(filePath))
        {
            await WriteErrorResponseAsync(context, 400, "Missing 'path' query parameter");
            return true;
        }

        if (string.IsNullOrEmpty(sessionId))
        {
            await WriteErrorResponseAsync(context, 400, "Missing 'session' query parameter");
            return true;
        }

        if (ViewMessageHandler.PathContainsTraversal(filePath))
        {
            await WriteErrorResponseAsync(context, 400, "Path contains invalid traversal sequence");
            return true;
        }

        try
        {
            var sessionContext = sessionContextManager.TryGetContext(sessionId)
                as BridgeSessionContext;
            if (sessionContext != null)
            {
                await ServeBridgeFileAsync(context, sessionContext, filePath, cancellationToken);
            }
            else
            {
                // The request NAMED a session the GUI does not hold (closed tab, restarted daemon,
                // a forged id). Fail closed: reading the GUI machine's disk instead would hand a
                // remote session's viewer a local file, and let any page that can guess an id
                // read local files. Local sessions are registered bridge contexts too.
                await WriteErrorResponseAsync(context, 404, "Session not found");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewFileServer] HandleSessionFileRequestAsync failed: {ex}");
            await WriteErrorResponseAsync(context, 500, ErrorSanitizer.ForClient(ex));
        }

        return true;
    }

    private static async Task ServeBridgeFileAsync(
        HttpListenerContext context,
        BridgeSessionContext bridgeContext,
        string filePath,
        CancellationToken cancellationToken)
    {
        var (content, mimeType, error) = await bridgeContext.ServeFileAsync(filePath, cancellationToken);
        if (error != null)
        {
            await WriteErrorResponseAsync(context, 404, error);
            return;
        }

        await WriteFileResponseAsync(context, content!, mimeType!, cancellationToken);
    }

    private static async Task WriteFileResponseAsync(
        HttpListenerContext context, byte[] content, string mimeType, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = mimeType;
        context.Response.ContentLength64 = content.Length;
        // No Access-Control-Allow-Origin: responses are same-origin only. A cross-origin page
        // must not be able to read these bytes even if it somehow reaches the endpoint.
        context.Response.Headers.Add("Cache-Control", "no-store");
        await context.Response.OutputStream.WriteAsync(content, cancellationToken);
        context.Response.Close();
    }

    private static async Task WriteErrorResponseAsync(HttpListenerContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain";
        var bytes = System.Text.Encoding.UTF8.GetBytes(message);
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
