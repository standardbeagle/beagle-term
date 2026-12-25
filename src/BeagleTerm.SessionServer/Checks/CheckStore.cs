namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// The daemon's check runs: every run in flight, the latest finished run per (repoRoot, kind, tool), and a
/// short history behind those — in memory, bounded, and mirrored to a small file on this host
/// (<see cref="CheckRecordFile"/>) so a daemon restart keeps the record of how the last build went.
/// A restart never re-runs anything: what comes back is marked <see cref="CheckRun.Recovered"/>.
///
/// <para>
/// One host per daemon, so "host" in the key is implicit: each daemon's store is that host's.
/// Every change is announced once through <see cref="Changed"/> (the RPC handler pushes it to windows and
/// onto the event bus); the store itself knows nothing of clients.
/// </para>
/// </summary>
internal sealed class CheckStore
{
    /// <summary>Finished runs kept, all keys together. Latest-per-key runs are evicted last.</summary>
    internal const int MaxHistory = 100;
    /// <summary>Runs in flight at once. A spawn loop of test runners cannot grow the store past this.</summary>
    internal const int MaxRunning = 64;

    internal enum Phase { Started, Updated, Finished }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, CheckRun> _running = new(StringComparer.Ordinal);
    private readonly List<CheckRun> _finished = []; // oldest first
    private readonly CheckRecordFile? _file;
    private readonly TimeProvider _time;
    private int _saveQueued;

    private readonly Announcements _announcements = new("check store");

    /// <summary>
    /// Called outside the lock with a copy of the run, after every change and in the order the changes were made: a run's
    /// findings are published off the thread that ends it, and must not be announced as "running" after its end.
    /// </summary>
    public Action<CheckRun, Phase>? Changed { get; set; }

    /// <summary>Test seam: runs after a change was made and before it is announced.</summary>
    internal Action<Phase>? AnnouncingForTest { get; set; }

    public CheckStore(CheckRecordFile? file = null, TimeProvider? time = null)
    {
        _file = file;
        _time = time ?? TimeProvider.System;
        if (_file is not null)
        {
            foreach (var run in _file.Load())
            {
                run.Recovered = true;
                _finished.Add(run);
            }
            _finished.Sort((a, b) => Nullable.Compare(a.EndedAt, b.EndedAt));
            TrimLocked();
        }
    }

    public DateTime Now => _time.GetUtcNow().UtcDateTime;

    public static string NewId() => "chk-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Told the folder of a run about to start, before it is in the list.</summary>
    internal Action<string?>? Beginning { get; set; }

    /// <summary>Starts a run. Returns its copy.</summary>
    public CheckRun Begin(CheckRun run)
    {
        if (run.State == CheckStates.Running) Beginning?.Invoke(run.Cwd ?? run.RepoRoot);
        CheckRun copy;
        lock (_gate)
        {
            if (_running.Count >= MaxRunning)
            {
                // The oldest in-flight record goes; its process may still run, but nobody will learn its end here.
                var oldest = _running.Values.MinBy(r => r.StartedAt)!;
                _running.Remove(oldest.Id);
                oldest.State = CheckStates.Cancelled;
                oldest.EndedAt = Now;
                // It ended as far as this store can tell: kept in the history like any other end.
                _finished.Add(oldest);
                TrimLocked();
                AnnounceLocked(oldest.Copy(), Phase.Finished);
                ServerLog.Log($"check store full ({MaxRunning} running): dropped {oldest.Id}");
            }
            _running[run.Id] = run;
            copy = run.Copy();
            AnnounceLocked(copy, Phase.Started);
        }
        Say(Phase.Started);
        return copy;
    }

    /// <summary>Replaces a running run's findings (counts, diagnostics, failed tests). False when it is not running.</summary>
    public bool Update(string id, CheckCounts counts, IReadOnlyList<CheckDiagnostic> diagnostics,
        IReadOnlyList<CheckFailedTest> failedTests, bool truncated, string? source = null)
    {
        lock (_gate)
        {
            if (!_running.TryGetValue(id, out var run)) return false;
            Apply(run, counts, diagnostics, failedTests, truncated, source);
            AnnounceLocked(run.Copy(), Phase.Updated);
        }
        Say(Phase.Updated);
        return true;
    }

    /// <summary>Ends a run with its outcome. False when it was not running (already finished, or never known).</summary>
    public bool Finish(string id, string state, int? exitCode, CheckCounts? counts = null,
        IReadOnlyList<CheckDiagnostic>? diagnostics = null, IReadOnlyList<CheckFailedTest>? failedTests = null,
        bool truncated = false, string? source = null, string? adapterError = null, bool stopped = false)
    {
        lock (_gate)
        {
            if (!_running.Remove(id, out var run)) return false;
            run.Stopped = stopped;
            run.AdapterError = adapterError;
            if (counts is not null) Apply(run, counts, diagnostics ?? run.Diagnostics, failedTests ?? run.FailedTests, truncated || run.Truncated, source);
            run.State = CheckStates.IsTerminal(state) ? state : CheckStates.Failed;
            run.ExitCode = exitCode;
            run.EndedAt = Now;
            _finished.Add(run);
            TrimLocked();
            AnnounceLocked(run.Copy(), Phase.Finished);
        }
        Say(Phase.Finished);
        QueueSave();
        return true;
    }

    /// <summary>A run that is still in flight, by id (a copy), or null.</summary>
    public CheckRun? GetRunning(string id)
    {
        lock (_gate) return _running.TryGetValue(id, out var r) ? r.Copy() : null;
    }

    /// <summary>Any run the store holds, by id (a copy), or null.</summary>
    public CheckRun? Get(string id)
    {
        lock (_gate)
        {
            if (_running.TryGetValue(id, out var r)) return r.Copy();
            for (var i = _finished.Count - 1; i >= 0; i--)
                if (_finished[i].Id == id) return _finished[i].Copy();
            return null;
        }
    }

    /// <summary>
    /// The runs in <paramref name="repoRoot"/> (every repository when null): every running one and the
    /// latest finished one per (repoRoot, kind, tool), newest first; with <paramref name="history"/>,
    /// every finished one it still holds.
    /// </summary>
    public IReadOnlyList<CheckRun> List(string? repoRoot = null, bool history = false)
    {
        lock (_gate)
        {
            var result = new List<CheckRun>();
            foreach (var r in _running.Values)
                if (repoRoot is null || CheckPaths.Same(r.RepoRoot, repoRoot)) result.Add(r.Copy());
            var seen = new HashSet<(string, string, string)>();
            for (var i = _finished.Count - 1; i >= 0; i--)
            {
                var r = _finished[i];
                if (repoRoot is not null && !CheckPaths.Same(r.RepoRoot, repoRoot)) continue;
                if (history || seen.Add(Key(r))) result.Add(r.Copy());
            }
            return result.OrderByDescending(r => r.StartedAt).ToList();
        }
    }

    public int RunningCount { get { lock (_gate) return _running.Count; } }
    public int FinishedCount { get { lock (_gate) return _finished.Count; } }

    private static (string, string, string) Key(CheckRun r) => (CheckPaths.Normalize(r.RepoRoot) ?? "", r.Kind, r.Tool);

    private static void Apply(CheckRun run, CheckCounts counts, IReadOnlyList<CheckDiagnostic> diagnostics,
        IReadOnlyList<CheckFailedTest> failedTests, bool truncated, string? source)
    {
        run.Counts = counts;
        run.Diagnostics = diagnostics.Take(CheckLimits.MaxDiagnostics).ToList();
        run.FailedTests = failedTests.Take(CheckLimits.MaxFailedTests).ToList();
        run.Truncated = truncated || diagnostics.Count > CheckLimits.MaxDiagnostics || failedTests.Count > CheckLimits.MaxFailedTests;
        if (source is not null) run.Source = source;
    }

    /// <summary>Within <see cref="MaxHistory"/>: superseded runs go first (oldest first), then the oldest latest.</summary>
    private void TrimLocked()
    {
        while (_finished.Count > MaxHistory)
        {
            var latest = new HashSet<CheckRun>(ReferenceEqualityComparer.Instance);
            var keys = new HashSet<(string, string, string)>();
            for (var i = _finished.Count - 1; i >= 0; i--)
                if (keys.Add(Key(_finished[i]))) latest.Add(_finished[i]);
            var victim = _finished.FindIndex(r => !latest.Contains(r));
            _finished.RemoveAt(victim >= 0 ? victim : 0);
        }
    }

    /// <summary>Puts a change in line to be announced, under the lock it was made under.</summary>
    private void AnnounceLocked(CheckRun copy, Phase phase) => _announcements.Add(() => Changed?.Invoke(copy, phase));

    private void Say(Phase phase)
    {
        AnnouncingForTest?.Invoke(phase);
        _announcements.Say();
    }

    /// <summary>Writes the record off the caller's thread; a burst of finishes is one write.</summary>
    /// <remarks>
    /// Snapshot and write happen together under <see cref="_saveGate"/>, and the queued flag is cleared
    /// inside it. Two saves used to overlap: the first cleared the flag and took its snapshot, a finish
    /// queued a second, and the second could reach the file first — the older snapshot then landed last
    /// and the record on disk lost the newer run until some later save. Clearing the flag under the gate
    /// also means a save is only queued once every earlier one holds or has released the gate, so the
    /// last queued task finishing implies all of them have (<see cref="QueuedSaveForTest"/>).
    /// </remarks>
    private void QueueSave()
    {
        if (_file is null || Interlocked.Exchange(ref _saveQueued, 1) == 1) return;
        _queuedSave = Task.Run(() =>
        {
            lock (_saveGate)
            {
                Interlocked.Exchange(ref _saveQueued, 0);
                SaveLocked();
            }
        });
    }

    private readonly Lock _saveGate = new();
    private volatile Task? _queuedSave;

    private bool SaveLocked()
    {
        List<CheckRun> snapshot;
        lock (_gate) snapshot = _finished.Select(r => r.Copy()).ToList();
        return _file!.Save(snapshot);
    }

    /// <summary>
    /// Test seam: the last queued background write. Awaiting it means every write queued so far has
    /// landed (see <see cref="QueueSave"/>), so a test can let them finish before it reads or deletes the directory.
    /// </summary>
    internal Task QueuedSaveForTest => _queuedSave ?? Task.CompletedTask;

    /// <summary>Test seam: writes the record now, on this thread.</summary>
    internal bool SaveNowForTest()
    {
        if (_file is null) return false;
        lock (_saveGate) return SaveLocked();
    }
}

/// <summary>Repository paths compared the way a user means them: separators and a trailing slash ignored, Windows paths case-folded.</summary>
internal static class CheckPaths
{
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim().Replace('\\', '/');
        while (p.Length > 1 && p.EndsWith('/') && !(p.Length == 3 && p[1] == ':')) p = p[..^1];
        var windowsLike = p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]);
        return windowsLike || OperatingSystem.IsWindows() ? p.ToLowerInvariant() : p;
    }

    public static bool Same(string? a, string? b)
    {
        var na = Normalize(a);
        return na is not null && na == Normalize(b);
    }
}
