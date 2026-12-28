using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>What the daemon keeps of one add-on across its own restarts: what Settings shows, and what it has already said.</summary>
internal sealed class AddonRecord
{
    public string? State { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    public string? LastOutput { get; set; }
    /// <summary>The configuration (<see cref="AddonEntry.Fingerprint"/>) whose problem the user was told about: not told again.</summary>
    public string? NotifiedFingerprint { get; set; }
    /// <summary>Which problem that was (<see cref="AddonStates.Missing"/>, <see cref="AddonStates.CrashLoop"/> or <see cref="AddonStates.Unsure"/>).</summary>
    public string? NotifiedState { get; set; }
    /// <summary>The configuration a stop (missing, crash loop, may be running, ended) is for: a different one starts again.</summary>
    public string? StoppedFingerprint { get; set; }
    /// <summary>The entry (<see cref="AddonEntry.Stamp"/>) somebody added or changed through the daemon: any other one is a hand edit, said once.</summary>
    public string? KnownFingerprint { get; set; }
    /// <summary>That entry has this server run its command, as opposed to one that is off, another machine's, or started by something else.</summary>
    public bool KnownRunsHere { get; set; }
    public void Know(AddonEntry entry, string machine) =>
        (KnownFingerprint, KnownRunsHere) = (entry.Stamp, entry is { Outside: false, Enabled: true } && entry.RunsOn(machine));
    /// <summary>
    /// The configuration that was started and must not be started again by itself (<see cref="RestartRules.Never"/>): written
    /// before the start, so a server or a computer that goes away under it cannot make it run twice.
    /// </summary>
    public string? RanFingerprint { get; set; }
    /// <summary>
    /// Set: a tman run of it may live, so nothing is started before tman has said that none does. A run started before this time
    /// says nothing about the service.
    /// </summary>
    public DateTimeOffset? RunsSince { get; set; }
    /// <summary>What it said when it reported an error, while the notice of it stands.</summary>
    public string? SaidError { get; set; }
    /// <summary><see cref="RunsSince"/> is there only because the records were lost: on a host without tman it means nothing.</summary>
    public bool RunsGuessed { get; set; }
    /// <summary>The terminal it was started in without tman: a live tman run beside it is a second copy.</summary>
    public string? Direct { get; set; }
    /// <summary>The tman run that was last shown as the service.</summary>
    public string? RunId { get; set; }
    /// <summary>The last runs whose end has no word on the service any more: decided on, or asked for by a server.</summary>
    public List<string>? DoneRuns { get; set; }
    /// <summary>The configuration (<see cref="AddonEntry.Fingerprint"/>) the last tman run was started with.</summary>
    public string? RunFor { get; set; }
    /// <summary>The rules (<see cref="RecycleRules.Stamp"/>) the last tman run was given to recycle it by; null: none.</summary>
    public string? RunRecycle { get; set; }
    /// <summary>The leak the user was told of (its run and time), while that notice stands.</summary>
    public string? SaidLeak { get; set; }
    /// <summary>tman has no live run of it, or the user said so.</summary>
    public void NoRun() => (RunsSince, RunId, RunsGuessed) = (null, null, false);

    /// <summary>For an entry of the same name that is added again: new, except that a run of the old one may still live.</summary>
    public AddonRecord ForNewEntry() => new() { RunsSince = RunsSince, RunsGuessed = RunsGuessed, DoneRuns = DoneRuns };

    /// <summary>The file does not name it any more; kept until tman names no live run of it.</summary>
    public bool Removed { get; set; }
    /// <summary>
    /// The command its program reported to be continued with (OSC 7577), for one start in place of the declared one after it was
    /// cut off or failed; <see cref="ResumeFor"/> is the configuration that program ran as.
    /// </summary>
    public string[]? ResumeArgv { get; set; }
    public string? ResumeCwd { get; set; }
    public string? ResumeFor { get; set; }
    /// <summary>The configuration <see cref="ProcessId"/> was started with; an entry may have changed since. Null when that is not known.</summary>
    public string? StartedFor { get; set; }
    /// <summary>It was started with a reported command, not with the declared one.</summary>
    public bool Continued { get; set; }
    /// <summary>The process the daemon last ran it as: the next one takes the record its shutdown left for it.</summary>
    public string? ProcessId { get; set; }
}

/// <summary>
/// <c>addons-state.json</c> (<see cref="BeagleTerm.Utilities.BeagleTermPaths.AddonsStatePathFor"/>): bounded (one record
/// per declared add-on, each text capped), written whole through a temp file, never fatal — a state that cannot be read
/// or written costs the history, never an add-on.
/// </summary>
internal sealed class AddonStateFile(string? path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const int MaxBytes = 1024 * 1024;

    /// <summary>There was a file, and it could not be read: what already ran once is not known.</summary>
    public bool Unread { get; private set; }

    public Dictionary<string, AddonRecord> Load()
    {
        if (path is null) return New();
        try
        {
            if (!File.Exists(path)) return New();
            if (AddonConfigFile.ReadBounded(path, MaxBytes) is not { } text)
            {
                Unread = true;
                return New();
            }
            var records = New();
            foreach (var (name, record) in JsonSerializer.Deserialize<Dictionary<string, AddonRecord>>(text, Json) ?? [])
                if (record is not null) records[name] = record;
            return records;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Unread = true;
            ServerLog.Log($"addons: {path} not read ({ex.GetType().Name}); starting without the last states");
            return New();
        }
    }

    /// <summary>By name whatever its case, as the add-ons are.</summary>
    private static Dictionary<string, AddonRecord> New() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False when the records are not on disk.</summary>
    public bool Save(IReadOnlyDictionary<string, AddonRecord> records)
    {
        if (path is null) return true;
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var text = JsonSerializer.Serialize(records.Take(SupervisedKind.Service.Max * 2).ToDictionary(), Json);
            if (text.Length > MaxBytes) { ServerLog.Log("addons: state not saved: larger than its bound"); return false; }
            // A reported command and a program's last output may hold what only the user may read.
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                BeagleTerm.Utilities.OwnerOnlyFile.WriteAllText(temp, text, flushToDisk: true);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"addons: state not saved ({ex.GetType().Name})");
            return false;
        }
    }
}
