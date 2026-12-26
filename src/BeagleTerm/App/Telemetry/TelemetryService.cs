using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Telemetry;

namespace BeagleTerm.App.Telemetry;

/// <summary>What "Delete my data" did.</summary>
internal sealed record TelemetryDeleteResult(int Ids, int Deleted, int Failed, bool CollectorContacted);

/// <summary>
/// Usage statistics for the desktop window's process: the ONE place that decides, counts, queues and
/// sends (docs/privacy/telemetry.md). The frontend only asks the user and reports facts from a
/// closed list; the daemons count in memory and hand their counts over when asked
/// (<see cref="DaemonSource"/>); nothing else sends.
///
/// <para>
/// Nothing here runs on the UI thread or blocks a caller: recording is a dictionary update, and the
/// work that touches disk or network runs on a background loop that ticks hourly. A day is sent the
/// day after, once; a send that fails is tried at most <see cref="MaxAttempts"/> times across ticks
/// and then dropped. Every failure is silent to the user and logged by type only.
/// </para>
/// </summary>
internal sealed class TelemetryService : IDisposable
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan FirstTick = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan TickEvery = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private readonly AppFacts _app;
    private readonly TelemetryStore _store;
    private readonly ITelemetryTransport _transport;
    private readonly TimeProvider _time;
    private readonly TelemetrySchema _schema;
    private readonly TelemetryTally _tally;
    private readonly CancellationTokenSource _stop = new();

    private TelemetryEnvironment _env;
    private TelemetryState _state = new();
    private TelemetryDecision _decision = new(TelemetryMode.Disabled, "dev", false);
    private DateOnly _day;
    private string? _pendingId;
    private int _startupRecorded;
    /// <summary>1: what the daemon has counted is from before a yes, and its next answer is dropped.</summary>
    private int _daemonStartsOver;
    private readonly LinkedList<ErrorSignature> _recentErrors = new();
    /// <summary>Error signatures kept in memory for a feedback message the user reviews; never sent otherwise.</summary>
    public const int RecentErrorsKept = 16;
    private Task? _loop;

    public TelemetryService(TelemetryEnvironment env, AppFacts app, TelemetryStore store, ITelemetryTransport transport,
        TimeProvider? time = null, TelemetrySchema? schema = null)
    {
        _env = env;
        _app = app;
        _store = store;
        _transport = transport;
        _time = time ?? TimeProvider.System;
        _schema = schema ?? TelemetrySchema.Current;
        _tally = new TelemetryTally(_schema);
        _day = Today();
    }

    /// <summary>Asks the local daemon for its counts (and resets them there). Set by the window's router.</summary>
    public Func<CancellationToken, Task<TallySnapshot?>>? DaemonSource { get; set; }

    /// <summary>Raised (on any thread) when the status the frontend shows changed.</summary>
    public event Action? StatusChanged;

    public TelemetryDecision Decision { get { lock (_lock) return _decision; } }
    /// <summary>This build does not offer usage statistics (<see cref="TelemetryEnvironment.Withheld"/>).</summary>
    public bool Withheld => _env.Withheld;
    public AppFacts App => _app;
    public TelemetrySchema Schema => _schema;

    /// <summary>The collector to send to, or null: dry-run, or no collector deployed yet.</summary>
    public Uri? Collector => _env.Withheld || Decision.DryRun ? null : TelemetryPolicy.CollectorBase(_env);

    /// <summary>Reads the stored answer and any day a previous run left unfinished.</summary>
    public void Initialize()
    {
        lock (_lock)
        {
            // Decided from the environment first: a disabled build (a test host, CI, a dev instance,
            // DO_NOT_TRACK) never reads or writes the telemetry directory at all.
            Recompute();
            if (_env.Withheld || _decision.Mode == TelemetryMode.Disabled && !_env.E2eHook) return;
            _state = _store.LoadState();
            Recompute();
            if (_decision.Mode == TelemetryMode.On)
            {
                if (_store.LoadCurrent() is { } current)
                {
                    var saved = TelemetryPayload.TallyFromWire(current.Tally, _schema);
                    if (current.Day == _day) _tally.Merge(saved);
                    else if (current.Day < _day && !saved.IsEmpty) EnqueueLocked(current.Day, saved);
                    _store.DeleteCurrent();
                }
            }
            else
            {
                // A no (or a disabled build) keeps nothing on disk to send later.
                _store.ClearQueue();
                _store.DeleteCurrent();
            }
        }
        Count("app.start");
    }

    /// <summary>Starts the background loop. Idempotent.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_loop is not null || _env.Withheld || _decision.Mode == TelemetryMode.Disabled && !_env.E2eHook) return;
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstTick, _time, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try { await TickAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { DiagnosticLog.Log($"[Telemetry] tick failed ({ex.GetType().Name})"); }
                await Task.Delay(TickEvery, _time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    // ---- recording: cheap, any thread, a no-op unless counting is allowed ----

    public void Count(string feature)
    {
        if (!Decision.Recording) return;
        RollIfNewDay();
        _tally.Count(feature);
    }

    public void Time(string metric, TimeSpan elapsed)
    {
        if (!Decision.Recording) return;
        RollIfNewDay();
        _tally.Time(metric, elapsed);
    }

    public void Error(Exception ex, string process = ErrorSignature.Gui)
    {
        var decision = Decision;
        if (decision.Mode == TelemetryMode.Disabled && decision.DisabledReason != "dev") return;
        try
        {
            var signature = ErrorSignature.From(ex, process);
            lock (_recentErrors)
            {
                _recentErrors.AddLast(signature);
                while (_recentErrors.Count > RecentErrorsKept) _recentErrors.RemoveFirst();
            }
            if (!decision.Recording) return;
            RollIfNewDay();
            _tally.Error(signature);
        }
        catch
        {
            // Statistics never add a second failure to the first.
        }
    }

    /// <summary>Process start to the page's first status request, once per process.</summary>
    public void RecordStartupOnce(TimeSpan elapsed)
    {
        if (Interlocked.Exchange(ref _startupRecorded, 1) == 0) Time("startup", elapsed);
    }

    /// <summary>The process is crashing: count it and keep the day's counts, synchronously and best-effort.</summary>
    public void RecordCrash(Exception ex)
    {
        try
        {
            Count("crash.gui");
            Error(ex);
            if (Decision.Mode == TelemetryMode.On) PersistCurrent();
        }
        catch
        {
            // Never in the way of a crash report.
        }
    }

    // ---- the user's answer ----

    /// <summary>Records yes or no, from the first-run card or Settings.</summary>
    public void Decide(bool allow)
    {
        lock (_lock)
        {
            if (_decision.Mode == TelemetryMode.Disabled) return;
            var now = _time.GetUtcNow();
            var state = _state with
            {
                Decision = allow ? TelemetryState.Allowed : TelemetryState.Declined,
                DecidedAt = now,
                DecidedVersion = _app.Version,
                DecidedMajor = _app.Major,
                DecidedFingerprint = _schema.Fingerprint,
            };
            if (allow && state.InstallId is null)
            {
                // The id the preview showed is the id that is used.
                state = state with { InstallId = _pendingId ?? TelemetryStore.NewInstallId(), InstallIdCreated = now };
                _pendingId = null;
            }
            _state = state;
            _store.SaveState(_state);
            Recompute();
            if (!allow)
            {
                _store.ClearQueue();
                _store.DeleteCurrent();
            }
        }
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// The card was closed without an answer. Kept beside a yes and a no, and neither: nothing is counted from here on, no install id
    /// is made, and the question is not asked again. An answer already given, here or in another window's process, stands.
    /// </summary>
    public void Close()
    {
        lock (_lock)
        {
            RereadLocked();
            if (_decision.Mode != TelemetryMode.Ask || _decision.Closed) return;
            _state = _state with { Decision = TelemetryState.Closed, DecidedAt = null, DecidedVersion = null, DecidedMajor = 0, DecidedFingerprint = null };
            _store.SaveState(_state);
            Recompute();
        }
        StatusChanged?.Invoke();
    }

    /// <summary>While the question is open, another window's process may have been given the answer, or the X: the file says.</summary>
    private void RereadLocked()
    {
        if (_decision.Mode != TelemetryMode.Ask || _decision.Closed) return;
        _state = _store.LoadState();
        Recompute();
    }

    /// <summary>
    /// Today's batch exactly as it would be sent, built by the same code that sends — the first-run
    /// card's "See exactly what would be sent" and Settings show this.
    /// </summary>
    public async Task<JsonObject> PreviewAsync(CancellationToken ct)
    {
        if (Decision.Recording) await MergeDaemonAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            var id = _state.InstallId ?? (_pendingId ??= TelemetryStore.NewInstallId());
            return TelemetryPayload.Batch(id, _day, _app, _tally.Snapshot());
        }
    }

    public IReadOnlyList<JsonObject> Log() => _store.ReadLog();

    /// <summary>The most recent error signatures, for a feedback message's diagnostics (counted, newest first).</summary>
    public IReadOnlyList<ErrorCount> RecentErrors()
    {
        lock (_recentErrors)
            return _recentErrors.Reverse().GroupBy(e => e.Key)
                .Select(g => new ErrorCount(g.First(), g.Count())).ToList();
    }

    public Dictionary<string, object?> Status()
    {
        lock (_lock)
        {
            RereadLocked();
            var collector = _env.Withheld || _decision.DryRun ? null : TelemetryPolicy.CollectorBase(_env);
            return new Dictionary<string, object?>
            {
                ["mode"] = _decision.Mode switch
                {
                    TelemetryMode.Ask => "ask",
                    TelemetryMode.On => "on",
                    TelemetryMode.Off => "off",
                    _ => "disabled",
                },
                ["closed"] = _decision.Closed,
                ["reason"] = _decision.DisabledReason,
                ["dryRun"] = _decision.DryRun,
                ["collectorLive"] = collector is not null,
                ["endpoint"] = (collector ?? new Uri(TelemetryPolicy.DefaultCollector)).ToString(),
                ["installId"] = _state.InstallId,
                ["decidedAt"] = _state.DecidedAt?.ToString("o"),
                ["queued"] = _store.QueueCount,
                ["schemaVersion"] = _schema.Version,
            };
        }
    }

    /// <summary>What sending a feedback message did.</summary>
    public enum FeedbackOutcome { Sent, NoCollector, Rejected, Failed }

    /// <summary>
    /// Sends a feedback message the user reviewed (<see cref="FeedbackBuilder"/>) to the collector, once,
    /// with the same timeout as everything else, and logs it in the local log. Not tied to the install id
    /// and independent of the usage-statistics answer: it is a message the user chose to send.
    /// </summary>
    public async Task<FeedbackOutcome> SendFeedbackAsync(JsonObject payload, CancellationToken ct)
    {
        if (_env.Withheld) return FeedbackOutcome.NoCollector;   // nothing sent, so nothing logged either
        var collector = Collector;
        if (collector is null)
        {
            _store.Append(new SentEntry(_time.GetUtcNow(), "feedback", Decision.DryRun ? "dry-run" : "not-sent-no-collector", null, null, payload));
            return FeedbackOutcome.NoCollector;
        }
        var status = await _transport.PostAsync(new Uri(collector, "v1/feedback"), payload.ToJsonString(), ct).ConfigureAwait(false);
        var outcome = status is >= 200 and < 300 ? FeedbackOutcome.Sent
            : status is >= 400 and < 500 ? FeedbackOutcome.Rejected
            : FeedbackOutcome.Failed;
        _store.Append(new SentEntry(_time.GetUtcNow(), "feedback", outcome.ToString().ToLowerInvariant(), null, status, payload));
        return outcome;
    }

    // ---- delete and reset ----

    /// <summary>
    /// Asks the collector to delete every row of every install id this install still knows, then
    /// deletes everything kept locally (queue, today's counts, the log, the ids). The answer stays as
    /// it was; a later batch uses a new id.
    /// </summary>
    public async Task<TelemetryDeleteResult> DeleteMyDataAsync(CancellationToken ct)
    {
        if (_env.Withheld) return new TelemetryDeleteResult(0, 0, 0, false);   // the stored answer stays untouched
        List<string> ids;
        lock (_lock)
        {
            ids = new List<string>();
            if (_state.InstallId is { } id) ids.Add(id);
            ids.AddRange(_state.RetiredIds.Select(r => r.Id));
            ids = ids.Distinct(StringComparer.Ordinal).ToList();
        }
        var collector = Collector;
        int deleted = 0, failed = 0;
        if (collector is not null)
            foreach (var id in ids)
            {
                var status = await _transport.DeleteAsync(new Uri(collector, "v1/install/" + id), ct).ConfigureAwait(false);
                if (status is >= 200 and < 300 or 404) deleted++;
                else failed++;
            }

        lock (_lock)
        {
            _tally.Drain();
            _store.ClearQueue();
            _store.DeleteCurrent();
            _store.ClearLog();
            // Ids the collector did not confirm are kept so a later attempt can name them again.
            var kept = failed > 0 ? ids.Select(i => new TelemetryState.RetiredId(i, _time.GetUtcNow())).ToList() : [];
            _state = _state with { InstallId = null, InstallIdCreated = null, RetiredIds = kept };
            _pendingId = null;
            _store.SaveState(_state);
        }
        var outcome = collector is null ? "local-only" : failed == 0 ? "deleted" : "partly-failed";
        _store.Append(new SentEntry(_time.GetUtcNow(), "delete", outcome, null, null,
            new JsonObject { ["ids"] = ids.Count, ["deleted"] = deleted, ["failed"] = failed }));
        StatusChanged?.Invoke();
        return new TelemetryDeleteResult(ids.Count, deleted, failed, collector is not null);
    }

    /// <summary>A new random install id from now on; the old one is kept only so "Delete my data" can still name it.</summary>
    public void ResetInstallId()
    {
        if (_env.Withheld) return;   // the state was never read: saving it would erase the stored answer
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var retired = _state.RetiredIds.ToList();
            if (_state.InstallId is { } old) retired.Add(new TelemetryState.RetiredId(old, now));
            _state = _state with
            {
                InstallId = _state.Decision == TelemetryState.Allowed ? TelemetryStore.NewInstallId() : null,
                InstallIdCreated = _state.Decision == TelemetryState.Allowed ? now : null,
                RetiredIds = retired.TakeLast(16).ToList(),
            };
            _pendingId = null;
            _store.SaveState(_state);
        }
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// The E2E backend's reset (<see cref="TelemetryEnvironment.E2eHook"/>): forget the answer and run in
    /// dry-run, so a spec can see the first-run card. Refused on the default instance and without the hook.
    /// </summary>
    public bool ResetForE2e()
    {
        if (_env.Withheld || !_env.E2eHook || _env.IsDefaultInstance) return false;
        lock (_lock)
        {
            _store.DeleteEverything();
            _env = _env with { Switch = "dry-run", DoNotTrack = null };
            _state = new TelemetryState();
            _pendingId = null;
            _tally.Drain();
            Recompute();
        }
        StatusChanged?.Invoke();
        return true;
    }

    // ---- the background tick ----

    /// <summary>One tick: collect the daemon's counts, close a finished day, rotate the id, send what is due.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var decision = Decision;
        if (!decision.Recording) return;
        await MergeDaemonAsync(ct).ConfigureAwait(false);
        RollIfNewDay();
        if (decision.Mode != TelemetryMode.On) return;
        RotateIdIfDue();
        PersistCurrent();
        await SendQueuedAsync(ct).ConfigureAwait(false);
    }

    private async Task MergeDaemonAsync(CancellationToken ct)
    {
        if (DaemonSource is not { } source) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            if (await source(cts.Token).ConfigureAwait(false) is not { } snapshot) return;
            if (Interlocked.Exchange(ref _daemonStartsOver, 0) == 0 && Decision.Recording) _tally.Merge(snapshot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[Telemetry] daemon counts unavailable ({ex.GetType().Name})");
        }
    }

    internal async Task SendQueuedAsync(CancellationToken ct)
    {
        var today = Today();
        var collector = Collector;
        var dryRun = Decision.DryRun;
        foreach (var q in _store.ListQueue())
        {
            ct.ThrowIfCancellationRequested();
            if (q.Day >= today) continue;
            if (Decision.Mode != TelemetryMode.On) return;   // the user said no mid-tick

            var json = q.Batch.ToJsonString();
            using (var doc = JsonDocument.Parse(json))
                if (_schema.ValidateBatch(doc.RootElement).Count > 0)
                {
                    Record("batch", "dropped-invalid", q, null);
                    _store.Dequeue(q);
                    continue;
                }

            if (dryRun || collector is null)
            {
                // Nothing to send to: logged as what would have gone, then dropped (the queue is bounded either way).
                Record("batch", dryRun ? "dry-run" : "not-sent-no-collector", q, null);
                _store.Dequeue(q);
                continue;
            }

            var attempts = q.Attempts + 1;
            var status = await _transport.PostAsync(new Uri(collector, "v1/batch"), json, ct).ConfigureAwait(false);
            if (status is >= 200 and < 300)
            {
                Record("batch", "sent", q, status);
                _store.Dequeue(q);
            }
            else if (status is >= 400 and < 500 and not 408 and not 429)
            {
                Record("batch", "rejected", q, status);   // the collector will never take it: never retried
                _store.Dequeue(q);
            }
            else if (attempts >= MaxAttempts)
            {
                Record("batch", "dropped-after-retries", q, status);
                _store.Dequeue(q);
            }
            else
            {
                _store.SetAttempts(q, attempts);
            }
        }
    }

    private void Record(string kind, string outcome, TelemetryStore.Queued q, int? status) =>
        _store.Append(new SentEntry(_time.GetUtcNow(), kind, outcome, TelemetryStore.Day(q.Day), status, q.Batch));

    private void RollIfNewDay()
    {
        var today = Today();
        lock (_lock)
        {
            if (_day == today) return;
            var closing = _tally.Drain();
            var day = _day;
            _day = today;
            if (_decision.Mode == TelemetryMode.On && !closing.IsEmpty) EnqueueLocked(day, closing);
        }
    }

    private void EnqueueLocked(DateOnly day, TallySnapshot tally)
    {
        if (_state.InstallId is not { } id) return;
        var batch = TelemetryPayload.Batch(id, day, _app, tally);
        using var doc = JsonDocument.Parse(batch.ToJsonString());
        var errors = _schema.ValidateBatch(doc.RootElement);
        if (errors.Count > 0)
        {
            // A bug, not a user's data: the batch is dropped whole rather than trimmed into shape.
            DiagnosticLog.Log($"[Telemetry] batch for {TelemetryStore.Day(day)} failed the schema ({errors.Count} problems); dropped");
            return;
        }
        _store.Enqueue(day, batch);
    }

    private void RotateIdIfDue()
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var retired = _state.RetiredIds.Where(r => now - r.RetiredAt < TelemetryStore.IdLifetime).ToList();
            var changed = retired.Count != _state.RetiredIds.Count;
            var state = _state with { RetiredIds = retired };
            if (state.InstallId is { } id && state.InstallIdCreated is { } created && now - created >= TelemetryStore.IdLifetime)
            {
                retired.Add(new TelemetryState.RetiredId(id, now));
                state = state with { InstallId = TelemetryStore.NewInstallId(), InstallIdCreated = now };
                changed = true;
            }
            if (!changed) return;
            _state = state;
            _store.SaveState(_state);
        }
    }

    private void PersistCurrent()
    {
        DateOnly day;
        TallySnapshot snapshot;
        lock (_lock)
        {
            if (_decision.Mode != TelemetryMode.On) return;
            day = _day;
            snapshot = _tally.Snapshot();
        }
        if (snapshot.IsEmpty) _store.DeleteCurrent();
        else _store.SaveCurrent(day, TelemetryPayload.TallyToWire(snapshot));
    }

    /// <summary>
    /// Decides again. Without permission to count nothing counted is kept, and a yes after that starts at zero: this
    /// process's counts go now, and once more then (a count may have been on its way); the daemon's go with its next answer.
    /// </summary>
    private void Recompute()
    {
        var before = _decision;
        _decision = TelemetryPolicy.Decide(_env, _state, _app.Major, _schema.Fingerprint);
        if (!before.Recording || !_decision.Recording) _tally.Drain();
        if (!_decision.Recording) Volatile.Write(ref _daemonStartsOver, 1);
        else if (!before.Recording && Volatile.Read(ref _daemonStartsOver) == 1) _ = MergeDaemonAsync(_stop.Token);
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    public void Dispose()
    {
        _stop.Cancel();
        try { PersistCurrent(); } catch { /* shutting down */ }
        _stop.Dispose();
    }
}
