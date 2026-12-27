namespace BeagleTerm.PowerShell;

/// <summary>
/// A session's files, on whatever host the session lives on. Reached through
/// <see cref="ISessionContext.Files"/> — a sub-context, not a set of passthroughs on the session
/// itself. <see cref="BridgeSessionContext"/> used to forward each of these by hand to
/// <c>BridgeFileContext</c>, which is how it grew past a thousand lines while doing none of it.
/// </summary>
public interface ISessionFiles
{
    /// <summary>
    /// Probe a file for existence and size. Returns (exists, sizeInBytes, errorMessage,
    /// resolvedPath, isDirectory) — resolvedPath the absolute path the session's host resolved
    /// <paramref name="path"/> to (a relative one against the session's live cwd), or null when the
    /// host did not say; isDirectory the host's own word that the path is a folder (exists is true
    /// for one too, at size 0).
    /// </summary>
    Task<(bool Exists, long Size, string? Error, string? ResolvedPath, bool IsDirectory)> ProbeFileAsync(
        string path, CancellationToken ct = default);

    /// <summary>
    /// Read a text file's content, truncating at maxSize bytes if needed.
    /// Returns (content, truncated, totalSizeInBytes, errorMessage).
    /// </summary>
    Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default);

    /// <summary>
    /// Read a file for editing. A missing file reads as empty with <c>IsNew</c>. The cwd resolves a
    /// relative path; the reply's <see cref="FileEditRead.ResolvedPath"/> is the absolute path it
    /// resolved to on the session's host, which an editor pins and saves to from then on — never
    /// the relative path again, which a later cwd would point somewhere else (B03). It also carries
    /// the baseline <see cref="FileEditRead.Version"/> a save must name, and the text encoding and
    /// newline convention a save writes back in (B09).
    /// </summary>
    Task<FileEditRead> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default);

    /// <summary>
    /// Write a file for editing. Creates parent directories as needed. With an expected version
    /// the host replaces the file only if it is still that version; otherwise the result carries a
    /// typed <see cref="FileEditWrite.Conflict"/> rather than an error (B04).
    /// </summary>
    Task<FileEditWrite> WriteFileAsync(
        string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default);

    Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default);

    /// <summary>
    /// One slice of a file for a media viewer: up to <paramref name="length"/> bytes from
    /// <paramref name="offset"/> (the host caps a slice), with the file's whole length so the caller
    /// can answer a <c>Range</c> request. Not bound by the whole-file cap of
    /// <see cref="ServeFileAsync"/>. A session that cannot do it answers an error.
    /// </summary>
    Task<(byte[]? Content, string? MimeType, long TotalSize, string? Error)> ServeRangeAsync(
        string path, long offset, long length, CancellationToken ct = default)
        => Task.FromResult<(byte[]?, string?, long, string?)>((null, null, 0, "Range requests are not supported"));

    /// <summary>
    /// One slice of a download: <see cref="ServeRangeAsync"/>, plus what a caller that joins slices must know — which state of
    /// the file it came from, and whether a host without ranges sent the whole file instead (offset 0 only). A
    /// <paramref name="length"/> of <see cref="HostFileSlice.WholeLength"/> asks for the whole file.
    /// </summary>
    async Task<HostFileSlice> ServeSliceAsync(string path, long offset, long length, CancellationToken ct = default)
    {
        var range = length == HostFileSlice.WholeLength ? default : await ServeRangeAsync(path, offset, length, ct);
        if (range.Error is null && range.Content is not null)
            return new HostFileSlice { Content = range.Content, MimeType = range.MimeType ?? "application/octet-stream", TotalSize = range.TotalSize };
        if (offset == 0 && await ServeFileAsync(path, ct) is { Error: null, Content: { } whole } file)
            return new HostFileSlice { Content = whole, MimeType = file.MimeType ?? "application/octet-stream", TotalSize = whole.LongLength, WholeFile = true };
        return HostFileSlice.Failed(range.Error ?? "Empty content from remote");
    }

    /// <summary>
    /// Sends a file of this computer, of any size, to <paramref name="path"/> on the session's host, which resolves it: a folder takes
    /// the file under <paramref name="name"/>. <paramref name="onSent"/> is told how many bytes the host has. Answers with the file's path
    /// there; a failure throws, and leaves what was at the path as it was.
    /// </summary>
    Task<string> UploadFileAsync(FileStream source, string name, string path, Action<long>? onSent, CancellationToken ct = default)
        => throw new NotSupportedException("This session takes no files");
}

/// <summary>A session's environment variables (see <see cref="ISessionContext.EnvironmentVariables"/>).</summary>
public interface ISessionEnvironmentVariables
{
    /// <summary>Get all environment variables from the session.</summary>
    Task<Dictionary<string, string>> GetEnvironmentVariablesAsync(CancellationToken ct = default);

    /// <summary>Set an environment variable in the session.</summary>
    Task<bool> SetEnvironmentVariableAsync(string name, string value, CancellationToken ct = default);

    /// <summary>Delete an environment variable from the session.</summary>
    Task<bool> DeleteEnvironmentVariableAsync(string name, CancellationToken ct = default);
}
