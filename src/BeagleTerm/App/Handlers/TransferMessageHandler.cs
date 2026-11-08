using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles transfer:* messages for file downloads and uploads across
/// local, WSL, SSH/workspace, and session bridge transports.
/// </summary>
internal sealed class TransferMessageHandler : IMessageHandler
{
    // Matches the daemon's file.write byte limit, before bridge base64 encoding.
    internal const int MaxUploadBytes = 50 * 1024 * 1024;
    /// <summary>
    /// Default download directory under the user's profile.
    /// </summary>
    private static readonly string DefaultTransferDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "beagle-transfers");

    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;
    private readonly Func<string?, ISessionContext> _contextResolver;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTransfers = new();

    public TransferMessageHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _contextResolver = GetContext;
    }

    /// <summary>
    /// Test-only constructor that accepts a custom context resolver.
    /// </summary>
    internal TransferMessageHandler(
        MessageSender sender,
        Func<string?, ISessionContext> contextResolver)
    {
        _sender = sender;
        _sessionContextManager = null!;
        _contextResolver = contextResolver;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("transfer:download", HandleDownload);
        register("transfer:upload", HandleUpload);
        register("transfer:uploadTree", HandleUploadTree);
        register("transfer:cancel", p => { HandleCancel(p); return Task.CompletedTask; });
    }

    /// <summary>
    /// Places dropped files and folders inside a directory on the session's host.
    ///
    /// <para>
    /// This is what a drop onto a directory listing sends: the real OS paths WebView2 attaches
    /// to dropped items (folders included), the listing's own directory as the target, and the
    /// session manager the listing belongs to. The bytes move by whatever the session's transport
    /// does best — <see cref="Pty.Transport.ITreeUploader"/> — through <see cref="ISessionContext"/>,
    /// so nothing here knows or asks which transport it is. Unlike <c>transfer:upload</c>, which
    /// reads one binary file into a <c>file.write</c> bounded at 50 MB, this streams whole trees.
    /// </para>
    /// <para>
    /// Progress rides the same <c>transfer:started/progress/complete/error</c> messages the single
    /// file paths use, so the existing transfer widget renders it unchanged.
    /// </para>
    /// </summary>
    private async Task HandleUploadTree(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var targetDir = payload.TryGetProperty("targetDir", out var tdEl) ? tdEl.GetString() : null;
        var sessionKey = ids.RoutingSessionId;
        var localPaths = new List<string>();
        if (payload.TryGetProperty("localPaths", out var lpEl) && lpEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in lpEl.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } p) localPaths.Add(p);
        }

        // The transfer has an identity before anything is checked, so a request refused by
        // validation is a FAILED TRANSFER the frontend can show and retry, not an id-less error
        // nobody is listening for (see SendError).
        var transferId = Guid.NewGuid().ToString("N");
        var label = localPaths.Count == 1
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(localPaths[0]))
            : $"{localPaths.Count} items";
        var retry = RetryDescriptor("transfer:uploadTree", new Dictionary<string, object?>
        {
            ["localPaths"] = localPaths, ["targetDir"] = targetDir, ["sessionManagerId"] = sessionKey
        });

        if (localPaths.Count == 0)
        {
            SendError(transferId, ids, "localPaths is required", null, "upload");
            return;
        }
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            SendError(transferId, ids, "targetDir is required", label, "upload");
            return;
        }
        if (PathContainsTraversal(targetDir) || localPaths.Any(PathContainsTraversal))
        {
            SendError(transferId, ids, "path contains invalid traversal sequence", label, "upload");
            return;
        }
        // Every source is a real item on this machine, or the whole drop is refused up front —
        // a partial upload that silently skipped one folder is worse than none.
        var missing = localPaths.FirstOrDefault(p => !File.Exists(p) && !Directory.Exists(p));
        if (missing is not null)
        {
            SendError(transferId, ids, "Item not found on this machine",
                Path.GetFileName(Path.TrimEndingDirectorySeparator(missing)), "upload", retry);
            return;
        }

        var cts = new CancellationTokenSource();
        _activeTransfers[transferId] = cts;

        try
        {
            var context = _contextResolver(sessionKey);

            // Started BEFORE the tree is measured. Measuring walks the whole drop, and a large one
            // (a repo with node_modules) takes long enough that a user reaches for Cancel — which
            // needs this transfer id. Announced after the walk, the frontend had nothing to cancel
            // with until the walk was over. The total is unknown here; it follows as progress.
            // Dictionaries, not anonymous objects: the payload carries both spellings the two
            // sides use (`fileName`/`operation` here, `filename`/`direction` in the store), and
            // System.Text.Json refuses an anonymous type whose members differ only by case.
            _sender.ReplyAs("transfer:started", ids, new Dictionary<string, object?>
            {
                ["transferId"] = transferId, ["operation"] = "upload", ["direction"] = "upload",
                ["fileName"] = label, ["filename"] = label, ["totalBytes"] = null,
                ["files"] = null, ["targetDir"] = targetDir, ["host"] = context.Host,
                ["retry"] = retry
            });

            // Off the dispatch path and under the transfer's own token, so transfer:cancel stops
            // the walk instead of queueing behind it.
            var (files, totalBytes, _) = await Task.Run(
                () => Pty.Transport.LocalTreeInventory.Measure(localPaths, cts.Token), cts.Token);
            _sender.Send("transfer:progress", new Dictionary<string, object?>
            {
                ["transferId"] = transferId, ["bytesTransferred"] = 0L, ["totalBytes"] = totalBytes,
                ["files"] = files, ["fileName"] = label, ["filename"] = label
            });

            var sw = Stopwatch.StartNew();
            long lastReported = -1;
            var progress = new Progress<Pty.Transport.TreeUploadProgress>(p =>
            {
                if (p.BytesTransferred == lastReported) return;
                lastReported = p.BytesTransferred;
                _sender.Send("transfer:progress", new Dictionary<string, object?>
                {
                    ["transferId"] = transferId, ["bytesTransferred"] = p.BytesTransferred,
                    ["totalBytes"] = p.TotalBytes,
                    ["fileName"] = p.CurrentItem ?? label, ["filename"] = p.CurrentItem ?? label
                });
            });

            var result = await context.UploadTreeAsync(localPaths, targetDir, progress, cts.Token);
            sw.Stop();

            if (result.SkippedLinks.Count > 0)
            {
                DiagnosticLog.Log($"[TransferMessageHandler] HandleUploadTree skipped " +
                    $"{result.SkippedLinks.Count} symlink/reparse entr" +
                    $"{(result.SkippedLinks.Count == 1 ? "y" : "ies")} in '{label}': " +
                    string.Join(", ", result.SkippedLinks.Take(10)));
            }

            _sender.Send("transfer:complete", new
            {
                transferId, filesTransferred = result.FilesTransferred, totalSize = result.TotalBytes,
                bytesTransferred = result.TotalBytes, duration = sw.ElapsedMilliseconds,
                localPath = targetDir, targetDir, method = result.Method, correlationId = ids.CorrelationId,
                // Symlinks/reparse points inside the dropped tree are never followed or copied
                // (AGENTS.md security requirement 1's shape, applied here); the drop otherwise
                // succeeds, so the count and paths ride the completion payload instead of an error.
                skippedLinks = result.SkippedLinks.Count,
                skippedLinkPaths = result.SkippedLinks
            });
        }
        catch (OperationCanceledException)
        {
            SendError(transferId, ids, "Transfer cancelled", label, "upload", retry);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] HandleUploadTree failed: {ex}");
            SendError(transferId, ids, ErrorSanitizer.ForClient(ex), label, "upload", retry);
        }
        finally
        {
            _activeTransfers.TryRemove(transferId, out _);
            cts.Dispose();
        }
    }

    private async Task HandleDownload(JsonElement payload)
    {
        var path = payload.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
        var localPath = payload.TryGetProperty("localPath", out var lpEl) ? lpEl.GetString() : null;
        var ids = RequestIds.From(payload);
        // The session the request NAMES, under either spelling. Reading `sessionId` alone sent a
        // request that named its session manager to the local default instead.
        var sessionId = ids.RoutingSessionId;
        var transferId = Guid.NewGuid().ToString("N");

        if (string.IsNullOrWhiteSpace(path))
        {
            SendError(transferId, ids, "path is required", null, "download");
            return;
        }

        var fileName = GetRemoteFileName(path);
        if (PathContainsTraversal(path))
        {
            SendError(transferId, ids, "path contains invalid traversal sequence", fileName, "download");
            return;
        }

        var retry = RetryDescriptor("transfer:download", new Dictionary<string, object?>
        {
            ["path"] = path, ["localPath"] = localPath, ["sessionId"] = sessionId
        });
        var cts = new CancellationTokenSource();
        _activeTransfers[transferId] = cts;

        try
        {
            var context = _contextResolver(sessionId);
            var hostLabel = context.Host ?? "remote";
            await DownloadViaSessionBridge(transferId, ids, path, localPath, hostLabel, context, retry, cts.Token);
        }
        catch (OperationCanceledException)
        {
            SendError(transferId, ids, "Transfer cancelled", fileName, "download", retry);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] HandleDownload failed: {ex}");
            SendError(transferId, ids, ErrorSanitizer.ForClient(ex), fileName, "download", retry);
        }
        finally
        {
            _activeTransfers.TryRemove(transferId, out _);
            cts.Dispose();
        }
    }

    private async Task HandleUpload(JsonElement payload)
    {
        var localPath = payload.TryGetProperty("localPath", out var lpEl) ? lpEl.GetString() : null;
        var remotePath = payload.TryGetProperty("remotePath", out var rpEl) ? rpEl.GetString() : null;
        var ids = RequestIds.From(payload);
        // The session the request NAMES, under either spelling. Reading `sessionId` alone sent a
        // request that named its session manager to the local default instead.
        var sessionId = ids.RoutingSessionId;
        var transferId = Guid.NewGuid().ToString("N");

        if (string.IsNullOrWhiteSpace(localPath))
        {
            SendError(transferId, ids, "localPath is required", null, "upload");
            return;
        }

        var fileName = Path.GetFileName(localPath);
        if (PathContainsTraversal(localPath))
        {
            SendError(transferId, ids, "localPath contains invalid traversal sequence", fileName, "upload");
            return;
        }

        var retry = RetryDescriptor("transfer:upload", new Dictionary<string, object?>
        {
            ["localPath"] = localPath, ["remotePath"] = remotePath, ["sessionId"] = sessionId
        });
        var cts = new CancellationTokenSource();
        _activeTransfers[transferId] = cts;

        try
        {
            // Upload source is always the local GUI machine -- probe locally
            var (sourceExists, _, sourceError) = await ProbeLocalFileAsync(localPath, cts.Token);
            if (!sourceExists)
            {
                // A folder is the usual cause: this path writes ONE file. Say so, rather than
                // "not found" for something the user can see in Explorer.
                var reason = Directory.Exists(localPath)
                    ? "That is a folder; use /sync up <folder> to upload a directory tree"
                    : sourceError ?? "Local file not found";
                SendError(transferId, ids, reason, fileName, "upload", retry);
                return;
            }

            var context = _contextResolver(sessionId);
            await UploadViaSessionBridge(transferId, ids, localPath, remotePath, context, retry, cts.Token);
        }
        catch (OperationCanceledException)
        {
            SendError(transferId, ids, "Transfer cancelled", fileName, "upload", retry);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] HandleUpload failed: {ex}");
            SendError(transferId, ids, ErrorSanitizer.ForClient(ex), fileName, "upload", retry);
        }
        finally
        {
            _activeTransfers.TryRemove(transferId, out _);
            cts.Dispose();
        }
    }

    private void HandleCancel(JsonElement payload)
    {
        var transferId = payload.TryGetProperty("transferId", out var tidEl) ? tidEl.GetString() : null;
        if (string.IsNullOrEmpty(transferId)) return;

        if (_activeTransfers.TryGetValue(transferId, out var cts))
        {
            cts.Cancel();
        }
    }

    /// <summary>
    /// Downloads a file from a remote host via the session bridge RPC.
    /// </summary>
    private async Task DownloadViaSessionBridge(string transferId, RequestIds ids, string remotePath,
        string? localPath, string hostLabel, ISessionContext context, object retry, CancellationToken ct)
    {
        var fileName = GetRemoteFileName(remotePath);
        var destDir = localPath ?? Path.Combine(DefaultTransferDir, SanitizeHostLabel(hostLabel));

        EnsureDirectoryExists(destDir);

        // Dictionary, not an anonymous type: `fileName`/`filename` differ only by case.
        _sender.ReplyAs("transfer:started", ids, new Dictionary<string, object?>
        {
            ["transferId"] = transferId, ["operation"] = "download", ["direction"] = "download",
            ["fileName"] = fileName, ["filename"] = fileName, ["totalBytes"] = null, ["retry"] = retry
        });

        var sw = Stopwatch.StartNew();

        // Ranged first: a file past the whole-file cap can only arrive in slices. A host that
        // predates ranges answers an error on the first slice and the whole-file path takes over.
        var first = await context.Files.ServeRangeAsync(remotePath, 0, DownloadChunkBytes, ct);
        if (first.Error is null && first.Content is not null)
        {
            await DownloadSlicesAsync(transferId, ids, remotePath, fileName, destDir, first.Content,
                first.TotalSize, context, sw, retry, ct);
            return;
        }

        var (bytes, _, error) = await context.Files.ServeFileAsync(remotePath, ct);

        if (error is not null || bytes is null)
        {
            SendError(transferId, ids, error ?? "Missing file content", fileName, "download", retry);
            return;
        }

        ct.ThrowIfCancellationRequested();

        // The name is reserved and written in one step: picking a free name first and writing
        // later let two concurrent downloads of the same file choose the same name and overwrite.
        var destPath = await WriteUniqueLocalFileAsync(Path.Combine(destDir, fileName), bytes, ct);
        sw.Stop();

        _sender.Send("transfer:progress", new
        {
            transferId, bytesTransferred = (long)bytes.Length,
            totalBytes = (long)bytes.Length, fileName
        });

        _sender.Send("transfer:complete", new
        {
            transferId, filesTransferred = 1, totalSize = (long)bytes.Length,
            bytesTransferred = (long)bytes.Length, duration = sw.ElapsedMilliseconds, localPath = destPath
        });
    }

    private const int DownloadChunkBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Writes a remote file to disk slice by slice, so its size is bounded by the disk and not by
    /// one RPC reply. Progress is real (bytes written / total). A partial file is removed on failure.
    /// </summary>
    private async Task DownloadSlicesAsync(string transferId, RequestIds ids, string remotePath, string fileName,
        string destDir, byte[] firstSlice, long total, ISessionContext context, Stopwatch sw, object retry,
        CancellationToken ct)
    {
        var (stream, destPath) = OpenUniqueLocalFile(Path.Combine(destDir, fileName));
        long written = 0;
        try
        {
            await using (stream)
            {
                var slice = firstSlice;
                while (true)
                {
                    await stream.WriteAsync(slice, ct);
                    written += slice.Length;
                    _sender.Send("transfer:progress", new
                    {
                        transferId, bytesTransferred = written, totalBytes = total, fileName
                    });
                    if (written >= total || slice.Length == 0) break;
                    ct.ThrowIfCancellationRequested();

                    var next = await context.Files.ServeRangeAsync(remotePath, written, DownloadChunkBytes, ct);
                    if (next.Error is not null || next.Content is null)
                        throw new IOException(next.Error ?? "Missing file content");
                    slice = next.Content;
                }
            }
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(destPath); } catch { /* best effort */ }
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(destPath); } catch { /* best effort */ }
            DiagnosticLog.Log($"[TransferMessageHandler] ranged download failed: {ex}");
            SendError(transferId, ids, "Could not download the file", fileName, "download", retry);
            return;
        }

        sw.Stop();
        _sender.Send("transfer:complete", new
        {
            transferId, filesTransferred = 1, totalSize = written,
            bytesTransferred = written, duration = sw.ElapsedMilliseconds, localPath = destPath
        });
    }

    /// <summary>
    /// Uploads a local file to a remote host via the session bridge RPC.
    /// </summary>
    private async Task UploadViaSessionBridge(string transferId, RequestIds ids, string localPath,
        string? remotePath, ISessionContext context, object retry, CancellationToken ct)
    {
        var fileName = Path.GetFileName(localPath);
        await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var totalBytes = source.Length;
        if (totalBytes > MaxUploadBytes)
        {
            SendError(transferId, ids, "File exceeds the 50 MiB upload limit", fileName, "upload", retry);
            return;
        }

        _sender.ReplyAs("transfer:started", ids, new Dictionary<string, object?>
        {
            ["transferId"] = transferId, ["operation"] = "upload", ["direction"] = "upload",
            ["fileName"] = fileName, ["filename"] = fileName, ["totalBytes"] = totalBytes, ["retry"] = retry
        });

        var sw = Stopwatch.StartNew();
        var content = new byte[(int)totalBytes];
        await source.ReadExactlyAsync(content, ct);
        // Do not let a growing source expand the allocation or reach bridge encoding.
        if (await source.ReadAsync(new byte[1], ct) != 0)
        {
            SendError(transferId, ids, "File grew during upload; retry with a file no larger than 50 MiB", fileName, "upload", retry);
            return;
        }

        ct.ThrowIfCancellationRequested();

        var targetPath = remotePath ?? fileName;
        var (success, resolvedPath, error) = await context.Files.WriteFileBytesAsync(targetPath, null, content, ct);
        sw.Stop();

        if (!success || error is not null)
        {
            SendError(transferId, ids, error ?? "File upload failed", fileName, "upload", retry);
            return;
        }

        totalBytes = content.LongLength;

        _sender.Send("transfer:progress", new
        {
            transferId, bytesTransferred = totalBytes,
            totalBytes, fileName
        });

        _sender.Send("transfer:complete", new
        {
            transferId, filesTransferred = 1, totalSize = totalBytes,
            bytesTransferred = totalBytes, duration = sw.ElapsedMilliseconds, localPath = resolvedPath ?? targetPath
        });
    }

    /// <summary>
    /// Reports a failed transfer. EVERY failure carries a transfer id, the request's own ids, the
    /// name and direction, and (when the request can be replayed) its retry descriptor — including
    /// the ones raised before <c>transfer:started</c>. Those used to go out with a null transfer id
    /// and nothing else: the frontend's store keys on the id of a transfer it has seen start, so a
    /// missing file or an oversized upload left "Uploading…" on screen with no reason and no retry.
    /// </summary>
    private void SendError(string transferId, RequestIds ids, string error, string? fileName,
        string direction, object? retry = null)
    {
        // A dictionary: `fileName`/`filename` differ only by case (see transfer:started).
        var fields = new Dictionary<string, object?>
        {
            ["transferId"] = transferId, ["error"] = error,
            ["fileName"] = fileName, ["filename"] = fileName,
            ["operation"] = direction, ["direction"] = direction
        };
        if (retry is not null) fields["retry"] = retry;
        _sender.ReplyAs("transfer:error", ids, fields);
    }

    /// <summary>
    /// The complete request a transfer was started from, echoed on <c>transfer:started</c> so the
    /// frontend's Retry can replay it: the store only ever sees the started/progress/error
    /// stream, never the request, so it cannot rebuild one from a filename.
    /// </summary>
    private static object RetryDescriptor(string type, Dictionary<string, object?> payload)
        => new { type, payload };

    /// <summary>
    /// Get the session context for the given session ID, or the default local context.
    /// </summary>
    private ISessionContext GetContext(string? sessionId)
    {
        return _sessionContextManager.GetContextForSession(sessionId);
    }

    /// <summary>
    /// Probes a local file on the GUI machine. Returns (exists, sizeBytes, errorMessage).
    /// Transfer always reads/writes the local side from the GUI machine's own filesystem.
    /// </summary>
    private static Task<(bool Exists, long Size, string? Error)> ProbeLocalFileAsync(
        string path, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                return Task.FromResult((false, 0L, (string?)"Local file not found"));

            var info = new FileInfo(path);
            return Task.FromResult((true, info.Length, (string?)null));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] GetContext failed: {ex}");
            return Task.FromResult((false, 0L, (string?)ErrorSanitizer.ForClient(ex)));
        }
    }

    /// <summary>
    /// Writes bytes to a NEW file on the local GUI machine, taking the first free name from
    /// <paramref name="path"/> / "name (1)" / "name (2)" ... by creating it with
    /// <see cref="FileMode.CreateNew"/>, so a concurrent writer can never be handed the same
    /// name. Returns the path actually written; a partial file is removed on failure.
    /// </summary>
    internal static async Task<string> WriteUniqueLocalFileAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var (stream, candidate) = OpenUniqueLocalFile(path);
        try
        {
            await using (stream)
                await stream.WriteAsync(bytes, ct);
            return candidate;
        }
        catch
        {
            try { File.Delete(candidate); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Reserves the first free name (see <see cref="WriteUniqueLocalFileAsync"/>) and returns it open.</summary>
    private static (FileStream Stream, string Path) OpenUniqueLocalFile(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        for (var i = 0; ; i++)
        {
            var candidate = i == 0 ? path
                : i < 1000 ? Path.Combine(dir, $"{name} ({i}){ext}")
                : Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
            try
            {
                return (new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous), candidate);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // lost the race for this name (or it already existed) -- try the next
            }
        }
    }

    /// <summary>
    /// Ensures a directory exists on the local GUI machine.
    /// </summary>
    private static void EnsureDirectoryExists(string path)
    {
        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);
    }

    /// <summary>
    /// Resolves filename collisions by appending (1), (2), etc.
    /// </summary>
    internal static string ResolveCollision(string path)
    {
        if (!File.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }

        // Fallback with GUID suffix
        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    /// <summary>
    /// Extracts the filename from a remote (Linux/Unix) path.
    /// </summary>
    internal static string GetRemoteFileName(string remotePath)
    {
        // Handle both Windows and Unix path separators
        var lastSlash = remotePath.LastIndexOfAny(['/', '\\']);
        return lastSlash >= 0 ? remotePath[(lastSlash + 1)..] : remotePath;
    }

    /// <summary>
    /// Sanitizes a host label for use as a directory name.
    /// </summary>
    internal static string SanitizeHostLabel(string hostLabel)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new char[hostLabel.Length];
        for (var i = 0; i < hostLabel.Length; i++)
        {
            sanitized[i] = Array.IndexOf(invalid, hostLabel[i]) >= 0 ? '_' : hostLabel[i];
        }
        return new string(sanitized);
    }

    /// <summary>
    /// Checks for directory traversal patterns in the raw path.
    /// </summary>
    // Forwards to the single implementation. Kept as a member so existing call sites and
    // tests read unchanged; the guard itself lives in PathSafety.
    internal static bool PathContainsTraversal(string path)
        => PathSafety.PathContainsTraversal(path);
}
