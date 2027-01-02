using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>
/// What a finished task shows for itself (docs/features/proof.md): asked of its agent as it starts, handed in by it, and accepted or sent back
/// by the user. It holds up nothing in the backlog: a task without its proof is as finished as any other.
/// </summary>
internal sealed class ProofService(ProofStore store, SettingsFile<ProofSettings> settings, TimeProvider? time = null)
{
    internal const int MaxLineChars = 300, MaxCommentChars = 3000, MaxPartBytes = PageUploads.MaxPartBytes, MaxPerClient = 2;
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    /// <summary>Why something was not done, in words for who asked.</summary>
    internal sealed class Refusal(string reason, string text) : Exception(text) { public string Reason { get; } = reason; }

    /// <param name="At">When its last part came.</param>
    private sealed record Upload(string Client, string ItemId, string Kind, string Extension, long Bytes, string Sha256, string Shows, string? Commit, FileStream File, IncrementalHash Hash)
    {
        public DateTime At;
        public long Received;
        public bool Over;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private DateTime _lookedAt;

    internal ProofStore Store => store;
    internal SettingsFile<ProofSettings> Settings => settings;

    /// <summary>A record is another. Can be told under this service's lock: take no other lock in it.</summary>
    internal Action<ProofRecord>? Changed { get; set; }

    /// <summary>The hourly look was done, at this time.</summary>
    internal Action<DateTime>? Looked { get; set; }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- the task's side ------------------------------------------------------------------------------------------

    /// <summary>An agent starts on the item: what it has to bring is on record before it is told. Null: nothing is wanted.</summary>
    internal string? Begin(BacklogItem item)
    {
        if (!ProofStore.IsItem(item.Id) || item.IsBranchSettler) return null;
        var asked = settings.Now.AsksOf(item.Project, WishesOf(item));
        ProofRecord record;
        try
        {
            if (asked.Count == 0 && store.Get(item.Id) is null) return null;
            record = Change(item.Id, was => ProofRule.Begin(was, new ProofRecord(item.Id, item.Title, item.Project, item.ProjectName, Now) { Asked = asked, ChangedAt = Now }))!;
        }
        // The work matters more: without a record nothing is asked.
        catch (Exception ex) when (Unusable(ex)) { ServerLog.Log($"proof: {item.Id} starts without being asked for proof ({ex.GetType().Name})"); return null; }
        return asked.Count == 0 ? null : AskText(item.Id, asked, record.Comment);
    }

    /// <summary>What was chosen for this task alone. What can't be read (a newer build's) chooses nothing.</summary>
    private static IReadOnlyDictionary<string, ProofWish>? WishesOf(BacklogItem item)
    {
        try { return item.Proof is { } own ? ProofSettings.ParseWishes(own) : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>The bytes of all proof on this computer.</summary>
    internal long UsedBytes() => store.List().Sum(r => r.Bytes);

    /// <summary>The item's agent is finished, and said that its task is solved or ended so.</summary>
    /// <param name="ended">When, if that is known: an agent that began after it is another.</param>
    internal void Finished(string id, DateTime? ended = null)
    {
        try { if (store.Get(id) is { Stage: ProofStage.Open }) Change(id, r => r is null || ended < r.BeganAt ? r : ProofRule.Finish(r, Now)); }
        catch (Exception ex) when (Unusable(ex)) { ServerLog.Log($"proof: that {id} is finished could not be saved ({ex.GetType().Name}); the next look tries again"); }
    }

    /// <summary>Whether the item counts as finished for its proof. One that only rests, without a word of how its task ended, goes on.</summary>
    internal static bool IsFinished(BacklogItem item) => !item.Unsolved && (item.State == BacklogStates.Finished ? item.Succeeded : BacklogClosingWord.IsGiven(item));

    /// <summary>What a restart missed, and the user's rule for old videos. Cheap: it is asked at every look of the backlog.</summary>
    internal void Look(IEnumerable<BacklogItem> items)
    {
        foreach (var item in items.Where(i => i.State == BacklogStates.Finished && ProofStore.IsItem(i.Id) && IsFinished(i))) Finished(item.Id, item.EndedAt);
        if (Now - _lookedAt < TimeSpan.FromHours(1)) return;
        _lookedAt = Now;
        try
        {
            DropIdleUploads();
            store.SweepIncoming(DateTime.UtcNow - TimeSpan.FromDays(1));
            if (settings.Now.OldVideos.Days is { } days) DropVideos(store.List(), r => Now - r.ChangedAt >= TimeSpan.FromDays(days), long.MaxValue);
            Looked?.Invoke(Now);
        }
        catch (Exception ex) when (Unusable(ex)) { ServerLog.Log($"proof: old files could not be looked at ({ex.GetType().Name})"); }
    }

    /// <summary>A project has another key.</summary>
    internal void MoveProject(string from, string to, string? name)
    {
        foreach (var record in store.List().Where(r => r.Project == from))
            Change(record.ItemId, r => r is null ? null : r with { Project = to, ProjectName = name ?? r.ProjectName });
    }

    // ---- handing in -----------------------------------------------------------------------------------------------

    /// <summary>Begins a file. Every bound is checked before anything is written.</summary>
    internal string BeginFile(string client, BacklogItem? item, string id, string kind, string name, string shows, string? commit, long bytes, string? sha256)
    {
        var text = kind != ProofKinds.Video;
        var extension = Path.GetExtension(name).ToLowerInvariant();
        string[] takes = kind switch { ProofKinds.Video => [".mp4", ".webm"], ProofKinds.PressRelease => [".md"], ProofKinds.Presentation or ProofKinds.Report => [".html"], _ => throw new Refusal("bad-request", $"A proof is one of: {string.Join(", ", ProofKinds.All)}") };
        if (extension == ".htm") extension = ".html";
        if (!takes.Contains(extension)) throw new Refusal("bad-file", $"The {ProofKinds.Name(kind)} is a file that ends in {string.Join(" or ", takes)}");
        Line(shows, "what it shows");
        if (commit is not null && (commit.Length is < 7 or > 64 || !commit.All(char.IsAsciiHexDigit))) throw new Refusal("bad-request", "The commit is its hash");
        if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigitLower)) throw new Refusal("bad-request", "'sha256' is the file's SHA-256 in lower-case hex");
        var record = Known(id, item);
        var now = settings.Now;
        var most = text ? Math.Min(PageUploads.MaxPageBytes, now.TaskMegabytes * 1024L * 1024) : now.TaskMegabytes * 1024L * 1024;
        if (bytes <= 0) throw new Refusal("bad-file", "The file is empty");
        if (bytes > most) throw new Refusal("too-large", $"The file has {PageUploads.Megabytes(bytes)}; a {ProofKinds.Name(kind)} may have {PageUploads.Megabytes(most)}");
        DropIdleUploads();
        lock (_gate)
        {
            if (_uploads.Values.Count(u => u.Client == client) >= MaxPerClient) throw new Refusal("too-many", $"This connection already sends {MaxPerClient} files; finish one first");
            var others = record.Bytes - (record.Piece(kind) is { GoneAt: null } replaced ? replaced.Bytes : 0);
            if (others + bytes > now.TaskMegabytes * 1024L * 1024)
                throw new Refusal("too-large", $"With it the task's proof would have {PageUploads.Megabytes(others + bytes)}; this computer keeps {now.TaskMegabytes} MB for one task");
            MakeRoom(bytes, now, delete: false);
            var upload = new Upload(client, id, kind, extension, bytes, sha256, shows.Trim(), commit?.ToLowerInvariant(), store.Incoming(), IncrementalHash.CreateHash(HashAlgorithmName.SHA256)) { At = Now };
            var key = "pf-" + Guid.NewGuid().ToString("N");
            _uploads[key] = upload;
            return key;
        }
    }

    /// <summary>The next part of a file, in order. The last one puts it on record.</summary>
    internal (long Received, ProofRecord? Done) Part(string client, string? key, long offset, string? data)
    {
        if (data is null || data.Length > (MaxPartBytes + 2) / 3 * 4) throw new Refusal("bad-part", $"A part holds up to {PageUploads.Megabytes(MaxPartBytes)}, in base64");
        if (key is null || !_uploads.TryGetValue(key, out var u) || u.Client != client) throw new Refusal("no-upload", "No such file is on its way; begin it again");
        lock (u)
        {
            if (u.Over) throw new Refusal("no-upload", "No such file is on its way; begin it again");
            if (offset != u.Received) throw new Refusal("bad-offset", $"The next part starts at {u.Received}");
            var part = new byte[MaxPartBytes];
            if (!Convert.TryFromBase64String(data, part, out var length) || length == 0 || u.Received + length > u.Bytes)
                throw new Refusal("bad-part", "The part is not base64, or runs past the size that was given");
            try
            {
                u.File.Write(part, 0, length);
                u.Hash.AppendData(part, 0, length);
                u.Received = offset + length;
                u.At = Now;
                if (u.Received < u.Bytes) return (u.Received, null);
                if (Convert.ToHexStringLower(u.Hash.GetHashAndReset()) != u.Sha256) throw new Refusal("bad-file", "The file changed on the way (its SHA-256 differs); send it again");
                var done = Take(u);
                End(key, u, delete: false);
                return (u.Received, done);
            }
            catch { End(key, u, delete: true); throw; }
        }
    }

    internal ProofRecord Explain(BacklogItem? item, string id, string kind, string why)
    {
        if (!ProofKinds.All.Contains(kind)) throw new Refusal("bad-request", $"A proof is one of: {string.Join(", ", ProofKinds.All)}");
        Line(why, "why it is not there");
        Known(id, item);
        return Change(id, r => ProofRule.Explain(r ?? Fresh(item!), new ProofReason(kind, Clean(why.Trim()).Text, Now)))!;
    }

    internal void ClientGone(string client)
    {
        foreach (var (key, u) in _uploads.Where(x => x.Value.Client == client)) lock (u) End(key, u, delete: true);
    }

    private ProofRecord Take(Upload u)
    {
        var withheld = 0;
        u.File.Position = 0;
        if (u.Kind == ProofKinds.Video)
        {
            var head = new byte[12];
            var read = u.File.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            var isMp4 = read == 12 && head.AsSpan(4, 4).SequenceEqual("ftyp"u8);
            var isWebm = read >= 4 && head.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]);
            if (u.Extension == ".mp4" ? !isMp4 : !isWebm) throw new Refusal("bad-file", $"The file is no {u.Extension[1..]} video");
        }
        else
        {
            string text;
            // Its first bytes must not choose another encoding: every reader of the file takes it for UTF-8.
            using (var reader = new StreamReader(u.File, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false, leaveOpen: true))
            {
                try { text = reader.ReadToEnd().TrimStart('\uFEFF'); }
                catch (DecoderFallbackException) { throw new Refusal("bad-file", "The file is not UTF-8 text"); }
            }
            if (text.Contains('\0') || string.IsNullOrWhiteSpace(text)) throw new Refusal("bad-file", "The file holds no text");
            (text, withheld) = Clean(text);
            u.File.SetLength(0);
            u.File.Write(new UTF8Encoding(false).GetBytes(text));
        }
        u.File.Flush(flushToDisk: true);
        var bytes = u.File.Length;
        u.File.Dispose();
        lock (_gate)
        {
            // Only now that it came whole: one that is broken off has cost no video. It is counted among those on their way.
            MakeRoom(0, settings.Now, delete: true);
            var file = store.Keep(u.ItemId, u.File.Name, u.Kind, u.Extension);
            return Change(u.ItemId, r => ProofRule.Bring(r ?? throw new Refusal("not-found", "The task's record is gone"),
                new ProofPiece(u.Kind, file, bytes, Clean(u.Shows).Text, u.Commit, Now, withheld)))!;
        }
    }

    private (string Text, int Withheld) Clean(string text) => ProofText.Clean(text, settings.Now.Private);

    private void End(string key, Upload u, bool delete)
    {
        if (u.Over) return;
        u.Over = true;
        _uploads.TryRemove(key, out _);
        var name = u.File.Name;
        u.File.Dispose();
        u.Hash.Dispose();
        if (delete) ProofStore.Drop(name);
    }

    private void DropIdleUploads()
    {
        foreach (var (key, u) in _uploads.Where(x => Now - x.Value.At > IdleLimit)) lock (u) End(key, u, delete: true);
    }

    // ---- the user's side ------------------------------------------------------------------------------------------

    /// <param name="seen">The <see cref="ProofRecord.ChangedAt"/> of what was on the user's screen: their word is on that.</param>
    internal ProofRecord Accept(string id, DateTime seen) => Change(Existing(id).ItemId, r =>
        ProofRule.Accept(Seen(r!, seen), Now) ?? throw new Refusal("not-now", r!.Stage == ProofStage.Accepted ? "It is accepted already" : "Its agent is still at work on it"))!;

    private static ProofRecord Seen(ProofRecord r, DateTime seen) =>
        r.ChangedAt == seen ? r : throw new Refusal("not-now", "It changed since you looked at it. Look at it again");

    internal ProofRecord SendBack(string id, DateTime seen, string comment)
    {
        if (string.IsNullOrWhiteSpace(comment) || comment.Length > MaxCommentChars) throw new Refusal("bad-request", $"Say what should be otherwise, in up to {MaxCommentChars} characters");
        return Change(Existing(id).ItemId, r => ProofRule.SendBack(Seen(r!, seen), comment.Trim(), Now) ?? throw new Refusal("not-now", "Its agent is still at work on it"))!;
    }

    /// <summary>A slice of a file that was handed in, for a viewer.</summary>
    internal (byte[] Data, long Length, string File) Read(string id, string kind, long offset)
    {
        var record = Existing(id);
        if (record.Piece(kind) is not { } piece) throw new Refusal("not-found", "That was not handed in");
        if (piece.GoneAt is not null) throw new Refusal("gone", "The video was deleted by your rule for old videos");
        try
        {
            using var file = SharedFile.OpenRead(store.PathOf(record, piece));
            if (offset < 0 || offset > file.Length) throw new Refusal("bad-offset", "That is past the end of the file");
            file.Position = offset;
            var data = new byte[Math.Min(MaxPartBytes, file.Length - offset)];
            file.ReadExactly(data);
            return (data, file.Length, piece.File);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw new Refusal("gone", "The file is not on this computer any more"); }
    }

    // ---- records --------------------------------------------------------------------------------------------------

    private ProofRecord? Change(string id, Func<ProofRecord?, ProofRecord?> step)
    {
        ProofRecord? next;
        lock (_gate)
        {
            var was = store.Get(id);
            next = step(was);
            if (next is null || next == was) return next;
            store.Save(next);
            store.Tidy(next);
        }
        Changed?.Invoke(next);
        return next;
    }

    private ProofRecord Existing(string id) =>
        (ProofStore.IsItem(id) ? store.Get(id) : null) ?? throw new Refusal("not-found", "That task has no proof on this computer");

    /// <summary>The task's record; a task that began before proof was asked for gets one that asks for nothing.</summary>
    private ProofRecord Known(string id, BacklogItem? item)
    {
        if (!ProofStore.IsItem(id)) throw new Refusal("not-found", "That is no item of the backlog");
        return store.Get(id) ?? Change(id, r => r ?? Fresh(item ?? throw new Refusal("not-found", "That item is not in the backlog of this computer")))!;
    }

    private ProofRecord Fresh(BacklogItem item) => new(item.Id, item.Title, item.Project, item.ProjectName, Now) { ChangedAt = Now };

    private static void Line(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLineChars || text.AsSpan().ContainsAny('\r', '\n'))
            throw new Refusal("bad-request", $"Say {what} in one line of up to {MaxLineChars} characters");
    }

    // ---- room -----------------------------------------------------------------------------------------------------

    /// <summary>Whether there is room for that much more, where the user's rule lets old videos go: none of them goes when that would not be enough.</summary>
    private void MakeRoom(long bytes, ProofSettings now, bool delete)
    {
        var records = store.List();
        var over = records.Sum(r => r.Bytes) + _uploads.Values.Sum(u => u.Bytes) + bytes - now.HostGigabytes * 1024L * 1024 * 1024;
        if (over <= 0) return;
        if (now.OldVideos.WhenFull && records.Where(HasOldVideo).Sum(r => r.Piece(ProofKinds.Video)!.Bytes) >= over)
        {
            if (delete) DropVideos(records, _ => true, over);
        }
        else throw new Refusal("full", $"The proof on this computer has reached its limit of {now.HostGigabytes} GB. The user sets that limit and what becomes of old videos in Settings, Finished work");
    }

    /// <summary>Deletes videos of accepted work, the oldest first, until <paramref name="enough"/> bytes are free. Reports are never deleted.</summary>
    private void DropVideos(IReadOnlyList<ProofRecord> records, Func<ProofRecord, bool> old, long enough)
    {
        var freed = 0L;
        foreach (var record in records.Where(r => HasOldVideo(r) && old(r)).Reverse())
        {
            if (freed >= enough) break;
            Change(record.ItemId, r => r is null || !HasOldVideo(r) ? r : Without(r, r.Piece(ProofKinds.Video)!));
        }

        ProofRecord Without(ProofRecord r, ProofPiece video)
        {
            freed += video.Bytes;
            return r with { Pieces = [.. r.Pieces.Select(p => p == video ? p with { GoneAt = Now } : p)] };
        }
    }

    private static bool HasOldVideo(ProofRecord r) => r.Stage == ProofStage.Accepted && r.Piece(ProofKinds.Video) is { GoneAt: null };

    private static bool Unusable(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException;

    // ---- what the agent is told -----------------------------------------------------------------------------------

    /// <param name="comment">Why the user sent back what an earlier agent of the task brought.</param>
    internal static string AskText(string id, IReadOnlyList<ProofAsk> asked, string? comment = null)
    {
        var text = new StringBuilder("\n\n---\nThis task is finished together with its proof. Hand in each of these before you say how it ended, from this terminal:\n");
        foreach (var ask in asked)
            text.Append($"- {What(ask)}: `bctl proof add {id} {ask.Kind} FILE --shows \"what it shows, in one line\"`\n");
        text.Append($"What does not apply, or can't be made: `bctl proof skip {id} KIND --why \"the reason\"` (or the proof_add and proof_skip tools).\n");
        text.Append("Show the real product at the finished commit, never a mock-up, recorded on a test machine or in a clean window with made-up data. ");
        text.Append("Keep secrets, names of computers and clients, other terminals and private files out of every picture and text. Never open or record the user's own desktop. ");
        text.Append("Give each figure its source, and say what is not proven. Where there is nothing to see, the report shows the test that failed before and passes now.");
        if (comment is not null) text.Append($"\nThe user sent back what was handed in for this task before. They said: {comment}");
        return text.ToString();
    }

    private static string What(ProofAsk ask) => ask.Kind switch
    {
        ProofKinds.Video => $"A video (.mp4 or .webm, 30 to 90 seconds, with captions) of the finished thing in use{(ask.IfItApplies ? ", if something visible changed" : "")}",
        ProofKinds.Presentation => $"A presentation (one .html file, a few pages): before and after, figures, what is not proven{(ask.IfItApplies ? ", if there is something to present" : "")}",
        ProofKinds.Report => $"An executive report (one .html page in plain words): what is better and for whom, the evidence, the risk, the cost, what comes next{(ask.IfItApplies ? ", if it matters beyond this task" : "")}",
        _ => $"The facts for a press release (.md), each with its evidence{(ask.IfItApplies ? ", if this is a new feature or a release" : "")}. Write no press release yourself: another model writes it from your facts",
    };
}
