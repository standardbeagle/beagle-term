using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// <c>paste.file*</c>: a FILE of any type attached to a terminal or an agent chat — dropped, pasted or chosen — is written on THIS host, and the daemon answers with its path and the text to type at the
/// prompt. The same reasoning as <c>paste.saveImage</c>: the program in the terminal reads files from the host it
/// runs on, so the file goes there and the terminal gets its path.
///
/// <para>
/// In chunks, because nothing on the way may hold a large file as one message: a paired phone's frames are bounded
/// (the web host's <c>DeviceSocketHub.MaxInboundBytes</c>) and a single 50 MB base64 frame would be a cheap way to
/// make every hop allocate it whole. The size is declared up front and has no cap but the room on the disk
/// (<see cref="DiskRoom"/>, asked at the start and at every chunk), each chunk is at most <see cref="MaxChunkBytes"/> and must
/// start exactly where the bytes so far end, and the file takes its name only when every declared byte arrived.
/// </para>
/// <para>
/// A lost connection ends nothing: a chunk that was cut off does not count and is written over, <c>paste.fileStatus</c> says how
/// far the upload is, and <c>paste.fileEnd</c> asked again answers with the same file. The rules are
/// tests/Statewalk/models/file-upload.kdl.
/// </para>
/// <para>
/// Every file gets a directory of its own (<c>pasted-files/&lt;stamp&gt;-&lt;random&gt;/&lt;name&gt;</c>), so its
/// name is kept — a program reading <c>report.pdf</c> is told it is a PDF — and two attachments with the same name
/// never meet. The name is reduced to a safe file name here (<see cref="SafeName"/>): no separators, no leading dot,
/// nothing a shell would read as syntax. At most <see cref="MaxPendingUploads"/> uploads are open at once; one left idle for
/// <see cref="PendingIdle"/> gives its place to a new one that needs it, and goes after <see cref="PendingKept"/> in any case.
/// Attached files are kept as long as a program runs that may have been given them (<see cref="OldestProgram"/>), and for
/// <see cref="FileRetention"/> after they were last written, read or held by one. The rules are tests/Statewalk/models/file-kept.kdl.
/// </para>
/// </summary>
internal sealed partial class PasteRpcHandler
{
    /// <summary>The most bytes one <c>paste.fileAppend</c> may carry, decoded.</summary>
    internal const int MaxChunkBytes = 192 * 1024;

    /// <summary>Uploads open at once on this daemon; past it a begin is refused (busy).</summary>
    internal const int MaxPendingUploads = 16;

    /// <summary>An upload nobody has added to for this long is removed when another needs its place.</summary>
    internal static readonly TimeSpan PendingIdle = TimeSpan.FromMinutes(10);

    /// <summary>An upload nobody has added to for this long is removed.</summary>
    internal static readonly TimeSpan PendingKept = TimeSpan.FromDays(1);

    /// <summary>How long an attached file stays after it was last written or read, or held by a program that runs.</summary>
    internal static readonly TimeSpan FileRetention = TimeSpan.FromDays(30);

    /// <summary>How often a file that is held is marked as used, and how much later than the file a program may have begun: clocks are set back.</summary>
    internal static readonly TimeSpan HeldMark = TimeSpan.FromDays(1);

    /// <summary>
    /// When the oldest program that runs on this host for a window began (UTC): a terminal's, or an agent chat's. Null when none
    /// runs; <see cref="DateTime.MinValue"/> while that is not known, which holds every file.
    /// <para>
    /// Nobody says which agent a file was for: an older window doesn't, and one agent hands a path on to another. But a file
    /// is only sent to a program that runs, so one that began after the file came was not given it.
    /// </para>
    /// </summary>
    internal Func<DateTime?>? OldestProgram { get; set; }

    /// <summary>How often the folder is looked through for what can go.</summary>
    internal static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(5);
    private DateTimeOffset _pruned = DateTimeOffset.MinValue;

    /// <summary>
    /// How often it is looked through when nobody attaches anything. What a running program holds is marked then, so that its
    /// files are still there when it ends after a quiet month and is started again.
    /// </summary>
    internal static readonly TimeSpan SweepEvery = TimeSpan.FromDays(1);

    /// <summary>How long a finished upload can be asked for again, and how many are remembered.</summary>
    internal static readonly TimeSpan SavedKept = TimeSpan.FromDays(1);
    internal const int MaxSaved = 256;

    /// <summary>The longest file name kept (in UTF-16 chars, extension included), and in UTF-8 bytes: most disks take 255.</summary>
    internal const int MaxNameChars = 96;
    internal const int MaxNameBytes = 200;

    /// <summary>The time an upload's folder begins with.</summary>
    private const string StampFormat = "yyyyMMdd-HHmmss";

    private const string PartName = ".upload.part";

    /// <summary>
    /// Lies beside a file that <c>file.place</c> copies to its real place (<c>paste.fileBegin {toPlace: true}</c>). Nobody works with
    /// this copy, so what a sender that went away leaves of it goes after <see cref="PendingKept"/>, whole or not.
    /// </summary>
    private const string ToPlaceName = ".upload.toplace";

    // Public (allowlisted) messages.
    internal const string TooLargeMessage = "The upload is larger than it said it would be";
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
        /// <summary>The question it is attached to, and the sender's type (PasteRpcHandler.Answers.cs); null for any other file.</summary>
        public string? For { get; init; }
        /// <summary>The post that question was shown as when the upload began, which outlives its terminal.</summary>
        public string? ForPost { get; init; }
        public string? Type { get; init; }
        /// <summary>It is a copy on its way to a place the user named.</summary>
        public bool ToPlace { get; init; }
        public long Received { get; set; }
        public DateTimeOffset Touched { get; set; }
        public bool Busy { get; set; }
    }

    /// <summary>Finished uploads by id: the reply to an end can be lost, and asking again must not make a second file.</summary>
    private readonly Dictionary<string, SavedUpload> _saved = new(StringComparer.Ordinal);

    private sealed record SavedUpload(SavedFileResponse File, string Directory, DateTimeOffset At, string? For = null, string? Type = null, string? ForPost = null, StagedUpload? Staged = null);

    private async Task HandleFileBegin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var size = request.GetParam("size") is { ValueKind: System.Text.Json.JsonValueKind.Number } s && s.TryGetInt64(out var n) ? n : -1;
        if (size < 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'size' parameter", ct);
            return;
        }
        var name = SafeName(request.GetStringParam("name"));
        var question = request.GetStringParam("for");
        if (question is { Length: 0 or > MaxForChars })
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'for' names the question the file is attached to", ct);
            return;
        }
        var toPlace = request.GetParam("toPlace") is { ValueKind: System.Text.Json.JsonValueKind.True };
        if (toPlace && question is not null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "A file is for a question or for a place, not for both", ct);
            return;
        }
        try
        {
            // Before the room is looked at: what is old may be what fills the disk.
            PruneNowAndThen(PruneEvery);
            // What the uploads that are going still need is not free: otherwise the one that is nearly done finds the disk full.
            var promised = Promised();
            if (!_room(_filesDirectory).HasRoomFor(size > long.MaxValue - promised ? long.MaxValue : size + promised, out var free))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, NoSpace(size, Math.Max(0, free - promised)), new { code = "disk-full" }, ct);
                return;
            }
            var upload = Begin(name, size, question, CleanType(request.GetStringParam("type")), toPlace);
            if (upload is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, BusyMessage, new { code = "busy" }, ct);
                return;
            }
            // An empty file has nothing to append: it is finished at once. `forAnswer`: a window attaches a file to a question only on a
            // session server that says so; an older one would take the answer and drop its files.
            await client.WriteResponseAsync(request.Id, new { uploadId = upload, chunkBytes = MaxChunkBytes, forAnswer = question is not null }, ct);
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
        var written = false;
        try
        {
            var remaining = upload.Size - offset;
            var room = _room(upload.Directory);
            if (!room.HasRoomFor(remaining, out var free))
            {
                Discard(upload);
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, NoSpace(remaining, free), new { code = "disk-full" }, ct);
                return;
            }
            // At the offset, not at the end of the file: a chunk that was cut off left bytes that were never counted.
            // A scanner may still read the last one.
            await using (var stream = SharedFile.OpenWrite(upload.PartPath))
            {
                stream.Position = offset;
                await stream.WriteAsync(bytes.AsMemory(0, length), ct);
            }
            written = true;
        }
        catch (Exception ex) when (DiskRoom.IsDiskFull(ex))
        {
            Discard(upload);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                NoSpace(upload.Size - offset, _room(_filesDirectory).Free), new { code = "disk-full" }, ct);
            return;
        }
        catch (OperationCanceledException)
        {
            return; // the connection went: what was written does not count
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteFileMethods.Append, ex, ct);
            return;
        }
        finally
        {
            Release(upload, written ? length : 0);
        }
        await client.WriteResponseAsync(request.Id, new { uploadId = id, received = offset + length }, ct);
    }

    private async Task HandleFileStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("uploadId");
        long received = -1, size = -1;
        Recall(id);
        lock (_uploadsLock)
        {
            if (id is not null && _uploads.TryGetValue(id, out var upload))
            {
                // Asking keeps no place: only bytes do.
                (received, size) = (upload.Received, upload.Size);
            }
            else if (id is not null && _saved.TryGetValue(id, out var saved))
            {
                received = size = saved.File.Bytes;
            }
        }
        if (received < 0)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, UnknownUploadMessage, new { code = "unknown-upload" }, ct);
            return;
        }
        await client.WriteResponseAsync(request.Id, new { uploadId = id, received, size }, ct);
    }

    private async Task HandleFileEnd(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("uploadId");
        PendingUpload? upload = null;
        Recall(id);
        SavedFileResponse? already = null;
        (string Message, string Code) refusal = (UnknownUploadMessage, "unknown-upload");
        lock (_uploadsLock)
        {
            if (id is not null && _saved.TryGetValue(id, out var saved)) already = saved.File;
            else if (id is not null && _uploads.TryGetValue(id, out var open))
            {
                if (open.Busy) refusal = (OutOfStepMessage, "out-of-step");
                else if (open.Received != open.Size) refusal = (IncompleteMessage, "incomplete");
                else
                {
                    open.Busy = true;
                    upload = open;
                }
            }
        }
        if (already is not null)
        {
            await client.WriteResponseAsync(request.Id, already, ct);
            return;
        }
        if (upload is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, refusal.Message, new { code = refusal.Code }, ct);
            return;
        }
        SavedFileResponse file;
        try
        {
            var final = Path.Combine(upload.Directory, upload.Name);
            // The folder is this upload's own, so a refusal is a scanner on the file just written, not a taken name.
            WriteRecord(upload);
            SharedFile.Retry(() => { File.Move(upload.PartPath, final, overwrite: false); return true; }, renameOrDelete: true);
            var path = Path.GetFullPath(final);
            file = new SavedFileResponse(path, upload.Size, InsertText(path), upload.Name);
        }
        catch (Exception ex)
        {
            // Every byte is here: it can be ended again.
            Release(upload, 0);
            if (ex is OperationCanceledException) return;
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, PasteFileMethods.End, ex, ct);
            return;
        }
        bool kept;
        lock (_uploadsLock)
        {
            // One step: whoever asks finds the upload or the file, never neither. Gone from the list, it was given up meanwhile.
            kept = _uploads.Remove(upload.Id);
            if (kept)
            {
                if (_saved.Count >= MaxSaved) _saved.Remove(_saved.MinBy(s => s.Value.At).Key);
                _saved[upload.Id] = new(file, upload.Directory, _time.GetUtcNow(), upload.For, upload.Type, upload.ForPost,
                    upload.ToPlace ? new StagedUpload(file.Path, file.Bytes) : null);
            }
        }
        if (!kept)
        {
            TryDelete(upload.Directory);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, UnknownUploadMessage, new { code = "unknown-upload" }, ct);
            return;
        }
        await client.WriteResponseAsync(request.Id, file, ct);
    }

    private async Task HandleFileAbort(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("uploadId");
        var aborted = GiveUp(id);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { uploadId = id, aborted }, ct);
    }

    private bool GiveUp(string? id)
    {
        string? directory = null;
        SavedUpload? finished = null;
        Recall(id);
        lock (_uploadsLock)
        {
            if (id is not null && _uploads.Remove(id, out var open)) directory = open.Directory;
            else if (id is not null && !_taking.Contains(id) && _saved.Remove(id, out finished))
            {
                // Out of the list and without its record in one step: no answer takes a file that is being deleted.
                directory = finished.Directory;
                // Also when it can't be deleted now: a copy to its place that is under way ends.
                if (finished.Staged is { } staged) staged.GivenUp = true;
                DeleteRecord(Path.Combine(directory, RecordName));
            }
        }
        if (directory is not null)
        {
            TryDelete(directory);
            // A finished file that another program holds open stays known, so that it can be given up again.
            if (Directory.Exists(directory))
            {
                directory = null;
                if (finished is not null) lock (_uploadsLock) _saved.TryAdd(id!, finished);
            }
        }
        return directory is not null;
    }

    /// <summary>
    /// A finished upload that was begun for a place, for <c>file.place</c> to copy there; null for any other, and once it was given up.
    /// </summary>
    internal StagedUpload? StagedUploadOf(string uploadId)
    {
        lock (_uploadsLock)
            return _saved.TryGetValue(uploadId, out var saved) && saved.Staged is { GivenUp: false } staged ? staged : null;
    }

    /// <summary>Free bytes on the disk uploads go to first, once what is too old is gone; -1 when the system does not say.</summary>
    internal long MakeRoom()
    {
        PruneNowAndThen(PruneEvery);
        return _room(_filesDirectory).Free;
    }

    /// <summary>Opens an upload of <paramref name="size"/> bytes under <paramref name="name"/>; null when too many are open.</summary>
    internal string? Begin(string name, long size, string? question = null, string? type = null, bool toPlace = false)
    {
        BeagleTerm.Utilities.PrivateDirectory.Ensure(_filesDirectory);
        if (!MakePlace()) return null;
        var now = _time.GetLocalNow();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var dir = Path.Combine(_filesDirectory, $"{now.ToString(StampFormat, CultureInfo.InvariantCulture)}-{KeyOf(id)[..8]}");
        Directory.CreateDirectory(dir);
        var part = Path.Combine(dir, PartName);
        using (new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        if (toPlace) File.WriteAllBytes(Path.Combine(dir, ToPlaceName), []);
        var upload = new PendingUpload { Id = id, Directory = dir, PartPath = part, Name = name, Size = size, For = question, ForPost = question is null ? null : PostBehind?.Invoke(question), Type = type, ToPlace = toPlace, Touched = _time.GetUtcNow() };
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

    /// <summary>The step on this upload is over; <paramref name="added"/> bytes more count.</summary>
    private void Release(PendingUpload upload, int added)
    {
        lock (_uploadsLock)
        {
            upload.Received = upload.Received + added; // a byte count, not an event (the += lint cannot tell)
            upload.Touched = _time.GetUtcNow();
            upload.Busy = false;
        }
    }

    /// <summary>False when every place is taken by an upload that is still going.</summary>
    private bool MakePlace()
    {
        PendingUpload? idle;
        lock (_uploadsLock)
        {
            if (_uploads.Count < MaxPendingUploads) return true;
            var now = _time.GetUtcNow();
            idle = _uploads.Values.Where(u => !u.Busy && now - u.Touched > PendingIdle).MinBy(u => u.Touched);
            if (idle is null) return false;
            _uploads.Remove(idle.Id);
        }
        TryDelete(idle.Directory);
        return true;
    }

    /// <summary>Bytes that uploads which are going have still to receive. One left idle promises nothing.</summary>
    private long Promised()
    {
        lock (_uploadsLock)
        {
            var now = _time.GetUtcNow();
            long sum = 0;
            foreach (var u in _uploads.Values.Where(u => now - u.Touched <= PendingIdle))
            {
                var left = u.Size - u.Received;
                sum = left > long.MaxValue - sum ? long.MaxValue : sum + left;
            }
            return sum;
        }
    }

    /// <summary>The session server's timer: <see cref="PruneFiles"/>, at most once in <see cref="SweepEvery"/>.</summary>
    internal void SweepFiles() => PruneNowAndThen(SweepEvery);

    /// <summary><see cref="PruneFiles"/>, which reads every folder there is, unless it was done less than <paramref name="every"/> ago.</summary>
    private void PruneNowAndThen(TimeSpan every)
    {
        lock (_uploadsLock)
        {
            var now = _time.GetUtcNow();
            if (now - _pruned < every) return;
            _pruned = now;
        }
        PruneFiles();
    }

    private static string NoSpace(long needed, long free)
        => $"Not enough disk space on this host: the file needs {DiskRoom.Describe(needed, free)}";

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
    /// Removes uploads idle past <see cref="PendingKept"/>, what an earlier session server left unfinished for as long, and
    /// attached files neither written, read nor held for <see cref="FileRetention"/>. Best effort: a file in use stays until the next begin.
    /// </summary>
    internal void PruneFiles()
    {
        var now = _time.GetUtcNow();
        List<PendingUpload> idle;
        HashSet<string> open;
        lock (_uploadsLock)
        {
            idle = _uploads.Values.Where(u => !u.Busy && now - u.Touched > PendingKept).ToList();
            foreach (var u in idle) _uploads.Remove(u.Id);
            foreach (var id in _saved.Where(s => now - s.Value.At > SavedKept).Select(s => s.Key).ToList()) _saved.Remove(id);
            open = _uploads.Values.Select(u => u.Directory).ToHashSet(StringComparer.Ordinal);
        }
        foreach (var u in idle) TryDelete(u.Directory);

        if (!Directory.Exists(_filesDirectory)) return;
        var oldest = OldestProgram?.Invoke();
        foreach (var dir in Directory.EnumerateDirectories(_filesDirectory))
        {
            if (open.Contains(dir)) continue;
            try
            {
                var unfinished = File.Exists(Path.Combine(dir, PartName)) || File.Exists(Path.Combine(dir, ToPlaceName));
                var held = !unfinished && oldest is { } began && began <= CameAt(dir) + HeldMark;
                var used = LastUsed(dir);
                if (held)
                {
                    if (used < now.UtcDateTime - HeldMark) MarkUsed(dir, now.UtcDateTime);
                }
                else if (used < now.UtcDateTime - (unfinished ? PendingKept : FileRetention)) TryDelete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Since when somebody can have the file (UTC): the folder is written when its file takes its name, and when an answer takes
    /// the file. An agent that unpacks an archive there can set that time back (<c>tar</c>, <c>cp -a</c>), so never before the
    /// time in the folder's name. That one is this host's own time, less than <see cref="HeldMark"/> from UTC.
    /// </summary>
    private static DateTime CameAt(string dir)
    {
        var written = Directory.GetLastWriteTimeUtc(dir);
        var name = Path.GetFileName(dir);
        return name.Length > StampFormat.Length
            && DateTime.TryParseExact(name[..StampFormat.Length], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var named)
            && named > written ? named : written;
    }

    /// <summary>
    /// When the folder or anything in it was last written or, where the disk keeps that, read: an agent may have unpacked an
    /// attached archive beside it and work there. Links are not followed.
    /// </summary>
    private static DateTime LastUsed(string dir)
    {
        var last = Directory.GetLastWriteTimeUtc(dir);
        foreach (var file in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", s_ownTree))
        {
            if (file.LastWriteTimeUtc > last) last = file.LastWriteTimeUtc;
            // A folder's own access time is this look at it.
            if (file is FileInfo && file.LastAccessTimeUtc > last) last = file.LastAccessTimeUtc;
        }
        return last;
    }

    /// <summary>
    /// A program that may have been given the file runs now. Marked on the file, so that one which is started again and goes on with
    /// its conversation still finds it. Never on the folder: its time says since when the file is there.
    /// </summary>
    private static void MarkUsed(string dir, DateTime now)
    {
        if (new DirectoryInfo(dir).EnumerateFiles("*", s_ownTree).FirstOrDefault() is { } file) file.LastAccessTimeUtc = now;
    }

    private static readonly EnumerationOptions s_ownTree = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private static void TryDelete(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            // The mark goes last: a file that can't be deleted now must not lose it, or it would stay for FileRetention.
            if (File.Exists(Path.Combine(dir, ToPlaceName)))
                foreach (var file in Directory.EnumerateFiles(dir).Where(f => Path.GetFileName(f) != ToPlaceName).ToList()) File.Delete(file);
            Directory.Delete(dir, recursive: true);
        }
        catch (DirectoryNotFoundException) { } // somebody else removed it meanwhile
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder's own name only: the exception's text may name the user's file.
            ServerLog.Log($"attached files: {Path.GetFileName(dir)} could not be removed and is tried again later ({ex.GetType().Name} 0x{ex.HResult:X8})");
        }
    }

    /// <summary>
    /// The name an attached file is stored under: the last segment of what the client said (either separator), every
    /// character that is not a letter, a digit, <c>.</c>, <c>_</c> or <c>-</c> made <c>_</c> (so the path is one word
    /// to every shell), no leading dots (never hidden, never <c>..</c>) and none at the end, which Windows drops, at most
    /// <see cref="MaxNameChars"/> chars and <see cref="MaxNameBytes"/> bytes long with its extension kept, and never a name Windows
    /// keeps for a device (<c>CON</c>, <c>nul.txt</c>). <c>file</c> when nothing is left.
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
        var safe = sb.ToString().Trim('.');
        if (safe.Length > MaxNameChars || Encoding.UTF8.GetByteCount(safe) > MaxNameBytes)
        {
            var ext = Path.GetExtension(safe);
            if (ext.Length is 0 or > 17) ext = "";
            var stem = safe[..^ext.Length];
            var kept = new StringBuilder();
            var bytes = Encoding.UTF8.GetByteCount(ext);
            foreach (var rune in stem.EnumerateRunes())   // whole characters: never half a surrogate pair
            {
                bytes = bytes + rune.Utf8SequenceLength;
                if (bytes > MaxNameBytes || kept.Length + rune.Utf16SequenceLength + ext.Length > MaxNameChars) break;
                kept.Append(rune.ToString());
            }
            safe = (kept + ext).TrimEnd('.');
        }
        if (safe.Trim('_').Length == 0) return "file";
        return IsDeviceName(safe.Split('.')[0]) ? "_" + safe : safe;
    }

    private static bool IsDeviceName(string stem)
        => stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && char.IsAsciiDigit(stem[3]));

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
