using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Transfers;

/// <summary>
/// Saves a host's file on this computer: into a hidden part file in the destination folder, then renamed to the first free
/// name once every byte has arrived. It never overwrites. A download that fails or is cancelled leaves nothing behind; one that
/// arrived whole and only could not be renamed is kept (<see cref="FileDownloadFailure.Kept"/>).
/// </summary>
internal static class LocalFileSaver
{
    internal const string PartPrefix = ".beagleterm-";
    internal const string PartSuffix = ".part";

    /// <summary>A part file this old belongs to a BeagleTerm that was killed: a running download writes to its own all the time.</summary>
    private static readonly TimeSpan StalePartAge = TimeSpan.FromHours(24);

    /// <returns>The path the file was saved to.</returns>
    /// <param name="progress">Called on the caller's thread after each slice, with the bytes written so far.</param>
    /// <exception cref="FileDownloadException">With the reason; the part file is gone unless the reason is <see cref="FileDownloadFailure.Kept"/>.</exception>
    public static async Task<string> SaveAsync(HostFileStream source, string folder, string name, DiskRoom room,
        Action<long>? progress, CancellationToken ct, FinishedDownload.Steps? steps = null)
    {
        name = FileTransferHandler.SafeFileName(name);
        RequireRoom(room, source.TotalSize);
        var part = PartPath(folder, name);
        long written = 0;
        var keep = false;
        try
        {
            Directory.CreateDirectory(folder);
            RemoveStaleParts(folder);
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
            {
                while (await source.NextAsync(ct) is { } slice)
                {
                    RequireRoom(room, source.TotalSize - written);
                    await file.WriteAsync(slice, ct);
                    written += slice.Length;
                    progress?.Invoke(written);
                }
                await file.FlushAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            return await MoveToFreeNameAsync(part, folder, name, ct, steps);
        }
        catch (FileDownloadException ex) when (ex.Reason == FileDownloadFailure.Kept)
        {
            keep = true;
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileDownloadException)
        {
            if (DiskRoom.IsDiskFull(ex)) throw FileDownloadException.NoSpace(source.TotalSize - written, room.Free, ex);
            throw FileDownloadException.WriteFailed(ex);
        }
        finally
        {
            if (!keep) await FinishedDownload.DiscardAsync(() => File.Delete(part), steps?.Wait);
        }
    }

    private static void RequireRoom(DiskRoom room, long bytes)
    {
        if (!room.HasRoomFor(bytes, out var free)) throw FileDownloadException.NoSpace(bytes, free);
    }

    /// <summary>
    /// Renames a finished part file to "name", or "name (1)", "name (2)"… when that is taken.
    /// </summary>
    /// <exception cref="FileDownloadException"><see cref="FileDownloadFailure.Kept"/>: the part file must stay.</exception>
    internal static Task<string> MoveToFreeNameAsync(string part, string folder, string name, CancellationToken ct,
        FinishedDownload.Steps? steps = null)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        // ".bashrc" is all extension: number it after the name, not before the dot.
        if (stem.Length == 0) (stem, ext) = (name, "");
        return FinishedDownload.PlaceAsync(part, folder,
            i => FinishedDownload.FitName(stem, i == 0 ? "" : i < 10_000 ? $" ({i})" : $" ({Guid.NewGuid():N})", ext),
            steps ?? FinishedDownload.Steps.ForFile, ct);
    }

    /// <summary>
    /// A new part file's path. It carries the file's name, because a finished download that cannot be renamed stays there.
    /// </summary>
    internal static string PartPath(string folder, string name)
    {
        // In bytes and short: some encrypted file systems take names of only 143 bytes.
        var shown = FinishedDownload.Cut(name, 60, utf16: false);
        return Path.Combine(folder, $"{PartPrefix}{Guid.NewGuid():N}-{shown}{PartSuffix}");
    }

    /// <summary>
    /// Marks a part file that holds a whole download, so no later download removes it as a leftover. Setting an
    /// attribute works even while another program holds the file, which is why it is not a rename.
    /// </summary>
    internal static void MarkKept(string part)
    {
        try { File.SetAttributes(part, File.GetAttributes(part) | FileAttributes.ReadOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[LocalFileSaver] could not mark a kept download: {ex.GetType().Name}");
        }
    }

    private static void RemoveStaleParts(string folder)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, PartPrefix + "*" + PartSuffix))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > StalePartAge
                    && (File.GetAttributes(path) & FileAttributes.ReadOnly) == 0) Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[LocalFileSaver] could not look for old part files: {ex.GetType().Name}");
        }
    }

    internal static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[LocalFileSaver] could not remove a part file: {ex.GetType().Name}");
        }
    }
}
