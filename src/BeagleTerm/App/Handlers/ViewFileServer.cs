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
    /// Maximum file size for the session-file proxy (50 MB).
    /// </summary>
    private const long MaxSessionFileSize = 50L * 1024 * 1024;

    /// <summary>
    /// Handle an HTTP request for a session file proxy.
    /// Expected URL: /session-file?path=<path>&amp;session=<id>
    /// For remote sessions, proxies through the session bridge's file.serve RPC.
    /// For local sessions, reads the file directly from disk.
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
                // Session not registered -- serve from local filesystem as fallback
                await ServeLocalFileFromDiskAsync(context, filePath, cancellationToken);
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

    private static async Task ServeLocalFileFromDiskAsync(
        HttpListenerContext context,
        string filePath,
        CancellationToken cancellationToken)
    {
        filePath = Path.GetFullPath(filePath);

        if (!File.Exists(filePath))
        {
            await WriteErrorResponseAsync(context, 404, "File not found");
            return;
        }

        var info = new FileInfo(filePath);
        if (info.Length > MaxSessionFileSize)
        {
            await WriteErrorResponseAsync(context, 413, $"File exceeds {MaxSessionFileSize / (1024 * 1024)} MB limit");
            return;
        }

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var mimeType = MimeTypes.GetMimeType(filePath);

        await WriteFileResponseAsync(context, bytes, mimeType, cancellationToken);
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
        // These bytes are untrusted file content on the app's own origin. nosniff stops a
        // mislabeled file being parsed as HTML; the CSP sandbox + default-src 'none' makes the
        // document inert even when navigated to directly, outside the viewer's sandboxed iframe.
        // PDF is exempt from the CSP only because Chromium's viewer refuses to load under it;
        // with nosniff it is never parsed as HTML.
        context.Response.Headers.Add("X-Content-Type-Options", "nosniff");
        if (ContentSecurityPolicyFor(mimeType) is { } csp)
            context.Response.Headers.Add("Content-Security-Policy", csp);
        await context.Response.OutputStream.WriteAsync(content, cancellationToken);
        context.Response.Close();
    }

    /// <summary>
    /// Null for PDF: Chromium's viewer fails under both the sandbox directive and a restrictive
    /// default-src. Everything else is rendered natively and needs nothing but itself.
    /// </summary>
    internal static string? ContentSecurityPolicyFor(string mimeType)
        => mimeType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase)
            ? null
            : "sandbox; default-src 'none'; img-src 'self' data:; media-src 'self'; style-src 'unsafe-inline'";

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
