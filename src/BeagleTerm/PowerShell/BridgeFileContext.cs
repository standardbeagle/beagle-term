using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.PowerShell;

/// <summary>
/// File operations delegated from <see cref="BridgeSessionContext"/>.
/// Handles ServeFile, ReadFile, WriteFile, GetChildren, ProbeFile, and ReadFileContent
/// via JSON-RPC calls through a shared bridge accessor.
/// </summary>
internal sealed class BridgeFileContext : ISessionFiles
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getBridge;
    private readonly Func<string?> _sessionManagerId;

    internal const string TruncatedForEditMessage =
        "The file could not be read completely (it changed while being read, or has no fixed size), so it cannot be edited safely";

    /// <param name="getBridge">The bridge to the session's host.</param>
    /// <param name="sessionManagerId">
    /// The session manager this context is, as the host's daemon knows it (null when unknown). Sent
    /// with every request so the daemon resolves a relative path against THAT session's live cwd —
    /// the one resolution point (<c>FileRpcHandler.ResolveRequestPath</c>). An explicit <c>cwd</c>
    /// still wins over it.
    /// </param>
    public BridgeFileContext(Func<CancellationToken, Task<ISessionBridge>> getBridge, Func<string?>? sessionManagerId = null)
    {
        _getBridge = getBridge;
        _sessionManagerId = sessionManagerId ?? (() => null);
    }

    private string? SessionManagerId => _sessionManagerId();

    /// <summary>
    /// One request to the host. A daemon error is already allowlisted on its side
    /// (<c>RpcErrorScrub</c>) and is passed through; a caught exception is not — it can carry
    /// paths, host names and socket text — so it is logged and reported through
    /// <see cref="ErrorSanitizer.ForClient"/>. Only the caller's own cancellation propagates: a
    /// bridge deadline is a failure of this request, reported like any other.
    /// </summary>
    private Task<T> CallAsync<T>(
        string method, object args, Func<JsonElement, T> parse, Func<string, T> fail, CancellationToken ct)
        => SendAsync(method, args, response =>
        {
            if (response.IsError) return fail(response.Error!.Message);
            return response.Result is { } result ? parse(result) : fail("Empty response from remote");
        }, ex => fail(ErrorSanitizer.ForClient(ex)), ct);

    private async Task<T> SendAsync<T>(
        string method, object args, Func<JsonRpcResponse, T> read, Func<Exception, T> fail, CancellationToken ct)
    {
        try
        {
            var bridge = await _getBridge(ct);
            return read(await bridge.SendRequestAsync(method, args, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BridgeFileContext] {method} failed: {ex}");
            return fail(ex);
        }
    }

    public Task<HostFileSlice> ServeSliceAsync(string path, long offset, long length, CancellationToken ct = default)
        => SendAsync("file.serve", HostFileSlice.Request(path, SessionManagerId, offset, length),
            response => HostFileSlice.From(response, offset),
            ex => HostFileSlice.Failed(ErrorSanitizer.ForClient(ex), HostFileSlice.NoAnswer), ct);

    public async Task<(byte[]? Content, string? MimeType, long TotalSize, string? Error)> ServeRangeAsync(
        string path, long offset, long length, CancellationToken ct = default)
    {
        var slice = await ServeSliceAsync(path, offset, length, ct);
        // A media element asked for a range, so the whole file is not an answer to it, not even from the start.
        if (slice.WholeFile) return (null, null, 0, HostFileSlice.NoRangesMessage);
        return slice.Error is null ? (slice.Content, slice.MimeType, slice.TotalSize, null) : (null, null, 0, slice.Error);
    }

    public Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default)
        => CallAsync<(byte[]?, string?, string?)>("file.serve", new { path, sessionManagerId = SessionManagerId }, result =>
        {
            var base64 = StringOf(result, "content");
            if (base64 is null)
                return (null, null, "Empty content from remote");
            return (Convert.FromBase64String(base64), StringOf(result, "mimeType") ?? "application/octet-stream", null);
        }, error => (null, null, error), ct);

    public Task<FileEditRead> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default)
        => CallAsync("file.read", new { path, cwd, sessionManagerId = SessionManagerId }, result =>
        {
            var error = StringOf(result, "error");
            if (error is not null) return FileEditRead.Failed(error);
            // This read feeds the editor, and the editor saves what it was given back over
            // the file. A prefix — the file grew past what was read, or a pseudo-file had no
            // end — would be saved as the whole file, so it is refused, never shown as one.
            if (IsTrue(result, "truncated"))
                return FileEditRead.Failed(TruncatedForEditMessage);

            // A daemon from before identity/versioning does not send `editable`; its reads are
            // as editable as they always were (and it has no version, so the editor treats the
            // buffer as baseline-less — see FileEditor).
            // Content the editor must not edit is still returned: it is shown read-only, as a
            // lossy preview, beside the reason.
            var editable = !result.TryGetProperty("editable", out var edEl) || edEl.ValueKind != JsonValueKind.False;
            return new FileEditRead(StringOf(result, "content"), IsTrue(result, "isNew"), null)
            {
                ResolvedPath = StringOf(result, "path"),
                Version = StringOf(result, "version"),
                TextEncoding = StringOf(result, "textEncoding"),
                Newline = StringOf(result, "newline"),
                MixedNewlines = IsTrue(result, "mixedNewlines"),
                Editable = editable,
                UnsupportedReason = StringOf(result, "unsupportedReason"),
            };
        }, FileEditRead.Failed, ct);

    public Task<FileEditWrite> WriteFileAsync(
        string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default)
        => CallAsync("file.write", new
        {
            path, cwd, sessionManagerId = SessionManagerId, content = request.Content, encoding = "utf8",
            expectedVersion = request.ExpectedVersion,
            textEncoding = request.TextEncoding,
            newline = request.Newline,
        }, result =>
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
            return new FileEditWrite(IsTrue(result, "success"), resolvedPath, StringOf(result, "error"))
            {
                Version = StringOf(result, "version"),
            };
        }, FileEditWrite.Failed, ct);

    private static string? StringOf(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool IsTrue(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;

    private static long Int64Of(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.TryGetInt64(out var value) ? value : 0L;

    public Task<string> UploadFileAsync(FileStream source, string name, string path, Action<long>? onSent, CancellationToken ct = default)
        => new HostFileUpload(async (method, args, token) =>
        {
            // Every step names the session: its host is asked anew each time, and a session on a host reached for commands only is refused.
            args["sessionManagerId"] = SessionManagerId;
            var bridge = await _getBridge(token);
            return await bridge.SendRequestAsync(method, args, token);
        }).SendAsync(source, name, path, onSent, ct);

    /// <summary>
    /// Asks the host to describe the path. Uses <c>file.stat</c>, not <c>file.read</c>: reading is
    /// both the wrong answer and the wrong cost. <c>file.read</c> reports a missing file as empty
    /// content with <c>isNew = true</c> rather than as an error, so probing through it declared
    /// every nonexistent path to exist at zero bytes — the viewer then opened an empty pane
    /// instead of saying "not found". It also pulled the whole file across the bridge, and
    /// reported its length in UTF-16 characters where callers expect bytes.
    /// <para>
    /// <c>ResolvedPath</c> is the absolute path the host resolved the request to (null from a daemon
    /// that predates it): a relative path is resolved there, against this session's live cwd.
    /// </para>
    /// </summary>
    public Task<(bool Exists, long Size, string? Error, string? ResolvedPath, bool IsDirectory)> ProbeFileAsync(
        string path, CancellationToken ct = default)
        => CallAsync<(bool, long, string?, string?, bool)>("file.stat", new { path, sessionManagerId = SessionManagerId },
            result => (IsTrue(result, "exists"), Int64Of(result, "size"), null, StringOf(result, "path"), IsTrue(result, "isDirectory")),
            error => (false, 0L, error, null, false), ct);

    /// <summary>
    /// Reads at most <paramref name="maxSize"/> bytes. The ceiling is enforced on the host, so a
    /// preview of a large file does not first pull the whole thing across the bridge, and
    /// <c>TotalSize</c> is the file's real byte length rather than the length of what was returned.
    /// </summary>
    public Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default)
        => CallAsync<(string?, bool, long, string?)>("file.read", new { path, sessionManagerId = SessionManagerId, maxBytes = maxSize },
            result => (StringOf(result, "content"), IsTrue(result, "truncated"), Int64Of(result, "size"), null),
            error => (null, false, 0L, error), ct);
}
