using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles view:* messages for the /view command — file type detection,
/// text content reading, and external file opening.
/// </summary>
internal sealed class ViewMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;
    private readonly Func<string?, ISessionContext> _contextResolver;
    private readonly MediaServer? _media;

    /// <summary>
    /// Maximum text file size to read (10 MB).
    /// </summary>
    private const long DefaultMaxTextSize = 10 * 1024 * 1024;

    public ViewMessageHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager,
        MediaServer? media = null)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _media = media;
        _contextResolver = GetContext;
    }

    /// <summary>
    /// Test-only constructor that accepts a custom context resolver.
    /// </summary>
    internal ViewMessageHandler(
        MessageSender sender,
        Func<string?, ISessionContext> contextResolver,
        MediaServer? media = null)
    {
        _sender = sender;
        _sessionContextManager = null!;
        _contextResolver = contextResolver;
        _media = media;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("view:open", HandleViewOpen);
        register("view:readFile", HandleViewReadFile);
        register("view:openExternal", HandleViewOpenExternal);
    }

    private async Task HandleViewOpen(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var ids = RequestIds.From(payload);
        var sessionId = ids.RoutingSessionId;

        try
        {
            // The overlay waits on view:info and nothing else — a rejection on view:open:error
            // left it spinning until its own timer. Same shape as every other view:open failure.
            // Every reply echoes the request's ids: the overlay matches on correlationId, not path.
            if (ValidatePath(path) is { } invalid)
            {
                _sender.ReplyAs("view:info", ids, Fields(("path", path), ("exists", false), ("error", invalid)));
                return;
            }

            // The path goes to the host as typed, and the host resolves it: a relative path against
            // the live cwd of the session the request names (FileRpcHandler.ResolveRequestPath) —
            // the session the user typed it into, on whatever host that is. It used to resolve
            // against $HOME, so `/view README.md` beside the user said "File not found".
            var context = _contextResolver(sessionId);
            var (exists, size, error, resolvedPath, isDirectory) = await context.Files.ProbeFileAsync(path);

            if (!exists)
            {
                _sender.ReplyAs("view:info", ids,
                    Fields(("path", path), ("exists", false), ("error", error ?? "File not found")));
                return;
            }

            // A folder is the host's to say (file.stat isDirectory), and the page shows it as its
            // listing. Answered as a zero-byte file it opened as "No preview for scripts".
            if (isDirectory)
            {
                _sender.ReplyAs("view:info", ids, Fields(
                    ("path", string.IsNullOrEmpty(resolvedPath) ? path : resolvedPath),
                    ("exists", true),
                    ("isDirectory", true)));
                return;
            }

            // From here on the file is addressed by the absolute path the host answered with, so
            // every later request — the preview URL, view:readFile, the persisted viewer, a reload —
            // names the same file however the session's cwd moves. An older daemon does not say;
            // the path as sent is then all there is.
            var canonical = string.IsNullOrEmpty(resolvedPath) ? path : resolvedPath;
            var mimeType = MimeTypes.GetMimeType(canonical);
            var viewerType = GetViewerType(mimeType);

            // An extension the table does not know (Makefile, .gitignore, .jsonl, .kdl, a script
            // with no extension) is not evidence of a binary: most such files are text. Ask the
            // host for the head of the file and decide from the bytes. A file the table names as a
            // binary type (.exe, .zip) is not sniffed — the extension already answered.
            if (viewerType == "binary" && !MimeTypes.IsKnownExtension(canonical))
            {
                var (head, _, _, headError) = await context.Files.ServeRangeAsync(canonical, 0, TextSniffer.SniffBytes);
                if (headError is null && head is not null && TextSniffer.LooksLikeText(head))
                {
                    mimeType = "text/plain";
                    viewerType = "text";
                }
            }

            // Every preview loads from the loopback file server. It answers Range requests (a video
            // seeks, a file past the whole-file cap plays) and, unlike the packaged page's custom
            // scheme, it serves asynchronously off the window's UI thread: a custom-scheme request is
            // answered ON the UI thread, so a remote file there froze the whole window until it arrived.
            var fileUrl = _media?.UrlFor(canonical, string.IsNullOrEmpty(sessionId) ? null : sessionId);

            _sender.ReplyAs("view:info", ids, Fields(
                ("path", canonical),
                ("mimeType", mimeType),
                ("size", size),
                ("viewerType", viewerType),
                ("fileUrl", fileUrl),
                ("exists", true)));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewMessageHandler] HandleViewOpen failed: {ex}");
            // A session this backend cannot reach (an id minted before a daemon handover or a GUI
            // restart, a host that is down) is not a fact about the file: it says so, so the viewer
            // waits for its host instead of showing "Session '…' is not registered." as its content.
            if (IsSessionUnavailable(ex))
            {
                // No `error`: the page's request layer reads one as a failed request, and this is
                // not a failure of the request — it is "not yet".
                _sender.ReplyAs("view:info", ids, Fields(
                    ("path", path), ("exists", false), ("sessionUnavailable", true)));
                return;
            }
            _sender.ReplyAs("view:info", ids,
                Fields(("path", path), ("exists", false), ("error", ErrorSanitizer.ForClient(ex))));
        }
    }

    /// <summary>The request named a session this backend has no live route to.</summary>
    internal static bool IsSessionUnavailable(Exception ex) =>
        ex is UnknownSessionException or SessionRuntimeUnavailableException;

    private static Dictionary<string, object?> Fields(params (string Key, object? Value)[] pairs)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs) fields[key] = value;
        return fields;
    }

    private async Task HandleViewReadFile(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var ids = RequestIds.From(payload);
        var sessionId = ids.RoutingSessionId;
        var maxSize = payload.TryGetProperty("maxSize", out var msEl) ? msEl.GetInt64() : DefaultMaxTextSize;

        try
        {
            // Rejected on view:fileContent, the channel TreeViewer waits on (keyed by path, and
            // it clears its own isLoading only there) — a view:readFile:error nobody subscribes
            // to would leave the viewer spinning. Same reasoning as view:open / view:info.
            if (ValidatePath(path) is { } invalid)
            {
                _sender.ReplyAs("view:fileContent", ids, Fields(("path", path), ("error", invalid)));
                return;
            }
            var resolvedPath = path;

            var context = _contextResolver(sessionId);
            var (content, truncated, totalSize, error) = await context.Files.ReadFileContentAsync(resolvedPath, maxSize);

            if (error != null)
            {
                _sender.ReplyAs("view:fileContent", ids, Fields(("path", path), ("error", error)));
                return;
            }

            var mimeType = MimeTypes.GetMimeType(path);
            _sender.ReplyAs("view:fileContent", ids, Fields(
                ("path", path),
                ("content", content),
                ("mimeType", mimeType),
                ("truncated", truncated),
                ("totalSize", totalSize)));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewMessageHandler] HandleViewReadFile failed: {ex}");
            _sender.ReplyAs("view:fileContent", ids, Fields(("path", path), ("error", ErrorSanitizer.ForClient(ex))));
        }
    }

    private Task HandleViewOpenExternal(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var sessionId = RequestIds.From(payload).RoutingSessionId;

        try
        {
            // One channel per method: every other openExternal outcome, success or failure, goes
            // out as view:openExternal:result, so the rejection does too.
            if (ValidatePath(path) is { } invalid)
            {
                _sender.Send("view:openExternal:result", new { path, success = false, error = invalid });
                return Task.CompletedTask;
            }
            // The path is the session's host's. This computer may well have another file there.
            if (sessionId is not null && _contextResolver(sessionId).OtherComputer is { } host)
            {
                _sender.Send("view:openExternal:result", new
                {
                    path, success = false,
                    error = $"This file is on {host}. Choose Save to computer, then open the copy.",
                });
                return Task.CompletedTask;
            }
            var resolvedPath = path;

            // Only files that exist on the local GUI machine can be opened externally
            if (!File.Exists(resolvedPath))
            {
                _sender.Send("view:openExternal:result", new { path, success = false, error = "File not found locally. Use /download to transfer remote files first." });
                return Task.CompletedTask;
            }

            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = resolvedPath,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(startInfo);

            _sender.Send("view:openExternal:result", new { path, success = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ViewMessageHandler] HandleViewOpenExternal failed: {ex}");
            _sender.Send("view:openExternal:result", new { path, success = false, error = ErrorSanitizer.ForClient(ex) });
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Get the session context for the given session ID, or the default local context.
    /// </summary>
    private ISessionContext GetContext(string? sessionId)
    {
        return _sessionContextManager.GetContextForSession(sessionId);
    }

    /// <summary>
    /// The allowlisted rejection for <paramref name="path"/>, or null when it is acceptable.
    ///
    /// <para>
    /// It returns the text rather than sending it, because each <c>view:*</c> method must fail on
    /// the channel its own caller is waiting on — <c>view:info</c>, <c>view:fileContent</c>,
    /// <c>view:openExternal:result</c>. A shared helper that sent <c>{method}:error</c> put the
    /// rejection somewhere nothing subscribed, and the overlay spun until its own timer.
    /// </para>
    ///
    /// <para>
    /// This is not containment: all sessions route through a session bridge and the path is
    /// resolved on the server side. It rejects the obvious traversal shapes only; real
    /// containment is <c>GitRpcHandler.ResolveContainedChild</c> (AGENTS.md security
    /// requirement 1).
    /// </para>
    /// </summary>
    private static string? ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "view: path is required";

        // Reject obvious traversal patterns
        if (PathContainsTraversal(path))
            return "view: path contains invalid traversal sequence";

        return null;
    }

    /// <summary>
    /// Check for directory traversal patterns in the raw path.
    /// </summary>
    // Forwards to the single implementation. Kept as a member so existing call sites and
    // tests read unchanged; the guard itself lives in PathSafety.
    internal static bool PathContainsTraversal(string path)
        => PathSafety.PathContainsTraversal(path);

    /// <summary>
    /// Determine the viewer type from the MIME type.
    /// </summary>
    internal static string GetViewerType(string mimeType)
    {
        if (mimeType.StartsWith("text/", StringComparison.Ordinal))
            return "text";
        if (mimeType.StartsWith("image/", StringComparison.Ordinal))
            return "image";
        if (mimeType.StartsWith("audio/", StringComparison.Ordinal))
            return "media";
        if (mimeType.StartsWith("video/", StringComparison.Ordinal))
            return "media";
        if (mimeType == "application/pdf")
            return "pdf";
        if (mimeType == "application/json" || mimeType == "application/xml" ||
            mimeType == "application/javascript" || mimeType == "application/typescript" ||
            mimeType == "application/x-ndjson" || mimeType == "application/toml" ||
            mimeType.EndsWith("+json", StringComparison.Ordinal) || mimeType.EndsWith("+xml", StringComparison.Ordinal))
            return "text";

        return "binary";
    }
}

/// <summary>
/// Decides from a file's first bytes whether it is text. Used only for a file whose extension
/// says nothing (no extension, or one the MIME table does not list).
/// </summary>
internal static class TextSniffer
{
    /// <summary>How much of the file's head is read to decide.</summary>
    public const int SniffBytes = 8192;

    public static bool LooksLikeText(ReadOnlySpan<byte> head)
    {
        if (head.Length == 0) return true; // an empty file is an empty text file
        // A byte-order mark says so outright (UTF-16 text is full of NULs, so check this first).
        if (head.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) return true;
        if (head.StartsWith(new byte[] { 0xFF, 0xFE }) || head.StartsWith(new byte[] { 0xFE, 0xFF })) return true;
        if (head.IndexOf((byte)0) >= 0) return false;

        // Valid UTF-8 (ASCII included) is text. The slice may end inside a multi-byte sequence,
        // so up to three trailing bytes of an incomplete sequence are forgiven.
        var decoder = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true);
        for (var trim = 0; trim <= 3 && trim < head.Length; trim++)
        {
            try
            {
                decoder.GetCharCount(head[..^trim]);
                return ControlRatioOk(head);
            }
            catch (System.Text.DecoderFallbackException)
            {
                if (head.Length < SniffBytes) return false; // the whole file, so no truncation to forgive
            }
        }
        return false;
    }

    /// <summary>Text has few control characters besides tab, newline, carriage return, form feed and escape.</summary>
    private static bool ControlRatioOk(ReadOnlySpan<byte> head)
    {
        var control = 0;
        foreach (var b in head)
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B)) control++;
        return control * 100 <= head.Length * 2;
    }
}

/// <summary>
/// MIME type detection based on file extension.
/// </summary>
internal static class MimeTypes
{
    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Text
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".css"] = "text/css",
        [".xml"] = "application/xml",
        [".json"] = "application/json",
        [".webmanifest"] = "application/manifest+json",
        [".yaml"] = "text/yaml",
        [".yml"] = "text/yaml",
        [".toml"] = "text/plain",
        [".ini"] = "text/plain",
        [".cfg"] = "text/plain",
        [".conf"] = "text/plain",
        [".log"] = "text/plain",

        // Code
        [".js"] = "application/javascript",
        [".mjs"] = "application/javascript",
        [".ts"] = "application/typescript",
        [".tsx"] = "application/typescript",
        [".jsx"] = "application/javascript",
        [".cs"] = "text/x-csharp",
        [".py"] = "text/x-python",
        [".rb"] = "text/x-ruby",
        [".go"] = "text/x-go",
        [".rs"] = "text/x-rust",
        [".java"] = "text/x-java",
        [".c"] = "text/x-c",
        [".cpp"] = "text/x-c++",
        [".h"] = "text/x-c",
        [".hpp"] = "text/x-c++",
        [".sh"] = "text/x-shellscript",
        [".bash"] = "text/x-shellscript",
        [".ps1"] = "text/x-powershell",
        [".psm1"] = "text/x-powershell",
        [".psd1"] = "text/x-powershell",
        [".sql"] = "text/x-sql",
        [".svelte"] = "text/x-svelte",
        [".vue"] = "text/x-vue",

        // Images
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
        [".avif"] = "image/avif",

        // Audio
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".flac"] = "audio/flac",
        [".aac"] = "audio/aac",
        [".m4a"] = "audio/mp4",
        [".wma"] = "audio/x-ms-wma",

        // Video
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
        [".mkv"] = "video/x-matroska",
        [".mov"] = "video/quicktime",
        [".wmv"] = "video/x-ms-wmv",

        // Documents
        [".pdf"] = "application/pdf",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",

        // Archives
        [".zip"] = "application/zip",
        [".tar"] = "application/x-tar",
        [".gz"] = "application/gzip",
        [".7z"] = "application/x-7z-compressed",
        [".rar"] = "application/x-rar-compressed",

        // Other
        [".wasm"] = "application/wasm",
        [".dll"] = "application/octet-stream",
        [".exe"] = "application/octet-stream",
        [".so"] = "application/octet-stream",
    };

    /// <summary>True when the table names the file's extension (whatever type it maps to).</summary>
    public static bool IsKnownExtension(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExtensionMap.ContainsKey(ext);
    }

    public static string GetMimeType(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return "application/octet-stream";

        return ExtensionMap.TryGetValue(ext, out var mimeType)
            ? mimeType
            : "application/octet-stream";
    }
}
