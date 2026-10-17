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
    /// Probe a file for existence and size. Returns (exists, sizeInBytes, errorMessage).
    /// </summary>
    Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
        string path, CancellationToken ct = default);

    /// <summary>
    /// Read a text file's content, truncating at maxSize bytes if needed.
    /// Returns (content, truncated, totalSizeInBytes, errorMessage).
    /// </summary>
    Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default);

    /// <summary>
    /// Read a file for editing. Returns (content, isNew, errorMessage).
    /// If the file does not exist, returns empty content with isNew=true.
    /// The cwd parameter is used to resolve relative paths.
    /// </summary>
    Task<(string? Content, bool IsNew, string? Error)> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default);

    /// <summary>
    /// Write a file for editing. Creates parent directories as needed.
    /// Returns (success, resolvedPath, errorMessage).
    /// The cwd parameter is used to resolve relative paths.
    /// </summary>
    Task<(bool Success, string? Path, string? Error)> WriteFileAsync(
        string path, string? cwd, string content, CancellationToken ct = default);

    Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default);

    Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
        string path, string? cwd, byte[] content, CancellationToken ct = default);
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
