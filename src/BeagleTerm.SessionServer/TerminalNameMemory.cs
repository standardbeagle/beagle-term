using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The last real session title each agent conversation had, kept across a daemon restart, so a terminal that resumes
/// the conversation (<c>claude --resume &lt;id&gt;</c>, <c>claude -c</c> whose SessionStart hook reports the id) is named
/// by it before the agent sets one again (docs/design/terminal-names.md, Decision 2).
///
/// <para>
/// Why it exists: Claude Code sets its terminal title only when it (re)decides what the conversation is about, so a
/// resumed conversation reads <c>Claude Code</c> until the next prompt — and every surface used to fall back to the
/// command line, which is how "labels for claude sessions are getting lost" on every restart and upgrade.
/// </para>
///
/// <para>
/// Keyed by the conversation (<see cref="KeyOf"/>), never by the process id (a resume is a new process). Holds titles
/// only — never a command line or a path. Persisted in <c>terminal-names.json</c> in the daemon's data directory:
/// staged, flushed and renamed over the old file, so a crash leaves the old titles or the new ones. Bounded at
/// <see cref="MaxEntries"/> (the least recently set goes first) and <see cref="MaxBytes"/> on read; an unreadable file
/// is logged and read as empty — a name falls back, nothing breaks. A null path keeps titles in memory only (tests).
/// </para>
///
/// <para>
/// The write is behind the caller, never on it. <see cref="Remember"/> is called from the 1 s activity tick and from
/// <c>process.*</c> handlers, and it used to stage, fsync and rename the file on that thread while holding the lock
/// every <see cref="TitleFor"/> needs — so on a disk another process saturated, one agent changing its topic held the
/// whole tick (every terminal's state) and every <c>process.list</c> that named an agent. Now it updates memory and
/// queues one background save; a burst of changes is one write of the latest titles, and the write takes the lock
/// only for the snapshot. <see cref="Flush"/> (bounded) drains it at shutdown.
/// </para>
/// </summary>
internal sealed class TerminalNameMemory
{
    internal const int MaxEntries = 256;
    internal const long MaxBytes = 256 * 1024;
    internal const int MaxKeyChars = 160;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<Entry>? Entries);

    internal sealed record Entry(string Key, string Title, DateTime At);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly List<Entry> _entries = [];
    private DiskSpaceGuard? _space;
    private readonly Lock _saveGate = new();
    private int _saveQueued;
    private volatile Task _queuedSave = Task.CompletedTask;

    public TerminalNameMemory(string? path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        if (path is not null) _entries.AddRange(Load(path));
    }

    /// <summary>
    /// The conversation a terminal runs, as a key: <c>claude:&lt;session id&gt;</c> from its resume record or its argv,
    /// <c>acp:&lt;id&gt;</c> from an agent record. Null when it names none (a bare
    /// <c>claude</c> before its hook reported, a shell).
    /// </summary>
    internal static string? KeyOf(ResumeCommand? resume, IReadOnlyList<string>? spawnArgv)
    {
        if (resume is { } r)
        {
            if (ResumeKinds.IsAgent(r.Kind) && r.AgentSessionId is { Length: > 0 } agentId) return Bound($"{r.Kind}:{agentId}");
            if (r.Kind == ResumeKinds.Argv && ClaudeTurnTail.FromArgv(r.Argv) is { SessionId: { } fromRecord }) return Bound($"claude:{fromRecord}");
        }
        if (spawnArgv is { Count: > 0 } && ClaudeTurnTail.FromArgv(spawnArgv) is { SessionId: { } fromArgv }) return Bound($"claude:{fromArgv}");
        return null;
    }

    private static string? Bound(string key) => key.Length <= MaxKeyChars ? key : null;

    /// <summary>The title last remembered for <paramref name="key"/>, or null.</summary>
    public string? TitleFor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (_lock) return _entries.LastOrDefault(e => e.Key == key)?.Title;
    }

    /// <summary>
    /// Remembers <paramref name="title"/> for <paramref name="key"/>. A title the conversation already has is not
    /// written again (the activity tick calls this every time it sees one).
    /// </summary>
    public void Remember(string? key, string? title)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(title)) return;
        var t = title.Trim();
        if (t.Length > TerminalNaming.MaxNameChars) t = t[..TerminalNaming.MaxNameChars];
        lock (_lock)
        {
            var i = _entries.FindLastIndex(e => e.Key == key);
            if (i >= 0 && _entries[i].Title == t) return;
            if (i >= 0) _entries.RemoveAt(i);
            _entries.Add(new Entry(key, t, _time.GetUtcNow().UtcDateTime));
            while (_entries.Count > MaxEntries) _entries.RemoveAt(0);
        }
        QueueSave();
    }

    /// <summary>
    /// Writes the titles off the caller's thread; a burst of changes is one write. The queued flag is cleared and the
    /// snapshot taken under <see cref="_saveGate"/>, so two saves never overlap and an older snapshot never lands last
    /// (the <c>CheckStore</c> shape), and a save queued after a change always sees it.
    /// </summary>
    private void QueueSave()
    {
        if (_path is null || Interlocked.Exchange(ref _saveQueued, 1) == 1) return;
        _queuedSave = Task.Run(() =>
        {
            lock (_saveGate)
            {
                Interlocked.Exchange(ref _saveQueued, 0);
                List<Entry> snapshot;
                lock (_lock) snapshot = [.. _entries];
                Save(snapshot);
            }
        });
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for every save queued so far to land. Returns false when the bound ran
    /// out (a stuck disk must not hold shutdown). The last queued save finishing implies every earlier one has.
    /// </summary>
    public bool Flush(TimeSpan timeout)
    {
        try { return _queuedSave.Wait(timeout); }
        catch (AggregateException) { return true; } // Save logs its own failures; a fault is still "done"
    }

    internal int Count { get { lock (_lock) return _entries.Count; } }

    private static List<Entry> Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"terminal names: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { ServerLog.Log($"terminal names: {path} is version {doc?.Version}; ignored"); return []; }
            return (doc.Entries ?? [])
                .Where(e => e is { Key.Length: > 0 and <= MaxKeyChars, Title.Length: > 0 and <= TerminalNaming.MaxNameChars })
                .TakeLast(MaxEntries).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"terminal names: {path} could not be read: {ex.GetType().Name}; resumed agents are named by their project until they set a title");
            return [];
        }
    }

    /// <summary>Test seam: runs on the writer just before the file is written — a block here is a stalled disk.</summary>
    internal Action? BeforeWriteForTests { get; set; }

    /// <summary>Stages, flushes and renames. Runs only under <see cref="_saveGate"/>, never under <see cref="_lock"/>.</summary>
    private void Save(List<Entry> entries)
    {
        if (_path is null) return;
        var tmp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            _space ??= new DiskSpaceGuard(_path, DiskSpaceGuard.FloorFromEnvironment(), "terminal name writes");
            if (!_space.HasRoom(out var transition))
            {
                if (transition is not null) ServerLog.Log($"terminal names: {transition}; titles are kept for this daemon's life only");
                return;
            }
            BeforeWriteForTests?.Invoke();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, entries), Json);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            SharedFile.Replace(tmp, _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"terminal names: {_path} could not be written: {ex.GetType().Name}; titles are kept for this daemon's life only");
            try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
        }
    }
}
