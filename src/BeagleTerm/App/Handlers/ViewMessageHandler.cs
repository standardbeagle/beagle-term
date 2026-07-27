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

    /// <summary>
    /// Maximum text file size to read (10 MB).
    /// </summary>
    private const long DefaultMaxTextSize = 10 * 1024 * 1024;

    public ViewMessageHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _contextResolver = GetContext;
    }

    /// <summary>
    /// Test-only constructor that accepts a custom context resolver.
    /// </summary>
    internal ViewMessageHandler(
        MessageSender sender,
        Func<string?, ISessionContext> contextResolver)
    {
        _sender = sender;
        _sessionContextManager = null!;
        _contextResolver = contextResolver;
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
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        try
        {
            var resolvedPath = ResolvePath(path);
            if (resolvedPath == null) return;

            var context = _contextResolver(sessionId);
            var (exists, size, error) = await context.ProbeFileAsync(resolvedPath);

            if (!exists)
            {
                _sender.Send("view:info", new { path, exists = false, error = error ?? "File not found" });
                return;
            }

            var mimeType = MimeTypes.GetMimeType(path);
            var viewerType = GetViewerType(mimeType);

            _sender.Send("view:info", new
            {
                path,
                mimeType,
                size,
                viewerType,
                exists = true
            });
        }
        catch (Exception ex)
        {
            _sender.Send("view:info", new { path, exists = false, error = ex.Message });
        }
    }

    private async Task HandleViewReadFile(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;
        var maxSize = payload.TryGetProperty("maxSize", out var msEl) ? msEl.GetInt64() : DefaultMaxTextSize;

        try
        {
            var resolvedPath = ResolvePath(path);
            if (resolvedPath == null) return;

            var context = _contextResolver(sessionId);
            var (content, truncated, totalSize, error) = await context.ReadFileContentAsync(resolvedPath, maxSize);

            if (error != null)
            {
                _sender.Send("view:fileContent", new { path, error });
                return;
            }

            var mimeType = MimeTypes.GetMimeType(path);
            _sender.Send("view:fileContent", new
            {
                path,
                content,
                mimeType,
                truncated,
                totalSize
            });
        }
        catch (Exception ex)
        {
            _sender.Send("view:fileContent", new { path, error = ex.Message });
        }
    }

    private Task HandleViewOpenExternal(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        try
        {
            var resolvedPath = ResolvePath(path);
            if (resolvedPath == null) return Task.CompletedTask;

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
            _sender.Send("view:openExternal:result", new { path, success = false, error = ex.Message });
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
    /// Resolve and validate a file path, preventing directory traversal attacks.
    /// All sessions route through session bridges, so paths are passed through as-is
    /// for the session context to resolve on the server side.
    /// </summary>
    private string? ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _sender.SendError("view: path is required");
            return null;
        }

        // Reject obvious traversal patterns
        if (PathContainsTraversal(path))
        {
            _sender.SendError("view: path contains invalid traversal sequence");
            return null;
        }

        return path;
    }

    /// <summary>
    /// Check for directory traversal patterns in the raw path.
    /// </summary>
    internal static bool PathContainsTraversal(string path)
    {
        // Normalize separators for consistent checking
        var normalized = path.Replace('\\', '/');

        // Block ".." path components
        if (normalized.Contains("/../") || normalized.EndsWith("/..") || normalized.StartsWith("../") || normalized == "..")
            return true;

        // Block null bytes (path truncation attack)
        if (path.Contains('\0'))
            return true;

        return false;
    }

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
            mimeType == "application/javascript" || mimeType == "application/typescript")
            return "text";

        return "binary";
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
