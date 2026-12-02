namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Follows a terminal from spawn to exit when its command is a check (<see cref="CheckRecognizer"/>):
/// begins the run, reads the output stream as it is stored (<see cref="Live.Feed"/>, post-redaction —
/// the same bytes the ring keeps, so a leased secret never reaches a diagnostic), and at exit settles
/// the outcome from the exit code, the parsed output, and the tool's report file when it wrote one.
///
/// <para>
/// Publishing while running is throttled (<see cref="UpdateInterval"/>) and done off the read loop:
/// <see cref="Live.Feed"/> runs under the output pump's lock, so it only parses and, at most once per
/// interval, queues the update to the thread pool.
/// </para>
/// </summary>
internal sealed class CheckTracker(CheckStore store, Func<string?, string?>? repoRootOf = null)
{
    internal static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(750);

    /// <summary>Exit codes that mean "stopped by a signal or Ctrl+C", not "the check failed".</summary>
    private static readonly HashSet<int> CancelExitCodes = [130, 137, 143, -1073741510, unchecked((int)3221225786u)];

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Live> _byProcess = new(StringComparer.Ordinal);

    public CheckStore Store => store;

    /// <summary>A check run in flight: its parser and the process it reads.</summary>
    internal sealed class Live
    {
        private readonly CheckTracker _owner;
        private readonly Lock _gate = new();
        private readonly CheckOutputParser _parser;
        private readonly CheckLineAssembler _assembler;
        private int _publishedVersion;
        private long _lastPublishTicks;
        private int _publishQueued;

        public string RunId { get; }
        public CheckRun Run { get; }
        public bool CancelRequested { get; set; }

        internal Live(CheckTracker owner, CheckRun run, CheckParserFamilies families)
        {
            _owner = owner;
            Run = run;
            RunId = run.Id;
            _parser = new CheckOutputParser(families);
            _assembler = new CheckLineAssembler(_parser.Line);
        }

        /// <summary>One stored chunk. Cheap: decode, split, match; publication is queued, never done here.</summary>
        public void Feed(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                _assembler.Feed(bytes);
                if (_parser.Version == _publishedVersion) return;
                var now = Environment.TickCount64;
                if (now - _lastPublishTicks < UpdateInterval.TotalMilliseconds) return;
                _lastPublishTicks = now;
            }
            if (Interlocked.Exchange(ref _publishQueued, 1) == 1) return;
            ThreadPool.UnsafeQueueUserWorkItem(static live => live.Publish(), this, preferLocal: false);
        }

        private void Publish()
        {
            Interlocked.Exchange(ref _publishQueued, 0);
            CheckCounts counts;
            List<CheckDiagnostic> diagnostics;
            List<CheckFailedTest> failed;
            bool truncated;
            lock (_gate)
            {
                _publishedVersion = _parser.Version;
                counts = _parser.Counts;
                diagnostics = [.. _parser.Diagnostics];
                failed = [.. _parser.FailedTests];
                truncated = _parser.Truncated;
            }
            _owner.Store.Update(RunId, counts, diagnostics, failed, truncated);
        }

        /// <summary>The stream ended: what the parser read, with the screen's end read too when the stream was not.</summary>
        internal (CheckCounts Counts, List<CheckDiagnostic> Diagnostics, List<CheckFailedTest> Failed, bool Truncated) Close(string? screenTail)
        {
            lock (_gate)
            {
                _assembler.Flush();
                // Nothing streamed (a terminal adopted mid-run), or the stream outgrew its budget: the end of
                // the screen is where a summary is, so it is read as well.
                if (screenTail is not null && (_parser.LinesRead == 0 || _assembler.Exhausted))
                    foreach (var line in screenTail.Split('\n')) _parser.Line(line);
                _parser.Finish();
                return (_parser.Counts, [.. _parser.Diagnostics], [.. _parser.FailedTests], _parser.Truncated);
            }
        }
    }

    /// <summary>
    /// Starts following <paramref name="processId"/> when its command is a check. Returns the live run (whose
    /// <see cref="Live.Feed"/> the caller connects to the process's stored output), or null when it is not one.
    /// </summary>
    public Live? Start(string processId, string? sessionManagerId, string program, IReadOnlyList<string>? args, string? cwd)
    {
        if (CheckRecognizer.Recognize(program, args) is not { } rec) return null;
        var argv = new List<string>();
        if (args is null or { Count: 0 } && program.Contains(' ')) argv.AddRange(CheckRecognizer.SplitCommandLine(program));
        else { argv.Add(program); if (args is not null) argv.AddRange(args.Take(63)); }
        var line = string.Join(' ', argv.Select(a => a.Contains(' ') ? '"' + a + '"' : a));

        string? repo = null;
        try { repo = repoRootOf?.Invoke(cwd); }
        catch (Exception ex) { ServerLog.Log($"check: repo of a run's cwd not read: {ex.GetType().Name}"); }

        var run = new CheckRun
        {
            Id = CheckStore.NewId(),
            Kind = rec.Kind,
            Tool = rec.Tool,
            // Recorded as a command line can be logged: leased secrets replaced.
            Command = CheckLimits.Clip(Secrets.SecretText.Redact(line), CheckLimits.MaxCommandChars),
            Argv = argv.Select(Secrets.SecretText.Redact).ToList(),
            Cwd = cwd,
            RepoRoot = repo ?? cwd,
            ProcessId = processId,
            SessionManagerId = sessionManagerId,
            StartedAt = store.Now,
        };
        var live = new Live(this, run, rec.Families);
        _byProcess[processId] = live;
        store.Begin(run);
        return live;
    }

    /// <summary>The user (or an agent) asked for <paramref name="processId"/> to stop: its end is a cancel, not a failure.</summary>
    public void OnCancelRequested(string processId)
    {
        if (_byProcess.TryGetValue(processId, out var live)) live.CancelRequested = true;
    }

    /// <summary>
    /// The process ended. Settles the run off the caller's thread (a report file may need reading).
    /// Returns the task for tests; production ignores it.
    /// </summary>
    public Task? OnExited(string processId, int exitCode, string? screenTail, bool cancelled = false)
    {
        if (!_byProcess.TryRemove(processId, out var live)) return null;
        return Task.Run(() => Settle(live, exitCode, screenTail, cancelled || live.CancelRequested));
    }

    internal void Settle(Live live, int exitCode, string? screenTail, bool cancelled)
    {
        try
        {
            var (counts, diagnostics, failed, truncated) = live.Close(screenTail);
            var source = CheckSources.Output;

            var reports = CheckReportLocator.Candidates(live.Run, live.Run.StartedAt)
                .Select(CheckReportParser.TryParseFile).Where(r => r is not null).Cast<CheckReportParser.Parsed>().ToList();
            if (reports.Count > 0)
            {
                source = CheckSources.Report;
                int passed = 0, failedCount = 0, skipped = 0, errors = counts.Errors, warnings = counts.Warnings;
                var reportFailed = new List<CheckFailedTest>();
                var reportDiags = new List<CheckDiagnostic>();
                var sawLint = false;
                foreach (var r in reports)
                {
                    passed += r.Counts.Passed; failedCount += r.Counts.Failed; skipped += r.Counts.Skipped;
                    reportFailed.AddRange(r.FailedTests);
                    if (r.Format == "eslint-json")
                    {
                        if (!sawLint) { errors = 0; warnings = 0; sawLint = true; }
                        errors += r.Counts.Errors; warnings += r.Counts.Warnings;
                        reportDiags.AddRange(r.Diagnostics);
                    }
                    truncated |= r.Truncated;
                }
                var tests = reports.Any(r => r.Format != "eslint-json");
                counts = new CheckCounts(errors, warnings,
                    tests ? passed : counts.Passed, tests ? failedCount : counts.Failed, tests ? skipped : counts.Skipped);
                if (tests && reportFailed.Count > 0) failed = reportFailed;
                if (sawLint) diagnostics = reportDiags;
            }

            var state = cancelled || CancelExitCodes.Contains(exitCode) ? CheckStates.Cancelled
                : exitCode == 0 ? CheckStates.Passed
                : CheckStates.Failed;
            store.Finish(live.RunId, state, exitCode, counts, diagnostics, failed, truncated, source);
        }
        catch (Exception ex)
        {
            // A run that cannot be settled must still end, or it reads "running" for the daemon's life.
            ServerLog.Log($"check {live.RunId}: settle failed: {ex.GetType().Name}");
            store.Finish(live.RunId, exitCode == 0 ? CheckStates.Passed : CheckStates.Failed, exitCode);
        }
    }

    /// <summary>The live run following a process (tests, health).</summary>
    internal Live? LiveFor(string processId) => _byProcess.TryGetValue(processId, out var l) ? l : null;

    /// <summary>A process left the index without an exit (swept): its run ends as cancelled.</summary>
    public void OnGone(string processId)
    {
        if (_byProcess.TryRemove(processId, out var live))
            _ = Task.Run(() => Settle(live, -1, null, cancelled: true));
    }
}
