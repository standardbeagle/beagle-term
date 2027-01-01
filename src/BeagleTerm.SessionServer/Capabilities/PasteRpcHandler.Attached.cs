using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>What an agent chat may take for a file the user attached: one that lies in the store of this handler.</summary>
internal sealed partial class PasteRpcHandler
{
    /// <summary>
    /// The attached file at <paramref name="path"/>, with its bytes when <paramref name="withPicture"/> and it is a picture a prompt
    /// can carry. Null when it is not a file of this store: outside it, behind a link, still on its way, or gone.
    /// </summary>
    internal async Task<AcpAttachedFile?> FindAttachedAsync(string path, bool withPicture, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        foreach (var root in (string[])[_directory, _filesDirectory])
        {
            try
            {
                var relative = Path.GetRelativePath(Path.GetFullPath(root), path);
                if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith('.')) continue;
                using var handle = GitRpcHandler.OpenRegularFile(GitRpcHandler.ResolveContainedChild(root, relative), FileAccess.Read);
                GitRpcHandler.EnsureHandleRemainsContained(root, handle);
                var length = RandomAccess.GetLength(handle);
                if (!withPicture || length is 0 or > AcpAttachments.MaxPictureBytes) return new AcpAttachedFile();
                var head = new byte[12];
                var got = await RandomAccess.ReadAsync(handle, head, 0, ct).ConfigureAwait(false);
                if (AcpAttachments.MimeTypeOf(head.AsSpan(0, got)) is not { } type) return new AcpAttachedFile();
                var bytes = new byte[length];
                var at = 0;
                while (at < bytes.Length && await RandomAccess.ReadAsync(handle, bytes.AsMemory(at), at, ct).ConfigureAwait(false) is > 0 and var n) at += n;
                return new AcpAttachedFile(at == bytes.Length ? new AcpPicture(type, bytes) : null);
            }
            catch (Exception ex) when (ex is GitRpcHandler.GitRequestValidationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Not a file of this folder.
            }
        }
        return null;
    }
}
