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
    public static Task WriteAsync(string path, Func<Stream, CancellationToken, Task> writer,
        CancellationToken cancellationToken = default)
        => WriteAsync(path, writer, beforeReplace: null, cancellationToken);

    /// <summary>
    /// As <see cref="WriteAsync(string, Func{Stream, CancellationToken, Task}, CancellationToken)"/>,
    /// with <paramref name="beforeReplace"/> awaited after the temp file is complete and flushed and
    /// immediately before it is swapped in. A conditional write re-verifies its precondition there,
    /// which shrinks the window in which another writer can slip in to the rename itself. If the
    /// callback throws, the temp file is removed and the destination is untouched.
    /// </summary>
    /// <param name="flushToDisk">
    /// False only where nothing is replaced and thousands of files are written: a power cut can then leave a new file empty.
    /// </param>
    /// <param name="followLinks">False replaces a link instead of writing to the file behind it.</param>
    public static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> writer,
        Func<CancellationToken, Task>? beforeReplace, CancellationToken cancellationToken = default, bool flushToDisk = true,
        bool followLinks = true)
    {
        // Write through a symlink rather than replacing the link itself.
        var target = path;
        var info = new FileInfo(path);
        if (followLinks && info.LinkTarget is not null)
        {
            var link = info.ResolveLinkTarget(returnFinalTarget: true);
            if (link is not null) target = link.FullName;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var temp = Path.Combine(directory, TempName());
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            // The temp file holds the replacement's contents for the whole write, and the
            // original's mode is only carried over afterwards. Created with the process default
            // (0666 & ~umask) it was world-readable in the meantime, so saving a 0600 file showed
            // its new contents to anyone who could list the directory. Owner-only from the
            // open(2) that creates it; a file that did not exist before has no mode to protect
            // and keeps the umask default it would have been created with anyway.
            if (!OperatingSystem.IsWindows() && File.Exists(target))
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temp, options))
            {
                await writer(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (flushToDisk) stream.Flush(flushToDisk: true);
            }

            if (beforeReplace is not null)
                await beforeReplace(cancellationToken).ConfigureAwait(false);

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

    /// <summary>Without the target's name: that can be as long as the disk allows, with no room for more.</summary>
    private static string TempName() => $".{Guid.NewGuid():N}.tmp";
}
