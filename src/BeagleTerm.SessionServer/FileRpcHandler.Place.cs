using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>A finished upload on this host that has no place of its own yet.</summary>
internal sealed record StagedUpload(string Path, long Bytes);

/// <summary>
/// <c>file.place {path, name, size?, uploadId?, sessionManagerId?}</c>: puts an uploaded file of any size where the user said
/// (<c>/upload</c>). The bytes come through <c>paste.file*</c>; this is the last step, and it writes as <c>file.write</c> does: the
/// same resolution of the path, the same refusal of what is no regular file, through a link, with the permissions the file had, and
/// never a half-written target.
/// <para>
/// Without <c>uploadId</c> nothing is written: the answer is the path the file would get, so a target that can't be written to and a
/// session server without this method are known before the first byte is sent. Asked again with the same upload, it copies again.
/// </para>
/// <para>
/// A copy can take minutes. The client hears <c>$/progress</c> meanwhile, and a lost connection does not end it. Giving the
/// upload up (<c>paste.fileAbort</c>) does: nothing is placed from then on.
/// </para>
/// </summary>
internal sealed partial class FileRpcHandler
{
    // Public (allowlisted) messages.
    internal const string BadPlaceMessage = "That path can't be used on this host";
    internal const string BadNameMessage = "A file on this host can't have that name";
    internal const string NotAFolderMessage = "That path names a file, not a folder";
    internal const string NotPermittedMessage = "The user BeagleTerm runs as on this host may not write there";
    internal const string UploadGoneMessage = "That upload is not on this host (it was cancelled, or it was too long ago)";

    private const int PlaceBufferBytes = 1024 * 1024;

    /// <summary>A finished upload by its id; null when there is none, or when it belongs to a question.</summary>
    internal Func<string, StagedUpload?>? StagedUploads { get; set; }

    /// <summary>The room on the disk of a path (tests pretend it is full).</summary>
    internal Func<string, DiskRoom> Room { get; set; } = path => new DiskRoom(path);

    /// <summary>Test seam: awaited after each part of an upload is copied to the temp file beside its target.</summary>
    internal Func<Task>? DuringPlaceForTest { get; set; }

    private sealed class PlaceRefusedException(string publicMessage, string code) : Exception(publicMessage)
    {
        public string Code { get; } = code;
    }

    private async Task HandleFilePlace(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("path") is not { Length: > 0 } path)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'path' parameter", cancellationToken);
            return;
        }
        long needed = 0;
        try
        {
            var target = PlaceFor(path, ResolvePlace(request, path), request.GetStringParam("name"));
            if (request.GetStringParam("uploadId") is not { Length: > 0 } uploadId)
            {
                needed = Math.Max(0, GetLongParam(request, "size") ?? 0);
                EnsureRoom(target, needed);
                await client.WriteResponseAsync(request.Id, new { path = target }, cancellationToken);
                return;
            }
            var upload = Staged(uploadId);
            needed = upload.Bytes;
            using (await FileWriteLocks.AcquireAsync(target, cancellationToken))
            {
                // Looked at again: another write may have been waited for.
                if (HostFileClassifier.Classify(target) == HostFileKind.Other) throw new PlaceRefusedException(NotRegularFileMessage, "not-a-file");
                if (Path.GetDirectoryName(target) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
                EnsureRoom(target, needed);
                await AtomicFile.WriteAsync(target, (stream, ct) => CopyStagedAsync(uploadId, upload, stream, ct),
                    _ => { Staged(uploadId); return Task.CompletedTask; }, cancellationToken);
            }
            await client.WriteResponseAsync(request.Id, new { path = target, bytes = upload.Bytes }, cancellationToken);
        }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (PlaceRefusedException refused)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, refused.Message, new { code = refused.Code }, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            RpcErrorScrub.LogFault("file.place", ex);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, NotPermittedMessage, new { code = "not-permitted" }, cancellationToken);
        }
        catch (Exception ex) when (DiskRoom.IsDiskFull(ex))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, NoRoom(needed, 0), new { code = "disk-full" }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.place", ex, cancellationToken);
        }
    }

    private string ResolvePlace(JsonRpcRequest request, string path)
    {
        try { return ResolveRequestPath(request, path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new PlaceRefusedException(BadPlaceMessage, "bad-path");
        }
    }

    /// <summary>
    /// Where the file goes: into <paramref name="resolved"/> under <paramref name="name"/> when that is a folder, or is written as one
    /// (<paramref name="asked"/> ends in a separator); else to <paramref name="resolved"/> itself.
    /// </summary>
    private static string PlaceFor(string asked, string resolved, string? name)
    {
        var target = Path.TrimEndingDirectorySeparator(resolved);
        var writtenAsFolder = Path.EndsInDirectorySeparator(asked);
        if (writtenAsFolder && File.Exists(target)) throw new PlaceRefusedException(NotAFolderMessage, "not-a-folder");
        if (name is not null && (writtenAsFolder || Directory.Exists(target)))
        {
            var folder = target;
            // The system's own reading of the name has to be the name: a separator, "..", a Windows device or stream, and a dot at the
            // end that Windows drops all come out as something else.
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new PlaceRefusedException(BadNameMessage, "bad-name");
            target = Path.GetFullPath(Path.Combine(folder, name));
            if (Path.GetFileName(target) != name || Path.GetDirectoryName(target) != folder) throw new PlaceRefusedException(BadNameMessage, "bad-name");
        }
        if (HostFileClassifier.Classify(target) == HostFileKind.Other) throw new PlaceRefusedException(NotRegularFileMessage, "not-a-file");
        return target;
    }

    private void EnsureRoom(string target, long bytes)
    {
        if (!Room(Path.GetDirectoryName(target) ?? target).HasRoomFor(bytes, out var free))
            throw new PlaceRefusedException(NoRoom(bytes, free), "disk-full");
    }

    private static string NoRoom(long bytes, long free) => $"Not enough disk space on this host: the file needs {DiskRoom.Describe(bytes, free)}";

    private StagedUpload Staged(string uploadId)
        => StagedUploads?.Invoke(uploadId) ?? throw new PlaceRefusedException(UploadGoneMessage, "unknown-upload");

    private async Task CopyStagedAsync(string uploadId, StagedUpload upload, Stream target, CancellationToken cancellationToken)
    {
        FileStream source;
        // Delete is shared: giving the upload up must not wait for this copy.
        try
        {
            source = new FileStream(upload.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new PlaceRefusedException(UploadGoneMessage, "unknown-upload");
        }
        await using (source)
        {
            var buffer = new byte[PlaceBufferBytes];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                copied += read;
                if (DuringPlaceForTest is { } during) await during();
                Staged(uploadId);
            }
            if (copied != upload.Bytes) throw new IOException("the staged upload is not as long as it was");
        }
    }
}
