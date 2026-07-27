using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all file.* RPC methods: read, write, serve.
/// </summary>
internal sealed class FileRpcHandler : RpcHandlerBase
{
    private const long MaxFileServeBytes = 50L * 1024 * 1024; // 50 MB

    public FileRpcHandler()
    {
        Register("file.read", HandleFileRead);
        Register("file.write", HandleFileWrite);
        Register("file.serve", HandleFileServe);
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

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (!File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { content = "", isNew = true }, cancellationToken);
                return;
            }

            var content = await File.ReadAllTextAsync(resolved, cancellationToken);
            await client.WriteResponseAsync(request.Id,
                new { content }, cancellationToken);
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
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File not found: {resolved}", cancellationToken);
                return;
            }

            var info = new FileInfo(resolved);
            if (info.Length > MaxFileServeBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds 50 MB limit ({info.Length} bytes)", cancellationToken);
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
    /// Resolve a path on the remote host. If relative, combine with the provided cwd
    /// or fall back to $HOME.
    /// </summary>
    internal static string ResolveRemotePath(string path, string? cwd)
    {
        // Reject path-traversal. The daemon runs with the connecting user's uid and is
        // reachable over SSH-forwarded sockets, so an unconfined `..` lets an authenticated
        // client escape cwd to read/overwrite arbitrary files (~/.ssh/id_rsa, ~/.bashrc).
        // Mirror ProcessRpcHandler.IsValidCommandName's `..` rejection.
        if (ContainsTraversal(path))
            throw new ArgumentException($"Path traversal ('..') is not permitted: {path}");

        if (Path.IsPathRooted(path))
            return path;

        if (string.IsNullOrEmpty(cwd))
            cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(cwd, path);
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
}
