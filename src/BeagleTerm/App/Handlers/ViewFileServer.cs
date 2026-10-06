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
        var served = await ResolveAsync(query["path"], query["session"], sessionContextManager, cancellationToken);
        await WriteResponseAsync(context, served, cancellationToken);
        return true;
    }

    /// <summary>
    /// Transport-neutral core of the session-file proxy: validate, then read the file through the
    /// session's bridge (or the local disk when the session is unregistered). Shared by the HTTP
    /// listener (dev server) and the packaged app's custom-scheme handler, so both serve identically.
    /// </summary>
    internal async Task<ServedContent> ResolveAsync(
        string? filePath,
        string? sessionId,
        SessionContextManager sessionContextManager,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(filePath))
            return ServedContent.Error(400, "Missing 'path' query parameter");

        if (string.IsNullOrEmpty(sessionId))
            return ServedContent.Error(400, "Missing 'session' query parameter");

        if (ViewMessageHandler.PathContainsTraversal(filePath))
            return ServedContent.Error(400, "Path contains invalid traversal sequence");

        try
        {
            var sessionContext = sessionContextManager.TryGetContext(sessionId)
                as BridgeSessionContext;
            if (sessionContext != null)
            {
                var (content, mimeType, error) = await sessionContext.ServeFileAsync(filePath, cancellationToken);
                return error != null
                    ? ServedContent.Error(404, error)
                    : ServedContent.Ok(content!, mimeType!);
            }

            // Session not registered -- serve from local filesystem as fallback
            return await ServeLocalFileFromDiskAsync(filePath, cancellationToken);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewFileServer] HandleSessionFileRequestAsync failed: {ex}");
            return ServedContent.Error(500, ErrorSanitizer.ForClient(ex));
        }
    }

    private static async Task<ServedContent> ServeLocalFileFromDiskAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        filePath = Path.GetFullPath(filePath);

        if (!File.Exists(filePath))
            return ServedContent.Error(404, "File not found");

        var info = new FileInfo(filePath);
        if (info.Length > MaxSessionFileSize)
            return ServedContent.Error(413, $"File exceeds {MaxSessionFileSize / (1024 * 1024)} MB limit");

        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        return ServedContent.Ok(bytes, MimeTypes.GetMimeType(filePath));
    }

    private static async Task WriteResponseAsync(
        HttpListenerContext context, ServedContent served, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = served.Status;
        context.Response.ContentType = served.ContentType;
        context.Response.ContentLength64 = served.Content.Length;
        if (served.Status == 200)
        {
            // No Access-Control-Allow-Origin: responses are same-origin only. A cross-origin page
            // must not be able to read these bytes even if it somehow reaches the endpoint.
            context.Response.Headers.Add("Cache-Control", "no-store");
        }
        await context.Response.OutputStream.WriteAsync(served.Content, cancellationToken);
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

/// <summary>A resolved response body: status, bytes and content type, independent of transport.</summary>
internal readonly record struct ServedContent(int Status, byte[] Content, string ContentType)
{
    public static ServedContent Ok(byte[] content, string contentType) => new(200, content, contentType);

    public static ServedContent Error(int status, string message) =>
        new(status, System.Text.Encoding.UTF8.GetBytes(message), "text/plain");
}