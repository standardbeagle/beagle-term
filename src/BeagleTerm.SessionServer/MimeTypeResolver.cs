namespace BeagleTerm.SessionServer;

/// <summary>
/// Maps file extensions to MIME types for the file.serve RPC.
/// </summary>
public static class MimeTypeResolver
{
    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Images
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".avif"] = "image/avif",
        [".apng"] = "image/apng",

        // Documents
        [".pdf"] = "application/pdf",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".md"] = "text/markdown",

        // Video
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
        [".mkv"] = "video/x-matroska",
        [".mov"] = "video/quicktime",
        [".m4v"] = "video/mp4",
        [".ogv"] = "video/ogg",
        [".wmv"] = "video/x-ms-wmv",

        // Audio
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".flac"] = "audio/flac",
        [".aac"] = "audio/aac",
        [".m4a"] = "audio/mp4",
        [".opus"] = "audio/ogg",
        [".weba"] = "audio/webm",
        [".wma"] = "audio/x-ms-wma",

        // Archives
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",

        // Code / text
        [".js"] = "text/javascript",
        [".css"] = "text/css",
        [".wasm"] = "application/wasm",
    };

    /// <summary>
    /// Returns the MIME type for the given file path based on its extension.
    /// Falls back to <c>application/octet-stream</c> for unknown extensions.
    /// </summary>
    public static string GetMimeType(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
            return "application/octet-stream";

        return MimeTypes.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";
    }
}
