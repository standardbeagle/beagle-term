using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>A finished upload on this host that was begun for a place the user named.</summary>
internal sealed class StagedUpload(string path, long bytes)
{
    public string Path { get; } = path;
    public long Bytes { get; } = bytes;

    /// <summary>Where it was put. Read and written under that path's write lock.</summary>
    public string? PlacedAt { get; set; }

    /// <summary>Held while its files are unpacked: a second request waits, and finds them there.</summary>
    public SemaphoreSlim Unpacking { get; } = new(1, 1);

    /// <summary>How many of its entries are in place, and what they held. Read and written under <see cref="Unpacking"/>.</summary>
    public TreePlaced Tree { get; set; }

    private volatile bool _givenUp;
    /// <summary>Its sender gave it up: it is not placed any more.</summary>
    public bool GivenUp { get => _givenUp; set => _givenUp = value; }
}

/// <summary>What has been unpacked so far.</summary>
internal readonly record struct TreePlaced(int Entries, int Files, long Bytes);

/// <summary>
/// <c>file.place {path, name, size?, uploadId?, sessionManagerId?}</c>: puts an uploaded file of any size where the user said
/// (<c>/upload</c>). The bytes come through <c>paste.file*</c>; this is the last step, and it writes as <c>file.write</c> does: the
/// same resolution of the path, the same refusal of what is no regular file, through a link, with the permissions the file had, and
/// never a half-written target.
/// <para>
/// Without <c>uploadId</c> nothing is written: the answer is the path the file would get. A target that can't be written to, too little room
/// and a session server without this method are known then, before the first byte is sent. Asked again with the same upload, the answer
/// is the same and nothing is copied: the file may have been edited since.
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

    /// <summary>A finished upload by its id; null when there is none that was begun for a place.</summary>
    internal Func<string, StagedUpload?>? StagedUploads { get; set; }

    /// <summary>Clears old uploads away and says how much is free where uploads go first; null when that is not known here.</summary>
    internal Func<long>? MakeRoomForUploads { get; set; }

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
                EnsureWritable(target);
                EnsureRoom(target, needed, twice: true);
                await client.WriteResponseAsync(request.Id, new { path = target }, cancellationToken);
                return;
            }
            var upload = Staged(uploadId);
            needed = upload.Bytes;
            using (await FileWriteLocks.AcquireAsync(target, cancellationToken))
            {
                // Looked at again: another write may have been waited for.
                if (HostFileClassifier.Classify(target) == HostFileKind.Other) throw new PlaceRefusedException(NotRegularFileMessage, "not-a-file");
                if (upload.PlacedAt == target)
                {
                    await client.WriteResponseAsync(request.Id, new { path = target, bytes = upload.Bytes }, cancellationToken);
                    return;
                }
                if (Path.GetDirectoryName(target) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
                EnsureRoom(target, needed);
                await AtomicFile.WriteAsync(target, (stream, ct) => CopyStagedAsync(uploadId, upload, stream, ct),
                    _ => { Staged(uploadId); return Task.CompletedTask; }, cancellationToken);
                upload.PlacedAt = target;
            }
            await client.WriteResponseAsync(request.Id, new { path = target, bytes = upload.Bytes }, cancellationToken);
        }
        catch (Exception ex)
        {
            await WritePlaceErrorAsync(client, request, "file.place", ex, needed, cancellationToken);
        }
    }

    private static async Task WritePlaceErrorAsync(ServerClient client, JsonRpcRequest request, string method, Exception failure, long needed,
        CancellationToken cancellationToken, string placed = "")
    {
        try { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure); }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (PlaceRefusedException refused)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, refused.Message + placed, new { code = refused.Code }, cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            RpcErrorScrub.LogFault(method, ex);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, NotPermittedMessage + placed, new { code = "not-permitted" }, cancellationToken);
        }
        catch (Exception ex) when (DiskRoom.IsDiskFull(ex))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, NoRoom(needed, 0) + placed, new { code = "disk-full" }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, method, ex, cancellationToken);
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

    /// <param name="twice">
    /// Nothing is on the host yet. If uploads go to the same disk first, it holds the file twice for a moment. Whether it is one disk
    /// is told from the free bytes, so not surely: the room is looked at again before each of the two is written.
    /// </param>
    private void EnsureRoom(string target, long bytes, bool twice = false)
    {
        var room = Room(Path.GetDirectoryName(target) ?? target);
        var onOneDisk = twice && MakeRoomForUploads?.Invoke() is { } staging and >= 0 && staging == room.Free;
        if (onOneDisk) bytes = bytes > long.MaxValue / 2 ? long.MaxValue : bytes * 2;
        if (!room.HasRoomFor(bytes, out var free)) throw new PlaceRefusedException(NoRoom(bytes, free, onOneDisk), "disk-full");
    }

    /// <summary>
    /// Makes and removes what will be made: an empty file in the target's folder or, when there is no such folder yet, a folder in the
    /// nearest one there is. Windows has a right for each, and only trying says who may.
    /// </summary>
    private static void EnsureWritable(string target)
    {
        // Beside the file behind a link, as AtomicFile writes.
        var file = new FileInfo(target);
        if (file.LinkTarget is not null && file.ResolveLinkTarget(returnFinalTarget: true) is { } behind) target = behind.FullName;
        var own = Path.GetDirectoryName(target);
        var folder = own;
        while (folder is { Length: > 0 } && !Directory.Exists(folder))
        {
            if (File.Exists(folder)) throw new PlaceRefusedException(NotAFolderMessage, "not-a-folder");
            folder = Path.GetDirectoryName(folder);
        }
        if (folder is not { Length: > 0 }) throw new PlaceRefusedException(BadPlaceMessage, "bad-path");
        try
        {
            var probe = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
            if (folder == own) new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose).Dispose();
            else
            {
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && !DiskRoom.IsDiskFull(ex))
        {
            RpcErrorScrub.LogFault("file.place", ex);
            throw new PlaceRefusedException(NotPermittedMessage, "not-permitted");
        }
    }

    private static string NoRoom(long bytes, long free, bool twice = false)
        => $"Not enough disk space on this host: the file needs {(twice ? "room for two copies while it arrives, " : "")}{DiskRoom.Describe(bytes, free)}";

    private StagedUpload Staged(string uploadId)
        => StagedUploads?.Invoke(uploadId) ?? throw new PlaceRefusedException(UploadGoneMessage, "unknown-upload");

    private async Task CopyStagedAsync(string uploadId, StagedUpload upload, Stream target, CancellationToken cancellationToken)
    {
        await using var source = OpenStaged(upload);
        await CopyWhileWantedAsync(uploadId, source, target, upload.Bytes, new byte[PlaceBufferBytes], cancellationToken);
    }

    private static FileStream OpenStaged(StagedUpload upload)
    {
        // Delete is shared: giving the upload up must not wait for this copy.
        try
        {
            return new FileStream(upload.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new PlaceRefusedException(UploadGoneMessage, "unknown-upload");
        }
    }

    /// <summary>Copies <paramref name="length"/> bytes, and ends when the upload is given up.</summary>
    private async Task CopyWhileWantedAsync(string uploadId, Stream source, Stream target, long length, byte[] buffer, CancellationToken cancellationToken)
    {
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied += read;
            if (DuringPlaceForTest is { } during) await during();
            Staged(uploadId);
        }
        if (copied != length) throw new IOException("the staged upload is not as long as it was");
    }
}
