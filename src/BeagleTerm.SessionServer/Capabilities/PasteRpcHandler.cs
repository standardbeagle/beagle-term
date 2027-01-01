using System.Security.Cryptography;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Handles <c>paste.saveImage</c>: writes an image pasted into a terminal to a file ON THIS HOST and
/// answers with its path. A program in a terminal (Claude Code, an image viewer) reads its images
/// from the filesystem it runs on — it cannot reach the clipboard of the machine the user sits at
/// when that program runs in WSL or over SSH — so the image is put where the program is, and the
/// terminal pastes the path. Running here is what makes local, WSL and SSH one call: the daemon
/// knows its own host's directory layout and path dialect; the GUI never has to.
///
/// <para>
/// Files go in the daemon instance's data directory (<c>pasted-images/</c>), never a shared temp
/// directory: on a multi-user Linux host a predictable <c>/tmp</c> name can be taken first by
/// someone else. The directory is the user's own (0700 on Unix). Images older than
/// <see cref="Retention"/> are removed on each save, so the directory cannot grow without bound.
/// </para>
/// </summary>
internal sealed partial class PasteRpcHandler : CapabilityHandler
{
    /// <summary>The largest image accepted, decoded. Checked against the base64 length before decoding.</summary>
    internal const int MaxImageBytes = 20 * 1024 * 1024;

    /// <summary>How long a pasted image is kept: long enough for the program to read it, and for a re-run.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly Dictionary<string, string> ExtensionByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = "png",
        ["image/jpeg"] = "jpg",
        ["image/gif"] = "gif",
        ["image/webp"] = "webp",
        ["image/bmp"] = "bmp",
    };

    private readonly string _directory;
    private readonly string _filesDirectory;
    private TimeProvider _time;
    private readonly Func<string, DiskRoom> _room;
    private readonly object _uploadsLock = new();
    private readonly Dictionary<string, PendingUpload> _uploads = new(StringComparer.Ordinal);

    public override string CapabilityId => CapabilityIds.Paste;

    /// <summary>Another clock for the handler a whole test daemon has: files get old by it, not by setting their times back (see OldestProgramTests).</summary>
    internal void UseClockForTests(TimeProvider time) => _time = time;

    /// <param name="directory">Where pasted images go (<c>pasted-images/</c>).</param>
    /// <param name="filesDirectory">Where attached files go; default <c>pasted-files/</c> beside the images.</param>
    /// <param name="room">The room on the disk of a folder (tests pretend it is full).</param>
    public PasteRpcHandler(string directory, TimeProvider? time = null, string? filesDirectory = null, Func<string, DiskRoom>? room = null)
    {
        _directory = directory;
        _filesDirectory = filesDirectory
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(directory)) ?? directory, "pasted-files");
        _time = time ?? TimeProvider.System;
        _room = room ?? (path => new DiskRoom(path));
        Register(PasteCapabilityMethods.SaveImage, RpcWork.Plumbing, HandleSaveImage);
        Register(PasteFileMethods.Begin, RpcWork.Plumbing, HandleFileBegin);
        Register(PasteFileMethods.Append, RpcWork.Plumbing, HandleFileAppend);
        Register(PasteFileMethods.Status, RpcWork.Plumbing, HandleFileStatus);
        Register(PasteFileMethods.End, RpcWork.Plumbing, HandleFileEnd);
        Register(PasteFileMethods.Abort, RpcWork.Plumbing, HandleFileAbort);
    }

    private async Task HandleSaveImage(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var data = request.GetStringParam("data");
        var mimeType = request.GetStringParam("mimeType");
        if (string.IsNullOrEmpty(data))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'data' parameter", cancellationToken);
            return;
        }
        if (mimeType is null || !ExtensionByMime.TryGetValue(mimeType, out var extension))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Only PNG, JPEG, GIF, WebP and BMP images can be pasted", cancellationToken);
            return;
        }
        // Bound BEFORE decoding: the decoded size is at most 3/4 of the base64 length.
        if ((long)data.Length / 4 * 3 > MaxImageBytes)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"The image is larger than {MaxImageBytes / (1024 * 1024)} MB", cancellationToken);
            return;
        }

        var bytes = new byte[data.Length / 4 * 3];
        if (!Convert.TryFromBase64String(data, bytes, out var length) || length == 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "The image data is not valid base64", cancellationToken);
            return;
        }

        try
        {
            var path = await SaveAsync(bytes.AsMemory(0, length), extension, cancellationToken);
            await client.WriteResponseAsync(request.Id, new SaveImageResponse(path, length), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteCapabilityMethods.SaveImage, ex, cancellationToken);
        }
    }

    /// <summary>Writes the image under a fresh name and returns its absolute path. Never overwrites.</summary>
    internal async Task<string> SaveAsync(ReadOnlyMemory<byte> image, string extension, CancellationToken cancellationToken)
    {
        EnsureDirectory();
        Prune();

        var now = _time.GetLocalNow();
        var name = $"paste-{now:yyyyMMdd-HHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}.{extension}";
        var path = Path.Combine(_directory, name);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await stream.WriteAsync(image, cancellationToken);
        return Path.GetFullPath(path);
    }

    private void EnsureDirectory() => BeagleTerm.Utilities.PrivateDirectory.Ensure(_directory);

    /// <summary>Removes pasted images older than <see cref="Retention"/>. Best effort: a file in use stays.</summary>
    internal void Prune()
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - Retention;
        foreach (var file in Directory.EnumerateFiles(_directory, "paste-*"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Open in a program, or gone already: try again on the next save.
            }
        }
    }
}
