using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.StatusItems;

/// <summary>A status-bar command the user configured in Settings, as a window sent it (<c>status.configure</c>).</summary>
/// <param name="Id">The window's id for it: stable across edits, so an edit replaces the item in place.</param>
/// <param name="IntervalSeconds">How often it runs; null runs it only when the item is clicked.</param>
internal sealed record StatusCommandSpec(string Id, string Label, string Command, int? IntervalSeconds, int TimeoutSeconds)
{
    public const int MinIntervalSeconds = 2;
    public const int MaxIntervalSeconds = 24 * 60 * 60;
    public const int DefaultTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 120;
    public const int MaxPerWindow = 16;
}

/// <summary>What one run of a configured command produced.</summary>
internal readonly record struct StatusCommandResult(string Stdout, string Stderr, int ExitCode, bool TimedOut, bool Truncated, bool StartFailed);

/// <summary>
/// Runs the status-bar commands the user configured (docs/features/status-items.md) and keeps their items in the
/// <see cref="StatusItemStore"/>. The window decides only what is configured; when it runs, what counts as its text,
/// and what an error looks like are decided here.
///
/// <list type="bullet">
/// <item>Each window's set is its own (<see cref="Configure"/>); a command runs while at least one window that configured
/// it is connected, and stops when the last one leaves (<see cref="Release"/>). A host no window is connected to runs
/// nothing.</item>
/// <item>No shell profile: <c>/bin/sh -c</c> (<c>cmd.exe /d /s /c</c> on Windows), stdin closed, in the home directory,
/// with <c>NO_COLOR=1</c> and <c>TERM=dumb</c>.</item>
/// <item>Runs never stack: a tick that finds the previous run still going is skipped, and a click on a running item is
/// answered <c>running</c>. Every run has a hard timeout that kills its whole process tree.</item>
/// <item>The text is the last non-empty line of stdout, escapes stripped. A non-zero exit, a timeout or a failed start
/// is the <c>warn</c> tone with the stderr tail in the tooltip.</item>
/// </list>
/// </summary>
internal sealed class StatusCommandRunner : IDisposable
{
    internal const long MaxOutputChars = 64 * 1024;

    private sealed class Entry(StatusCommandSpec spec, long order)
    {
        public StatusCommandSpec Spec { get; } = spec;
        /// <summary>Its place among the configured items: its index in the list the last window configured.</summary>
        public long Order { get; set; } = order;
        public HashSet<string> Holders { get; } = new(StringComparer.Ordinal);
        public CancellationTokenSource Cts { get; } = new();
        public int Running;
        /// <summary>Switched off on this host (<see cref="SetOff"/>): configured, never run, no item on the bar.</summary>
        public bool Off { get; init; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly StatusItemStore _store;
    private readonly TimeProvider _time;
    private readonly Func<StatusCommandSpec, CancellationToken, Task<StatusCommandResult>> _run;
    private bool _disposed;
    private IReadOnlySet<string> _off = new HashSet<string>();

    public StatusCommandRunner(StatusItemStore store, TimeProvider? time = null,
        Func<StatusCommandSpec, CancellationToken, Task<StatusCommandResult>>? run = null)
    {
        _store = store;
        _time = time ?? TimeProvider.System;
        _run = run ?? RunProcessAsync;
    }

    /// <summary>The command ids that are configured now (any window). Test seam.</summary>
    internal IReadOnlyList<string> ConfiguredIds
    {
        get { lock (_gate) return _entries.Keys.ToList(); }
    }

    /// <summary>Every configured command, in the bar's order, and whether it is switched off here.</summary>
    internal IReadOnlyList<(StatusCommandSpec Spec, bool Off)> Specs
    {
        get { lock (_gate) return _entries.Values.OrderBy(e => e.Order).Select(e => (e.Spec, e.Off)).ToList(); }
    }

    /// <summary>The ids switched off on this host (Settings > Add-ons): one that is stops now, one that no longer is starts.</summary>
    internal void SetOff(IReadOnlySet<string> ids)
    {
        var stop = new List<Entry>();
        var start = new List<Entry>();
        lock (_gate)
        {
            _off = ids;
            if (_disposed) return;
            foreach (var (id, entry) in _entries.ToList())
            {
                if (entry.Off == ids.Contains(id)) continue;
                var next = new Entry(entry.Spec, entry.Order) { Off = !entry.Off };
                foreach (var h in entry.Holders) next.Holders.Add(h);
                _entries[id] = next;
                if (next.Off) stop.Add(entry); else start.Add(next);
            }
            foreach (var e in stop) TakeOff(e);
            foreach (var e in start) PutOn(e);
        }
        foreach (var e in stop) Stop(e);
        foreach (var e in start) Start(e);
    }

    /// <summary>
    /// <paramref name="clientId"/>'s configured commands are now exactly <paramref name="specs"/>: new ones start, changed ones
    /// restart, and ones it no longer lists stop unless another window still holds them. The list's order is the bar's:
    /// each command takes its index as its place, so reordering them in Settings reorders the items without rerunning
    /// anything.
    /// </summary>
    public void Configure(string clientId, IReadOnlyList<StatusCommandSpec> specs)
    {
        var start = new List<Entry>();
        var stop = new List<(Entry Entry, bool RemoveItem)>();
        var moved = new List<Entry>();
        lock (_gate)
        {
            if (_disposed) return;
            var wanted = specs.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (var (id, entry) in _entries.ToList())
            {
                if (wanted.ContainsKey(id) || !entry.Holders.Remove(clientId) || entry.Holders.Count > 0) continue;
                _entries.Remove(id);
                stop.Add((entry, true));
            }
            for (var place = 0; place < specs.Count; place++)
            {
                var spec = specs[place];
                if (_entries.TryGetValue(spec.Id, out var existing) && existing.Spec == spec)
                {
                    existing.Holders.Add(clientId);
                    if (existing.Order != place)
                    {
                        existing.Order = place;
                        moved.Add(existing);
                    }
                    continue;
                }
                // New, or edited: an edit replaces it for every window holding it (one user's settings), at its index.
                var entry = new Entry(spec, place) { Off = _off.Contains(spec.Id) };
                if (existing is not null)
                {
                    foreach (var h in existing.Holders) entry.Holders.Add(h);
                    stop.Add((existing, false));
                }
                entry.Holders.Add(clientId);
                _entries[spec.Id] = entry;
                start.Add(entry);
            }
#if STATEWALK_SEAMS
            StatewalkSeams.At("status.configured");
#endif
            foreach (var (e, remove) in stop) if (remove) TakeOff(e);
            foreach (var e in start) PutOn(e);
            foreach (var e in moved) _store.MoveConfigured(StatusItemStore.ConfiguredId(e.Spec.Id), e.Order);
        }
        foreach (var (e, _) in stop) Stop(e);
        foreach (var e in start) Start(e);
    }

    /// <summary>A window left: what only it configured stops, and its item goes.</summary>
    public void Release(string clientId)
    {
        var stop = new List<Entry>();
        lock (_gate)
        {
            foreach (var (id, entry) in _entries.ToList())
            {
                if (!entry.Holders.Remove(clientId) || entry.Holders.Count > 0) continue;
                _entries.Remove(id);
                stop.Add(entry);
            }
            foreach (var e in stop) TakeOff(e);
        }
        foreach (var e in stop) Stop(e);
    }

    /// <summary>Runs a configured command now (a click). <c>started</c>, <c>running</c> (one is already going) or <c>not-found</c>.</summary>
    public string RunNow(string configId)
    {
        Entry? entry;
        lock (_gate) _entries.TryGetValue(configId, out entry);
        if (entry is null || entry.Off) return "not-found";
        if (Volatile.Read(ref entry.Running) == 1) return "running";
        _ = RunOnceAsync(entry, manual: true);
        return "started";
    }

    // What is on the bar changes together with what is configured, under _gate: a change made in between was undone by the slower one.
    // The programs themselves are started and stopped outside it.

    private void PutOn(Entry entry)
    {
        if (entry.Off) return;
        var spec = entry.Spec;
        _store.PutConfigured(Item(entry, text: "", title: spec.IntervalSeconds is null ? $"Click to run: {spec.Command}" : null,
            tone: null, running: spec.IntervalSeconds is not null));
    }

    private void TakeOff(Entry entry) => _store.Remove(StatusItemStore.ConfiguredId(entry.Spec.Id));

    private void Start(Entry entry)
    {
        if (!entry.Off && entry.Spec.IntervalSeconds is { } seconds) _ = LoopAsync(entry, TimeSpan.FromSeconds(seconds));
    }

    private static void Stop(Entry entry)
    {
        try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Whether the entry is still the one configured. Under <c>_gate</c>.</summary>
    private bool IsCurrent(Entry entry) => _entries.TryGetValue(entry.Spec.Id, out var current) && ReferenceEquals(current, entry);

    private async Task LoopAsync(Entry entry, TimeSpan interval)
    {
        var ct = entry.Cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await RunOnceAsync(entry, manual: false).ConfigureAwait(false);
                await Task.Delay(interval, _time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ServerLog.Log($"status: loop for {entry.Spec.Id} ended: {ex.GetType().Name}"); }
    }

    private async Task RunOnceAsync(Entry entry, bool manual)
    {
        // Never two runs of one command at once: a tick that finds one going is skipped.
        if (Interlocked.CompareExchange(ref entry.Running, 1, 0) != 0) return;
        var ct = entry.Cts.Token;
        var released = false;
        try
        {
            lock (_gate)
                if (manual && IsCurrent(entry) && _store.Get(StatusItemStore.ConfiguredId(entry.Spec.Id)) is { } shown)
                    _store.PutConfigured(shown with { Running = true });
            StatusCommandResult result;
            try { result = await _run(entry.Spec, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                ServerLog.Log($"status: {entry.Spec.Id} did not start: {ex.GetType().Name}");
                result = new StatusCommandResult("", "", -1, false, false, StartFailed: true);
            }
            if (ct.IsCancellationRequested) return;
            var (text, title, tone) = Describe(entry.Spec, result);
            var item = Item(entry, text, title, tone, running: false);
            lock (_gate)
            {
                // Removed or replaced while it ran: its result belongs to nothing on screen.
                if (!IsCurrent(entry)) return;
                // Free before the result shows, so a click on the item it shows is never answered "running".
                Volatile.Write(ref entry.Running, 0);
                released = true;
#if STATEWALK_SEAMS
                StatewalkSeams.At("status.landing");
#endif
                _store.PutConfigured(item with { Order = entry.Order });
            }
        }
        finally
        {
            if (!released) Volatile.Write(ref entry.Running, 0);
#if STATEWALK_SEAMS
            StatewalkSeams.At("status.run.over");
#endif
        }
    }

    /// <summary>What a run shows: its text, its tooltip and its tone.</summary>
    internal static (string Text, string? Title, string? Tone) Describe(StatusCommandSpec spec, StatusCommandResult r)
    {
        var last = StatusItemText.LastLine(r.Stdout);
        var stderr = StatusItemText.Tail(r.Stderr);
        string Join(string head) => stderr.Length > 0 ? StatusItemText.Title(head + "\n" + stderr) : head;
        if (r.StartFailed) return ("failed to start", $"Could not start: {spec.Command}", "warn");
        if (r.TimedOut) return (last.Length > 0 ? last : "timed out", Join($"Timed out after {spec.TimeoutSeconds}s: {spec.Command}"), "warn");
        if (r.ExitCode != 0) return (last.Length > 0 ? last : $"exit {r.ExitCode}", Join($"Exited with {r.ExitCode}: {spec.Command}"), "warn");
        if (r.Truncated) return (last.Length > 0 ? last : "output too long", $"Printed over {MaxOutputChars / 1024} KB; only the start was read: {spec.Command}", "warn");
        if (last.Length == 0) return ("no output", Join($"Printed nothing: {spec.Command}"), "warn");
        return (last, StatusItemText.Title($"{spec.Command}\n(click to run it again)"), null);
    }

    private StatusItem Item(Entry entry, string text, string? title, string? tone, bool running) =>
        new(StatusItemStore.ConfiguredId(entry.Spec.Id), StatusItemSources.Configured, entry.Spec.Id, entry.Spec.Label,
            text, title, tone, null, StatusClickActions.Rerun, null, running, _time.GetUtcNow(), entry.Order);

    /// <summary>The argv that runs <paramref name="command"/> without any shell profile on this host.</summary>
    internal static (string Executable, string[] Args) ShellArgv(string command) =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/d", "/s", "/c", command])
            : ("/bin/sh", ["-c", command]);

    private static async Task<StatusCommandResult> RunProcessAsync(StatusCommandSpec spec, CancellationToken ct)
    {
        var (exe, args) = ShellArgv(spec.Command);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var r = await ProcessRunner.RunCappedAsync(exe, args, ct, new ProcessRunner.Options
        {
            WorkingDirectory = Directory.Exists(home) ? home : null,
            Timeout = TimeSpan.FromSeconds(spec.TimeoutSeconds),
            MaxOutputBytes = MaxOutputChars,
            NullStandardInput = true,
            Environment = new Dictionary<string, string> { ["NO_COLOR"] = "1", ["TERM"] = "dumb" },
        }).ConfigureAwait(false);
        return new StatusCommandResult(r.Stdout, r.Stderr, r.ExitCode, r.TimedOut, r.Truncated, false);
    }

    public void Dispose()
    {
        List<Entry> all;
        lock (_gate)
        {
            _disposed = true;
            all = _entries.Values.ToList();
            _entries.Clear();
        }
        foreach (var e in all) Stop(e);
    }
}
