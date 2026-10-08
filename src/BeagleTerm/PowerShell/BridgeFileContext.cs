using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// File operations delegated from <see cref="BridgeSessionContext"/>.
/// Handles ServeFile, ReadFile, WriteFile, GetChildren, ProbeFile, and ReadFileContent
/// via JSON-RPC calls through a shared bridge accessor.
/// </summary>
internal sealed class BridgeFileContext
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getBridge;
    /// <summary>Lazily resolved — see BridgeEnvContext for why this cannot be a captured value.</summary>
    private readonly Func<string> _sessionId;
    private readonly JsonSerializerOptions _jsonOptions;

    internal const string TruncatedForEditMessage =
        "The file could not be read completely (it changed while being read, or has no fixed size), so it cannot be edited safely";

    public BridgeFileContext(
        Func<CancellationToken, Task<ISessionBridge>> getBridge,
        Func<string> sessionId,
        JsonSerializerOptions jsonOptions)
    {
        _getBridge = getBridge;
        _sessionId = sessionId;
        _jsonOptions = jsonOptions;
    }

    public async Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.serve",
                new { path }, ct);

            if (response.IsError)
                return (null, null, response.Error!.Message);

            if (response.Result is { } result)
            {
                var base64 = result.TryGetProperty("content", out var cEl) ? cEl.GetString() : null;
                var mimeType = result.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() : null;

                if (base64 is null)
                    return (null, null, "Empty content from remote");

                var bytes = Convert.FromBase64String(base64);
                return (bytes, mimeType ?? "application/octet-stream", null);
            }

            return (null, null, "Empty response from remote");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, null, ex.Message);
        }
    }

    public async Task<(string? Content, bool IsNew, string? Error)> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.read",
                new { path, cwd }, ct);

            if (response.IsError)
                return (null, false, response.Error!.Message);

            if (response.Result is { } result)
            {
                var content = result.TryGetProperty("content", out var cEl) ? cEl.GetString() : null;
                var isNew = result.TryGetProperty("isNew", out var nEl) && nEl.ValueKind == JsonValueKind.True;
                var error = result.TryGetProperty("error", out var eEl) ? eEl.GetString() : null;
                // This read feeds the editor, and the editor saves what it was given back over
                // the file. A prefix — the file grew past what was read, or a pseudo-file had no
                // end — would be saved as the whole file, so it is refused, never shown as one.
                if (error is null && result.TryGetProperty("truncated", out var tEl)
                    && tEl.ValueKind == JsonValueKind.True)
                {
                    return (null, false, TruncatedForEditMessage);
                }
                return (content, isNew, error);
            }

            return (null, false, "Empty response from remote");
        }
        catch (Exception ex)
        {
            return (null, false, ex.Message);
        }
    }

    public Task<(bool Success, string? Path, string? Error)> WriteFileAsync(
        string path, string? cwd, string content, CancellationToken ct = default)
        => WriteFileEncodedAsync(path, cwd, content, "utf8", ct);

    public Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
        string path, string? cwd, byte[] content, CancellationToken ct = default)
        => WriteFileEncodedAsync(path, cwd, Convert.ToBase64String(content), "base64", ct);

    private async Task<(bool Success, string? Path, string? Error)> WriteFileEncodedAsync(
        string path, string? cwd, string content, string encoding, CancellationToken ct)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.write",
                new { path, cwd, content, encoding }, ct);

            if (response.IsError)
                return (false, null, response.Error!.Message);

            if (response.Result is { } result)
            {
                var success = result.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                var resolvedPath = result.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                var error = result.TryGetProperty("error", out var eEl) ? eEl.GetString() : null;
                return (success, resolvedPath, error);
            }

            return (false, null, "Empty response from remote");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public List<ObjectData> GetChildren(string directoryPath)
    {
        return GetChildrenInternalAsync(directoryPath).GetAwaiter().GetResult();
    }

    private async Task<List<ObjectData>> GetChildrenInternalAsync(string directoryPath)
    {
        try
        {
            var bridge = await _getBridge(default);
            var response = await bridge.SendRequestAsync("ps.getChildren",
                new { sessionId = _sessionId(), path = directoryPath });

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.TryGetProperty("children", out var childrenEl)
                && childrenEl.ValueKind == JsonValueKind.Array)
            {
                return childrenEl.Deserialize<List<ObjectData>>(_jsonOptions) ?? [];
            }
        }
        catch
        {
            // Return empty on any failure
        }

        return [];
    }

    /// <summary>
    /// Asks the host to describe the path. Uses <c>file.stat</c>, not <c>file.read</c>: reading is
    /// both the wrong answer and the wrong cost. <c>file.read</c> reports a missing file as empty
    /// content with <c>isNew = true</c> rather than as an error, so probing through it declared
    /// every nonexistent path to exist at zero bytes — the viewer then opened an empty pane
    /// instead of saying "not found". It also pulled the whole file across the bridge, and
    /// reported its length in UTF-16 characters where callers expect bytes.
    /// </summary>
    public async Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
        string path, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.stat", new { path }, ct);

            if (response.IsError)
                return (false, 0L, response.Error!.Message);

            if (response.Result is { } result)
            {
                var exists = result.TryGetProperty("exists", out var eEl)
                    && eEl.ValueKind == JsonValueKind.True;
                var size = result.TryGetProperty("size", out var sEl)
                    && sEl.TryGetInt64(out var bytes) ? bytes : 0L;
                return (exists, size, null);
            }

            return (false, 0L, "Empty response from remote");
        }
        catch (Exception ex)
        {
            return (false, 0L, ex.Message);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="maxSize"/> bytes. The ceiling is enforced on the host, so a
    /// preview of a large file does not first pull the whole thing across the bridge, and
    /// <c>TotalSize</c> is the file's real byte length rather than the length of what was returned.
    /// </summary>
    public async Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.read",
                new { path, maxBytes = maxSize }, ct);

            if (response.IsError)
                return (null, false, 0, response.Error!.Message);

            if (response.Result is { } result)
            {
                var content = result.TryGetProperty("content", out var cEl) ? cEl.GetString() : null;
                var truncated = result.TryGetProperty("truncated", out var tEl)
                    && tEl.ValueKind == JsonValueKind.True;
                var totalSize = result.TryGetProperty("size", out var sEl)
                    && sEl.TryGetInt64(out var bytes) ? bytes : 0L;
                return (content, truncated, totalSize, null);
            }

            return (null, false, 0, "Empty response from remote");
        }
        catch (Exception ex)
        {
            return (null, false, 0, ex.Message);
        }
    }
}
