using System.Text.Json;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// The user's answers to "trust this project's BeagleTerm config?" on this host
/// (docs/features/project-config.md): one decision per (repository root, config hash). A changed file
/// is a new hash, so nothing decided about the old bytes carries over to the new ones.
///
/// <para>
/// Persisted in <c>project-trust.json</c> in the daemon's data directory (per instance, like every
/// other daemon record; <see cref="ChoiceFile"/>). Bounded at <see cref="MaxEntries"/> — the oldest answer goes first,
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

    /// <summary>The question that lists everything a config asks for. An answer without it was given to one that could leave things out.</summary>
    internal const int CompleteQuestion = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<Entry>? Entries);

    /// <summary>
    /// One answer. <see cref="Root"/> is the repository root as this host spells it; <see cref="Question"/> is the form of the
    /// question it answered: <see cref="CompleteQuestion"/>, or 0 from before that was written down.
    /// </summary>
    internal sealed record Entry(string Root, string Hash, string Decision, DateTime At, int Question = 0);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly List<Entry> _entries = [];
    private readonly ChoiceFile _file;

    public ProjectTrustStore(string? path, TimeProvider? time = null, UnsavedChoices? unsaved = null)
    {
        _file = new ChoiceFile(path, "which projects you trust", Content, unsaved);
        _time = time ?? TimeProvider.System;
        if (path is not null) _entries.AddRange(Load(path));
    }

    /// <summary><see cref="Trusted"/>, <see cref="Declined"/>, or null when never answered for these bytes.</summary>
    public string? DecisionFor(string root, string hash) => AnswerFor(root, hash)?.Decision;

    /// <summary>The answer about these bytes, or null when never answered.</summary>
    internal Entry? AnswerFor(string root, string hash)
    {
        lock (_lock) return _entries.LastOrDefault(e => e.Root == root && e.Hash == hash);
    }

    /// <summary>
    /// Records the user's answer for (root, hash), replacing any earlier answer for that root. It holds at once. False when it is not
    /// on disk yet (<see cref="UnsavedChoices"/>).
    /// </summary>
    public bool Record(string root, string hash, string decision)
    {
        if (decision is not (Trusted or Declined)) throw new ArgumentOutOfRangeException(nameof(decision));
        lock (_lock)
        {
            // One answer per root: the bytes it was about are the only ones that can match again.
            _entries.RemoveAll(e => e.Root == root);
            _entries.Add(new Entry(root, hash, decision, _time.GetUtcNow().UtcDateTime, CompleteQuestion));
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
#if STATEWALK_SEAMS
        StatewalkSeams.At("trust.saving");
#endif
        return _file.Save();
    }

    private byte[] Content()
    {
        lock (_lock) return JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, [.. _entries]), Json);
    }
}
