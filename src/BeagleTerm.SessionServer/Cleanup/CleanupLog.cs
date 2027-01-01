using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Cleanup;

[JsonConverter(typeof(JsonStringEnumConverter<CleanupKind>))]
internal enum CleanupKind
{
    /// <summary>A Claude transcript: the long tool output in it goes.</summary>
    Transcript,
    /// <summary>A file or folder in a temporary folder: it goes whole.</summary>
    Folder,
    /// <summary>A cache that stays: the files in it that nobody used lately go.</summary>
    Cache,
}

[JsonConverter(typeof(JsonStringEnumConverter<CleanupState>))]
internal enum CleanupState
{
    /// <summary>The setting is to report: it would have been done, and nothing was.</summary>
    Reported,
    /// <summary>Written down, and not known to be finished. The next pass finishes it, or takes it back.</summary>
    Planned,
    /// <summary>The transcript is trimmed and its original is kept: this is what can be put back.</summary>
    Trimmed,
    /// <summary>The original is being put back. Not known to be finished.</summary>
    PuttingBack,
    /// <summary>A person put the original back. The transcript stays as it is from now on.</summary>
    PutBack,
    /// <summary>Done, and there is nothing to put back.</summary>
    Freed,
    /// <summary>It was not done after all.</summary>
    TakenBack,
}

/// <summary>One file taking the name of another: how many bytes of the old one were read, and how many the new one has.</summary>
internal sealed record ExchangedBytes(long From, long To);

/// <summary>A compressed original among the kept ones. The hashes are of the file's bytes before and after, which is what a restore is held against.</summary>
internal sealed record KeptOriginal(long Bytes, string Hash, string TrimmedHash);

/// <summary>One thing the clean-up did, from the line written before it to its end.</summary>
/// <param name="Why">What was found, for a person.</param>
/// <param name="Bytes">What it freed, without what a kept original takes up; before it is done, what it would free.</param>
/// <param name="Problem">Why the last try did not work; null when none failed.</param>
internal sealed record CleanupRecord(string Id, CleanupKind Kind, string Path, CleanupState State, DateTimeOffset At, DateTimeOffset ChangedAt,
    string Why, long Bytes, string? Problem = null)
{
    public ExchangedBytes? Trim { get; init; }
    public ExchangedBytes? Back { get; init; }
    public KeptOriginal? Original { get; init; }
    /// <summary>As <see cref="CleanupItem.ByAge"/>.</summary>
    public bool ByAge { get; init; }

    /// <summary>The one place that says what may follow what.</summary>
    public CleanupRecord To(CleanupState next, DateTimeOffset at) => (State, next) switch
    {
        (CleanupState.Planned, CleanupState.Trimmed or CleanupState.Freed or CleanupState.TakenBack) or
        (CleanupState.Trimmed, CleanupState.PuttingBack or CleanupState.Freed) or
        (CleanupState.PuttingBack, CleanupState.PutBack or CleanupState.Trimmed) => this with { State = next, ChangedAt = at, Problem = null },
        _ => throw new InvalidOperationException($"a clean-up that is {State} can't become {next}"),
    };

    /// <summary>A later pass has something to do for it.</summary>
    [JsonIgnore] public bool Open => State is CleanupState.Planned or CleanupState.Trimmed or CleanupState.PuttingBack;
}

/// <summary>What was freed in one hour; less than nothing when an original was put back.</summary>
/// <param name="At">When the hour began, in milliseconds.</param>
/// <param name="ByAge">How much of it was of things that went by their age alone (<see cref="CleanupItem.ByAge"/>).</param>
/// <param name="CountByAge">How many things that were. Each is one whose maker has no handler for its end.</param>
internal sealed record FreedHour(long At, long Bytes, long ByAge = 0, int CountByAge = 0);

/// <summary>
/// What was cleaned up, on disk before it is done (<c>cleanups.json</c>), so the next pass or the next server can finish it and a
/// person can undo it, and how much was freed by the hour. The file is what counts: it is read again before each use, since the
/// server before this one in a live upgrade may still be ending a step. Bounded: the oldest that are over go first; one that can
/// still be undone, or that a person put back, never does.
/// </summary>
internal sealed class CleanupLog
{
    internal const int MaxClosed = 300;
    internal static readonly TimeSpan HoursKept = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed record Saved(IReadOnlyList<CleanupRecord> Records, IReadOnlyList<FreedHour> Hours, long Total)
    {
        public static readonly Saved Nothing = new([], [], 0);
    }

    private readonly string? _path;
    private readonly Lock _gate = new();
    private Saved _saved = Saved.Nothing;

    /// <summary>The file is there and can't be read: nothing is cleaned up, since what was done before is not known.</summary>
    public string? Problem { get; private set; }

    public CleanupLog(string? path)
    {
        _path = path;
        Read();
    }

    /// <summary>Takes up what the file says now.</summary>
    public void Read()
    {
        if (_path is not { } path) return;
        try
        {
            var saved = File.Exists(path) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Options) : Saved.Nothing;
            if (saved is not { Records: not null, Hours: not null }) throw new JsonException("parts are missing");
            lock (_gate) _saved = saved;
            Problem = null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Problem = $"{Path.GetFileName(path)} can't be read ({ex.GetType().Name}), so nothing is cleaned up";
        }
    }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<CleanupRecord> All { get { lock (_gate) return _saved.Records; } }

    /// <summary>By the hour, the oldest first.</summary>
    public IReadOnlyList<FreedHour> Hours { get { lock (_gate) return _saved.Hours; } }

    /// <summary>Since this host began to count.</summary>
    public long Total { get { lock (_gate) return _saved.Total; } }

    /// <summary>
    /// Adds or replaces one, and what it <paramref name="freed"/> at that, and returns once it is on disk. One caller at a time (the
    /// duty's pass).
    /// </summary>
    public async Task WriteAsync(CleanupRecord record, CancellationToken ct, long freed = 0)
    {
        Read();
        if (Problem is { } problem) throw new IOException(problem);
        Saved was;
        lock (_gate) was = _saved;
        List<CleanupRecord> records = [.. was.Records.Where(r => r.Id != record.Id), record];
        records.Sort((a, b) => a.At.CompareTo(b.At));
        var over = records.Count(r => !Stays(r)) - MaxClosed;
        if (over > 0) records.RemoveAll(r => !Stays(r) && r.Id != record.Id && over-- > 0);
        var hours = was.Hours;
        var nobodys = record is { ByAge: true, State: CleanupState.Freed };
        if (freed != 0 || nobodys)
        {
            var hour = record.ChangedAt.ToUnixTimeMilliseconds() / 3_600_000 * 3_600_000;
            var oldest = (record.ChangedAt - HoursKept).ToUnixTimeMilliseconds();
            var so = was.Hours.FirstOrDefault(h => h.At == hour) ?? new FreedHour(hour, 0);
            hours = [.. was.Hours.Where(h => h.At != hour && h.At > oldest), new FreedHour(hour, so.Bytes + freed, so.ByAge + (record.ByAge ? freed : 0), so.CountByAge + (nobodys ? 1 : 0))];
        }
        var next = new Saved(records, hours, was.Total + freed);
        if (_path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAllTextAsync(_path, JsonSerializer.Serialize(next, Options), ct).ConfigureAwait(false);
        }
        lock (_gate) _saved = next;
    }

    // One that was put back must not be trimmed again, for as long as its transcript is there.
    private static bool Stays(CleanupRecord r) => r.Open || (r.State == CleanupState.PutBack && File.Exists(r.Path));
}
