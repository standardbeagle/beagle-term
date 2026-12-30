using System.Text.Json;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>One directory the smart <c>cd</c> knows, and how it ranks now.</summary>
/// <param name="Path">A fully qualified directory of this host.</param>
/// <param name="Score">The frecency score at the time of the query (<see cref="FrecencyStore.ScoreOf"/>).</param>
internal sealed record FrecencyMatch(string Path, double Score);

/// <summary>
/// The built-in frecency record a host uses when it has no <c>zoxide</c> (docs/features/smart-cd.md). It follows zoxide's
/// own algorithm so a user moving between the two sees the same ranking:
/// <list type="bullet">
/// <item>a visit adds 1 to the directory's rank and stamps it (<see cref="Add"/>);</item>
/// <item>the score is the rank aged by recency — ×4 within the hour, ×2 within the day, ÷2 within the week, ÷4 after
/// (<see cref="ScoreOf"/>);</item>
/// <item>when the ranks add up past <see cref="MaxAge"/> every rank is scaled down to 90% of it and ranks under 1 are
/// forgotten (<c>_ZO_MAXAGE</c>);</item>
/// <item>a query matches the keywords in order, the last one inside the last path component, case-insensitively
/// (<see cref="Matches"/>).</item>
/// </list>
///
/// <para>
/// Bounded twice, as the storage rules ask: aging bounds the total rank, and <see cref="MaxEntries"/> bounds the count
/// (the lowest-scored go first) — aging alone lets ten thousand directories visited once each stay forever. The file is
/// <c>smart-cd.json</c> in the daemon's data directory (<see cref="Utilities.BeagleTermPaths.SmartCdPath"/>), read
/// once (capped at <see cref="MaxBytes"/>; an unreadable or oversized file is logged and read as empty), and written
/// behind the caller: staged, flushed and renamed, so a crash leaves the old record or the new one. A null path keeps
/// it in memory (tests).
/// </para>
/// </summary>
internal sealed class FrecencyStore
{
    internal const double MaxAge = 10_000;
    internal const int MaxEntries = 1_000;
    internal const long MaxBytes = 1024 * 1024;
    internal const int MaxPathChars = 4096;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="Setting">The user's smart cd setting as last sent (absent: never sent). An older build ignores it.</param>
    private sealed record Doc(int Version, List<Entry>? Entries, string? Setting = null);

    internal sealed record Entry(string Path, double Rank, DateTime LastAccessed);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _directoryExists;
    private readonly Dictionary<string, Entry> _entries;
    private readonly Lock _saveGate = new();
    private readonly Lock _queueLock = new();
    private bool _saveQueued;
    private Task _queuedSave = Task.CompletedTask;
    private volatile bool _frozen;
    private string? _setting;
    private DiskSpaceGuard? _space;

    public FrecencyStore(string? path, TimeProvider? time = null, Func<string, bool>? directoryExists = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _directoryExists = directoryExists ?? Directory.Exists;
        _entries = new Dictionary<string, Entry>(PathComparer);
        if (path is not null)
        {
            var doc = Load(path);
            _setting = doc.Setting;
            foreach (var e in doc.Entries ?? []) _entries[e.Path] = e;
        }
    }

    /// <summary>
    /// The user's setting as it last reached this host, kept beside the record: a daemon that restarts or takes over
    /// terminals sees visits before any window has connected, and must not record them for a user who said <c>off</c>.
    /// </summary>
    internal string? Setting
    {
        get { lock (_lock) return _setting; }
        set
        {
            lock (_lock)
            {
                if (_setting == value) return;
                _setting = value;
            }
            QueueSave();
        }
    }

    /// <summary>Test seam: runs when a save is staged and not yet in place.</summary>
    internal Action? StagedForTests { get; set; }

    /// <summary>
    /// Writes the file no more, before a live upgrade's successor reads it: from then on it is the successor's, and a
    /// late save here would put the older record over the newer one. Waits up to <paramref name="timeout"/> for a save
    /// under way; one on a disk that takes longer is given up before it is put in place. The order is a model:
    /// tests/Statewalk/models/smart-cd-record-handover.kdl.
    /// </summary>
    internal bool Freeze(TimeSpan timeout)
    {
        _frozen = true;
        if (!_saveGate.TryEnter(timeout)) return false;
        _saveGate.Exit();
        return true;
    }

    /// <summary>The handover did not happen: this daemon keeps the file, with what it noted meanwhile.</summary>
    internal void Thaw()
    {
        if (!_frozen) return;
        _frozen = false;
        QueueSave();
    }

    /// <summary>Directory names compare as the host's file system does.</summary>
    internal static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal int Count { get { lock (_lock) return _entries.Count; } }

    internal double TotalRank { get { lock (_lock) return _entries.Values.Sum(e => e.Rank); } }

    /// <summary>A visit to <paramref name="path"/>: rank + 1, stamped now; then aged and bounded.</summary>
    public void Add(string path)
    {
        if (Normalize(path) is not { } key) return;
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            _entries[key] = _entries.TryGetValue(key, out var e)
                ? e with { Rank = e.Rank + 1, LastAccessed = now }
                : new Entry(key, 1, now);
            AgeLocked();
            BoundLocked(now);
        }
        QueueSave();
    }

    /// <summary>Forgets <paramref name="path"/> (a directory that no longer exists).</summary>
    public void Remove(string path)
    {
        if (Normalize(path) is not { } key) return;
        bool removed;
        lock (_lock) removed = _entries.Remove(key);
        if (removed) QueueSave();
    }

    /// <summary>
    /// The directories matching <paramref name="keywords"/>, best first, never <paramref name="exclude"/> (the
    /// directory the caller is already in) and never one that no longer exists — which is forgotten on the way, as
    /// zoxide does. No keywords lists everything.
    /// </summary>
    public IReadOnlyList<FrecencyMatch> Query(IReadOnlyList<string> keywords, string? exclude = null, int limit = int.MaxValue)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var lowered = keywords.Where(k => k.Length > 0).Select(k => k.ToLowerInvariant()).ToArray();
        var excluded = exclude is null ? null : Normalize(exclude);
        List<Entry> candidates;
        lock (_lock)
            candidates = _entries.Values.Where(e => Matches(e.Path, lowered)
                && (excluded is null || !PathComparer.Equals(e.Path, excluded))).ToList();
        var result = new List<FrecencyMatch>();
        var gone = new List<string>();
        foreach (var e in candidates.OrderByDescending(e => ScoreOf(e, now)).ThenBy(e => e.Path, StringComparer.Ordinal))
        {
            if (result.Count >= limit) break;
            if (!_directoryExists(e.Path)) { gone.Add(e.Path); continue; }
            result.Add(new FrecencyMatch(e.Path, ScoreOf(e, now)));
        }
        foreach (var g in gone) Remove(g);
        return result;
    }

    /// <summary>The current score of <paramref name="path"/>, or 0 when the record does not have it.</summary>
    public double ScoreOfPath(string path)
    {
        if (Normalize(path) is not { } key) return 0;
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock) return _entries.TryGetValue(key, out var e) ? ScoreOf(e, now) : 0;
    }

    /// <summary>zoxide's score: the rank, aged by how long ago the directory was last visited.</summary>
    internal static double ScoreOf(Entry e, DateTime now)
    {
        var age = now - e.LastAccessed;
        if (age < TimeSpan.FromHours(1)) return e.Rank * 4;
        if (age < TimeSpan.FromDays(1)) return e.Rank * 2;
        if (age < TimeSpan.FromDays(7)) return e.Rank / 2;
        return e.Rank / 4;
    }

    /// <summary>
    /// zoxide's match: each keyword found in order, right to left, and the last keyword inside the last path component.
    /// <paramref name="loweredKeywords"/> are already lower case.
    /// </summary>
    internal static bool Matches(string path, IReadOnlyList<string> loweredKeywords)
    {
        if (loweredKeywords.Count == 0) return true;
        var rest = path.ToLowerInvariant().AsSpan();
        var last = loweredKeywords[^1];
        var idx = rest.LastIndexOf(last.AsSpan(), StringComparison.Ordinal);
        if (idx < 0) return false;
        if (rest[(idx + last.Length)..].IndexOfAny('/', '\\') >= 0) return false;
        rest = rest[..idx];
        for (var i = loweredKeywords.Count - 2; i >= 0; i--)
        {
            idx = rest.LastIndexOf(loweredKeywords[i].AsSpan(), StringComparison.Ordinal);
            if (idx < 0) return false;
            rest = rest[..idx];
        }
        return true;
    }

    /// <summary>A fully qualified, bounded path without a trailing separator (a root keeps its own); else null.</summary>
    internal static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPathChars || path.Any(char.IsControl)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return null;
            var full = Path.GetFullPath(path);
            return Path.GetPathRoot(full) == full ? full : Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>zoxide's aging: past <see cref="MaxAge"/> total rank, scale to 90% of it and drop what falls under 1.</summary>
    private void AgeLocked()
    {
        var total = _entries.Values.Sum(e => e.Rank);
        if (total <= MaxAge) return;
        var factor = 0.9 * MaxAge / total;
        foreach (var key in _entries.Keys.ToList())
        {
            var e = _entries[key];
            var rank = e.Rank * factor;
            if (rank < 1) _entries.Remove(key);
            else _entries[key] = e with { Rank = rank };
        }
    }

    /// <summary>At most <see cref="MaxEntries"/>: the lowest-scored go first.</summary>
    private void BoundLocked(DateTime now)
    {
        if (_entries.Count <= MaxEntries) return;
        foreach (var e in _entries.Values.OrderBy(e => ScoreOf(e, now)).ThenBy(e => e.LastAccessed)
                     .Take(_entries.Count - MaxEntries).ToList())
            _entries.Remove(e.Path);
    }

    private void QueueSave()
    {
        if (_path is null || _frozen) return;
        lock (_queueLock)
        {
            if (_saveQueued) return;
            _saveQueued = true;
            _queuedSave = Task.Run(() =>
            {
#if STATEWALK_SEAMS
                StatewalkSeams.At("smart-cd.save-queued");
#endif
                lock (_saveGate)
                {
                    lock (_queueLock) _saveQueued = false;
                    if (_frozen) return;
                    Doc snapshot;
                    lock (_lock) snapshot = new Doc(Version, [.. _entries.Values], _setting);
                    Save(snapshot);
                }
            });
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the queued save; false when the bound ran out.</summary>
    public bool Flush(TimeSpan timeout)
    {
        Task queued;
        lock (_queueLock) queued = _queuedSave;
        try { return queued.Wait(timeout); }
        catch (AggregateException) { return true; } // Save logs its own failures
    }

    private static Doc Load(string path)
    {
        var none = new Doc(Version, null);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return none;
            if (info.Length > MaxBytes) { ServerLog.Log($"smart cd: {path} is over {MaxBytes} bytes; ignored"); return none; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { ServerLog.Log($"smart cd: {path} is version {doc?.Version}; ignored"); return none with { Setting = doc?.Setting }; }
            return doc with
            {
                Entries = (doc.Entries ?? [])
                .Where(e => e is { Path: not null } && Normalize(e.Path) == e.Path && e.Rank is >= 1 and <= MaxAge)
                .OrderByDescending(e => e.Rank).Take(MaxEntries).ToList(),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"smart cd: {path} could not be read: {ex.GetType().Name}; starting with an empty record");
            return none;
        }
    }

    private void Save(Doc doc)
    {
        if (_path is null) return;
        // This process's own stage: in a live upgrade the other daemon may be writing its one beside it.
        var tmp = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_path}.{Environment.ProcessId}.tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            _space ??= new DiskSpaceGuard(_path, DiskSpaceGuard.HostFloor, "smart cd writes");
            if (!_space.HasRoom(out var transition))
            {
                if (transition is not null) ServerLog.Log($"smart cd: {transition}; visits are kept for this daemon's life only");
                return;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, Json);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            StagedForTests?.Invoke();
            if (_frozen) File.Delete(tmp); // the file became the successor's while this disk was slow
            else SharedFile.Replace(tmp, _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"smart cd: {_path} could not be written: {ex.GetType().Name}; visits are kept for this daemon's life only");
            try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
        }
    }
}
