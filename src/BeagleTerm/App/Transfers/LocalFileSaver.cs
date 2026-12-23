using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Transfers;

/// <summary>
/// Saves a host's file on this computer: into a hidden part file in the destination folder, then renamed to the first free
/// name once every byte has arrived. It never overwrites, and nothing is left behind when it fails or is cancelled.
/// </summary>
internal static class LocalFileSaver
{
    internal const string PartPrefix = ".beagleterm-";
    internal const string PartSuffix = ".part";

    /// <summary>A part file this old belongs to a BeagleTerm that was killed: a running download writes to its own all the time.</summary>
    private static readonly TimeSpan StalePartAge = TimeSpan.FromHours(24);

    /// <returns>The path the file was saved to.</returns>
    /// <param name="progress">Called on the caller's thread after each slice, with the bytes written so far.</param>
    /// <exception cref="FileDownloadException">With the reason; the part file is gone.</exception>
    public static async Task<string> SaveAsync(HostFileStream source, string folder, string name, DiskRoom room,
        Action<long>? progress, CancellationToken ct)
    {
        RequireRoom(room, source.TotalSize);
        var part = Path.Combine(folder, $"{PartPrefix}{Guid.NewGuid():N}{PartSuffix}");
        long written = 0;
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
            return MoveToFreeName(part, folder, FileTransferHandler.SafeFileName(name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileDownloadException)
        {
            if (DiskRoom.IsDiskFull(ex)) throw FileDownloadException.NoSpace(source.TotalSize - written, room.Free, ex);
            throw FileDownloadException.WriteFailed(ex);
        }
        finally
        {
            Remove(part);
        }
    }

    private static void RequireRoom(DiskRoom room, long bytes)
    {
        if (!room.HasRoomFor(bytes, out var free)) throw FileDownloadException.NoSpace(bytes, free);
    }

    /// <summary>
    /// "name", then "name (1)", "name (2)"… The name is taken by creating it, which only one of two downloads that
    /// finish together can do: on Linux a move that must not overwrite looks first and then renames, so both could win.
    /// </summary>
    internal static string MoveToFreeName(string part, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        // ".bashrc" is all extension: number it after the name, not before the dot.
        if (stem.Length == 0) (stem, ext) = (name, "");
        for (var i = 0; ; i++)
        {
            var target = Path.Combine(folder, i == 0 ? name : i < 10_000 ? $"{stem} ({i}){ext}" : $"{stem} ({Guid.NewGuid():N}){ext}");
            if (Path.Exists(target)) continue;
            try
            {
                using var taken = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            }
            catch (IOException) when (i <= 10_000 && Path.Exists(target))
            {
                // Taken since it was looked at: the next name.
                continue;
            }
            try
            {
                File.Move(part, target, overwrite: true);
                return target;
            }
            catch
            {
                Remove(target);
                throw;
            }
        }
    }

    private static void RemoveStaleParts(string folder)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, PartPrefix + "*" + PartSuffix))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > StalePartAge) Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[LocalFileSaver] could not look for old part files: {ex.GetType().Name}");
        }
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[LocalFileSaver] could not remove a part file: {ex.GetType().Name}");
        }
    }
}
