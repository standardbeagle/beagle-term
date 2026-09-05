using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all file.* RPC methods: stat, read, write, serve.
/// </summary>
internal sealed class FileRpcHandler : RpcHandlerBase
{
    /// <summary>
    /// Upper bound on the bytes any single file.* call will materialize. The daemon runs with the
    /// connecting user's uid and serves an authenticated client over a forwarded socket, so an
    /// unbounded read is a trivial way to OOM the daemon (and with it every live PTY session) by
    /// naming a large file — /var/log/journal, a core dump, /proc/kcore. Applies uniformly to
    /// read, write and serve so no path is left as the cheap way in.
    /// </summary>
    internal const long MaxFileBytes = 50L * 1024 * 1024; // 50 MB

    public FileRpcHandler()
    {
        Register("file.stat", HandleFileStat);
        Register("file.read", HandleFileRead);
        Register("file.write", HandleFileWrite);
        Register("file.serve", HandleFileServe);
    }

    /// <summary>
    /// Describes a path without transferring its content: existence, byte length, and whether it is
    /// a directory. Callers that only need "does this exist and how big is it" must use this rather
    /// than reading the file and measuring the result.
    /// </summary>
    private async Task HandleFileStat(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (Directory.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { exists = true, isDirectory = true, size = 0L }, cancellationToken);
                return;
            }

            if (!File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { exists = false, isDirectory = false, size = 0L }, cancellationToken);
                return;
            }

            var info = new FileInfo(resolved);
            await client.WriteResponseAsync(request.Id,
                new { exists = true, isDirectory = false, size = info.Length }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.stat", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileRead(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        // Optional caller-supplied ceiling (a viewer asking for a preview). Never widens the
        // handler's own cap — the smaller of the two wins.
        var requested = GetLongParam(request, "maxBytes");
        var limit = requested is > 0 ? Math.Min(requested.Value, MaxFileBytes) : MaxFileBytes;

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (!File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { content = "", isNew = true, size = 0L, truncated = false },
                    cancellationToken);
                return;
            }

            var size = new FileInfo(resolved).Length;

            // No caller ceiling and the file is over the hard cap: refuse outright rather than
            // silently handing back a truncated file the caller may write back over the original.
            if (requested is null && size > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit ({size} bytes)",
                    cancellationToken);
                return;
            }

            var (content, truncated) = await ReadBoundedAsync(resolved, limit, cancellationToken);
            await client.WriteResponseAsync(request.Id,
                new { content, isNew = false, size, truncated }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.read", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileWrite(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var cwd = request.GetStringParam("cwd");
        var content = request.GetStringParam("content");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        if (content is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'content' parameter", cancellationToken);
            return;
        }

        if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Content exceeds the {MaxFileBytes / (1024 * 1024)} MB limit", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            var directory = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(resolved, content, cancellationToken);
            await client.WriteResponseAsync(request.Id,
                new { success = true, path = resolved }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.write", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileServe(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (!File.Exists(resolved))
            {
                // Echo what the caller sent, never the resolved absolute path: for a relative
                // request that would disclose the session's cwd / $HOME layout.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File not found: {path}", cancellationToken);
                return;
            }

            var info = new FileInfo(resolved);
            if (info.Length > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit ({info.Length} bytes)",
                    cancellationToken);
                return;
            }

            var bytes = await File.ReadAllBytesAsync(resolved, cancellationToken);
            var mimeType = MimeTypeResolver.GetMimeType(resolved);

            await client.WriteResponseAsync(request.Id,
                new { content = Convert.ToBase64String(bytes), mimeType, size = info.Length },
                cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.serve", ex,
                cancellationToken);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="limit"/> bytes and decodes them as UTF-8, reporting whether
    /// the file was longer. Reads through a fixed buffer so the ceiling bounds the allocation —
    /// <c>File.ReadAllTextAsync</c> would size its buffer from the file, which is the thing being
    /// defended against. A cut that lands mid-codepoint yields a replacement char in the last
    /// position; callers of a truncated read are previewing, not round-tripping.
    /// </summary>
    private static async Task<(string Content, bool Truncated)> ReadBoundedAsync(
        string path, long limit, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 64 * 1024, useAsync: true);

        var capped = (int)Math.Min(limit, int.MaxValue);

        // Size the buffer to the file when it fits under the ceiling. Allocating the ceiling
        // unconditionally would make every one-line read cost the cap.
        long length;
        try { length = stream.Length; }
        catch (NotSupportedException) { length = capped; }
        var buffer = new byte[(int)Math.Min(capped, Math.Max(length, 1))];
        capped = buffer.Length;
        var total = 0;

        while (total < capped)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, capped - total), cancellationToken);
            if (read == 0) break;
            total += read;
        }

        // Anything still readable past the ceiling means the caller is seeing a prefix.
        var truncated = total == capped && await stream.ReadAsync(new byte[1], cancellationToken) > 0;

        return (Encoding.UTF8.GetString(buffer, 0, total), truncated);
    }

    /// <summary>
    /// Resolves a path on the host this daemon runs on.
    ///
    /// A relative path is resolved against <paramref name="cwd"/> (or $HOME) and must stay inside
    /// it: <c>..</c> is rejected outright and the normalized result is re-checked against the root,
    /// so neither a literal nor a synthesized traversal escapes.
    ///
    /// An absolute path is normalized and returned. This is deliberate and is NOT containment —
    /// the file tree and the viewer browse the whole host by design, so file.* is an
    /// arbitrary-filesystem capability bounded by the daemon's uid, not by a path prefix. Anything
    /// that does need containment must resolve through
    /// <c>GitRpcHandler.ResolveContainedChild</c>, which pairs per-segment reparse-point checks
    /// with a post-open handle check.
    /// </summary>
    internal static string ResolveRemotePath(string path, string? cwd)
    {
        if (ContainsTraversal(path))
            throw new ArgumentException($"Path traversal ('..') is not permitted: {path}");

        if (Path.IsPathRooted(path))
            return Path.GetFullPath(path);

        if (string.IsNullOrEmpty(cwd))
            cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var resolved = Path.GetFullPath(Path.Combine(root, path));

        // The `..` scan above works on the raw string; normalization can still land outside the
        // root (a Windows drive-relative segment, an alternate data stream, a device path). Verify
        // the answer rather than trusting the input check.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(resolved, root, comparison) &&
            !resolved.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new ArgumentException($"Relative path escapes the session cwd: {path}");
        }

        return resolved;
    }

    /// <summary>True if any segment of the path is "..", on either separator style.</summary>
    private static bool ContainsTraversal(string path)
    {
        foreach (var segment in path.Split('/', '\\'))
        {
            if (segment == "..")
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reads a 64-bit integer parameter, or null when absent or not representable. Mirrors
    /// <see cref="RpcHandlerBase.GetIntParam"/>: a bad number yields null rather than throwing,
    /// since the dispatch loop has no per-request catch.
    /// </summary>
    private static long? GetLongParam(JsonRpcRequest request, string name)
    {
        var element = request.GetParam(name);
        if (element is not { } el) return null;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : null;
    }
}
