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
    private readonly string _sessionId;
    private readonly JsonSerializerOptions _jsonOptions;

    public BridgeFileContext(
        Func<CancellationToken, Task<ISessionBridge>> getBridge,
        string sessionId,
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

                if (string.IsNullOrEmpty(base64))
                    return (null, null, "Empty content from remote");

                var bytes = Convert.FromBase64String(base64);
                return (bytes, mimeType ?? "application/octet-stream", null);
            }

            return (null, null, "Empty response from remote");
        }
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
                return (content, isNew, error);
            }

            return (null, false, "Empty response from remote");
        }
        catch (Exception ex)
        {
            return (null, false, ex.Message);
        }
    }

    public async Task<(bool Success, string? Path, string? Error)> WriteFileAsync(
        string path, string? cwd, string content, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.write",
                new { path, cwd, content }, ct);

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
                new { sessionId = _sessionId, path = directoryPath });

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

    public async Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
        string path, CancellationToken ct = default)
    {
        var (content, _, error) = await ReadFileAsync(path, null, ct);
        if (error != null)
            return (false, 0L, error);

        return (true, (long)(content?.Length ?? 0), null);
    }

    public async Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default)
    {
        var (content, _, error) = await ReadFileAsync(path, null, ct);
        if (error != null)
            return (null, false, 0, error);

        var totalSize = (long)(content?.Length ?? 0);
        var truncated = totalSize > maxSize;
        if (truncated && content != null)
            content = content[..(int)maxSize];

        return (content, truncated, totalSize, null);
    }
}
