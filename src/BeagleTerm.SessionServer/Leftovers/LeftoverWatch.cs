using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>off: never looks. report: looks, reports, ends nothing by itself. auto: also ends the clear leftovers.</summary>
internal enum LeftoverMode { Off, Report, Auto }

/// <summary>What happened when a leftover was signalled.</summary>
internal enum SignalOutcome { Sent, Gone, NotSame, Failed }

/// <summary>The host operations the watch needs, so every decision is tested on a fake process table.</summary>
internal interface ILeftoverHost
{
    uint Uid { get; }

    /// <summary>The daemon's own cgroup path (<c>0::/…</c>), or null.</summary>
    string? OwnCgroup { get; }

    /// <summary>The shared process table (<see cref="AgentProcessDetector.SharedSnapshot"/>): pid, parent, name, arguments.</summary>
    IReadOnlyList<AgentProcessDetector.ProcInfo> Snapshot();

    /// <summary>The rest of what <see cref="LeftoverRules"/> needs about one process; null when it is gone or unreadable.</summary>
    ProcFacts? Read(AgentProcessDetector.ProcInfo info);

    /// <summary>Resident memory in bytes, or 0.</summary>
    long RssBytes(int pid);

    /// <summary>Signals the process only if it is still the one that started at <paramref name="startTicks"/>.</summary>
    SignalOutcome Signal(int pid, ulong startTicks, int signal);

    bool IsAlive(int pid, ulong startTicks);
}

/// <summary>One leftover as the RPC, the CLI, the MCP tool and the notices show it.</summary>
internal sealed record LeftoverEntry(
    int Pid, string Command, string Kind, string Reason, string? Terminal, string? AgentSession,
    long RssBytes, double ForSeconds);

/// <summary>One process the daemon ended.</summary>
internal sealed record ReapedEntry(int Pid, string Command, string Signal, string Reason, string? Terminal, string? AgentSession, long RssBytes);

/// <summary>
/// Notices leftover processes of the daemon's own terminals' agents and ends the provable ones
///. The ownership rule is <see cref="LeftoverRules"/>; this class is the lifecycle:
///
/// <list type="bullet">
/// <item>A sweep every <see cref="Interval"/> reads the SHARED process table the activity poll already takes and reads
/// <c>/proc</c> facts (uid, start time, a few environment markers, cgroup) once per new process — a process it has
/// seen is never read again, so a sweep costs the table plus what changed.</item>
/// <item>A clear leftover must have been one for <see cref="Grace"/> across sweeps before it is ended — except one whose
/// terminal ended just now (<see cref="OnTerminalEnded"/>), which is swept at once with no grace.</item>
/// <item>Ending is SIGTERM, then SIGKILL after <see cref="KillAfter"/>, each through a pidfd opened and checked against
/// the process's start time, so a reused pid is never signalled. Each is logged with pid, command, terminal and agent
/// session, and the window's host notices say what was done (<see cref="Posts.HostNotices"/>).</item>
/// <item>Uncertain leftovers are only reported: a notice with Clean up / Keep, <c>leftover.list</c>, and the person's own
/// <c>beaglectl procs leftover --reap --pid</c>.</item>
/// </list>
/// </summary>
internal sealed class LeftoverWatch : IDisposable
{
    internal const string EnvVar = "BEAGLE_LEFTOVERS";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan KillAfter = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan EndedSweepDelay = TimeSpan.FromSeconds(2);
    internal const int MaxEnded = 4096;
    internal const int MaxKept = 1024;
    internal const int MaxReapPerSweep = 256;
    private const int SigTerm = 15, SigKill = 9;

    private readonly ILeftoverHost _host;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlySet<string>> _liveTerminals;
    private readonly Func<IReadOnlySet<int>> _liveTerminalPids;
    private readonly string _instance;
    private readonly string? _settingsPath;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _sweeping = new(1, 1);
    private readonly Dictionary<int, ProcFacts?> _facts = [];
    private readonly Dictionary<(int Pid, ulong Start), DateTimeOffset> _firstSeen = [];
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);
    private readonly Queue<string> _endedOrder = new();
    private readonly Dictionary<string, DateTimeOffset> _endedAt = new(StringComparer.Ordinal);
    private readonly HashSet<(int Pid, ulong Start)> _kept = [];
    private string _lastFoundSignature = "";
    private CancellationTokenSource? _loop;
    private LeftoverMode _mode;

    public LeftoverWatch(ILeftoverHost host, Func<IReadOnlySet<string>> liveTerminals, Func<IReadOnlySet<int>> liveTerminalPids,
        string? instance = null, string? settingsPath = null, TimeProvider? time = null, string? envMode = null)
    {
        _host = host;
        _liveTerminals = liveTerminals;
        _liveTerminalPids = liveTerminalPids;
        _instance = BeagleTermPaths.Normalize(instance ?? BeagleTermPaths.InstanceName);
        _settingsPath = settingsPath;
        _time = time ?? TimeProvider.System;
        PinnedByEnvironment = ParseMode(envMode) is not null;
        _mode = ParseMode(envMode) ?? ReadSavedMode(settingsPath) ?? LeftoverMode.Auto;
    }

    /// <summary>The host notices that show what the watch did (null: log only).</summary>
    public Posts.HostNotices? Notices { get; set; }

    /// <summary>Set when <see cref="EnvVar"/> fixes the mode: <see cref="SetModeAsync"/> then refuses.</summary>
    public bool PinnedByEnvironment { get; }

    public LeftoverMode Mode { get { lock (_gate) return _mode; } }

    internal static LeftoverMode? ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" or "0" or "false" => LeftoverMode.Off,
        "report" => LeftoverMode.Report,
        "auto" or "on" or "1" or "true" => LeftoverMode.Auto,
        _ => null,
    };

    internal static string Wire(LeftoverMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>Changes the mode and saves it for this instance. False when the environment pins it.</summary>
    public async Task<bool> SetModeAsync(LeftoverMode mode, CancellationToken ct = default)
    {
        if (PinnedByEnvironment) return false;
        lock (_gate) _mode = mode;
        ServerLog.Log($"leftover: mode set to {Wire(mode)}", "leftover");
        if (_settingsPath is { } path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(new { mode = Wire(mode) }), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"leftover: the mode was not saved ({ex.GetType().Name}); it holds until the server restarts", "leftover");
            }
        }
        if (mode == LeftoverMode.Off) Notices?.LeftoversFound(0, []);
        return true;
    }

    private static LeftoverMode? ReadSavedMode(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? ParseMode(m.GetString()) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Starts the periodic sweep on a background loop. The real daemon only: never an in-process test daemon.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null) return;
            _loop = new CancellationTokenSource();
        }
        var token = _loop.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(Interval, _time);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) return;
                    if (Mode != LeftoverMode.Off) await SweepAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { ServerLog.Log($"leftover: sweep failed: {ex.GetType().Name}: {ex.Message}", "leftover"); }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// A terminal of this daemon ended: remember it (its orphans are then provably its leftovers) and sweep shortly
    /// after, without the grace, for what it left. The delay lets the PTY's own hang-up end what it reaches first.
    /// </summary>
    public void OnTerminalEnded(string processId)
    {
        lock (_gate)
        {
            if (_ended.Add(processId))
            {
                _endedOrder.Enqueue(processId);
                while (_endedOrder.Count > MaxEnded)
                {
                    var old = _endedOrder.Dequeue();
                    _ended.Remove(old);
                    _endedAt.Remove(old);
                }
            }
            _endedAt[processId] = _time.GetUtcNow();
            if (_loop is null || _mode == LeftoverMode.Off) return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(EndedSweepDelay, _time).ConfigureAwait(false);
                await SweepAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) { ServerLog.Log($"leftover: sweep after {processId} ended failed: {ex.GetType().Name}", "leftover"); }
        });
    }

    /// <summary>The leftovers right now (both kinds), oldest first. Reads the table; ends nothing.</summary>
    public IReadOnlyList<LeftoverEntry> List()
    {
        var (found, _) = Evaluate();
        return found.Select(f => f.Entry).ToList();
    }

    /// <summary>
    /// One sweep: evaluate, and in auto mode end the clear leftovers whose grace has passed (or whose terminal just ended).
    /// Reports the rest. Returns what it ended.
    /// </summary>
    public async Task<IReadOnlyList<ReapedEntry>> SweepAsync(CancellationToken ct)
    {
        await _sweeping.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (found, now) = Evaluate();
            var mode = Mode;
            var due = mode == LeftoverMode.Auto
                ? found.Where(f => f.Verdict.Kind == LeftoverKind.Clear && (f.Since + Grace <= now || TerminalJustEnded(f.Verdict.Terminal, now)))
                    .Take(MaxReapPerSweep).ToList()
                : [];
            var reaped = await ReapAsync(due, ct).ConfigureAwait(false);
            ReportRest(found.Where(f => !due.Contains(f)).ToList(), mode);
            return reaped;
        }
        finally { _sweeping.Release(); }
    }

    /// <summary>
    /// A person's (or an operator's) explicit clean-up: the clear leftovers, or exactly the listed pids among the current
    /// leftovers (uncertain ones included — the person decided). A pid that is not a leftover now is skipped and said.
    /// </summary>
    public async Task<(IReadOnlyList<ReapedEntry> Reaped, IReadOnlyList<int> Skipped)> ReapNowAsync(IReadOnlyCollection<int>? pids, CancellationToken ct)
    {
        await _sweeping.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (found, _) = Evaluate();
            List<Found> chosen;
            var skipped = new List<int>();
            if (pids is { Count: > 0 })
            {
                chosen = found.Where(f => pids.Contains(f.Facts.Pid)).ToList();
                skipped.AddRange(pids.Where(p => chosen.All(c => c.Facts.Pid != p)));
            }
            else chosen = found.Where(f => f.Verdict.Kind == LeftoverKind.Clear).ToList();
            var reaped = await ReapAsync(chosen.Take(MaxReapPerSweep).ToList(), ct).ConfigureAwait(false);
            ReportRest(found.Where(f => !chosen.Contains(f)).ToList(), Mode);
            return (reaped, skipped);
        }
        finally { _sweeping.Release(); }
    }

    /// <summary>The person chose Keep: the current uncertain leftovers are no longer reported (or ended by a sweep).</summary>
    public void KeepCurrent()
    {
        var (found, _) = Evaluate();
        lock (_gate)
            foreach (var f in found.Where(f => f.Verdict.Kind == LeftoverKind.Uncertain))
                if (_kept.Count < MaxKept) _kept.Add((f.Facts.Pid, f.Facts.StartTicks));
        Notices?.LeftoversFound(0, []);
        _lastFoundSignature = "";
    }

    /// <summary>The notice's buttons.</summary>
    public async Task ChooseAsync(string action)
    {
        if (action == Posts.HostNotices.ActKeepLeftovers) { KeepCurrent(); return; }
        if (action != Posts.HostNotices.ActReapLeftovers) return;
        var (found, _) = Evaluate();
        await ReapNowAsync(found.Select(f => f.Facts.Pid).ToList(), CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record Found(ProcFacts Facts, LeftoverVerdict Verdict, DateTimeOffset Since, LeftoverEntry Entry);

    private (List<Found> Found, DateTimeOffset Now) Evaluate()
    {
        var now = _time.GetUtcNow();
        var table = _host.Snapshot();
        var byPid = new Dictionary<int, AgentProcessDetector.ProcInfo>(table.Count);
        foreach (var p in table) byPid[p.Pid] = p;

        lock (_gate)
        {
            // O(changed): a process seen before keeps its facts (its parent is refreshed from the table, the one field that
            // moves when it is orphaned); only a new pid, or one whose command changed (a reused pid), is read.
            foreach (var pid in _facts.Keys.Where(k => !byPid.ContainsKey(k)).ToList()) _facts.Remove(pid);
            foreach (var p in table)
            {
                if (_facts.TryGetValue(p.Pid, out var known) && (known is null || (known.Name == p.Name && known.Args.SequenceEqual(p.Args))))
                {
                    if (known is not null && known.ParentPid != p.ParentPid) _facts[p.Pid] = known with { ParentPid = p.ParentPid };
                    continue;
                }
                _facts[p.Pid] = _host.Read(p);
            }

            var ctx = new LeftoverContext
            {
                Uid = _host.Uid,
                OwnCgroup = _host.OwnCgroup,
                Instance = _instance,
                LiveTerminals = _liveTerminals(),
                LiveTerminalPids = _liveTerminalPids(),
                EndedTerminals = new HashSet<string>(_ended, StringComparer.Ordinal),
                Lookup = pid => _facts.TryGetValue(pid, out var f) ? f : null,
            };
            var found = new List<Found>();
            var seenKeys = new HashSet<(int, ulong)>();
            foreach (var facts in _facts.Values)
            {
                if (facts is null || facts.Pid == Environment.ProcessId) continue;
                var verdict = LeftoverRules.Judge(facts, ctx);
                if (!verdict.IsLeftover) continue;
                var key = (facts.Pid, facts.StartTicks);
                if (_kept.Contains(key)) continue;
                seenKeys.Add(key);
                if (!_firstSeen.TryGetValue(key, out var since)) _firstSeen[key] = since = now;
                found.Add(new Found(facts, verdict, since, new LeftoverEntry(facts.Pid, facts.Command, verdict.Kind == LeftoverKind.Clear ? "clear" : "uncertain",
                    verdict.Reason, verdict.Terminal, verdict.AgentSession, _host.RssBytes(facts.Pid), (now - since).TotalSeconds)));
            }
            foreach (var key in _firstSeen.Keys.Where(k => !seenKeys.Contains(k)).ToList()) _firstSeen.Remove(key);
            _kept.RemoveWhere(k => !_facts.TryGetValue(k.Pid, out var f) || f is null || f.StartTicks != k.Start);
            found.Sort((a, b) => a.Since.CompareTo(b.Since));
            return (found, now);
        }
    }

    private bool TerminalJustEnded(string? terminal, DateTimeOffset now)
    {
        if (terminal is null) return false;
        lock (_gate) return _endedAt.TryGetValue(terminal, out var at) && now - at <= Interval + EndedSweepDelay;
    }

    private async Task<IReadOnlyList<ReapedEntry>> ReapAsync(IReadOnlyList<Found> chosen, CancellationToken ct)
    {
        if (chosen.Count == 0) return [];
        var termed = new List<(Found F, long Rss)>();
        foreach (var f in chosen)
        {
            var rss = _host.RssBytes(f.Facts.Pid);
            if (_host.Signal(f.Facts.Pid, f.Facts.StartTicks, SigTerm) == SignalOutcome.Sent) termed.Add((f, rss));
        }
        var deadline = _time.GetUtcNow() + KillAfter;
        while (termed.Any(t => _host.IsAlive(t.F.Facts.Pid, t.F.Facts.StartTicks)) && _time.GetUtcNow() < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct).ConfigureAwait(false);

        var reaped = new List<ReapedEntry>();
        foreach (var (f, rss) in termed)
        {
            var signal = "SIGTERM";
            if (_host.IsAlive(f.Facts.Pid, f.Facts.StartTicks))
            {
                if (_host.Signal(f.Facts.Pid, f.Facts.StartTicks, SigKill) != SignalOutcome.Sent) continue;
                signal = "SIGKILL";
            }
            var entry = new ReapedEntry(f.Facts.Pid, f.Facts.Command, signal, f.Verdict.Reason, f.Verdict.Terminal, f.Verdict.AgentSession, rss);
            reaped.Add(entry);
            ServerLog.Log($"leftover: ended pid={entry.Pid} ({signal}) terminal={entry.Terminal ?? "-"} agentSession={entry.AgentSession ?? "-"} "
                + $"rss={rss / 1024}KB reason=\"{entry.Reason}\" cmd=\"{entry.Command}\"", "leftover");
            lock (_gate) _firstSeen.Remove((f.Facts.Pid, f.Facts.StartTicks));
        }
        if (reaped.Count > 0)
        {
            ServerLog.Log($"leftover: ended {reaped.Count} process(es), {reaped.Sum(r => r.RssBytes) / 1024} KB", "leftover");
            Notices?.LeftoversReaped(reaped.Count, reaped.Sum(r => r.RssBytes), reaped.Select(Line).ToList());
        }
        return reaped;
    }

    private void ReportRest(IReadOnlyList<Found> rest, LeftoverMode mode)
    {
        // In auto, a clear leftover still in its grace is about to be ended: not a question. In report mode, it is.
        var ask = rest.Where(f => mode == LeftoverMode.Report || f.Verdict.Kind == LeftoverKind.Uncertain).ToList();
        var signature = string.Join(',', ask.Select(f => $"{f.Facts.Pid}:{f.Facts.StartTicks}"));
        if (signature == _lastFoundSignature) return;
        _lastFoundSignature = signature;
        foreach (var f in ask)
            ServerLog.Log($"leftover: found pid={f.Facts.Pid} kind={f.Entry.Kind} terminal={f.Verdict.Terminal ?? "-"} "
                + $"agentSession={f.Verdict.AgentSession ?? "-"} reason=\"{f.Verdict.Reason}\" cmd=\"{f.Facts.Command}\"", "leftover");
        Notices?.LeftoversFound(ask.Count, ask.Select(f => $"pid {f.Facts.Pid} `{Short(f.Facts.Command)}` — {f.Verdict.Reason}").ToList());
    }

    private static string Line(ReapedEntry r) => $"pid {r.Pid} `{Short(r.Command)}` — {r.Reason}";

    private static string Short(string s) => s.Length <= 80 ? s : s[..79] + "…";

    public void Dispose()
    {
        CancellationTokenSource? loop;
        lock (_gate) { loop = _loop; _loop = null; }
        loop?.Cancel();
        loop?.Dispose();
    }
}
