using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// How often the judge was right, by what the user did with its marks (docs/design/chat-threads.md §7). Numbers only, never
/// a word of a message, in one file of this host's data directory. Nothing sends them anywhere: they decide whether
/// moving by itself is good enough to be offered.
/// </summary>
internal sealed class ThreadJudgeCounts(string? path, Action<string>? log = null)
{
    internal const string FileName = "thread-judge.json";

    /// <summary>Messages it answered about.</summary>
    public const string Judged = "judged";
    /// <summary>Marked as separate work.</summary>
    public const string Marked = "marked";
    /// <summary>A marked message the user moved to a thread.</summary>
    public const string Accepted = "accepted";
    /// <summary>A marked message the user chose to keep here.</summary>
    public const string Kept = "kept";
    /// <summary>A marked message that was sent here with nothing chosen.</summary>
    public const string Ignored = "ignored";
    /// <summary>A message that moved by itself.</summary>
    public const string Moved = "moved";
    /// <summary>A move of a marked message, or one made by itself, that the user undid.</summary>
    public const string Undone = "undone";
    /// <summary>A message it left alone that the user moved to a thread.</summary>
    public const string Missed = "missed";

    private readonly object _lock = new();
    private Dictionary<string, long>? _counts;

    public long this[string what]
    {
        get { lock (_lock) return Load().GetValueOrDefault(what); }
    }

    public void Add(string what)
    {
        lock (_lock)
        {
            var counts = Load();
            counts[what] = counts.GetValueOrDefault(what) + 1;
            if (path is null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var next = path + ".tmp";
                File.WriteAllText(next, JsonSerializer.Serialize(counts));
                File.Move(next, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke($"thread judge: counts not saved ({ex.GetType().Name})"); }
        }
    }

    private Dictionary<string, long> Load()
    {
        if (_counts is not null) return _counts;
        try
        {
            if (path is not null && File.Exists(path))
                _counts = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Invoke($"thread judge: counts not read ({ex.GetType().Name}); counting from nothing");
        }
        return _counts ??= [];
    }
}
