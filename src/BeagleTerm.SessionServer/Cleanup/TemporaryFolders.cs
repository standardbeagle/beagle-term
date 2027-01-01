using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Lifetimes;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>
/// What is left in the temporary folders: each thing at the top of one is judged by the record of whose it is
/// (docs/features/lifetimes.md), then by the process it names itself (<see cref="FolderOwner"/>), else by its age. In Claude Code's own
/// temporary folder each session's folder is one thing, or a session that runs would hold all the others.
/// </summary>
internal sealed class TemporaryFolders(ICleanupHost host, LifetimeKeeper? lifetimes, OpenThreads threads)
{
    /// <summary>After its owner has ended: what it started may still be putting things away.</summary>
    internal static readonly TimeSpan OwnerGone = TimeSpan.FromMinutes(10);
    /// <summary>Within this of a session's start, a folder is that session's.</summary>
    internal static readonly TimeSpan StartSlack = TimeSpan.FromMinutes(5);
    /// <summary>A thing with more files than this is not gone through, and stays.</summary>
    internal const int MaxFiles = 1_200_000;
    /// <summary>What the system or a program's convention puts at the top of a temporary folder, in use without being open.</summary>
    private static readonly string[] Others = ["systemd-private-*", "snap-private-tmp", ".X*-lock", ".*-unix"];
    private const string Trash = ".beagle-cleanup-";

    /// <summary>How far each transcript was read, and the scratch folders it named.</summary>
    private readonly Dictionary<string, (long Read, HashSet<string> Folders)> _scratch = new(StringComparer.Ordinal);

    private enum ThingIn { Folder, ClaudeFolder, Cache }

    /// <param name="Records">Whose things are; null when that can't be read.</param>
    private sealed record Around(CleanupSurroundings Host, IReadOnlySet<string> Scratch, DateTimeOffset? Unplaced, IReadOnlyList<LifetimeRecord>? Records);

    /// <summary>Where the last look ran out of time.</summary>
    private string? _next;

    /// <summary>What is made of each thing, and how many were not looked at within the <paramref name="limit"/>.</summary>
    public (IReadOnlyList<CleanupItem> Items, int Unread) Judge(CleanupSurroundings around, TimeSpan limit)
    {
        var (with, began, items) = (Claude(around), Stopwatch.GetTimestamp(), new List<CleanupItem>());
        var things = new List<(string Path, ThingIn Kind, TimeSpan Age)>();
        foreach (var folder in around.Settings.Folders)
        {
            if (!CleanupSettings.IsTemporary(folder.Path))
            {
                items.Add(new(CleanupKind.Folder, folder.Path, CleanupVerdict.Unproven, "it is a home folder or at the top of the disk, and no temporary folder"));
                continue;
            }
            if (!Directory.Exists(folder.Path)) continue;
            var (age, old) = (Age(folder.Path, around.Settings, around.Settings.FolderIdle), Age(folder.Path, around.Settings, around.Settings.CacheIdle));
            things.AddRange(Things(folder, with).Select(t => (t.Path, t.Kind, t.Kind == ThingIn.Cache ? old : age)));
        }
        things = [.. things.DistinctBy(t => t.Path)];
        var from = Math.Max(0, things.FindIndex(t => t.Path == _next));
        _next = null;
        for (var i = 0; i < things.Count; i++)
        {
            var (path, kind, age) = things[(from + i) % things.Count];
            if (i > 0 && Stopwatch.GetElapsedTime(began) > limit)
            {
                _next = path;
                return (items, things.Count - i);
            }
            if (Judge(path, kind, age, with) is { } item) items.Add(item);
        }
        return (items, 0);
    }

    /// <summary>The same judgement again, right before it is removed.</summary>
    public CleanupItem? JudgeAgain(string path, CleanupSurroundings around)
    {
        var with = Claude(around);
        foreach (var folder in around.Settings.Folders.Where(f => CleanupSettings.IsTemporary(f.Path) && path.StartsWith(f.Path + "/", StringComparison.Ordinal)))
            foreach (var (thing, kind) in Things(folder, with))
                if (thing == path) return Judge(path, kind, Age(folder.Path, around.Settings, kind == ThingIn.Cache ? around.Settings.CacheIdle : around.Settings.FolderIdle), with);
        return null;
    }

    private TimeSpan Age(string folder, CleanupSettings settings, TimeSpan idle) =>
        host.FullPercent(folder) >= settings.FullPercent && settings.FullIdle < idle ? settings.FullIdle : idle;

    private IEnumerable<(string Path, ThingIn Kind)> Things(CleanupFolder folder, Around around)
    {
        var settings = around.Host.Settings;
        foreach (var path in Entries(folder.Path))
        {
            var name = Path.GetFileName(path);
            if (folder.Only is { } only && !FileSystemName.MatchesSimpleExpression(only, name, ignoreCase: false)) continue;
            // Claude Code's folder; or one it was told to make its folder in, which goes as a whole when something says whose it is.
            if (name == ClaudeName ? IsOwnFolder(path) : HoldsClaude(path) && !HasOwner(path, around) && Sessions(Path.Combine(path, ClaudeName)).Any())
                foreach (var session in Sessions(name == ClaudeName ? path : Path.Combine(path, ClaudeName))) yield return (session, ThingIn.ClaudeFolder);
            else yield return (path, settings.Caches.Any(c => FileSystemName.MatchesSimpleExpression(c, name, ignoreCase: false)) ? ThingIn.Cache : ThingIn.Folder);
        }
    }

    private static IEnumerable<string> Sessions(string claude)
    {
        foreach (var inside in Entries(claude))
            // The folder of a project ("-home-me-work"), or of the sessions by their start.
            if ((Path.GetFileName(inside) is "s" or ['-', ..]) && IsOwnFolder(inside) && Entries(inside) is { Count: > 0 } sessions)
                foreach (var session in sessions) yield return session;
            else yield return inside;
    }

    /// <summary>A folder of this user's, and no link to one: what a link leads to has another path, by which everything else knows it.</summary>
    private static bool IsOwnFolder(string path)
    {
        try { return FileFacts.Of(path) is { IsFolder: true } facts && facts.Uid == FileFacts.Me; }
        catch (IOException) { return false; } // what can't be looked at is not Claude's
    }

    private static bool HoldsClaude(string path) => IsOwnFolder(path) && IsOwnFolder(Path.Combine(path, ClaudeName));

    private bool HasOwner(string path, Around around) => FolderOwner.Of(path, around.Host.Settings.OwnerFiles, host.Process) != OwnerState.Unknown
        || (lifetimes is not null && (around.Records is not { } records || records.Any(r => r.Thing == Thing.Folder(path))));

    private static string ClaudeName => $"claude-{FileFacts.Me}";

    private static List<string> Entries(string folder)
    {
        try { return [.. Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Null for what is nobody's business here: it is gone, or another user's.</summary>
    private CleanupItem? Judge(string path, ThingIn kind, TimeSpan idle, Around around)
    {
        var (now, settings) = (around.Host.Now, around.Host.Settings);
        var as_ = kind == ThingIn.Cache ? CleanupKind.Cache : CleanupKind.Folder;
        FileFacts top;
        try
        {
            if (FileFacts.Of(path) is not { } facts) return IsGarbled(path) ? Says(CleanupVerdict.Unproven, "its name can't be read") : null;
            if (facts.Uid != FileFacts.Me) return null;
            top = facts;
        }
        catch (IOException) { return Says(CleanupVerdict.Unproven, "it can't be looked at"); }
        if (settings.KeepsPath(path) is { } keep) return Says(CleanupVerdict.Stays, keep);
        if (Others.Any(o => FileSystemName.MatchesSimpleExpression(o, Path.GetFileName(path), ignoreCase: false))) return Says(CleanupVerdict.Stays, "the system or a display keeps it there");
        if (settings.KeepsInside(path)) return Says(CleanupVerdict.Stays, "something in it is on the keep list");
        if (kind == ThingIn.Cache) return JudgeCache(path, idle, around.Host);
        if (around.Host.Open.Holds(path)) return Says(CleanupVerdict.Stays, "a process has it open");

        if (IsScratch(path)) return Says(CleanupVerdict.Stays, "a Claude session uses it");
        // Whoever goes through a link has open what it leads to.
        if (top.IsLink && (Path.GetFileName(path) == ClaudeName || (CleanupSettings.RealPath(path) is var target && target != path && (around.Host.Open.Holds(target) || IsScratch(target)))))
            return Says(CleanupVerdict.Stays, "what the link leads to is in use");

        var (after, whose, byAge) = (idle, "nothing says whose it is", true);
        if (top.IsFolder)
        {
            if (Recorded(path, around.Records) is var (verdict, why) && verdict is not null) return Says(verdict.Value, why);
            else if (why.Length > 0) (after, whose, byAge) = (TimeSpan.Zero, why, false);
            else
                switch (FolderOwner.Of(path, settings.OwnerFiles, host.Process))
                {
                    case OwnerState.Runs: return Says(CleanupVerdict.Stays, "the process it belongs to runs");
                    case OwnerState.Ended: (after, whose, byAge) = (OwnerGone, "the process it belongs to has ended", false); break;
                }
        }
        var claudes = kind == ThingIn.ClaudeFolder || HoldsClaude(path);
        if (kind == ThingIn.ClaudeFolder && ClaudesOwn(path, top, around) is { } claude) return claude;
        if (claudes && kind != ThingIn.ClaudeFolder)
            foreach (var session in Sessions(Path.Combine(path, ClaudeName)))
                if (IsOwnFolder(session) && FileFacts.Of(session) is { } of && ClaudesOwn(session, of, around) is { } its) return its with { Path = path };

        var found = Contents(path, now - after);
        if (found.Problem is { } problem) return Says(CleanupVerdict.Unproven, problem);
        if (found.Newest > now - after) return Says(CleanupVerdict.Early, "something in it is new");
        if (claudes && around.Unplaced is { } start && found.Newest >= start - StartSlack)
            return Says(CleanupVerdict.Stays, "a Claude session that runs does not say which folder is its own");
        if (found.Inodes.Any(around.Host.Open.IsLocked)) return Says(CleanupVerdict.Stays, "a process has a file in it locked");
        var hours = Math.Floor((now - found.Newest).TotalHours);
        return new CleanupItem(as_, path, CleanupVerdict.Due, $"{whose}, and nothing in it changed for {(hours < 1 ? "some minutes" : hours == 1 ? "an hour" : $"{hours} hours")}", found.Bytes, byAge && kind == ThingIn.Folder);

        CleanupItem Says(CleanupVerdict verdict, string why) => new(as_, path, verdict, why);
        bool IsScratch(string at) => around.Scratch.Any(s => s == at || s.StartsWith(at + "/", StringComparison.Ordinal) || at.StartsWith(s + "/", StringComparison.Ordinal));
    }

    /// <summary>What the record of whose it is says: a verdict with its reason, a reason alone when it may go, or nothing.</summary>
    private (CleanupVerdict? Verdict, string Why) Recorded(string path, IReadOnlyList<LifetimeRecord>? records)
    {
        if (lifetimes is null) return (null, "");
        if (records is null) return (CleanupVerdict.Unproven, LifetimeKeeper.Unread);
        var thing = Thing.Folder(path);
        var record = records.FirstOrDefault(r => r.Thing == thing);
        if (lifetimes.WhyKept(thing, record, records) is { } kept) return (CleanupVerdict.Stays, kept);
        if (record is null) return (null, "");
        if (record.By.Runs) return (CleanupVerdict.Stays, "the server that made it runs");
        if (record.End.Kind == EndKind.Outlives) return (CleanupVerdict.Stays, "it was made to outlive its owner");
        return (null, record.Owner.Kind == OwnerKind.Server ? "its record says that it ends with its server, which has ended" : "");
    }

    private static CleanupItem? ClaudesOwn(string path, FileFacts top, Around around)
    {
        var host = around.Host;
        if (host.Threads is not { } use) return new(CleanupKind.Folder, path, CleanupVerdict.Unproven, host.ThreadsUnknown!);
        var parts = path.Split('/');
        var mine = use.HasId(TranscriptTrim.Uuid().Matches(parts[^1]).Select(m => m.Value))
            || (parts[^2] == "s" && host.Claudes.Any(c => c.StartedAt is { } at && (top.ChangedAt - at).Duration() <= StartSlack));
        return mine ? new(CleanupKind.Folder, path, CleanupVerdict.Stays, "a Claude session uses it") : null;
    }

    /// <summary>The scratch folders of the Claude sessions that run, as their transcripts name them, and since when one runs that names none.</summary>
    private Around Claude(CleanupSurroundings around)
    {
        var (folders, read) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var roots = threads.ProjectRoots;
        DateTimeOffset? unplaced = null;
        foreach (var claude in around.Claudes)
        {
            var placed = claude.Named;
            foreach (var file in claude.Ids.SelectMany(id => roots.Select(r => Capabilities.ClaudeSessionDirectory.Find(r, id))))
            {
                if (file is null || !read.Add(file.FullName)) continue;
                try { folders.UnionWith(ScratchIn(file.FullName)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { placed = false; }
            }
            if (!placed && claude.StartedAt is { } at && (unplaced is null || at < unplaced)) unplaced = at;
            else if (!placed && claude.StartedAt is null) unplaced = DateTimeOffset.MinValue + StartSlack;
        }
        foreach (var gone in _scratch.Keys.Except(read).ToList()) _scratch.Remove(gone);
        IReadOnlyList<LifetimeRecord>? records = null;
        try { records = lifetimes?.Store.List(); }
        catch (IOException) { }
        return new Around(around, folders, unplaced, records);
    }

    private HashSet<string> ScratchIn(string transcript)
    {
        var (from, folders) = _scratch.GetValueOrDefault(transcript, (0, []));
        foreach (var line in TranscriptLines.Read(transcript, from))
        {
            if (line[^1] != '\n') break; // still being written
            from += line.Length;
            if (line.AsSpan().IndexOf("\"scratchpadDirectory\""u8) < 0 || Encoding.UTF8.GetString(line) is not { } text) continue;
            for (var at = text.IndexOf("\"scratchpadDirectory\"", StringComparison.Ordinal); at >= 0; at = text.IndexOf("\"scratchpadDirectory\"", at + 1, StringComparison.Ordinal))
                if (text.IndexOf("\"/", at + 21, StringComparison.Ordinal) is var open and >= 0 && open - at < 30 && text.IndexOf('"', open + 1) is var close and > 0)
                    // The folder of the session, which the scratch folder is in.
                    if (Path.GetDirectoryName(text[(open + 1)..close].TrimEnd('/')) is { Length: > 1 } session) folders.Add(CleanupSettings.RealPath(session));
        }
        _scratch[transcript] = (from, folders);
        return folders;
    }

    private static CleanupItem JudgeCache(string path, TimeSpan idle, CleanupSurroundings around)
    {
        long bytes = 0;
        var count = 0;
        foreach (var (_, facts) in OldFiles(path, idle, around)) (bytes, count) = (bytes + facts.Allocated, count + 1);
        return count == 0 ? new(CleanupKind.Cache, path, CleanupVerdict.Early, "a cache in use, with no old file in it")
            : new(CleanupKind.Cache, path, CleanupVerdict.Due, $"{count} files of a cache that nobody wrote to for {idle.TotalHours} hours", bytes);
    }

    private static IEnumerable<(string Path, FileFacts Facts)> OldFiles(string folder, TimeSpan idle, CleanupSurroundings around)
    {
        foreach (var (path, facts) in Walk(folder, static () => { }))
            if (facts is { IsFile: true } f && f.Uid == FileFacts.Me && f.ChangedAt <= around.Now - idle && !around.Open.IsLocked(f.Inode) && !around.Open.Holds(path)) yield return (path, f);
    }

    /// <summary>Removes the old files of a cache. Returns what that freed.</summary>
    public long RemoveOldFiles(string cache, CleanupSurroundings around)
    {
        long freed = 0;
        foreach (var (path, facts) in OldFiles(cache, Age(Path.GetDirectoryName(cache)!, around.Settings, around.Settings.CacheIdle), around).ToList())
        {
            File.Delete(path);
            freed += facts.Allocated;
        }
        return freed;
    }

    private sealed record Found(long Bytes, DateTimeOffset Newest, List<ulong> Inodes, string? Problem);

    /// <summary>Goes through a thing until something in it is newer than <paramref name="since"/>, which is answer enough.</summary>
    private static Found Contents(string path, DateTimeOffset since)
    {
        var (bytes, newest, inodes, problem) = (0L, DateTimeOffset.MinValue, new List<ulong>(), (string?)null);
        try
        {
            foreach (var (_, facts) in Walk(path, () => problem = "something in it can't be read"))
            {
                if (facts.Uid != FileFacts.Me) problem ??= "files of another user are in it";
                // One with a second name stays on the disk.
                if (facts.IsFolder || facts.Links == 1) bytes += facts.Allocated;
                if (facts.ChangedAt > newest) newest = facts.ChangedAt;
                if (newest > since) return new(0, newest, inodes, null);
                inodes.Add(facts.Inode);
                if (inodes.Count > MaxFiles) return new(bytes, newest, inodes, "it holds too many files to go through");
            }
        }
        catch (IOException) { problem = "something in it can't be looked at"; }
        return new(bytes, newest, inodes, problem);
    }

    /// <summary>The thing itself and all in it. Links are not followed.</summary>
    private static IEnumerable<(string Path, FileFacts Facts)> Walk(string path, Action unreadable)
    {
        var open = new Stack<string>([path]);
        while (open.TryPop(out var at))
        {
            if (FileFacts.Of(at) is not { } facts)
            {
                if (IsGarbled(at)) unreadable();
                continue;
            }
            yield return (at, facts);
            if (!facts.IsFolder) continue;
            string[] inside;
            try { inside = Directory.GetFileSystemEntries(at); }
            catch (DirectoryNotFoundException) { continue; }
            catch (UnauthorizedAccessException)
            {
                unreadable();
                continue;
            }
            foreach (var entry in inside) open.Push(entry);
        }
    }

    /// <summary>A name that is no UTF-8 reaches .NET with marks in the place of its letters, and no file is found by it.</summary>
    private static bool IsGarbled(string path) => path.Contains('\uFFFD', StringComparison.Ordinal);

    /// <summary>The name under which a thing waits to be removed: whoever looks for it finds it whole or not at all.</summary>
    public static string TrashOf(string path, string id) => Path.Combine(Path.GetDirectoryName(path)!, Trash + id);

    /// <summary>Moves it aside, and looks once more whether a process has it open; if so, it gets its name back.</summary>
    /// <returns>Null, or why it was not done.</returns>
    public string? MoveAside(string path, string id)
    {
        var trash = TrashOf(path, id);
        FileFacts.Rename(path, trash);
        if (!host.Open().Holds(trash)) return null;
        FileFacts.Rename(trash, path);
        return "a process opened it meanwhile";
    }

    /// <summary>What a server that ended had moved aside: it gets its name back when a process has it open or wrote to it since, or else it goes.</summary>
    /// <param name="since">When it was found that it may go.</param>
    /// <returns>Null when it is gone, or why it is there.</returns>
    /// <exception cref="IOException">It can't get its name back, or something of it is left: it stays aside for the next time.</exception>
    public string? Settle(string path, string id, DateTimeOffset since)
    {
        var trash = TrashOf(path, id);
        // By when a file was written: removing half of it changed the folders, and the names of the files.
        var late = (since - DateTimeOffset.UnixEpoch).Ticks * 100;
        var why = host.Open().Holds(trash) ? "a process opened it meanwhile"
            : Walk(trash, static () => { }).Any(f => f.Facts.IsFile && f.Facts.ModifiedNs > late) ? "something was written to it meanwhile" : null;
        if (why is not null)
        {
            FileFacts.Rename(trash, path);
            return why;
        }
        Remove(trash);
        return null;
    }

    /// <summary>Removes what was moved aside; safe to repeat.</summary>
    /// <exception cref="IOException">Something of it is left.</exception>
    public static void Remove(string trash)
    {
        if (FileFacts.Of(trash) is not { } facts) return;
        if (!facts.IsFolder)
        {
            File.Delete(trash);
            return;
        }
        // A folder that is read-only, as Go's modules are, lets nothing in it go.
        foreach (var (path, inside) in Walk(trash, static () => { }))
            if (inside.IsFolder && (inside.Mode & 0x1C0) != 0x1C0 && inside.Uid == FileFacts.Me)
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(trash, recursive: true);
    }
}
