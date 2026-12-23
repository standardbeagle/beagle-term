using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// <c>paste.file*</c>: a FILE of any type attached to a terminal — dropped or pasted on the desktop, chosen with the
/// phone's attach button — is written on THIS host, and the daemon answers with its path and the text to type at the
/// prompt. The same reasoning as <c>paste.saveImage</c>: the program in the terminal reads files from the host it
/// runs on, so the file goes there and the terminal gets its path.
///
/// <para>
/// In chunks, because nothing on the way may hold a large file as one message: a paired phone's frames are bounded
/// (the web host's <c>DeviceSocketHub.MaxInboundBytes</c>) and a single 50 MB base64 frame would be a cheap way to
/// make every hop allocate it whole. The size is declared up front and capped at
/// <see cref="FileRpcHandler.MaxFileBytes"/>, each chunk is at most <see cref="MaxChunkBytes"/> and must start exactly
/// where the bytes so far end, and the file takes its name only when every declared byte arrived.
/// </para>
/// <para>
/// Every file gets a directory of its own (<c>pasted-files/&lt;stamp&gt;-&lt;random&gt;/&lt;name&gt;</c>), so its
/// name is kept — a program reading <c>report.pdf</c> is told it is a PDF — and two attachments with the same name
/// never meet. The name is reduced to a safe file name here (<see cref="SafeName"/>): no separators, no leading dot,
/// nothing a shell would read as syntax. At most <see cref="MaxPendingUploads"/> uploads are open at once; one left
/// idle for <see cref="PendingIdle"/> is removed, and attached files are kept for <see cref="Retention"/>, like
/// pasted images.
/// </para>
/// </summary>
internal sealed partial class PasteRpcHandler
{
    /// <summary>The most bytes one <c>paste.fileAppend</c> may carry, decoded.</summary>
    internal const int MaxChunkBytes = 192 * 1024;

    /// <summary>Uploads open at once on this daemon; past it a begin is refused (busy).</summary>
    internal const int MaxPendingUploads = 16;

    /// <summary>An upload nobody has added to for this long is abandoned and removed.</summary>
    internal static readonly TimeSpan PendingIdle = TimeSpan.FromMinutes(10);

    /// <summary>The longest file name kept (in UTF-16 chars, extension included).</summary>
    internal const int MaxNameChars = 96;

    // Public (allowlisted) messages.
    internal const string TooLargeMessage = "The file is larger than the 50 MB limit";
    internal const string UnknownUploadMessage = "That upload is not open on this host (it finished, was cancelled or timed out)";
    internal const string BusyMessage = "Too many files are being attached on this host; try again";
    internal const string OutOfStepMessage = "The upload's chunks arrived out of order";
    internal const string IncompleteMessage = "The upload did not receive every byte";

    private sealed class PendingUpload
    {
        public required string Id { get; init; }
        public required string Directory { get; init; }
        public required string PartPath { get; init; }
        public required string Name { get; init; }
        public required long Size { get; init; }
        public long Received { get; set; }
        public DateTimeOffset Touched { get; set; }
        public bool Busy { get; set; }
    }

    private async Task HandleFileBegin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var size = request.GetParam("size") is { ValueKind: System.Text.Json.JsonValueKind.Number } s && s.TryGetInt64(out var n) ? n : -1;
        if (size < 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'size' parameter", ct);
            return;
        }
        if (size > FileRpcHandler.MaxFileBytes)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, TooLargeMessage, new { code = "too-large" }, ct);
            return;
        }
        var name = SafeName(request.GetStringParam("name"));
        try
        {
            var upload = Begin(name, size);
            if (upload is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, BusyMessage, new { code = "busy" }, ct);
                return;
            }
            // An empty file has nothing to append: it is finished at once.
            await client.WriteResponseAsync(request.Id, new { uploadId = upload, chunkBytes = MaxChunkBytes }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteFileMethods.Begin, ex, ct);
        }
    }

    private async Task HandleFileAppend(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("uploadId");
        var data = request.GetStringParam("data");
        var offset = request.GetParam("offset") is { ValueKind: System.Text.Json.JsonValueKind.Number } o && o.TryGetInt64(out var off) ? off : -1;
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(data) || offset < 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'uploadId', 'offset' or 'data' parameter", ct);
            return;
        }
        // Bound BEFORE decoding, from the length alone (security requirement 2).
        if (!FileRpcHandler.Base64FitsCap(data, MaxChunkBytes))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, $"A chunk may carry at most {MaxChunkBytes / 1024} KB", ct);
            return;
        }
        var bytes = new byte[data.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(data, bytes, out var length) || length == 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "The chunk is not valid base64", ct);
            return;
        }

        var (upload, refusal) = Claim(id, offset, length);
        if (upload is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, refusal!.Value.Message, new { code = refusal.Value.Code }, ct);
            return;
        }
        try
        {
            await using (var stream = new FileStream(upload.PartPath, FileMode.Append, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await stream.WriteAsync(bytes.AsMemory(0, length), ct);
            lock (_uploadsLock)
            {
                upload.Received = upload.Received + length; // a byte count, not an event (the += lint cannot tell)
                upload.Touched = _time.GetUtcNow();
                upload.Busy = false;
            }
            await client.WriteResponseAsync(request.Id, new { uploadId = id, received = upload.Received }, ct);
        }
        catch (Exception ex)
        {
            // A write that failed part-way leaves the file in an unknown state: the upload is over.
            Discard(upload);
            if (ex is OperationCanceledException) return;
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteFileMethods.Append, ex, ct);
        }
    }

    private async Task HandleFileEnd(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("uploadId");
        PendingUpload? upload;
        lock (_uploadsLock)
        {
            if (id is null || !_uploads.TryGetValue(id, out upload) || upload.Busy) upload = null;
            else if (upload.Received != upload.Size) upload = null;
            else _uploads.Remove(id);
        }
        if (upload is null)
        {
            var known = id is not null && IsOpen(id);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                known ? IncompleteMessage : UnknownUploadMessage, new { code = known ? "incomplete" : "unknown-upload" }, ct);
            return;
        }
        try
        {
            var final = Path.Combine(upload.Directory, upload.Name);
            // The folder is this upload's own, so a refusal is a scanner on the file just written, not a taken name.
            SharedFile.Retry(() => { File.Move(upload.PartPath, final, overwrite: false); return true; }, renameOrDelete: true);
            var path = Path.GetFullPath(final);
            await client.WriteResponseAsync(request.Id, new SavedFileResponse(path, upload.Size, InsertText(path), upload.Name), ct);
        }
        catch (Exception ex)
        {
            Discard(upload);
            if (ex is OperationCanceledException) return;
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteFileMethods.End, ex, ct);
        }
    }

    private async Task HandleFileAbort(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("uploadId");
        PendingUpload? upload = null;
        lock (_uploadsLock)
            if (id is not null && _uploads.Remove(id, out var u)) upload = u;
        if (upload is not null) Discard(upload);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { uploadId = id, aborted = upload is not null }, ct);
    }

    /// <summary>Opens an upload of <paramref name="size"/> bytes under <paramref name="name"/>; null when too many are open.</summary>
    internal string? Begin(string name, long size)
    {
        BeagleTerm.Utilities.PrivateDirectory.Ensure(_filesDirectory);
        PruneFiles();
        lock (_uploadsLock)
        {
            if (_uploads.Count >= MaxPendingUploads) return null;
        }
        var now = _time.GetLocalNow();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var dir = Path.Combine(_filesDirectory, $"{now:yyyyMMdd-HHmmss}-{id[..8]}");
        Directory.CreateDirectory(dir);
        var part = Path.Combine(dir, ".upload.part");
        using (new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var upload = new PendingUpload { Id = id, Directory = dir, PartPath = part, Name = name, Size = size, Touched = _time.GetUtcNow() };
        lock (_uploadsLock)
        {
            if (_uploads.Count >= MaxPendingUploads)
            {
                TryDelete(dir);
                return null;
            }
            _uploads[id] = upload;
        }
        return id;
    }

    private (PendingUpload? Upload, (string Message, string Code)? Refusal) Claim(string id, long offset, int length)
    {
        lock (_uploadsLock)
        {
            if (!_uploads.TryGetValue(id, out var upload)) return (null, (UnknownUploadMessage, "unknown-upload"));
            if (upload.Busy || offset != upload.Received) return (null, (OutOfStepMessage, "out-of-step"));
            if (upload.Received + length > upload.Size) return (null, (TooLargeMessage, "too-large"));
            upload.Busy = true;
            return (upload, null);
        }
    }

    private bool IsOpen(string id)
    {
        lock (_uploadsLock) return _uploads.ContainsKey(id);
    }

    /// <summary>Uploads open now (tests).</summary>
    internal int OpenUploads
    {
        get { lock (_uploadsLock) return _uploads.Count; }
    }

    private void Discard(PendingUpload upload)
    {
        lock (_uploadsLock) _uploads.Remove(upload.Id);
        TryDelete(upload.Directory);
    }

    /// <summary>
    /// Removes abandoned uploads (idle past <see cref="PendingIdle"/>) and attached files older than
    /// <see cref="Retention"/>. Best effort: a file in use stays until the next begin.
    /// </summary>
    internal void PruneFiles()
    {
        var now = _time.GetUtcNow();
        List<PendingUpload> idle;
        lock (_uploadsLock)
        {
            idle = _uploads.Values.Where(u => !u.Busy && now - u.Touched > PendingIdle).ToList();
            foreach (var u in idle) _uploads.Remove(u.Id);
        }
        foreach (var u in idle) TryDelete(u.Directory);

        HashSet<string> open;
        lock (_uploadsLock) open = _uploads.Values.Select(u => u.Directory).ToHashSet(StringComparer.Ordinal);
        var cutoff = now.UtcDateTime - Retention;
        if (!Directory.Exists(_filesDirectory)) return;
        foreach (var dir in Directory.EnumerateDirectories(_filesDirectory))
        {
            if (open.Contains(dir)) continue;
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff) TryDelete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The name an attached file is stored under: the last segment of what the client said (either separator), every
    /// character that is not a letter, a digit, <c>.</c>, <c>_</c> or <c>-</c> made <c>_</c> (so the path is one word
    /// to every shell), no leading dots (never hidden, never <c>..</c>), at most <see cref="MaxNameChars"/> long with
    /// its extension kept. <c>file</c> when nothing is left.
    /// </summary>
    internal static string SafeName(string? name)
    {
        var last = (name ?? "").Replace('\\', '/').Split('/').LastOrDefault() ?? "";
        var sb = new StringBuilder(last.Length);
        foreach (var rune in last.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '_' or '-') sb.Append(rune.ToString());
            else sb.Append('_');
        }
        var safe = sb.ToString().TrimStart('.');
        if (safe.Length > MaxNameChars)
        {
            var ext = Path.GetExtension(safe);
            if (ext.Length is 0 or > 16) ext = "";
            var stem = safe[..(MaxNameChars - ext.Length)];
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1];   // never split a surrogate pair
            safe = stem + ext;
        }
        return safe.Trim('_').Length == 0 ? "file" : safe;
    }

    /// <summary>
    /// The path as it is typed at a prompt on this host: bare when every character is one no shell reads as syntax,
    /// else quoted — single quotes on Unix (a <c>'</c> inside closed, escaped and reopened), double quotes on Windows
    /// (a Windows path cannot hold a <c>"</c>). The host decides, because it knows its own dialect; a client inserts
    /// what it is given.
    /// </summary>
    internal static string InsertText(string path, bool? windows = null)
    {
        if (path.All(IsPlain)) return path;
        return windows ?? OperatingSystem.IsWindows()
            ? $"\"{path}\""
            : "'" + path.Replace("'", "'\\''") + "'";

        bool IsPlain(char c) => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or '+' or ':' or ',' or '@' or '%'
            || ((windows ?? OperatingSystem.IsWindows()) && c == '\\');
    }
}
