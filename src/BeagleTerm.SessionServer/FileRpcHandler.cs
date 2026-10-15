using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all file.* RPC methods: stat, read, write, serve.
/// </summary>
internal sealed class FileRpcHandler : RpcHandlerBase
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
    /// <c>stat</c> WITHOUT opening (see <see cref="Capabilities.DbFileClassifier"/>), before any
    /// budget is charged: <c>File.Exists</c> is true for a FIFO, <c>open(2)</c> on one blocks until
    /// a writer appears, and its zero length was charged the full cap — so one <c>mkfifo</c>'d path
    /// parked a call forever with the lease held, and every later file.read/serve from every client
    /// answered busy until the daemon restarted. A character device (<c>/dev/zero</c>) is refused
    /// for the same reason: some block on open, and none is a file anyone is viewing.
    /// </summary>
    private static bool IsRegularFile(string resolved)
        => Capabilities.DbFileClassifier.Classify(resolved) == Capabilities.DbFileKind.Regular;

    internal static readonly TimeSpan DefaultBudgetWait = TimeSpan.FromSeconds(30);

    private readonly ByteBudget _budget;
    internal TimeSpan BudgetWait { get; }

    /// <summary>
    /// Test seam: awaited with the resolved path immediately before the bytes are written, so a
    /// test can hold a <c>file.write</c> in flight and drop the client mid-write. Production
    /// leaves this null.
    /// </summary>
    internal Func<string, Task>? BeforeWriteForTest { get; set; }

    public FileRpcHandler() : this(null, null) { }

    /// <param name="budget">Shared in-flight budget; null for a private one of the default size.</param>
    /// <param name="budgetWait">How long a call waits for budget before answering busy.</param>
    internal FileRpcHandler(ByteBudget? budget, TimeSpan? budgetWait)
    {
        _budget = budget ?? new ByteBudget(DefaultInFlightBudgetBytes);
        BudgetWait = budgetWait ?? DefaultBudgetWait;
        Register("file.stat", HandleFileStat);
        Register("file.read", HandleFileRead);
        Register("file.write", HandleFileWrite);
        Register("file.serve", HandleFileServe);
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
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (Directory.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { exists = true, isDirectory = true, size = 0L }, cancellationToken);
                return;
            }

            if (!File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { exists = false, isDirectory = false, size = 0L }, cancellationToken);
                return;
            }

            var info = new FileInfo(resolved);
            await client.WriteResponseAsync(request.Id,
                new { exists = true, isDirectory = false, size = info.Length }, cancellationToken);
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
        var cwd = request.GetStringParam("cwd");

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
            var resolved = ResolveRemotePath(path, cwd);

            if (!File.Exists(resolved))
            {
                await client.WriteResponseAsync(request.Id,
                    new { content = "", isNew = true, size = 0L, truncated = false },
                    cancellationToken);
                return;
            }

            if (!IsRegularFile(resolved))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    NotRegularFileMessage, cancellationToken);
                return;
            }

            var size = new FileInfo(resolved).Length;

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

            var (content, truncated) = await ReadBoundedAsync(resolved, limit, cancellationToken);
            await client.WriteResponseAsync(request.Id,
                new { content, isNew = false, size, truncated }, cancellationToken);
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
        var cwd = request.GetStringParam("cwd");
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

        var encoding = request.GetStringParam("encoding") ?? "utf8";
        if (encoding is not ("utf8" or "base64"))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Unsupported file encoding", cancellationToken);
            return;
        }

        if (encoding == "base64" ? content.Length > 4 * ((MaxFileBytes + 2) / 3)
            : Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Content exceeds the {MaxFileBytes / (1024 * 1024)} MB limit", cancellationToken);
            return;
        }

        try
        {
            byte[] bytes;
            try { bytes = encoding == "base64" ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content); }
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
            var resolved = ResolveRemotePath(path, cwd);

            // Something already there that is not a regular file (a FIFO, a device, a directory)
            // is refused rather than replaced: the atomic rename would swap a regular file in for
            // it. Nothing there at all is a new file, as before.
            if (Capabilities.DbFileClassifier.Classify(resolved) == Capabilities.DbFileKind.Other)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    NotRegularFileMessage, cancellationToken);
                return;
            }

            var directory = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            if (BeforeWriteForTest is { } beforeWrite) await beforeWrite(resolved);
            await AtomicFile.WriteAllBytesAsync(resolved, bytes, cancellationToken);
            await client.WriteResponseAsync(request.Id,
                new { success = true, path = resolved }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.write", ex,
                cancellationToken);
        }
    }

    private async Task HandleFileServe(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        try
        {
            var resolved = ResolveRemotePath(path, cwd);

            if (!File.Exists(resolved))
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

            var info = new FileInfo(resolved);
            if (info.Length > MaxFileBytes)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"File exceeds the {MaxFileBytes / (1024 * 1024)} MB limit ({info.Length} bytes)",
                    cancellationToken);
                return;
            }

            // Held until the reply has been written: the bytes, their base64 and the serialized
            // reply all live until then.
            using var lease = await _budget.AcquireAsync(
                ServeCostFactor * ChargedBytes(info.Length, MaxFileBytes), BudgetWait, cancellationToken);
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
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "file.serve", ex,
                cancellationToken);
        }
    }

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
    /// Reads at most <paramref name="limit"/> bytes and decodes them as UTF-8, reporting whether
    /// the file was longer. Reads through a fixed buffer so the ceiling bounds the allocation —
    /// <c>File.ReadAllTextAsync</c> would size its buffer from the file, which is the thing being
    /// defended against. A cut that lands mid-codepoint yields a replacement char in the last
    /// position; callers of a truncated read are previewing, not round-tripping.
    /// </summary>
    private static async Task<(string Content, bool Truncated)> ReadBoundedAsync(
        string path, long limit, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 64 * 1024, useAsync: true);
        return await ReadBoundedAsync(stream, limit, cancellationToken);
    }

    internal static async Task<(string Content, bool Truncated)> ReadBoundedAsync(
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

        return (Encoding.UTF8.GetString(buffer, 0, total), truncated);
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
    private static long? GetLongParam(JsonRpcRequest request, string name)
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
