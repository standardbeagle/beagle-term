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
        register("transfer:cancel", p => { HandleCancel(p); return Task.CompletedTask; });
    }

    private async Task HandleDownload(JsonElement payload)
    {
        var path = payload.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
        var localPath = payload.TryGetProperty("localPath", out var lpEl) ? lpEl.GetString() : null;
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        if (string.IsNullOrWhiteSpace(path))
        {
            _sender.Send("transfer:error", new { transferId = (string?)null, error = "path is required" });
            return;
        }

        if (PathContainsTraversal(path))
        {
            _sender.Send("transfer:error", new { transferId = (string?)null, error = "path contains invalid traversal sequence" });
            return;
        }

        var transferId = Guid.NewGuid().ToString("N");
        var cts = new CancellationTokenSource();
        _activeTransfers[transferId] = cts;

        try
        {
            var context = _contextResolver(sessionId);
            var hostLabel = context.Host ?? "remote";
            await DownloadViaSessionBridge(transferId, path, localPath, hostLabel, context, cts.Token);
        }
        catch (OperationCanceledException)
        {
            _sender.Send("transfer:error", new { transferId, error = "Transfer cancelled", fileName = Path.GetFileName(path) });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] HandleDownload failed: {ex}");
            _sender.Send("transfer:error", new { transferId, error = ErrorSanitizer.ForClient(ex), fileName = Path.GetFileName(path) });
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
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        if (string.IsNullOrWhiteSpace(localPath))
        {
            _sender.Send("transfer:error", new { transferId = (string?)null, error = "localPath is required" });
            return;
        }

        if (PathContainsTraversal(localPath))
        {
            _sender.Send("transfer:error", new { transferId = (string?)null, error = "localPath contains invalid traversal sequence" });
            return;
        }

        var transferId = Guid.NewGuid().ToString("N");
        var cts = new CancellationTokenSource();
        _activeTransfers[transferId] = cts;

        try
        {
            // Upload source is always the local GUI machine -- probe locally
            var (sourceExists, _, sourceError) = await ProbeLocalFileAsync(localPath, cts.Token);
            if (!sourceExists)
            {
                _sender.Send("transfer:error", new { transferId, error = sourceError ?? "Local file not found", fileName = Path.GetFileName(localPath) });
                return;
            }

            var context = _contextResolver(sessionId);
            await UploadViaSessionBridge(transferId, localPath, remotePath, context, cts.Token);
        }
        catch (OperationCanceledException)
        {
            _sender.Send("transfer:error", new { transferId, error = "Transfer cancelled", fileName = Path.GetFileName(localPath) });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[TransferMessageHandler] HandleUpload failed: {ex}");
            _sender.Send("transfer:error", new { transferId, error = ErrorSanitizer.ForClient(ex), fileName = Path.GetFileName(localPath) });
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
    private async Task DownloadViaSessionBridge(string transferId, string remotePath,
        string? localPath, string hostLabel, ISessionContext context, CancellationToken ct)
    {
        var fileName = GetRemoteFileName(remotePath);
        var destDir = localPath ?? Path.Combine(DefaultTransferDir, SanitizeHostLabel(hostLabel));

        EnsureDirectoryExists(destDir);
        var destPath = ResolveCollision(Path.Combine(destDir, fileName));

        _sender.Send("transfer:started", new
        {
            transferId, operation = "download", fileName, totalBytes = (long?)null
        });

        var sw = Stopwatch.StartNew();
        var (content, _, error) = await context.ReadFileAsync(remotePath, null, ct);

        if (error is not null)
        {
            _sender.Send("transfer:error", new { transferId, error, fileName });
            return;
        }

        ct.ThrowIfCancellationRequested();

        var bytes = System.Text.Encoding.UTF8.GetBytes(content ?? "");
        await WriteLocalBytesAsync(destPath, bytes, ct);
        sw.Stop();

        _sender.Send("transfer:progress", new
        {
            transferId, bytesTransferred = (long)bytes.Length,
            totalBytes = (long)bytes.Length, fileName
        });

        _sender.Send("transfer:complete", new
        {
            transferId, filesTransferred = 1, totalSize = (long)bytes.Length,
            duration = sw.ElapsedMilliseconds, localPath = destPath
        });
    }

    /// <summary>
    /// Uploads a local file to a remote host via the session bridge RPC.
    /// </summary>
    private async Task UploadViaSessionBridge(string transferId, string localPath,
        string? remotePath, ISessionContext context, CancellationToken ct)
    {
        var fileName = Path.GetFileName(localPath);
        var (_, totalBytes, _) = await ProbeLocalFileAsync(localPath, ct);

        _sender.Send("transfer:started", new
        {
            transferId, operation = "upload", fileName, totalBytes
        });

        var sw = Stopwatch.StartNew();
        var content = await ReadLocalTextAsync(localPath, ct);

        ct.ThrowIfCancellationRequested();

        var targetPath = remotePath ?? fileName;
        var (success, resolvedPath, error) = await context.WriteFileAsync(targetPath, null, content, ct);
        sw.Stop();

        if (error is not null)
        {
            _sender.Send("transfer:error", new { transferId, error, fileName });
            return;
        }

        _sender.Send("transfer:progress", new
        {
            transferId, bytesTransferred = totalBytes,
            totalBytes, fileName
        });

        _sender.Send("transfer:complete", new
        {
            transferId, filesTransferred = 1, totalSize = totalBytes,
            duration = sw.ElapsedMilliseconds, localPath = resolvedPath ?? targetPath
        });
    }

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
    /// Reads a text file from the local GUI machine's filesystem.
    /// </summary>
    private static Task<string> ReadLocalTextAsync(string path, CancellationToken ct)
        => File.ReadAllTextAsync(path, ct);

    /// <summary>
    /// Writes bytes to a file on the local GUI machine's filesystem.
    /// </summary>
    private static Task WriteLocalBytesAsync(string path, byte[] bytes, CancellationToken ct)
        => File.WriteAllBytesAsync(path, bytes, ct);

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
