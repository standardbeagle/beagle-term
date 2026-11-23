using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods exposed by the paste capability.</summary>
public static class PasteCapabilityMethods
{
    /// <summary>Store an image pasted into a terminal as a file on the daemon's host.</summary>
    public const string SaveImage = "paste.saveImage";
}

/// <summary>
/// Request for <c>paste.saveImage</c>: the image's bytes (base64) and its MIME type, which picks the
/// file's extension. Only image types a terminal program can be handed are accepted.
/// </summary>
public sealed record SaveImageRequest(
    [property: JsonPropertyName("data")] string Data,
    [property: JsonPropertyName("mimeType")] string MimeType);

/// <summary>
/// Response to <c>paste.saveImage</c>: where the image now is, as an absolute path in the host's
/// own dialect — the string a program running on that host can open.
/// </summary>
public sealed record SaveImageResponse(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] long Bytes);
