using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// File operations delegated from <see cref="BridgeSessionContext"/>.
/// Handles ServeFile, ReadFile, WriteFile, GetChildren, ProbeFile, and ReadFileContent
/// via JSON-RPC calls through a shared bridge accessor.
/// </summary>
internal sealed class BridgeFileContext : ISessionFiles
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

    public async Task<(byte[]? Content, string? MimeType, long TotalSize, string? Error)> ServeRangeAsync(
        string path, long offset, long length, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.serve", new { path, offset, length }, ct);

            if (response.IsError)
                return (null, null, 0, response.Error!.Message);

            if (response.Result is { } result)
            {
                var base64 = result.TryGetProperty("content", out var cEl) ? cEl.GetString() : null;
                var mimeType = result.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() : null;
                // A daemon that predates ranges ignores offset/length and sends the whole file,
                // with no totalSize: treating that as a slice would corrupt the stream.
                if (!result.TryGetProperty("totalSize", out var tEl) || !tEl.TryGetInt64(out var total))
                    return (null, null, 0, "The host does not support range requests");
                if (base64 is null)
                    return (null, null, 0, "Empty content from remote");

                return (Convert.FromBase64String(base64), mimeType ?? "application/octet-stream", total, null);
            }

            return (null, null, 0, "Empty response from remote");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return (null, null, 0, "Could not read the file");
        }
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

    public async Task<FileEditRead> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.read",
                new { path, cwd }, ct);

            if (response.IsError)
                return FileEditRead.Failed(response.Error!.Message);

            if (response.Result is { } result)
            {
                var content = StringOf(result, "content");
                var isNew = result.TryGetProperty("isNew", out var nEl) && nEl.ValueKind == JsonValueKind.True;
                var error = StringOf(result, "error");
                if (error is not null) return FileEditRead.Failed(error);
                // This read feeds the editor, and the editor saves what it was given back over
                // the file. A prefix — the file grew past what was read, or a pseudo-file had no
                // end — would be saved as the whole file, so it is refused, never shown as one.
                if (result.TryGetProperty("truncated", out var tEl) && tEl.ValueKind == JsonValueKind.True)
                    return FileEditRead.Failed(TruncatedForEditMessage);

                // A daemon from before identity/versioning does not send `editable`; its reads are
                // as editable as they always were (and it has no version, so the editor treats the
                // buffer as baseline-less — see FileEditor).
                // Content the editor must not edit is still returned: it is shown read-only, as a
                // lossy preview, beside the reason.
                var editable = !result.TryGetProperty("editable", out var edEl) || edEl.ValueKind != JsonValueKind.False;
                return new FileEditRead(content, isNew, null)
                {
                    ResolvedPath = StringOf(result, "path"),
                    Version = StringOf(result, "version"),
                    TextEncoding = StringOf(result, "textEncoding"),
                    Newline = StringOf(result, "newline"),
                    MixedNewlines = result.TryGetProperty("mixedNewlines", out var mEl) && mEl.ValueKind == JsonValueKind.True,
                    Editable = editable,
                    UnsupportedReason = StringOf(result, "unsupportedReason"),
                };
            }

            return FileEditRead.Failed("Empty response from remote");
        }
        catch (Exception ex)
        {
            return FileEditRead.Failed(ex.Message);
        }
    }

    public async Task<FileEditWrite> WriteFileAsync(
        string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default)
    {
        try
        {
            var bridge = await _getBridge(ct);
            var response = await bridge.SendRequestAsync("file.write",
                new
                {
                    path, cwd, content = request.Content, encoding = "utf8",
                    expectedVersion = request.ExpectedVersion,
                    textEncoding = request.TextEncoding,
                    newline = request.Newline,
                }, ct);

            if (response.IsError)
                return FileEditWrite.Failed(response.Error!.Message);

            if (response.Result is { } result)
            {
                var resolvedPath = StringOf(result, "path");
                if (result.TryGetProperty("conflict", out var cEl) && cEl.ValueKind == JsonValueKind.Object)
                {
                    return new FileEditWrite(false, resolvedPath, null)
                    {
                        Conflict = new FileWriteConflict(
                            StringOf(cEl, "reason") ?? BeagleTerm.Capabilities.FileConflictReasons.Modified,
                            StringOf(cEl, "currentVersion")),
                    };
                }
                var success = result.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                return new FileEditWrite(success, resolvedPath, StringOf(result, "error"))
                {
                    Version = StringOf(result, "version"),
                };
            }

            return FileEditWrite.Failed("Empty response from remote");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return FileEditWrite.Failed(ex.Message);
        }
    }

    private static string? StringOf(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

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
