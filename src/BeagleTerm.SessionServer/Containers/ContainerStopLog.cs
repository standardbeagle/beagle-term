using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Containers;

[JsonConverter(typeof(JsonStringEnumConverter<ContainerStopState>))]
internal enum ContainerStopState
{
    /// <summary>The setting is to report: it would have been stopped, and nothing was done.</summary>
    Reported,
    /// <summary>Written down, and not known to be done. The next pass finishes it, or takes it back.</summary>
    Planned,
    /// <summary>Its containers are stopped. This is what can be started again.</summary>
    Stopped,
    /// <summary>They run again, whoever started them.</summary>
    Started,
    /// <summary>It was in use after all, and what had been done was taken back.</summary>
    TakenBack,
    /// <summary>A container of it was removed since, so there is nothing to start.</summary>
    Gone,
}

/// <param name="Restart">Its restart policy before the stop, which a start gives back.</param>
/// <param name="Pid">Its main process when it was stopped.</param>
internal sealed record StoppedContainer(string Id, string Name, string Restart, int Pid);

/// <summary>One stop, from the line written before it to its end.</summary>
/// <param name="Why">What was found, for a person.</param>
/// <param name="Problem">Why the last try did not work; null when none failed.</param>
internal sealed record ContainerStop(string Id, string Group, ContainerStopState State, DateTimeOffset At, DateTimeOffset ChangedAt,
    IReadOnlyList<StoppedContainer> Containers, double IdleMinutes, string Why, string? Problem = null)
{
    /// <summary>The one place that says what may follow what.</summary>
    public ContainerStop To(ContainerStopState next, DateTimeOffset at) => (State, next) switch
    {
        (ContainerStopState.Planned, ContainerStopState.Stopped or ContainerStopState.TakenBack or ContainerStopState.Started or ContainerStopState.Gone) or
        (ContainerStopState.Stopped, ContainerStopState.Started or ContainerStopState.Gone) => this with { State = next, ChangedAt = at, Problem = null },
        _ => throw new InvalidOperationException($"a container stop that is {State} can't become {next}"),
    };

    [JsonIgnore] public bool Open => State is ContainerStopState.Planned or ContainerStopState.Stopped;
}

/// <summary>
/// What was stopped, on disk before it is done (<c>container-stops.json</c>), so the next pass or the next server can finish it
/// and a person can undo it. The file is what counts: it is read again before each use, since the server before this one in a
/// live upgrade may still be ending a stop. Bounded: the oldest that are over go first, and one that can still be undone never does.
/// </summary>
internal sealed class ContainerStopLog
{
    internal const int MaxClosed = 300;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly string? _path;
    private readonly Lock _gate = new();
    private List<ContainerStop> _stops = [];

    /// <summary>The file is there and can't be read: nothing is stopped, since what was done before is not known.</summary>
    public string? Problem { get; private set; }

    public ContainerStopLog(string? path)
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
            var stops = File.Exists(path) ? JsonSerializer.Deserialize<List<ContainerStop>>(File.ReadAllText(path), Options) ?? [] : [];
            lock (_gate) _stops = stops;
            Problem = null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Problem = $"{Path.GetFileName(path)} can't be read ({ex.GetType().Name}), so nothing is stopped";
        }
    }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<ContainerStop> All { get { lock (_gate) return [.. _stops]; } }

    /// <summary>Adds or replaces one, and returns once it is on disk. One caller at a time (the duty's pass).</summary>
    public async Task WriteAsync(ContainerStop stop, CancellationToken ct)
    {
        Read();
        if (Problem is { } problem) throw new IOException(problem);
        List<ContainerStop> next = [.. All.Where(s => s.Id != stop.Id), stop];
        next.Sort((a, b) => a.At.CompareTo(b.At));
        var over = next.Count(s => !s.Open) - MaxClosed;
        if (over > 0) next.RemoveAll(s => !s.Open && s.Id != stop.Id && over-- > 0);
        if (_path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicFile.WriteAllTextAsync(_path, JsonSerializer.Serialize(next, Options), ct).ConfigureAwait(false);
        }
        lock (_gate) _stops = next;
    }
}
