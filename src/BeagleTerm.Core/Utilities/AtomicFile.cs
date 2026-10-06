namespace BeagleTerm.Utilities;

/// <summary>
/// Replace a file's contents without ever exposing a truncated one. <c>File.WriteAllBytes</c>
/// truncates the destination before writing, so a full disk or a crash mid-write destroys the
/// original even though the operation reports failure. This writes a sibling temp file, flushes it
/// to disk, then swaps it in; on any failure the temp file is removed and the original is untouched.
/// </summary>
public static class AtomicFile
{
    public static Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) =>
        WriteAsync(path, async (stream, ct) => await stream.WriteAsync(bytes, ct).ConfigureAwait(false), cancellationToken);

    public static Task WriteAllTextAsync(string path, string content, CancellationToken cancellationToken = default) =>
        WriteAllBytesAsync(path, new System.Text.UTF8Encoding(false).GetBytes(content), cancellationToken);

    /// <summary>Stream contents into a temp file via <paramref name="writer"/>, then atomically replace <paramref name="path"/>.</summary>
    public static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> writer,
        CancellationToken cancellationToken = default)
    {
        // Write through a symlink rather than replacing the link itself.
        var target = path;
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            var link = info.ResolveLinkTarget(returnFinalTarget: true);
            if (link is not null) target = link.FullName;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            }))
            {
                await writer(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(target))
            {
                // Rename-based replace drops the original's mode on Unix; carry it over.
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
                File.Replace(temp, target, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, target);
            }
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
