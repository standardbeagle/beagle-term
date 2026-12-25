using System.Text.Json;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// The user's answers to "trust this project's BeagleTerm config?" on this host
/// (docs/features/project-config.md): one decision per (repository root, config hash). A changed file
/// is a new hash, so nothing decided about the old bytes carries over to the new ones.
///
/// <para>
/// Persisted in <c>project-trust.json</c> in the daemon's data directory (per instance, like every
/// other daemon record): staged to a temp file, flushed and renamed over the old one, so a crash leaves
/// the old answers or the new ones. Bounded at <see cref="MaxEntries"/> — the oldest answer goes first,
/// logged — and at <see cref="MaxBytes"/> on read. A file that cannot be read is logged, left on disk and
/// treated as no answers: every config is then untrusted until asked again, which is the safe side.
/// A test or in-memory store (null path) keeps answers for its own life only.
/// </para>
/// </summary>
internal sealed class ProjectTrustStore
{
    internal const int MaxEntries = 1000;
    internal const long MaxBytes = 1024 * 1024;
    private const int Version = 1;

    internal const string Trusted = "trusted";
    internal const string Declined = "declined";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<Entry>? Entries);

    /// <summary>One answer. <see cref="Root"/> is the repository root as this host spells it.</summary>
    internal sealed record Entry(string Root, string Hash, string Decision, DateTime At);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly List<Entry> _entries = [];
    private DiskSpaceGuard? _space;

    public ProjectTrustStore(string? path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        if (path is not null) _entries.AddRange(Load(path));
    }

    /// <summary><see cref="Trusted"/>, <see cref="Declined"/>, or null when never answered for these bytes.</summary>
    public string? DecisionFor(string root, string hash)
    {
        lock (_lock) return _entries.LastOrDefault(e => e.Root == root && e.Hash == hash)?.Decision;
    }

    /// <summary>
    /// Records the user's answer for (root, hash), replacing any earlier answer for that root. False when it could not be saved: it
    /// then holds for this daemon's life only.
    /// </summary>
    public bool Record(string root, string hash, string decision)
    {
        if (decision is not (Trusted or Declined)) throw new ArgumentOutOfRangeException(nameof(decision));
        lock (_lock)
        {
            // One answer per root: the bytes it was about are the only ones that can match again.
            _entries.RemoveAll(e => e.Root == root);
            _entries.Add(new Entry(root, hash, decision, _time.GetUtcNow().UtcDateTime));
            while (_entries.Count > MaxEntries)
            {
                ServerLog.Log($"project trust: over {MaxEntries} answers; forgot the oldest ({_entries[0].Root})");
                _entries.RemoveAt(0);
            }
        }
        return Save();
    }

    /// <summary>Forgets every answer about <paramref name="root"/>; the next sight of its config asks again.</summary>
    public bool Forget(string root)
    {
        lock (_lock)
            if (_entries.RemoveAll(e => e.Root == root) == 0) return false;
        Save();
        return true;
    }

    internal int Count { get { lock (_lock) return _entries.Count; } }

    private static List<Entry> Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"project trust: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { ServerLog.Log($"project trust: {path} is version {doc?.Version}; ignored"); return []; }
            return (doc.Entries ?? [])
                .Where(e => e is { Root.Length: > 0, Hash.Length: 64 } && e.Decision is Trusted or Declined)
                .TakeLast(MaxEntries).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"project trust: {path} could not be read: {ex.GetType().Name}; every project config is untrusted until answered again");
            return [];
        }
    }

    /// <summary>Writes the answers as they stand: of two given at once, the one given first may be saved last, and must not undo the other.</summary>
    private bool Save()
    {
        if (_path is null) return true;
#if STATEWALK_SEAMS
        StatewalkSeams.At("trust.saving");
#endif
        lock (_lock)
        {
            var tmp = _path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                _space ??= new DiskSpaceGuard(_path, DiskSpaceGuard.FloorFromEnvironment(), "project trust writes");
                if (!_space.HasRoom(out var transition))
                {
                    if (transition is not null) ServerLog.Log($"project trust: {transition}; the answer holds for this daemon's life only");
                    return false;
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, [.. _entries]), Json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                SharedFile.Replace(tmp, _path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"project trust: {_path} could not be written: {ex.GetType().Name}; the answer holds for this daemon's life only");
                try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
                return false;
            }
        }
    }
}
