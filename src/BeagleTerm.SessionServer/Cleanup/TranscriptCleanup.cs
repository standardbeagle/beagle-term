using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>Why a transcript was not trimmed or put back. The message is for a person.</summary>
internal sealed class CleanupRefusedException(string reason, string why) : Exception(why)
{
    /// <summary><c>not-found</c>, <c>in-use</c> or <c>failed</c>.</summary>
    public string Reason => reason;
}

/// <summary>
/// Trims old Claude transcripts (<see cref="TranscriptTrim"/>) and puts them back (docs/features/disk-cleanup.md; model:
/// tests/Statewalk/models/disk-cleanup.kdl). The order, each step safe to repeat or to take back:
/// <list type="number">
/// <item>The record says that it is planned.</item>
/// <item>The new file is made beside the transcript and read back, the original is kept compressed and read back, and the record says so.</item>
/// <item>A fresh look: nobody uses the thread. The new file takes the name (<see cref="FileExchange"/>).</item>
/// <item>A later pass takes over what was still written to the old file, and the record says that it is trimmed.</item>
/// <item>After <see cref="CleanupSettings.OriginalKept"/> the original goes.</item>
/// </list>
/// Used by one pass at a time.
/// </summary>
internal sealed class TranscriptCleanup(OpenThreads threads, CleanupLog log, string originals, TimeProvider time)
{
    /// <summary>Less than this is not worth a second file.</summary>
    internal const long LeastGain = 16 * 1024;
    /// <summary>How long the old file of an exchange is watched for a late line.</summary>
    internal static readonly TimeSpan SettlesAfter = TimeSpan.FromSeconds(30);
    private const int MostAncestors = 100;

    /// <summary>What reading a transcript told, for as long as it stays the same.</summary>
    private sealed record Seen(FileFacts At, long Gain, IReadOnlySet<string> CameFrom);

    /// <summary>As the last look at all of them found them: following the links again for each transcript would cost more than the rest of it.</summary>
    private IReadOnlyList<ProjectsFolder>? _folders;
    private IReadOnlyList<ProjectsFolder> Folders => _folders ??= threads.ProjectsFolders;
    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);

    /// <summary>The bytes free on the disk of a path; null when it does not say.</summary>
    public Func<string, long?> Free { get; init; } = DiskSpaceGuard.QueryFreeBytes;

    /// <summary>Told of a step that is done, before the next begins. A test ends the server here.</summary>
    internal Action<CleanupStep>? Did { get; set; }

    internal enum CleanupStep { Exchanged, ExchangedBack }

    /// <summary>What is made of each transcript from which enough would go, and how many were not read within the <paramref name="limit"/>.</summary>
    public (IReadOnlyList<CleanupItem> Items, int Unread) Judge(CleanupSurroundings around, TimeSpan limit)
    {
        if (!around.Settings.Transcripts) return ([], 0);
        var folders = _folders = threads.ProjectsFolders;
        if (around.ThreadsUnknown is { } unknown) return ([.. folders.Select(f => new CleanupItem(CleanupKind.Transcript, f.Path, CleanupVerdict.Unproven, unknown))], 0);
        var (items, unread, began) = (new List<CleanupItem>(), 0, Stopwatch.GetTimestamp());
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in folders.SelectMany(f => FilesIn(f.Path)))
        {
            found.Add(path);
            CleanupItem? item;
            try { item = Judge(path, around, mayRead: Stopwatch.GetElapsedTime(began) <= limit, own: null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { item = new(CleanupKind.Transcript, path, CleanupVerdict.Unproven, "it can't be read"); }
            if (item == Unread) unread++;
            else if (item is not null) items.Add(item);
        }
        foreach (var gone in _seen.Keys.Except(found).ToList()) _seen.Remove(gone);
        return (items, unread);
    }

    private static readonly CleanupItem Unread = new(CleanupKind.Transcript, "", CleanupVerdict.Early, "");

    /// <summary>The transcripts of a projects folder, and those of each session's helpers. Links are not followed.</summary>
    private static IEnumerable<string> FilesIn(string root)
    {
        var here = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var below = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true, RecurseSubdirectories = true };
        return Directory.EnumerateDirectories(root, "*", here).SelectMany(project => Directory.EnumerateFiles(project, "*.jsonl", below));
    }

    /// <summary>Null when nothing would go from it.</summary>
    private CleanupItem? Judge(string path, CleanupSurroundings around, bool mayRead, string? own)
    {
        if (FileFacts.Of(path) is not { IsFile: true } facts || facts.Uid != FileFacts.Me || facts.Size < LeastGain) return null;
        if (_seen.TryGetValue(path, out var seen) && !seen.At.SameAs(facts)) seen = null;
        if (seen?.Gain < LeastGain) return null;
        var ids = IdsOf(path);
        if (log.All.LastOrDefault(r => r.Path == path && r.Id != own && (r.Open || r.State == CleanupState.PutBack)) is { } record)
            return record.State == CleanupState.PutBack ? Says(CleanupVerdict.Stays, "a person put it back") : Says(CleanupVerdict.Early, "its original is still kept from the last time");
        if (PathsOf(path).Select(around.Settings.KeepsPath).FirstOrDefault(k => k is not null) is { } keep) return Says(CleanupVerdict.Stays, keep);
        if (around.Settings.Keep.FirstOrDefault(k => ids.Contains(k.What, StringComparer.OrdinalIgnoreCase)) is { } kept) return Says(CleanupVerdict.Stays, $"the keep list: {kept.Why}");
        var idle = around.Now - DateTimeOffset.UnixEpoch.AddTicks(facts.ModifiedNs / 100);
        if (idle < around.Settings.TranscriptIdle) return Says(CleanupVerdict.Early, "it was written to lately");
        if (facts.Links > 1) return Says(CleanupVerdict.Stays, "the file has a second name");
        if (WhyInUse(path, around) is { } use) return Says(CleanupVerdict.Stays, use);
        if (seen is null)
        {
            if (!mayRead) return Unread;
            seen = Look(path, facts);
            if (seen.Gain < LeastGain) return null;
        }
        return ComesFromOneInUse(ids, seen.CameFrom, around.Threads!) ? Says(CleanupVerdict.Stays, "it goes on from a thread that has a panel")
            : new(CleanupKind.Transcript, path, CleanupVerdict.Due, $"nobody wrote to it for {Math.Floor(idle.TotalHours)} hours, and its thread has no panel", seen.Gain);

        CleanupItem Says(CleanupVerdict verdict, string why) => new(CleanupKind.Transcript, path, verdict, why, seen?.Gain ?? 0);
    }

    /// <summary>Who uses the thread, without those it goes on from; null when nobody does.</summary>
    private string? WhyInUse(string path, CleanupSurroundings around)
    {
        if (around.Threads is not { } use) return around.ThreadsUnknown;
        if (use.HasId(IdsOf(path))) return "its thread runs or has a panel";
        if (use.HasFolder(ProjectOf(path))) return "a Claude session of its folder does not say which thread it has";
        return around.Open.Holds(path) ? "a process has it open" : null;
    }

    /// <summary>The thread of a transcript, and the one whose helper it is.</summary>
    private string[] IdsOf(string path) => [.. TranscriptTrim.Uuid().Matches(InProjects(path)).Select(m => m.Value)];
    private string ProjectOf(string path) => InProjects(path).Split('/')[0];
    private ProjectsFolder? FolderOf(string path) => Folders.FirstOrDefault(f => path.StartsWith(f.Path + "/", StringComparison.Ordinal));
    /// <summary>The path itself, and those by which the other accounts have the same file: the keep list may name any.</summary>
    private IEnumerable<string> PathsOf(string path) => FolderOf(path) is { } folder ? [path, .. folder.OtherPaths.Select(o => o + path[folder.Path.Length..])] : [path];
    /// <summary>The path in the folder of the projects, whatever that folder is called. Of a folder that is gone by now, by its usual name.</summary>
    private string InProjects(string path) => FolderOf(path) is { } folder
        ? path[(folder.Path.Length + 1)..] : path[(path.LastIndexOf("/projects/", StringComparison.Ordinal) is var at and >= 0 ? at + "/projects/".Length : 0)..];

    private Seen Look(string path, FileFacts facts)
    {
        var trim = new TranscriptTrim();
        long gain = 0;
        foreach (var line in TranscriptLines.Read(path)) gain += line.Length - trim.Line(line).Length;
        return _seen[path] = new Seen(facts, gain, trim.CameFrom);
    }

    /// <summary>A panel may still have the id of the thread this one went on from: after a clear, or a resume that got a new one.</summary>
    private bool ComesFromOneInUse(IEnumerable<string> own, IReadOnlySet<string> from, ThreadsInUse use)
    {
        var known = own.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var open = new Queue<string>(from);
        while (open.TryDequeue(out var id))
        {
            if (!known.Add(id)) continue;
            if (use.HasId([id]) || known.Count > MostAncestors) return true;
            foreach (var file in Folders.Select(f => Capabilities.ClaudeSessionDirectory.Find(f.Path, id)?.FullName).OfType<string>())
                if (FileFacts.Of(file) is { } facts)
                    foreach (var next in (_seen.TryGetValue(file, out var seen) && seen.At.SameAs(facts) ? seen : Look(file, facts)).CameFrom) open.Enqueue(next);
        }
        return false;
    }

    private string OriginalOf(string id) => Path.Combine(originals, id + ".gz");

    /// <summary>Trims one. What it freed is counted by <see cref="SettleAsync"/>, once it is finished.</summary>
    /// <param name="look">A fresh look at the host.</param>
    /// <exception cref="CleanupRefusedException">It was not done, and the record says so.</exception>
    public async Task<CleanupRecord> TrimAsync(CleanupItem item, string id, Func<CleanupSurroundings> look, CancellationToken ct)
    {
        var (path, now) = (item.Path, time.GetUtcNow());
        if (FileFacts.Of(path) is not { } before) throw new CleanupRefusedException("failed", "it is gone");
        NeedRoom(path, before.Size);
        var record = new CleanupRecord(id, CleanupKind.Transcript, path, CleanupState.Planned, now, now, item.Why, item.Bytes);
        await log.WriteAsync(record, ct).ConfigureAwait(false);
        try
        {
            var fresh = FileExchange.NewName(path, id);
            var trim = new TranscriptTrim();
            var (hash, trimmedHash) = WriteTrimmed(path, fresh, trim);
            Compare(path, fresh, trim);
            TakeOn(fresh, before);
            var kept = Keep(path, id, hash);
            var to = new FileInfo(fresh).Length;
            var frees = before.Size - to - kept;
            if (frees < LeastGain)
            {
                _seen[path] = new Seen(before, 0, trim.CameFrom);
                throw new CleanupRefusedException("failed", "with its original kept it would free nothing");
            }
            record = record with { Trim = new(before.Size, to), Original = new(kept, hash, trimmedHash), Bytes = frees, ChangedAt = time.GetUtcNow() };
            await log.WriteAsync(record, ct).ConfigureAwait(false);
            var around = look();
            if (Judge(path, around, mayRead: true, own: id) is not { Verdict: CleanupVerdict.Due }) throw new CleanupRefusedException("in-use", WhyInUse(path, around) ?? "it was written to meanwhile");
            if (FileExchange.Swap(path, id, before) is { } why) throw new CleanupRefusedException("in-use", why);
        }
        catch (Exception ex) when (ex is CleanupRefusedException or InvalidDataException)
        {
            await TakeBackAsync(record, ex.Message, ct).ConfigureAwait(false);
            throw ex as CleanupRefusedException ?? new CleanupRefusedException("failed", ex.Message);
        }
        Did?.Invoke(CleanupStep.Exchanged);
        return record;
    }

    private async Task TakeBackAsync(CleanupRecord record, string why, CancellationToken ct)
    {
        // The files first: a record that is over is not looked at again.
        FileExchange.Forget(record.Path, record.Id);
        File.Delete(OriginalOf(record.Id));
        await log.WriteAsync(record.To(CleanupState.TakenBack, time.GetUtcNow()) with { Problem = why }, ct).ConfigureAwait(false);
    }

    private void NeedRoom(string path, long size)
    {
        var needed = 2 * size + Settings.ServerSettings.Current.MinFreeDiskBytes;
        if (Free(path) < needed || Free(originals) < needed) throw new CleanupRefusedException("failed", "there is too little room on the disk to keep its original");
    }

    private static (string Hash, string TrimmedHash) WriteTrimmed(string path, string fresh, TranscriptTrim trim)
    {
        using var was = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var now = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var file = CreateOwn(fresh);
        foreach (var line in TranscriptLines.Read(path))
        {
            var next = trim.Line(line);
            was.AppendData(line);
            now.AppendData(next);
            file.Write(next);
        }
        file.Flush(flushToDisk: true);
        return (Convert.ToHexString(was.GetHashAndReset()), Convert.ToHexString(now.GetHashAndReset()));
    }

    /// <summary>Holds what is on the disk against the original, line by line.</summary>
    /// <exception cref="InvalidDataException"/>
    private static void Compare(string path, string fresh, TranscriptTrim trim)
    {
        using var now = TranscriptLines.Read(fresh).GetEnumerator();
        foreach (var line in TranscriptLines.Read(path))
        {
            if (!now.MoveNext()) throw new InvalidDataException("the trimmed file has fewer lines");
            trim.Check(line, now.Current);
        }
        if (now.MoveNext()) throw new InvalidDataException("the trimmed file has more lines");
    }

    private static FileStream CreateOwn(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.Read | FileShare.Delete, BufferSize = 1 << 16,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
    });

    /// <summary>A new file looks as the one whose name it takes: Claude Code sorts its threads by the time.</summary>
    private static void TakeOn(string fresh, FileFacts of)
    {
        File.SetUnixFileMode(fresh, (UnixFileMode)(of.Mode & 0xFFF));
        File.SetLastWriteTimeUtc(fresh, DateTime.UnixEpoch.AddTicks(of.ModifiedNs / 100));
    }

    /// <summary>Keeps the original, compressed, and reads it back. Returns what it takes up.</summary>
    private long Keep(string path, string id, string hash)
    {
        Directory.CreateDirectory(originals, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var kept = OriginalOf(id);
        using (var file = CreateOwn(kept))
        {
            using (var zip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true))
            using (var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) from.CopyTo(zip);
            file.Flush(flushToDisk: true);
        }
        FileFacts.SyncFolder(originals);
        using var back = new GZipStream(File.OpenRead(kept), CompressionMode.Decompress);
        if (Convert.ToHexString(SHA256.HashData(back)) != hash) throw new CleanupRefusedException("in-use", "it was written to meanwhile");
        return new FileInfo(kept).Length;
    }

    /// <summary>Finishes, takes back or closes what earlier passes left open, and lets go of originals that were kept long enough.</summary>
    public async Task SettleAsync(CleanupRecord record, CleanupSurroundings around, CancellationToken ct)
    {
        var (path, id, now) = (record.Path, record.Id, time.GetUtcNow());
        if (record.State == CleanupState.Trimmed)
        {
            FileExchange.Forget(path, id);
            if (now - record.ChangedAt < around.Settings.OriginalKept) return;
            File.Delete(OriginalOf(id));
            await log.WriteAsync(record.To(CleanupState.Freed, now), ct, freed: record.Original?.Bytes ?? 0).ConfigureAwait(false);
            return;
        }
        if (now - record.ChangedAt < SettlesAfter || around.Open.Holds(FileExchange.OldName(path, id))) return;
        if (record.State == CleanupState.Planned)
        {
            if (!FileExchange.Finish(path, id, record.Trim))
            {
                await TakeBackAsync(record, "the server ended before it was done", ct).ConfigureAwait(false);
                return;
            }
            await log.WriteAsync(record.To(CleanupState.Trimmed, now), ct, freed: record.Bytes).ConfigureAwait(false);
            FileExchange.Forget(path, id);
            return;
        }
        // Without bytes to exchange its transcript was gone, and the whole file only had to get the name.
        var done = record.Back is null ? !File.Exists(FileExchange.NewName(path, id)) && File.Exists(path) : FileExchange.Finish(path, id, record.Back);
        var next = record.To(done ? CleanupState.PutBack : CleanupState.Trimmed, now);
        await log.WriteAsync(done ? next : next with { Problem = "putting it back was cut off" }, ct, freed: done ? -record.Bytes : 0).ConfigureAwait(false);
        FileExchange.Forget(path, id);
        if (done) File.Delete(OriginalOf(id));
    }

    /// <summary>Removes what no record knows among the originals, and the second name of one that was put back. Only after the records were read.</summary>
    public void DropOrphans()
    {
        foreach (var back in log.All.Where(r => r.State == CleanupState.PutBack)) FileExchange.Forget(back.Path, back.Id);
        if (!Directory.Exists(originals)) return;
        var known = log.All.Where(r => r.Open).Select(r => OriginalOf(r.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(originals, "*.gz").Where(f => !known.Contains(f)).ToList()) File.Delete(file);
    }

    /// <summary>Puts an original back, with what was written to the transcript since. The next pass finishes it.</summary>
    /// <exception cref="CleanupRefusedException"/>
    public async Task<CleanupRecord> PutBackAsync(CleanupRecord record, Func<CleanupSurroundings> look, CancellationToken ct)
    {
        var (path, id, trim, original) = (record.Path, record.Id, record.Trim!, record.Original!);
        if (WhyInUse(path, look()) is { } use) throw new CleanupRefusedException("in-use", use);
        FileExchange.Forget(path, id);
        var fresh = FileExchange.NewName(path, id);
        var before = FileFacts.Of(path);
        NeedRoom(path, trim.From + (before?.Size ?? 0));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = CreateOwn(fresh))
            {
                using (var hash = SHA256.Create())
                using (var zip = new GZipStream(File.OpenRead(OriginalOf(id)), CompressionMode.Decompress))
                using (var through = new CryptoStream(file, hash, CryptoStreamMode.Write, leaveOpen: true))
                {
                    zip.CopyTo(through);
                    through.FlushFinalBlock();
                    if (Convert.ToHexString(hash.Hash!) != original.Hash) throw new CleanupRefusedException("failed", "the kept original is damaged");
                }
                if (before is not null)
                {
                    using var now = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (HashOfFirst(now, trim.To) != original.TrimmedHash) throw new CleanupRefusedException("failed", "the transcript was changed by something else since it was trimmed");
                    now.CopyTo(file);
                }
                file.Flush(flushToDisk: true);
            }
            if (before is { } b) TakeOn(fresh, b);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CleanupRefusedException)
        {
            File.Delete(fresh);
            throw ex as CleanupRefusedException ?? new CleanupRefusedException("failed", "the kept original can't be read");
        }
        var back = record.To(CleanupState.PuttingBack, time.GetUtcNow()) with { Back = before is { } was ? new(was.Size, new FileInfo(fresh).Length) : null };
        await log.WriteAsync(back, ct).ConfigureAwait(false);
        var why = WhyInUse(path, look());
        if (why is null && before is { } then) why = FileExchange.Swap(path, id, then);
        else if (why is null)
            try { File.Move(fresh, path, overwrite: false); }
            catch (IOException) { why = "a session began to write it meanwhile"; }
        if (why is not null)
        {
            FileExchange.Forget(path, id);
            await log.WriteAsync(back.To(CleanupState.Trimmed, record.ChangedAt), ct).ConfigureAwait(false);
            throw new CleanupRefusedException("in-use", why);
        }
        Did?.Invoke(CleanupStep.ExchangedBack);
        return back;
    }

    private static string HashOfFirst(Stream file, long bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        while (bytes > 0 && file.Read(buffer, 0, (int)Math.Min(buffer.Length, bytes)) is var n and > 0)
        {
            hash.AppendData(buffer, 0, n);
            bytes -= n;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
