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

        await ServeRequestAsync(context, sessionContextManager, cancellationToken);
        return true;
    }

    /// <summary>
    /// Answers one already-admitted request (path and origin checked by the caller): a whole file, or
    /// the slice a <c>Range</c> header names. Shared by the dev server's /session-file route and the
    /// loopback <see cref="MediaServer"/> the packaged app uses, so both serve identically.
    /// </summary>
    internal async Task ServeRequestAsync(
        HttpListenerContext context, SessionContextManager sessionContextManager, CancellationToken cancellationToken)
    {
        var query = context.Request.QueryString;
        var rangeHeader = context.Request.Headers["Range"];
        var served = rangeHeader is null
            ? await ResolveAsync(query["path"], query["session"], sessionContextManager, cancellationToken)
            : await ResolveRangeAsync(query["path"], query["session"], rangeHeader, sessionContextManager, cancellationToken);
        await WriteResponseAsync(context, served, cancellationToken);
    }

    /// <summary>
    /// Transport-neutral core of the session-file proxy: validate, then read the file through the
    /// session's bridge; an unregistered session is an error, never a local read. Shared by the HTTP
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
                var (content, mimeType, error) = await sessionContext.Files.ServeFileAsync(filePath, cancellationToken);
                return error != null
                    ? ServedContent.Error(404, error)
                    : ServedContent.Ok(content!, HostMediaType.Read(mimeType));
            }

            // The request NAMED a session the GUI does not hold (closed tab, restarted daemon,
            // a forged id). Fail closed: reading the GUI machine's disk instead would hand a
            // remote session's viewer a local file, and let any page that can guess an id
            // read local files. Local sessions are registered bridge contexts too.
            return ServedContent.Error(404, "Session not found");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewFileServer] HandleSessionFileRequestAsync failed: {ex}");
            return ServedContent.Error(500, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// The most one response carries. A media element asks for <c>bytes=N-</c> and plays what comes
    /// back, then asks again from where it ended, so a short answer is correct and keeps each hop
    /// (and the daemon's memory charge) small.
    /// </summary>
    internal const long RangeChunkBytes = 4L * 1024 * 1024;

    /// <summary>
    /// A <c>Range</c> request, answered with 206 and the slice. This is what lets a video be seeked and
    /// a file larger than the whole-file cap be played: only the requested bytes cross the bridge.
    /// An unusable header (a suffix range, several ranges, garbage) is a 416 — never the whole file.
    /// </summary>
    internal async Task<ServedContent> ResolveRangeAsync(
        string? filePath, string? sessionId, string rangeHeader,
        SessionContextManager sessionContextManager, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(filePath))
            return ServedContent.Error(400, "Missing 'path' query parameter");
        if (string.IsNullOrEmpty(sessionId))
            return ServedContent.Error(400, "Missing 'session' query parameter");
        if (ViewMessageHandler.PathContainsTraversal(filePath))
            return ServedContent.Error(400, "Path contains invalid traversal sequence");
        if (!TryParseRange(rangeHeader, out var start, out var end))
            return ServedContent.Error(416, "Unsupported range");

        try
        {
            if (sessionContextManager.TryGetContext(sessionId) is not BridgeSessionContext sessionContext)
                return ServedContent.Error(404, "Session not found");

            var length = end is { } e ? Math.Min(e - start + 1, RangeChunkBytes) : RangeChunkBytes;
            var (content, mimeType, total, error) =
                await sessionContext.Files.ServeRangeAsync(filePath, start, length, cancellationToken);
            if (error != null)
                return ServedContent.Error(404, error);

            var last = start + content!.Length - 1;
            return new ServedContent(206, content, HostMediaType.Read(mimeType), $"bytes {start}-{last}/{total}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewFileServer] ResolveRangeAsync failed: {ex}");
            return ServedContent.Error(500, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// <c>bytes=START-END</c> or <c>bytes=START-</c>. Suffix ranges (<c>bytes=-N</c>) and range lists
    /// are not supported: a player that needs the tail asks for it by offset once it knows the size.
    /// </summary>
    internal static bool TryParseRange(string header, out long start, out long? end)
    {
        start = 0; end = null;
        const string unit = "bytes=";
        if (!header.StartsWith(unit, StringComparison.OrdinalIgnoreCase)) return false;
        var spec = header[unit.Length..].Trim();
        if (spec.Contains(',')) return false;
        var dash = spec.IndexOf('-');
        if (dash <= 0) return false; // no start (a suffix range) or no dash
        if (!long.TryParse(spec[..dash], out start) || start < 0) return false;
        var tail = spec[(dash + 1)..];
        if (tail.Length == 0) return true;
        if (!long.TryParse(tail, out var e) || e < start) return false;
        end = e;
        return true;
    }

    private static async Task WriteResponseAsync(
        HttpListenerContext context, ServedContent served, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = served.Status;
        context.Response.ContentType = served.HeaderContentType;
        context.Response.ContentLength64 = served.Content.Length;
        // nosniff stops a mislabeled file being parsed as HTML.
        context.Response.Headers.Add("X-Content-Type-Options", "nosniff");
        if (served.Status is 200 or 206)
        {
            context.Response.Headers.Add("Accept-Ranges", "bytes");
            if (served.ContentRange is { } contentRange)
                context.Response.Headers.Add("Content-Range", contentRange);
            // No Access-Control-Allow-Origin: responses are same-origin only. A cross-origin page
            // must not be able to read these bytes even if it somehow reaches the endpoint.
            context.Response.Headers.Add("Cache-Control", "no-store");
            // These bytes are untrusted file content (in development, on the app's own origin). The CSP sandbox + default-src 'none' makes the
            // document inert even when navigated to directly, outside the viewer's sandboxed iframe.
            // PDF is exempt from the CSP only because Chromium's viewer refuses to load under it;
            // with nosniff it is never parsed as HTML.
            if (ContentSecurityPolicyFor(served.ContentType) is { } csp)
                context.Response.Headers.Add("Content-Security-Policy", csp);
        }
        await context.Response.OutputStream.WriteAsync(served.Content, cancellationToken);
        context.Response.Close();
    }

    /// <summary>
    /// Null for PDF: Chromium's viewer fails under both the sandbox directive and a restrictive
    /// default-src. Everything else is rendered natively and needs nothing but itself. Exactly PDF: a type that only
    /// starts like it keeps the policy, since the frame that shows a .pdf has no sandbox of its own (viewer-routing.ts).
    /// </summary>
    internal static string? ContentSecurityPolicyFor(string mimeType)
        => mimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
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

/// <summary>A resolved response body: status, bytes and content type, independent of transport.</summary>
internal readonly record struct ServedContent(int Status, byte[] Content, string ContentType, string? ContentRange = null)
{
    public static ServedContent Ok(byte[] content, string contentType) => new(200, content, contentType);

    public static ServedContent Error(int status, string message) =>
        new(status, System.Text.Encoding.UTF8.GetBytes(message), "text/plain");

    /// <summary>
    /// The Content-Type header to send: <see cref="ContentType"/> with a charset when it is text.
    /// Every writer of a served body uses this (the loopback file server and the packaged page's
    /// custom scheme), so a file previews the same whichever path served it.
    /// </summary>
    public string HeaderContentType
        => WithCharset(ContentType, Content, startsAtZero: ContentRange is null || ContentRange.StartsWith("bytes 0-", StringComparison.Ordinal));

    /// <summary>
    /// Adds a charset to a text type that does not carry one. A text body sent without one is
    /// decoded by the browser as windows-1252, so every UTF-8 file previewed as mojibake
    /// (<c>ðŸš€</c> for 🚀, <c>â”œâ”€â”€</c> for <c>├──</c>).
    /// <para>
    /// The charset is UTF-8 — what the hosts this app reaches write, and what every text file the
    /// app itself writes is — unless the body opens with a UTF-16 byte-order mark, which is then
    /// declared as such. (A browser lets a BOM override the header anyway; declaring it keeps the
    /// header from contradicting the body.) A UTF-16 file WITHOUT a BOM is indistinguishable from
    /// bytes and is not guessed at. A range that does not start at byte 0 cannot see the BOM, so
    /// it is labelled UTF-8 like any other text slice. Binary types and a type that already names
    /// a charset are returned unchanged.
    /// </para>
    /// </summary>
    internal static string WithCharset(string contentType, ReadOnlySpan<byte> body, bool startsAtZero = true)
    {
        if (string.IsNullOrEmpty(contentType) || !IsText(contentType)
            || contentType.Contains("charset=", StringComparison.OrdinalIgnoreCase))
            return contentType;
        var charset = !startsAtZero ? "utf-8"
            : body.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? "utf-16le"
            : body.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? "utf-16be"
            : "utf-8";
        return $"{contentType}; charset={charset}";
    }

    /// <summary>Types whose body is text: <c>text/*</c>, JSON, XML, JavaScript/TypeScript, and their <c>+json</c>/<c>+xml</c> kin.</summary>
    internal static bool IsText(string contentType)
    {
        var semi = contentType.IndexOf(';');
        var type = (semi >= 0 ? contentType[..semi] : contentType).Trim().ToLowerInvariant();
        return type.StartsWith("text/", StringComparison.Ordinal)
            || type.EndsWith("+json", StringComparison.Ordinal)
            || type.EndsWith("+xml", StringComparison.Ordinal)
            || type is "application/json" or "application/xml" or "application/javascript"
                or "application/x-javascript" or "application/ecmascript" or "application/typescript"
                or "application/x-typescript" or "application/x-sh" or "application/x-yaml"
                or "application/yaml" or "application/toml" or "application/sql";
    }
}
