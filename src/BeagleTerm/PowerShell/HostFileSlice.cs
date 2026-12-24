using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.PowerShell;

/// <summary>
/// One answer of the host's <c>file.serve</c> for a slice: the bytes, or why there are none. The one reader of that
/// reply, for a download through a session (<see cref="ISessionFiles.ServeSliceAsync"/>) and for one through a bridge.
/// </summary>
public sealed record HostFileSlice
{
    /// <summary>The slice's bytes; null when the host refused (<see cref="Error"/>).</summary>
    public byte[]? Content { get; init; }

    public string MimeType { get; init; } = "application/octet-stream";

    /// <summary>The whole file's length when this slice was read.</summary>
    public long TotalSize { get; init; }

    /// <summary>Which file, in which state, the slice was read from; null from a host that does not say.</summary>
    public string? Version { get; init; }

    /// <summary>The file changed while this slice was being read.</summary>
    public bool Changed { get; init; }

    /// <summary><see cref="Changed"/>, and what changed is that the file got longer.</summary>
    public bool Grew { get; init; }

    /// <summary>Which file the slice was read from, whatever its length; null when the host does not say or cannot tell.</summary>
    public string? Identity { get; init; }

    /// <summary>
    /// The host knows no ranges and <see cref="Content"/> is the whole file. Only an answer for offset 0 can be this: from
    /// any other offset it would put the file's start in its middle, so that is an <see cref="Error"/> instead.
    /// </summary>
    public bool WholeFile { get; init; }

    /// <summary>The host's allowlisted refusal.</summary>
    public string? Error { get; init; }

    /// <summary>The refusal's structured code (<c>data.code</c>), when it has one.</summary>
    public string? ErrorCode { get; init; }

    internal const string NoRangesMessage = "The host does not support range requests";

    /// <summary><see cref="ErrorCode"/> when the request got no answer at all: the connection dropped, or went silent.</summary>
    internal const string NoAnswer = "disconnected";

    /// <summary>A length that asks for the whole file in one read, which the host limits.</summary>
    internal const long WholeLength = -1;

    /// <summary>The <c>file.serve</c> request for a slice, or for the whole file (<see cref="WholeLength"/>).</summary>
    internal static object Request(string path, string? sessionManagerId, long offset, long length)
        => length == WholeLength ? new { path, sessionManagerId } : new { path, sessionManagerId, offset, length };

    /// <summary>
    /// A slice of a path that is already resolved, asked through a session without being read in that session's folder.
    /// </summary>
    internal static object RequestThrough(string path, string? throughSessionManagerId, long offset, long length)
        => length == WholeLength ? new { path, throughSessionManagerId } : new { path, throughSessionManagerId, offset, length };

    public static HostFileSlice Failed(string error, string? code = null) => new() { Error = error, ErrorCode = code };

    internal static HostFileSlice From(JsonRpcResponse response, long offset)
    {
        if (response.IsError)
            return Failed(response.Error!.Message,
                response.Error.Data is JsonElement { ValueKind: JsonValueKind.Object } data ? StringOf(data, "code") : null);
        if (response.Result is not { ValueKind: JsonValueKind.Object } result) return Failed("Empty response from remote");
        if (StringOf(result, "content") is not { } base64) return Failed("Empty content from remote");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return Failed("Damaged content from remote"); }

        var mime = StringOf(result, "mimeType") ?? "application/octet-stream";
        // A daemon that predates ranges ignores offset and length and sends the whole file, with no totalSize.
        if (!result.TryGetProperty("totalSize", out var t) || !t.TryGetInt64(out var total))
            return offset == 0
                ? new HostFileSlice { Content = bytes, MimeType = mime, TotalSize = bytes.LongLength, WholeFile = true }
                : Failed(NoRangesMessage);
        return new HostFileSlice
        {
            Content = bytes, MimeType = mime, TotalSize = total, Version = StringOf(result, "version"),
            Changed = result.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.True,
            Grew = result.TryGetProperty("grew", out var g) && g.ValueKind == JsonValueKind.True,
            Identity = StringOf(result, "identity"),
        };
    }

    private static string? StringOf(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
