using BeagleTerm.Core.Utilities;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all file.* RPC methods: stat, read, write, serve.
/// </summary>
internal sealed partial class FileRpcHandler : RpcHandlerBase
{
    /// <summary>
    /// Upper bound on the bytes any single file.* call will materialize. The daemon runs with the
    /// connecting user's uid and serves an authenticated client over a forwarded socket, so an
    /// unbounded read is a trivial way to OOM the daemon (and with it every live PTY session) by
    /// naming a large file — /var/log/journal, a core dump, /proc/kcore. Applies uniformly to
    /// read, write and serve so no path is left as the cheap way in.
    /// </summary>
    internal const long MaxFileBytes = 50L * 1024 * 1024; // 50 MB

    /// <summary>
    /// Whether base64 text can decode to at most <paramref name="maxBytes"/>, judged from its
    /// length alone — BEFORE the decode allocates the bytes (security requirement 2). The exact
    /// size is still checked after decoding; this bounds what a decode can cost.
    /// </summary>
    internal static bool Base64FitsCap(string base64, long maxBytes) =>
        base64.Length <= 4 * ((maxBytes + 2) / 3);

    /// <summary>
    /// How much <c>file.read</c> takes from a file that reports no length. Linux pseudo-files
    /// (<c>/proc</c>, <c>/sys</c>) are small and report 0; a device like <c>/dev/zero</c> never
    /// ends, so this must stay modest. Past it the read is reported <c>truncated</c>.
    /// </summary>
    internal const long UnsizedReadBytes = 1024 * 1024; // 1 MB

    /// <summary>
    /// Ceiling on the memory all in-flight <c>file.read</c> / <c>file.serve</c> calls may hold at
    /// once, estimated per call from the file's size (see <see cref="ServeCostFactor"/>). The
    /// per-call cap alone is not a memory bound: file.* is unordered, so a client can run many at
    /// once, and one 50 MB serve holds the bytes, their base64 and the serialized reply — roughly
    /// 6x the file in managed memory. A call that would exceed the budget WAITS for room
    /// (cancellable, bounded by <see cref="BudgetWait"/>) rather than allocating past it.
    /// </summary>
    internal const long DefaultInFlightBudgetBytes = 256L * 1024 * 1024;

    /// <summary>Peak managed bytes per file byte for file.serve: bytes + base64 (UTF-16) + reply text.</summary>
    internal const int ServeCostFactor = 6;

    /// <summary>Peak managed bytes per file byte for file.read: bytes + decoded string + reply text.</summary>
    internal const int ReadCostFactor = 5;

    /// <summary>Public (allowlisted) message when a call could not get budget in time.</summary>
    internal const string BusyMessage = "File transfer capacity reached; try again";

    /// <summary>
    /// Public (allowlisted) message for a path that names a FIFO, socket, device or directory.
    /// </summary>
    internal const string NotRegularFileMessage = "Not a regular file";

    /// <summary>
    /// Whether <paramref name="resolved"/> is something read/serve/write may open. Checked by
    /// <c>stat</c> WITHOUT opening (see <see cref="HostFileClassifier"/>), before any
    /// budget is charged: <c>File.Exists</c> is true for a FIFO, <c>open(2)</c> on one blocks until
    /// a writer appears, and its zero length was charged the full cap — so one <c>mkfifo</c>'d path
    /// parked a call forever with the lease held, and every later file.read/serve from every client
    /// answered busy until the daemon restarted. A character device (<c>/dev/zero</c>) is refused
    /// for the same reason: some block on open, and none is a file anyone is viewing.
    /// </summary>
    private static bool IsRegularFile(string resolved)
        => HostFileClassifier.Classify(resolved) == HostFileKind.Regular;

    internal static readonly TimeSpan DefaultBudgetWait = TimeSpan.FromSeconds(30);

    private readonly ByteBudget _budget;
    internal TimeSpan BudgetWait { get; }

    /// <summary>
    /// Test seam: awaited with the resolved path immediately before the bytes are written, so a
    /// test can hold a <c>file.write</c> in flight and drop the client mid-write. Production
    /// leaves this null.
    /// </summary>
    internal Func<string, Task>? BeforeWriteForTest { get; set; }

    /// <summary>Test seam: called with the path and "opened" before a slice is read, and "read" after.</summary>
    internal Func<string, string, Task>? DuringSliceForTest { get; set; }

    /// <summary>
    /// Test seam: awaited inside a conditional <c>file.write</c> after the replacement is written to
    /// its temp file and immediately before the precondition is re-verified for the rename, so a
    /// test can change the file in exactly the window the first check cannot see.
    /// </summary>
    internal Func<string, Task>? BeforeReplaceForTest { get; set; }

    /// <summary>
    /// The live working directory of a session manager this daemon holds, by id; null when it
    /// holds no such manager. The daemon is the one place that knows where a session is
    /// (<c>SessionManagerInstance.Cwd</c>, refreshed after every command), so a relative path a
    /// client names alongside its <c>sessionManagerId</c> is resolved HERE, against that, rather
    /// than against a copy each GUI feature kept of its own.
    /// </summary>
    private readonly Func<string, string?>? _managerCwd;

    /// <summary>Public (allowlisted) message for a <c>sessionManagerId</c> this daemon does not hold.</summary>
    internal const string SessionGoneMessage = "The session is no longer available";

    /// <summary>Public (allowlisted) message for a session whose working directory is not known yet.</summary>
    internal const string CwdUnknownMessage = "The session's working directory is not known yet";

    public FileRpcHandler() : this(null, null) { }

    /// <param name="managerCwd">Looks up a held session manager's live cwd (see <see cref="_managerCwd"/>).</param>
    public FileRpcHandler(Func<string, string?> managerCwd) : this(null, null, managerCwd) { }

    /// <param name="budget">Shared in-flight budget; null for a private one of the default size.</param>
    /// <param name="budgetWait">How long a call waits for budget before answering busy.</param>
    /// <param name="managerCwd">Looks up a held session manager's live cwd; null resolves no manager.</param>
    internal FileRpcHandler(ByteBudget? budget, TimeSpan? budgetWait, Func<string, string?>? managerCwd = null)
    {
        _budget = budget ?? new ByteBudget(DefaultInFlightBudgetBytes);
        BudgetWait = budgetWait ?? DefaultBudgetWait;
        _managerCwd = managerCwd;
        Register("file.stat", RpcWork.Plumbing, HandleFileStat);
        Register("file.read", RpcWork.Plumbing, HandleFileRead);
        Register("file.write", RpcWork.Plumbing, HandleFileWrite);
        Register(CompleteMethod, RpcWork.Plumbing, HandleFileComplete);
        Register("file.serve", RpcWork.Plumbing, HandleFileServe);
        Register("file.place", RpcWork.Plumbing, HandleFilePlace);
        Register("file.placeTree", RpcWork.Plumbing, HandleFilePlaceTree);
    }

    /// <summary>
    /// Describes a path without transferring its content: existence, byte length, and whether it is
    /// a directory. Callers that only need "does this exist and how big is it" must use this rather
    /// than reading the file and measuring the result.
    /// </summary>
    private async Task HandleFileStat(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRequestPath(request, path);

            // `path` is the absolute path an existing file resolved to on this host: the caller learns
            // the canonical path from the host instead of computing one, and addresses every later
            // request (serve, read) by it, so a later `cd` cannot move what it is looking at.
            //
            // A link is described by its TARGET (FollowedLink): a symlinked video is the video's size,
            // not the 64 bytes of link text lstat reports, and a ranged serve sized from this answer
            // must match the bytes a read of the path returns. `path` stays the link's own path.
            var followed = FollowedLink.Inspect(resolved);
            if (followed.IsDirectory)
            {
                await client.WriteResponseAsync(request.Id,
                    new { exists = true, isDirectory = true, size = 0L, path = resolved, isLink = followed.IsLink },
                    cancellationToken);
                return;
            }

            // A miss does not say where it looked — the same rule file.serve keeps for its not-found
            // error: for a relative request that would hand back the session's cwd for any probe. A
            // link that leads nowhere is a miss too, flagged so the caller can say "broken link".
            if (followed.Broken || !File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    followed.Broken
                        ? new { exists = false, isDirectory = false, size = 0L, brokenLink = true }
                        : (object)new { exists = false, isDirectory = false, size = 0L },
                    cancellationToken);
                return;
            }

            await client.WriteResponseAsync(request.Id,
                new { exists = true, isDirectory = false, size = followed.Length, path = resolved, isLink = followed.IsLink },
                cancellationToken);
        }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.stat", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileRead(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        // Optional caller-supplied ceiling (a viewer asking for a preview). Never widens the
        // handler's own cap — the smaller of the two wins.
        var requested = GetLongParam(request, "maxBytes");
        var limit = requested is > 0 ? Math.Min(requested.Value, MaxFileBytes) : MaxFileBytes;

        try
        {
            var resolved = ResolveRequestPath(request, path);

            if (!File.Exists(resolved))
            {
                // A new file: its identity is pinned like any other (B03), its baseline is "nothing
                // here" so a save that finds one created meanwhile conflicts instead of replacing it
                // (B04), and it will be written as UTF-8 with the host's line ending.
                await client.WriteResponseAsync(request.Id,
                    new
                    {
                        content = "", isNew = true, size = 0L, truncated = false,
                        path = resolved, version = FileVersions.Absent,
                        textEncoding = FileTextEncodings.Utf8, newline = FileTextCodec.HostDefaultNewline,
                        mixedNewlines = false, editable = true, unsupportedReason = (string?)null,
                    },
                    cancellationToken);
                return;
            }

            if (!IsRegularFile(resolved))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    NotRegularFileMessage, cancellationToken);
                return;
            }

            // The target's length when `resolved` is a link (FollowedLink): lstat's would be the link text.
            var size = FollowedLink.LengthOf(resolved);

            // No caller ceiling and the file is over the hard cap: refuse outright rather than
            // silently handing back a truncated file the caller may write back over the original.
            if (requested is null && size > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit ({size} bytes)",
                    cancellationToken);
                return;
            }

            // Held until the reply has been written: the decoded string lives until then.
            // ReadBoundedAsync reads a sized file up to its reported length, and an unsized one
            // (a /proc file, a device) up to UnsizedReadBytes — so that is what it is charged.
            var charged = size > 0 ? Math.Min(size, limit) : Math.Min(UnsizedReadBytes, limit);
            using var lease = await _budget.AcquireAsync(
                ReadCostFactor * charged, BudgetWait, cancellationToken);
            if (lease is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    BusyMessage, cancellationToken);
                return;
            }

            var (buffer, length, truncated) = await ReadBoundedBytesAsync(resolved, limit, cancellationToken);

            // A prefix is a preview: it can be decoded for display, but it is not a file anyone may
            // save back, so it gets no version and is never editable. A whole file is classified
            // strictly — see FileTextCodec — and versioned by its content.
            if (truncated)
            {
                await client.WriteResponseAsync(request.Id,
                    new
                    {
                        content = FileTextCodec.DecodePrefix(buffer.AsSpan(0, length)), isNew = false, size,
                        truncated, path = resolved, version = (string?)null,
                        // Still the daemon's call, not the viewer's: a prefix full of NULs is a binary file.
                        editable = false, unsupportedReason = FileTextCodec.PrefixUnsupportedReason(buffer.AsSpan(0, length)),
                    },
                    cancellationToken);
                return;
            }

            var decoded = FileTextCodec.Decode(buffer.AsSpan(0, length));
            await client.WriteResponseAsync(request.Id,
                new
                {
                    content = decoded.Text, isNew = false, size, truncated,
                    // The resolved absolute path IS the file's identity on this host: the editor
                    // saves to it, never to the relative spelling re-resolved against whatever the
                    // session's cwd has become since (B03).
                    path = resolved,
                    version = FileTextCodec.VersionOf(buffer.AsSpan(0, length)),
                    textEncoding = decoded.Encoding, newline = decoded.Newline,
                    mixedNewlines = decoded.MixedNewlines,
                    editable = decoded.Editable, unsupportedReason = decoded.UnsupportedReason,
                },
                cancellationToken);
        }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.read", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileWrite(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var content = request.GetStringParam("content");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        if (content is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'content' parameter", cancellationToken);
            return;
        }

        // `encoding` is how `content` travels (text, or base64 bytes). `textEncoding` / `newline` are
        // how text is to be stored — the representation file.read reported, so a save reproduces
        // it (B09). Absent, text is stored as UTF-8 exactly as sent, as it always was.
        var encoding = request.GetStringParam("encoding") ?? "utf8";
        if (encoding is not ("utf8" or "base64"))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Unsupported file encoding", cancellationToken);
            return;
        }

        var textEncoding = request.GetStringParam("textEncoding") ?? FileTextEncodings.Utf8;
        var newline = request.GetStringParam("newline");
        if (encoding == "utf8" && (!FileTextEncodings.IsSupported(textEncoding)
            || (newline is not null && !FileNewlines.IsSupported(newline))))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Unsupported text encoding", cancellationToken);
            return;
        }

        // Conditional write (B04): replace the file only if it is still the version the caller's
        // buffer was based on. Absent, the write is unconditional — uploads and other callers that
        // mean "put these bytes here" are unchanged.
        var expectedVersion = request.GetStringParam("expectedVersion");

        // Every supported text encoding spends at least one byte per UTF-16 char, so this bounds
        // the result before anything is allocated; the exact size is checked after encoding.
        if (encoding == "base64" ? !Base64FitsCap(content, MaxFileBytes)
            : content.Length > MaxFileBytes)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Content exceeds the {MaxFileBytes / (1024 * 1024)} MB limit", cancellationToken);
            return;
        }

        try
        {
            byte[] bytes;
            try { bytes = encoding == "base64" ? Convert.FromBase64String(content) : FileTextCodec.Encode(content, textEncoding, newline); }
            catch (FormatException)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Invalid base64 content", cancellationToken);
                return;
            }
            if (bytes.LongLength > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Content exceeds the {MaxFileBytes / (1024 * 1024)} MB limit", cancellationToken);
                return;
            }
            var resolved = ResolveRequestPath(request, path);

            // Something already there that is not a regular file (a FIFO, a device, a directory)
            // is refused rather than replaced: the atomic rename would swap a regular file in for
            // it. Nothing there at all is a new file, as before.
            if (HostFileClassifier.Classify(resolved) == HostFileKind.Other)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    NotRegularFileMessage, cancellationToken);
                return;
            }

            // Check-and-replace is serialized per path across every client of this daemon (two
            // editors, two GUIs), so of two saves based on the same version exactly one lands and
            // the other is told it conflicts. See FileWriteLocks for what this does not cover.
            using var gate = await FileWriteLocks.AcquireAsync(resolved, cancellationToken);

            if (expectedVersion is not null)
            {
                var current = await FileTextCodec.CurrentVersionAsync(resolved, MaxFileBytes, cancellationToken);
                if (current != expectedVersion)
                {
                    await WriteConflictAsync(client, request, resolved, expectedVersion, current, cancellationToken);
                    return;
                }
            }

            var directory = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            if (BeforeWriteForTest is { } beforeWrite) await beforeWrite(resolved);

            // Re-verified once more after the temp file is complete, immediately before the rename:
            // the first check ran before the (possibly large, possibly slow) write, and a process
            // that does not go through this daemon — an agent's shell, an external editor — is not
            // held off by the lock. What remains is the gap between this hash and the rename itself.
            Func<CancellationToken, Task>? reverify = expectedVersion is null ? null : async ct =>
            {
                if (BeforeReplaceForTest is { } beforeReplace) await beforeReplace(resolved);
                var now = await FileTextCodec.CurrentVersionAsync(resolved, MaxFileBytes, ct);
                if (now != expectedVersion) throw new WriteConflictException(now);
            };

            try
            {
                await AtomicFile.WriteAsync(resolved,
                    async (stream, ct) => await stream.WriteAsync(bytes, ct), reverify, cancellationToken);
            }
            catch (WriteConflictException conflict)
            {
                await WriteConflictAsync(client, request, resolved, expectedVersion!, conflict.CurrentVersion,
                    cancellationToken);
                return;
            }

            await client.WriteResponseAsync(request.Id,
                new { success = true, path = resolved, version = FileTextCodec.VersionOf(bytes) },
                cancellationToken);
        }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.write", ex,
                cancellationToken);
        }
    }

    /// <summary>
    /// A typed "not written" answer, deliberately a RESULT rather than an error: the caller's draft
    /// is intact and it has choices to offer (reload, compare, save as, overwrite), which an
    /// allowlisted error string could not carry.
    /// </summary>
    private static Task WriteConflictAsync(ServerClient client, JsonRpcRequest request, string resolved,
        string expected, string current, CancellationToken cancellationToken)
    {
        var reason = current == FileVersions.Absent ? FileConflictReasons.Deleted
            : expected == FileVersions.Absent ? FileConflictReasons.Exists
            : FileConflictReasons.Modified;
        return client.WriteResponseAsync(request.Id,
            new
            {
                success = false, path = resolved,
                conflict = new
                {
                    reason,
                    // An oversize token is internal; the caller only needs "not what you had".
                    currentVersion = current == FileVersions.Absent
                        || current.StartsWith("sha256:", StringComparison.Ordinal) ? current : null,
                },
            },
            cancellationToken);
    }

    private sealed class WriteConflictException(string currentVersion) : Exception("write precondition failed")
    {
        public string CurrentVersion { get; } = currentVersion;
    }

    private async Task HandleFileServe(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRequestPath(request, path);

            // File.Exists follows a link on Unix but not on Windows, where a link to nothing
            // "exists" and the length lookup below then throws. A broken link is a miss on both.
            if (FollowedLink.Inspect(resolved).Broken || !File.Exists(resolved))
            {
                // Echo what the caller sent, never the resolved absolute path: for a relative
                // request that would disclose the session's cwd / $HOME layout.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File not found: {path}", cancellationToken);
                return;
            }

            if (!IsRegularFile(resolved))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    NotRegularFileMessage, cancellationToken);
                return;
            }

            // The target's length when `resolved` is a link: every Content-Range and cap below is
            // measured against the bytes a read returns, which open(2) takes from the target.
            var length = FollowedLink.LengthOf(resolved);

            // A ranged serve is how a viewer streams a file bigger than the whole-file cap: media
            // elements ask for the bytes they are about to play, never the entire file.
            if (GetLongParam(request, "length") is { } rangeLength)
            {
                await ServeRangeAsync(client, request, resolved, length, GetLongParam(request, "offset") ?? 0,
                    rangeLength, cancellationToken);
                return;
            }

            if (length > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit ({length} bytes)",
                    cancellationToken);
                return;
            }

            // Held until the reply has been written: the bytes, their base64 and the serialized
            // reply all live until then.
            using var lease = await _budget.AcquireAsync(
                ServeCostFactor * ChargedBytes(length, MaxFileBytes), BudgetWait, cancellationToken);
            if (lease is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    BusyMessage, cancellationToken);
                return;
            }

            await using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite, 64 * 1024, useAsync: true);
            var bytes = await ReadBytesBoundedAsync(stream, (int)MaxFileBytes, cancellationToken);
            if (bytes is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit", cancellationToken);
                return;
            }
            var mimeType = MimeTypeResolver.GetMimeType(resolved);

            await client.WriteResponseAsync(request.Id,
                new { content = Convert.ToBase64String(bytes), mimeType, size = bytes.LongLength },
                cancellationToken);
        }
        catch (SessionPathException gone)
        {
            await WriteSessionPathErrorAsync(client, request, gone, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.serve", ex,
                cancellationToken);
        }
    }

    /// <summary>Most bytes one ranged <c>file.serve</c> returns. The caller asks again for the rest.</summary>
    internal const long MaxRangeBytes = 8L * 1024 * 1024;

    /// <summary>Public (allowlisted) message for a range that starts at or past the end of the file.</summary>
    internal const string RangeNotSatisfiableMessage = "Range not satisfiable";

    /// <summary>
    /// <c>file.serve</c> with <c>offset</c> and <c>length</c>: one slice of a file, at most
    /// <see cref="MaxRangeBytes"/>, with no limit on the file's own size. The reply carries the slice
    /// (<c>content</c>, <c>size</c> = its length), where it starts (<c>offset</c>) and the file's
    /// whole length (<c>totalSize</c>) so the caller can build a <c>Content-Range</c>. Only the slice
    /// is charged to the budget.
    /// <para>
    /// A download is many of these, so the reply also says which file the slice came from
    /// (<c>version</c>, <see cref="VersionOf"/>) and whether that file changed while the slice was read
    /// (<c>changed</c>): a caller that joins slices compares them and never saves a mix of two files.
    /// <c>identity</c> (<see cref="OpenFileIdentity"/>, null where unknown) and <c>grew</c> (it changed by getting longer) let it
    /// keep a file that is only being added to, such as a live log.
    /// Length, version and bytes all come from the one open handle, never from the path again.
    /// </para>
    /// </summary>
    private async Task ServeRangeAsync(ServerClient client, JsonRpcRequest request, string resolved,
        long total, long offset, long length, CancellationToken cancellationToken)
    {
        if (offset < 0 || length <= 0 || (offset >= total && total > 0) || (total == 0 && offset > 0))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                RangeNotSatisfiableMessage, new { code = RangeCode }, cancellationToken);
            return;
        }

        var count = Math.Min(Math.Min(length, MaxRangeBytes), total - offset);
        using var lease = await _budget.AcquireAsync(ServeCostFactor * count, BudgetWait, cancellationToken);
        if (lease is null)
        {
            // Coded: a download that is part way through waits and asks again instead of failing.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, BusyMessage,
                new { code = BusyCode }, cancellationToken);
            return;
        }

        byte[] buffer;
        string version;
        string? identity;
        bool changed, grew;
        await using (var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, 64 * 1024, useAsync: true))
        {
            (total, version) = LookAt(stream);
            identity = OpenFileIdentity.Of(stream.SafeFileHandle);
            if (offset >= total && offset > 0)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    RangeNotSatisfiableMessage, new { code = RangeCode }, cancellationToken);
                return;
            }
            // Never more than was charged, also when the file grew since it was measured.
            buffer = new byte[Math.Min(count, total - offset)];
            stream.Seek(offset, SeekOrigin.Begin);
            if (DuringSliceForTest is { } opened) await opened(resolved, "opened");
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
                if (n == 0) break; // the file shrank under us: return what is there
                read += n;
            }
            var cutShort = read < buffer.Length;
            if (cutShort) Array.Resize(ref buffer, read);
            if (DuringSliceForTest is { } done) await done(resolved, "read");
            var now = LookAt(stream);
            // An append sets the write time a moment before the length: look again before calling it written to in place.
            for (var i = 0; i < 3 && now.Length == total && now.Version != version; i++)
            {
                await Task.Delay(5, cancellationToken);
                now = LookAt(stream);
            }
            changed = version != now.Version;
            // Read to its end before the length it had: it was cut, however long it is by now.
            grew = changed && !cutShort && now.Length > total;
            // What the file is after the read, so the next slice is compared with the longest it was seen.
            if (grew) (total, version) = now;
        }

        await client.WriteResponseAsync(request.Id,
            new
            {
                content = Convert.ToBase64String(buffer),
                mimeType = MimeTypeResolver.GetMimeType(resolved),
                size = (long)buffer.Length,
                offset,
                totalSize = total,
                version,
                changed,
                identity,
                grew,
            }, cancellationToken);
    }

    /// <summary><c>data.code</c> of a refusal that only means "not now" (<see cref="BusyMessage"/>).</summary>
    internal const string BusyCode = "busy";

    /// <summary><c>data.code</c> of <see cref="RangeNotSatisfiableMessage"/>: the file ends before the slice asked for.</summary>
    internal const string RangeCode = "range";

    /// <summary>
    /// Which file, in which state, an open handle reads: length, last write and creation time. Creation time is what
    /// tells a file replaced by another of the same length and write time (<c>cp -p</c>, a restored backup) apart.
    /// </summary>
    private static (long Length, string Version) LookAt(FileStream stream)
    {
        while (true)
        {
            var length = stream.Length;
            var version = VersionOf(stream, length);
            if (stream.Length == length) return (length, version);
        }
    }

    private static string VersionOf(FileStream stream, long length)
        => FormattableString.Invariant($"{length:x}-{File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks:x}-{File.GetCreationTimeUtc(stream.SafeFileHandle).Ticks:x}");

    /// <summary>
    /// Bytes a call is charged for: the file's reported length, capped by the call's read limit.
    /// A reported length of 0 is charged the full limit, because that is what a device or a /proc
    /// file reports, and the read that follows is bounded only by the limit.
    /// </summary>
    private static long ChargedBytes(long reportedLength, long limit)
        => reportedLength > 0 ? Math.Min(reportedLength, limit) : limit;

    // Metadata is only an early rejection: devices and growing files can outlive their length.
    // Read one extra byte to distinguish an exact-limit file from an oversized stream.
    internal static async Task<byte[]?> ReadBytesBoundedAsync(
        Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = limit - (int)output.Length;
            var read = await stream.ReadAsync(buffer.AsMemory(0,
                (int)Math.Min(buffer.Length, (long)remaining + 1)), cancellationToken);
            if (read == 0) return output.ToArray();
            if (read > remaining) return null;
            if (output.Length + read > output.Capacity)
                output.Capacity = (int)Math.Min(limit, Math.Max(output.Length + read, 2L * output.Capacity));
            output.Write(buffer, 0, read);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="limit"/> bytes, reporting whether the file was longer; the
    /// caller decodes (see <see cref="FileTextCodec"/>). Reads through a fixed buffer so the ceiling bounds the allocation —
    /// <c>File.ReadAllTextAsync</c> would size its buffer from the file, which is the thing being
    /// defended against. Callers of a truncated read are previewing, not round-tripping.
    /// </summary>
    private static async Task<(byte[] Buffer, int Length, bool Truncated)> ReadBoundedBytesAsync(
        string path, long limit, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 64 * 1024, useAsync: true);
        return await ReadBoundedBytesAsync(stream, limit, cancellationToken);
    }

    /// <summary>UTF-8 view of <see cref="ReadBoundedBytesAsync(Stream, long, CancellationToken)"/>.</summary>
    internal static async Task<(string Content, bool Truncated)> ReadBoundedAsync(
        Stream stream, long limit, CancellationToken cancellationToken)
    {
        var (buffer, length, truncated) = await ReadBoundedBytesAsync(stream, limit, cancellationToken);
        return (Encoding.UTF8.GetString(buffer, 0, length), truncated);
    }

    internal static async Task<(byte[] Buffer, int Length, bool Truncated)> ReadBoundedBytesAsync(
        Stream stream, long limit, CancellationToken cancellationToken)
    {
        var capped = (int)Math.Min(limit, int.MaxValue);

        // Size the buffer to the file when it fits under the ceiling. Allocating the ceiling
        // unconditionally would make every one-line read cost the cap.
        long length;
        try { length = stream.Length; }
        catch (NotSupportedException) { length = 0; }

        byte[] buffer;
        if (length > 0)
        {
            // A sized file: read what it reported; anything more is a prefix (it grew).
            buffer = new byte[(int)Math.Min(capped, length)];
            capped = buffer.Length;
        }
        else
        {
            // Unsized: a Linux /proc or /sys file reports 0 and still has content, and a device
            // such as /dev/zero never ends. Grow from a small buffer up to UnsizedReadBytes, the
            // amount the caller charged against the budget for it.
            capped = (int)Math.Min(capped, UnsizedReadBytes);
            buffer = new byte[Math.Min(capped, 4096)];
        }
        var total = 0;

        while (total < capped)
        {
            if (total == buffer.Length)
                Array.Resize(ref buffer, (int)Math.Min(capped, 2L * buffer.Length));
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0) break;
            total += read;
        }

        // Anything still readable past the ceiling means the caller is seeing a prefix.
        var truncated = total == capped && await stream.ReadAsync(new byte[1], cancellationToken) > 0;

        return (buffer, total, truncated);
    }

    /// <summary>
    /// Resolves a path on the host this daemon runs on.
    ///
    /// A relative path is resolved against <paramref name="cwd"/> (or $HOME) and must stay inside
    /// it: <c>..</c> is rejected outright and the normalized result is re-checked against the root,
    /// so neither a literal nor a synthesized traversal escapes.
    ///
    /// An absolute path is normalized and returned. This is deliberate and is NOT containment —
    /// the file tree and the viewer browse the whole host by design, so file.* is an
    /// arbitrary-filesystem capability bounded by the daemon's uid, not by a path prefix. Anything
    /// that does need containment must resolve through
    /// <c>GitRpcHandler.ResolveContainedChild</c>, which pairs per-segment reparse-point checks
    /// with a post-open handle check.
    /// </summary>
    internal static string ResolveRemotePath(string path, string? cwd)
    {
        if (ContainsTraversal(path))
            throw new ArgumentException($"Path traversal ('..') is not permitted: {path}");

        // `~` is the host user's home, the same expansion a shell on this host would make. Without
        // it `~/notes.md` resolved to a directory literally named `~` under the cwd.
        if (IsHomeRelative(path))
            path = Path.Combine(HomeDirectory, path.Length > 2 ? path[2..] : string.Empty);

        if (Path.IsPathRooted(path))
            return Path.GetFullPath(path);

        if (string.IsNullOrEmpty(cwd))
            cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var resolved = Path.GetFullPath(Path.Combine(root, path));

        // The `..` scan above works on the raw string; normalization can still land outside the
        // root (a Windows drive-relative segment, an alternate data stream, a device path). Verify
        // the answer rather than trusting the input check.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(resolved, root, comparison) &&
            !resolved.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            throw new ArgumentException($"Relative path escapes the session cwd: {path}");
        }

        return resolved;
    }

    /// <summary>The home directory of the user this daemon runs as.</summary>
    internal static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary><c>~</c>, <c>~/…</c> or <c>~\…</c>. <c>~user</c> is not expanded (it names another user).</summary>
    private static bool IsHomeRelative(string path)
        => path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal);

    /// <summary>
    /// The one place a <c>file.*</c> path is resolved: what every handler here calls with its request.
    ///
    /// <para>
    /// The base for a relative path, in order: the request's explicit <c>cwd</c> (an editor or a git
    /// panel that pinned a directory); else the live cwd of the session manager the request names
    /// (<c>sessionManagerId</c>) — the session the user typed the path into, so <c>/view README.md</c>
    /// opens the README beside them on whatever host that session runs; else, for a request that
    /// names neither, $HOME (older clients). A named manager this daemon does not hold is an error
    /// (<see cref="SessionGoneMessage"/>), never a quiet fall back to $HOME: that fallback is how a
    /// file in the cwd came back "File not found".
    /// </para>
    /// <para>
    /// The manager is consulted only when the path needs a base. An absolute or <c>~</c> path names
    /// its file on its own, so it keeps working after the session that opened it is gone — a viewer
    /// restored from its pinned absolute path, a download of a listed file.
    /// </para>
    /// </summary>
    internal static string ResolveRequestPath(
        string path, string? cwd, string? sessionManagerId, Func<string, string?>? managerCwd)
    {
        if (string.IsNullOrEmpty(cwd) && !string.IsNullOrEmpty(sessionManagerId)
            && !IsHomeRelative(path) && !Path.IsPathRooted(path) && !ContainsTraversal(path))
        {
            var live = managerCwd?.Invoke(sessionManagerId)
                ?? throw new SessionPathException(SessionGoneMessage, sessionManagerId);
            if (!Path.IsPathRooted(live))
                throw new SessionPathException(CwdUnknownMessage, sessionManagerId);
            cwd = live;
        }
        return ResolveRemotePath(path, cwd);
    }

    private string ResolveRequestPath(JsonRpcRequest request, string path)
        => ResolveRequestPath(path, request.GetStringParam("cwd"), request.GetStringParam("sessionManagerId"), _managerCwd);

    /// <summary>A path that cannot be resolved because of the session it names; the message is public.</summary>
    internal sealed class SessionPathException(string publicMessage, string sessionManagerId) : Exception(publicMessage)
    {
        public string SessionManagerId { get; } = sessionManagerId;
    }

    /// <summary>
    /// Answers a <see cref="SessionPathException"/> with its allowlisted message, carrying the id and
    /// this daemon's instance id like every other "session manager not found" so the GUI can tell a
    /// daemon restart from a refusal.
    /// </summary>
    private static Task WriteSessionPathErrorAsync(ServerClient client, JsonRpcRequest request,
        SessionPathException error, CancellationToken cancellationToken)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error.Message,
            new { sessionManagerId = error.SessionManagerId, daemonInstanceId = SessionServer.InstanceId },
            cancellationToken);

    /// <summary>True if any segment of the path is "..", on either separator style.</summary>
    private static bool ContainsTraversal(string path)
    {
        foreach (var segment in path.Split('/', '\\'))
        {
            if (segment == "..")
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reads a 64-bit integer parameter, or null when absent or not representable. Mirrors
    /// <see cref="RpcHandlerBase.GetIntParam"/>: a bad number yields null rather than throwing,
    /// since the dispatch loop has no per-request catch.
    /// </summary>
    internal static long? GetLongParam(JsonRpcRequest request, string name)
    {
        var element = request.GetParam(name);
        if (element is not { } el) return null;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : null;
    }
}

/// <summary>
/// A byte-weighted, FIFO, async semaphore: callers ask for a cost and wait until the total in
/// flight leaves room for it. A cost larger than the whole budget is clamped to it, so one
/// maximal call is always admissible on its own — it just runs alone. FIFO so a large request is
/// not starved by a stream of small ones slipping in ahead of it.
/// </summary>
internal sealed class ByteBudget
{
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private long _used;

    private sealed record Waiter(long Cost, TaskCompletionSource<bool> Granted);

    public ByteBudget(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
    }

    public long Capacity { get; }
    public long InUse { get { lock (_lock) return _used; } }

    /// <summary>
    /// Waits for <paramref name="cost"/> bytes of budget. Returns null if <paramref name="timeout"/>
    /// passes first; throws if <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<Lease?> AcquireAsync(long cost, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cost = Math.Clamp(cost, 1, Capacity);
        Waiter waiter;
        LinkedListNode<Waiter> node;
        lock (_lock)
        {
            if (_waiters.Count == 0 && _used + cost <= Capacity)
            {
                _used += cost;
                return new Lease(this, cost);
            }
            waiter = new Waiter(cost, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            node = _waiters.AddLast(waiter);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        bool granted;
        using (deadline.Token.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is null) return; // already granted
                _waiters.Remove(node);
                waiter.Granted.TrySetResult(false);
                // Leaving the head of the queue can let the next waiter in.
                GrantLocked();
            }
        }))
        {
            granted = await waiter.Granted.Task.ConfigureAwait(false);
        }

        if (granted) return new Lease(this, cost);
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private void Release(long cost)
    {
        lock (_lock)
        {
            _used -= cost;
            GrantLocked();
        }
    }

    private void GrantLocked()
    {
        while (_waiters.First is { } first && _used + first.Value.Cost <= Capacity)
        {
            _used += first.Value.Cost;
            _waiters.RemoveFirst();
            first.Value.Granted.TrySetResult(true);
        }
    }

    internal sealed class Lease : IDisposable
    {
        private ByteBudget? _owner;
        private readonly long _cost;

        internal Lease(ByteBudget owner, long cost) { _owner = owner; _cost = cost; }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_cost);
    }
}

/// <summary>
/// One async gate per resolved path, process-wide, held across a conditional write's
/// check-and-replace. Entries are reference-counted and removed when the last holder leaves, so the
/// table does not grow with every path ever saved.
///
/// <para>
/// What this does and does not make atomic. Two <c>file.write</c>s to one path through this daemon —
/// any client, any GUI — are serialized, so a lost update between them is impossible: the second
/// re-reads the version the first produced and conflicts. A writer that does NOT go through this
/// daemon (a shell redirect, an agent's tool, an external editor, another BeagleTerm instance's
/// daemon) is not held off; for it the precondition is re-verified after the temp file is complete
/// and immediately before the rename (<see cref="AtomicFile"/>'s <c>beforeReplace</c>), which leaves
/// only the hash-to-rename gap — a few system calls — in which such a write can still be replaced.
/// POSIX offers no compare-and-rename, so closing that last gap would need the other writers'
/// cooperation (a lock they honour), which a shell redirect never gives. Two spellings of one file
/// (a symlink and its target, or differing case on a case-insensitive Unix filesystem) take
/// different gates and fall back to the same re-verification.
/// </para>
/// </summary>
internal static class FileWriteLocks
{
    private static readonly Dictionary<string, Entry> Entries =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Refs;
    }

    public static async Task<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (Entries)
        {
            if (!Entries.TryGetValue(path, out entry!))
                Entries[path] = entry = new Entry();
            entry.Refs++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(path, entry, release: false);
            throw;
        }
        return new Holder(path, entry);
    }

    /// <summary>Test probe: whether a gate is live for this path.</summary>
    internal static bool IsTracked(string path) { lock (Entries) return Entries.ContainsKey(path); }

    private static void Leave(string path, Entry entry, bool release)
    {
        if (release) entry.Gate.Release();
        lock (Entries)
        {
            if (--entry.Refs == 0) Entries.Remove(path);
        }
    }

    private sealed class Holder(string path, Entry entry) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Leave(path, entry, release: true);
        }
    }
}
