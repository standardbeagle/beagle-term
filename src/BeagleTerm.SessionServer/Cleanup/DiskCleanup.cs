using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.SessionServer.Lifetimes;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>
/// The host duty that trims old Claude transcripts and removes old temporary folders (docs/features/disk-cleanup.md). What may go is
/// judged by <see cref="TranscriptCleanup"/> and <see cref="TemporaryFolders"/>; the mode and the passes are the <see cref="HostDuty"/>'s.
/// Here is the order of a pass: what earlier ones left open is settled, then the largest things that are due go, each written down first
/// (<see cref="CleanupLog"/>) and looked at again right before, up to the limit.
/// </summary>
internal sealed class DiskCleanup : IDisposable
{
    internal const string EnvVar = "BEAGLE_DISK_CLEANUP";
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    internal const int DefaultLimit = 20, MostLimit = 500;
    /// <summary>How long a list shows the last look, rather than going through the disk again.</summary>
    internal static readonly TimeSpan LookHolds = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FailedRests = TimeSpan.FromHours(6);
    /// <summary>For one look at each of the two kinds, and for what one pass does after it.</summary>
    private static readonly TimeSpan LookWithin = TimeSpan.FromSeconds(15), ActWithin = TimeSpan.FromSeconds(60);

    private readonly ICleanupHost _host;
    private readonly Func<CleanupSettings> _settings;
    private readonly OpenThreads _threads;
    private readonly TimeProvider _time;
    private readonly HostDuty _duty;
    private readonly CleanupLog _log;
    private readonly TemporaryFolders _folders;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal), _flagged = new(StringComparer.Ordinal);
    /// <summary>What did not work, and when: it is left alone for a while, or it would fill the record at each pass.</summary>
    private readonly Dictionary<string, DateTimeOffset> _failed = new(StringComparer.Ordinal);
    private volatile int _limit;
    private volatile CleanupLook? _last;

    /// <param name="directory">Where its settings, records and kept originals are.</param>
    public DiskCleanup(ICleanupHost host, Func<CleanupSettings> settings, OpenThreads threads, CleanupPlaces directory, LifetimeKeeper? lifetimes = null,
        TimeProvider? time = null, string? envMode = null, Func<bool>? settled = null, Func<string, long?>? free = null)
    {
        _host = host;
        _settings = settings;
        _threads = threads;
        _time = time ?? TimeProvider.System;
        _duty = new HostDuty("cleanup", HostDutyMode.Report, envMode, directory.Settings, _time, settled) { AddSettings = s => s["limit"] = _limit };
        _limit = _duty.Saved.TryGetProperty("limit", out var saved) && saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var limit)
            && limit is >= 1 and <= MostLimit ? limit : DefaultLimit;
        _log = new CleanupLog(directory.Records);
        if (_log.Problem is { } problem) Log(problem);
        _folders = new TemporaryFolders(host, lifetimes, threads);
        Transcripts = new TranscriptCleanup(threads, _log, directory.Originals, _time) { Free = free ?? DiskSpaceGuard.QueryFreeBytes };
    }

    internal TranscriptCleanup Transcripts { get; }

    /// <summary>Why the settings file does not count, for the user; null when it does.</summary>
    public Func<string?> SettingsProblem { get; init; } = static () => null;

    /// <summary>Told once of each thing that can't be proven or does not work, for the state review: its path, and why.</summary>
    public Action<string, string>? Unproven { get; init; }

    public HostDutyMode Mode => _duty.Mode;
    public bool PinnedByEnvironment => _duty.PinnedByEnvironment;
    public int Limit => _limit;
    public CleanupSettings Settings => _settings();
    public IReadOnlyList<CleanupRecord> Records => _log.All;
    public IReadOnlyList<FreedHour> Hours => _log.Hours;
    public long Total => _log.Total;

    public void Start() => _duty.Start(Interval, PassAsync);

    public Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default) => _duty.SetModeAsync(mode, ct);

    /// <summary>How many things one pass may take.</summary>
    public Task<bool> SetLimitAsync(int limit, CancellationToken ct = default)
    {
        _limit = Math.Clamp(limit, 1, MostLimit);
        return _duty.SaveAsync(ct);
    }

    /// <summary>What a pass would make of everything now. Changes nothing.</summary>
    /// <param name="fresh">Goes through the disk, also when the last look is recent.</param>
    public async Task<CleanupLook> LookAsync(bool fresh, CancellationToken ct)
    {
        if (!fresh && _last is { } last && _time.GetUtcNow() - last.At < LookHolds) return last;
        // Off the caller's thread: it is disk work from the first line.
        return await Task.Run(() => _duty.AloneAsync(() => Task.FromResult(Look(Surroundings())), ct), ct).ConfigureAwait(false);
    }

    private CleanupSurroundings Surroundings() => CleanupSurroundings.Of(_host, _threads, _settings(), _time.GetUtcNow());

    private string? Problem => _log.Problem ?? SettingsProblem();

    private CleanupLook Look(CleanupSurroundings around)
    {
        if (around.Settings.Broken) return _last = new CleanupLook(around.Now, Problem ?? "its settings file can't be read", [], 0);
        var (folders, unseen) = _folders.Judge(around, LookWithin);
        var (transcripts, unread) = Transcripts.Judge(around, LookWithin);
        return _last = new CleanupLook(around.Now, Problem, [.. transcripts, .. folders], unseen + unread);
    }

    /// <summary>One pass by the mode: settle what is open, then do, or report, what is due.</summary>
    public Task<IReadOnlyList<CleanupRecord>> PassAsync(CancellationToken ct) => PassAsync(byHand: false, ct);

    /// <summary>The user's or the operator's own pass: as one in auto, whatever the mode.</summary>
    public Task<IReadOnlyList<CleanupRecord>> RunNowAsync(CancellationToken ct) => PassAsync(byHand: true, ct);

    private Task<IReadOnlyList<CleanupRecord>> PassAsync(bool byHand, CancellationToken ct) => Task.Run(() => _duty.AloneAsync<IReadOnlyList<CleanupRecord>>(async () =>
    {
        var done = new List<CleanupRecord>();
        _log.Read();
        if (_log.Problem is not null || !_duty.Settled) return done;
        bool Acts() => (byHand || Mode == HostDutyMode.Auto) && _duty.Settled;

        var around = Surroundings();
        foreach (var open in Records.Where(r => r.Open)) await SettleAsync(open, around, ct).ConfigureAwait(false);
        Transcripts.DropOrphans();
        var look = Look(around);
        foreach (var item in look.Items.Where(i => i.Verdict == CleanupVerdict.Unproven)) Flag(item.Path, item.Why);
        var due = look.Items.Where(i => i.Verdict == CleanupVerdict.Due).OrderByDescending(i => i.Bytes).ToList();
        foreach (var of in due.Where(i => i.ByAge).GroupBy(i => Path.GetDirectoryName(i.Path)!))
            Flag(of.Key, $"{of.Count()} things in it go by their age alone, such as {Path.GetFileName(of.First().Path)}: what makes them says neither whose they are nor when they end, and does not remove them");
        foreach (var rested in _failed.Where(f => around.Now - f.Value >= FailedRests).ToList()) _failed.Remove(rested.Key);
        if (!Acts())
        {
            if (Mode == HostDutyMode.Report) await ReportAsync(due, ct).ConfigureAwait(false);
            return done;
        }
        var began = Stopwatch.GetTimestamp();
        // One that was begun and did not work is settled by the next pass, and not begun a second time.
        foreach (var item in due.Where(d => !Records.Any(r => r.State == CleanupState.Planned && r.Path == d.Path) && (byHand || !_failed.ContainsKey(d.Path))).Take(Limit))
        {
            if (!Acts() || Stopwatch.GetElapsedTime(began) > ActWithin) break;
            if (await TakeAsync(item, ct).ConfigureAwait(false) is { } record) done.Add(record);
        }
        // What is due is another now.
        _last = null;
        return done;
    }, ct), ct);

    /// <returns>Null when it stayed after all.</returns>
    private async Task<CleanupRecord?> TakeAsync(CleanupItem item, CancellationToken ct)
    {
        var id = NewId();
        try
        {
            var record = item.Kind == CleanupKind.Transcript ? await Transcripts.TrimAsync(item, id, Surroundings, ct).ConfigureAwait(false)
                : await RemoveAsync(item, id, ct).ConfigureAwait(false);
            if (record is not null) Log($"{(item.Kind == CleanupKind.Transcript ? "trimmed" : item.Kind == CleanupKind.Cache ? "removed old files of" : "removed")} {item.Path}: {item.Why}");
            return record;
        }
        catch (CleanupRefusedException ex) { Log($"{item.Path} stays: {ex.Message}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await FailedAsync(id, item.Path, ex, ct).ConfigureAwait(false); }
        return null;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    private async Task<CleanupRecord?> RemoveAsync(CleanupItem item, string id, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var record = new CleanupRecord(id, item.Kind, item.Path, CleanupState.Planned, now, now, item.Why, item.Bytes) { ByAge = item.ByAge };
        await _log.WriteAsync(record, ct).ConfigureAwait(false);
        var around = Surroundings();
        var again = _folders.JudgeAgain(item.Path, around);
        var why = again is { Verdict: CleanupVerdict.Due } ? null : again?.Why ?? "it is gone";
        if (why is null && item.Kind == CleanupKind.Cache) record = record with { Bytes = _folders.RemoveOldFiles(item.Path, around) };
        else if (why is null)
        {
            why = _folders.MoveAside(item.Path, id);
            if (why is null) TemporaryFolders.Remove(TemporaryFolders.TrashOf(item.Path, id));
        }
        if (why is not null)
        {
            await _log.WriteAsync(record.To(CleanupState.TakenBack, _time.GetUtcNow()) with { Problem = why }, ct).ConfigureAwait(false);
            return null;
        }
        record = record.To(CleanupState.Freed, _time.GetUtcNow());
        await _log.WriteAsync(record, ct, freed: record.Bytes).ConfigureAwait(false);
        return record;
    }

    private async Task SettleAsync(CleanupRecord record, CleanupSurroundings around, CancellationToken ct)
    {
        try
        {
            if (record.Kind == CleanupKind.Transcript)
            {
                await Transcripts.SettleAsync(record, around, ct).ConfigureAwait(false);
                return;
            }
            // Whoever moved it aside had found that it may go, and may have ended before it looked who uses it.
            var begun = FileFacts.Of(TemporaryFolders.TrashOf(record.Path, record.Id)) is not null;
            var why = begun ? _folders.Settle(record.Path, record.Id, record.ChangedAt) : null;
            var done = begun ? why is null : record.Kind == CleanupKind.Folder && FileFacts.Of(record.Path) is null;
            await _log.WriteAsync(record.To(done ? CleanupState.Freed : CleanupState.TakenBack, _time.GetUtcNow()) with { Problem = why }, ct, freed: done ? record.Bytes : 0).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await FailedAsync(record.Id, record.Path, ex, ct).ConfigureAwait(false); }
    }

    /// <summary>The record stays open, so the next pass goes on with it.</summary>
    private async Task FailedAsync(string id, string path, Exception ex, CancellationToken ct)
    {
        Log($"{path} could not be cleaned up: {ex.GetType().Name}: {ex.Message}");
        Flag(path, $"it could not be cleaned up ({ex.GetType().Name})");
        _failed[path] = _time.GetUtcNow();
        if (_log.Problem is null && Records.FirstOrDefault(r => r.Id == id) is { Open: true } record)
            await _log.WriteAsync(record with { Problem = $"it did not work ({ex.GetType().Name}); the next pass tries again" }, ct).ConfigureAwait(false);
    }

    private void Flag(string path, string why)
    {
        if (_flagged.Add($"{path} {why}")) Unproven?.Invoke(path, why);
    }

    /// <summary>In report: one line for each thing that became due, which is what auto would have taken.</summary>
    private async Task ReportAsync(IReadOnlyList<CleanupItem> due, CancellationToken ct)
    {
        foreach (var item in due.Where(i => !_reported.Contains(i.Path)).Take(Limit))
        {
            _reported.Add(item.Path);
            if (Records.Any(r => r.State == CleanupState.Reported && r.Path == item.Path)) continue; // by the server before this one
            var now = _time.GetUtcNow();
            await _log.WriteAsync(new CleanupRecord(NewId(), item.Kind, item.Path, CleanupState.Reported, now, now, item.Why, item.Bytes), ct).ConfigureAwait(false);
        }
        _reported.IntersectWith(due.Select(i => i.Path));
    }

    /// <summary>Puts the original of a trimmed transcript back: by the record's id, the transcript's path or the thread's id.</summary>
    /// <exception cref="CleanupRefusedException"/>
    public Task<CleanupRecord> UndoAsync(string what, CancellationToken ct) => Task.Run(() => _duty.AloneAsync(async () =>
    {
        _log.Read();
        if (_log.Problem is { } problem) throw new CleanupRefusedException("failed", problem);
        var real = what.StartsWith('/') ? CleanupSettings.RealPath(what) : what;
        CleanupRecord? Named(params CleanupState[] states) => Records.LastOrDefault(r => r.Kind == CleanupKind.Transcript && states.Contains(r.State)
            && (r.Id == what || r.Path == real || Path.GetFileNameWithoutExtension(r.Path) == what));
        // The pass that trimmed it leaves the end of that to the next one, and there may be none: the mode is off.
        if (Named(CleanupState.Trimmed, CleanupState.Planned) is { State: CleanupState.Planned } begun)
        {
            await SettleAsync(begun, Surroundings(), ct).ConfigureAwait(false);
            if (Records.FirstOrDefault(r => r.Id == begun.Id) is { State: CleanupState.Planned }) throw new CleanupRefusedException("in-use", "it is being trimmed right now; try again in a minute");
        }
        var record = Named(CleanupState.Trimmed)
            ?? throw new CleanupRefusedException("not-found", "no original of that name is kept: only a trimmed transcript can be put back, for as long as its original is kept");
        try
        {
            var back = await Transcripts.PutBackAsync(record, Surroundings, ct).ConfigureAwait(false);
            Log($"{record.Path} was put back");
            return back;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"{record.Path} could not be put back: {ex.GetType().Name}: {ex.Message}");
            throw new CleanupRefusedException("failed", $"it did not work ({ex.GetType().Name})");
        }
    }, ct), ct);

    private static void Log(string text) => ServerLog.Log($"cleanup: {text}", "cleanup");

    public void Dispose() => _duty.Dispose();
}

/// <summary>Where the duty keeps what it needs: its settings, its records (null: in memory) and the originals.</summary>
internal sealed record CleanupPlaces(string? Settings, string? Records, string Originals);
