using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>A typed capability response. Failures have no result, so they cannot be confused
/// with a valid empty or negative response.</summary>
internal sealed record FileTreeProxyResult<T>(T? Result, string? Error)
    where T : class;

internal sealed record FileTreeWatchResponse(bool Watching, string Path);

/// <summary>
/// GUI-side thin forwarder for the <c>filetree</c> capability. Sends a typed
/// <c>filetree.*</c> request over a session's <see cref="ISessionBridge"/> and returns the
/// typed response — no enumeration, watch, or path logic lives here (that is the server's
/// <c>FileTreeRpcHandler</c>, the single source of truth). The bridge abstracts local / WSL /
/// SSH, so this proxy never branches on connection kind (uniform behaviour rule).
/// On error it surfaces the server/bridge error message on the outcome's <c>Error</c> field
/// rather than fabricating an empty/negative result that a caller can't tell from real data.
/// </summary>
internal sealed class FileTreeProxy
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ISessionBridge _bridge;

    public FileTreeProxy(ISessionBridge bridge) => _bridge = bridge;

    /// <summary>
    /// Enumerates the tree rooted at <paramref name="path"/> down to <paramref name="depth"/>
    /// levels. On failure (access denied, bridge dropped, server exception, malformed response)
    /// returns no result and a non-null error — never a silent empty directory.
    /// </summary>
    public Task<FileTreeProxyResult<FileTreeListResponse>> ListAsync(string path, int depth = 1,
        CancellationToken cancellationToken = default)
        => InvokeAsync<FileTreeListRequest, FileTreeListResponse>(
            "filetree.list", new FileTreeListRequest(path, depth), cancellationToken);

    /// <summary>
    /// Describes the single entry at <paramref name="path"/>. A genuinely missing path is a
    /// negative answer (<c>Found == false, Error == null</c>); a failure surfaces a non-null
    /// error with no result so callers don't confuse the two.
    /// </summary>
    public Task<FileTreeProxyResult<FileTreeStatResponse>> StatAsync(string path,
        CancellationToken cancellationToken = default)
        => InvokeAsync<FileTreeStatRequest, FileTreeStatResponse>(
            "filetree.stat", new FileTreeStatRequest(path), cancellationToken);

    /// <summary>
    /// Begins streaming <c>filetree.event</c> notifications for the directory at
    /// <paramref name="path"/>, scoped to <paramref name="sessionId"/> so events route back to the
    /// requesting session on a shared bridge. On rejection (e.g. the per-client watch cap) the
    /// outcome has no result and carries a non-null reason.
    /// </summary>
    public Task<FileTreeProxyResult<FileTreeWatchResponse>> WatchAsync(string path, string? sessionId = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync<FileTreeWatchRequest, FileTreeWatchResponse>(
            "filetree.watch", new FileTreeWatchRequest(path, sessionId), cancellationToken);

    /// <summary>Extracts the JSON-RPC error message from a failed response, or a fallback.</summary>
    private static string ErrorMessage(JsonRpcResponse response, string fallback)
        => string.IsNullOrEmpty(response.Error?.Message) ? fallback : response.Error!.Message;

    /// <summary>
    /// Ends streaming filesystem changes for the directory at <paramref name="path"/> for
    /// <paramref name="sessionId"/>. Returns whether the unwatch was accepted.
    /// </summary>
    public Task<FileTreeProxyResult<FileTreeWatchResponse>> UnwatchAsync(string path, string? sessionId = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync<FileTreeWatchRequest, FileTreeWatchResponse>(
            "filetree.unwatch", new FileTreeWatchRequest(path, sessionId), cancellationToken);

    private async Task<FileTreeProxyResult<TResponse>> InvokeAsync<TRequest, TResponse>(
        string method, TRequest request, CancellationToken cancellationToken)
        where TResponse : class
    {
        var response = await _bridge.SendRequestAsync(method, request, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
            return new(null, ErrorMessage(response, $"{method} failed"));

        try
        {
            return new(result.Deserialize<TResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, $"{method} returned a malformed response");
        }
    }
}
