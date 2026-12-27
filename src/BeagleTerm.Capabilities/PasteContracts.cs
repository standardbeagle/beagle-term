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

/// <summary>
/// JSON-RPC methods for attaching a FILE of any type to a terminal or an agent chat (docs/design/file-transfer.md): the bytes land on the daemon's host in chunks
/// (a paired phone's frames are bounded, and a large file must not be one message anywhere), and the daemon answers
/// with the path and the text to put at the terminal's prompt. Desktop drop and paste and the phone's attach button
/// are one mechanism over these.
/// </summary>
public static class PasteFileMethods
{
    /// <summary><c>{name, size}</c> → <c>{uploadId, chunkBytes}</c>: reserves an upload of exactly <c>size</c> bytes.
    /// With <c>toPlace: true</c> it is a copy that <c>file.place</c> takes to where the user wants it.</summary>
    public const string Begin = "paste.fileBegin";
    /// <summary><c>{uploadId, offset, data}</c> → <c>{received}</c>: the next chunk, at exactly the offset received so far.</summary>
    public const string Append = "paste.fileAppend";
    /// <summary><c>{uploadId}</c> → <c>{received, size}</c>: how far an upload is, to go on after a lost connection.</summary>
    public const string Status = "paste.fileStatus";
    /// <summary><c>{uploadId}</c> → <see cref="SavedFileResponse"/>: every byte arrived; the file takes its name. Asked again, the same answer.</summary>
    public const string End = "paste.fileEnd";
    /// <summary><c>{uploadId}</c> → <c>{aborted}</c>: gives up an upload and removes what arrived, the finished file included.</summary>
    public const string Abort = "paste.fileAbort";
}

/// <summary>
/// Where an attached file now is on the host (<see cref="Path"/>, absolute, the host's own dialect), its length, and
/// <see cref="Insert"/>: the path as the host says it should be typed at a prompt (quoted when it has to be). The
/// client inserts <see cref="Insert"/> and never re-quotes the path itself.
/// </summary>
public sealed record SavedFileResponse(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("insert")] string Insert,
    [property: JsonPropertyName("name")] string Name);
