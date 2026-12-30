using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Leftovers;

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
/// <param name="Kind">
/// <c>clear</c> only when the process AND every leftover in its subtree are followers; a follower under a server (or
/// above one) is <c>uncertain</c>, because ending it could break the server.
/// </param>
/// <param name="Root">The topmost leftover of its subtree: what the notice names, Keep remembers and Clean up ends.</param>
internal sealed record LeftoverEntry(
    int Pid, string Command, string Kind, string Reason, string? Terminal, string? AgentSession,
    long RssBytes, double ForSeconds, int Root = 0);

/// <summary>One process the daemon ended.</summary>
internal sealed record ReapedEntry(int Pid, string Command, string Signal, string Reason, string? Terminal, string? AgentSession, long RssBytes);

/// <summary>
/// Notices leftover processes of the daemon's own terminals' agents and ends the provable ones. The ownership rule is
/// <see cref="LeftoverRules"/>; the mode, the settings file and the periodic pass are the <see cref="HostDuty"/>'s:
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
/// <c>bctl procs leftover --reap --pid</c>.</item>
/// <item>Leftovers are grouped by subtree (<see cref="LeftoverVerdict.Root"/>): one line per root ("… and 3 helpers"),
/// and a subtree is auto-ended only when every member is a follower. The notice is ONE per host (its key), re-raised only
/// when a root it has never asked about appears — a helper that comes and goes under a root already asked about changes
/// nothing — and quietly corrected in place when roots go. Clean up ends exactly the subtrees the notice showed; Keep
/// remembers those roots (saved beside the mode) and so covers every child they spawn later.</item>
/// <item>A server that handed its terminals over in a live upgrade judges, reports and ends nothing any more: it knows no
/// terminal, and its successor has them all. A notice it left up is corrected or withdrawn by the successor's first sweep.</item>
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
    private readonly HostDuty _duty;
    private readonly string _instance;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, ProcFacts?> _facts = [];
    private readonly Dictionary<(int Pid, ulong Start), DateTimeOffset> _firstSeen = [];
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);
    private readonly Queue<string> _endedOrder = new();
    private readonly Dictionary<string, DateTimeOffset> _endedAt = new(StringComparer.Ordinal);
    private readonly HashSet<(int Pid, ulong Start)> _kept = [];
    private readonly HashSet<(int Pid, ulong Start)> _asked = [];
    private readonly HashSet<(int Pid, ulong Start)> _shown = [];
    private bool _noticeUp = true; // the server before this one may have left it up: the first look puts it right

    public LeftoverWatch(ILeftoverHost host, Func<IReadOnlySet<string>> liveTerminals, Func<IReadOnlySet<int>> liveTerminalPids,
        string? instance = null, string? settingsPath = null, TimeProvider? time = null, string? envMode = null,
        Func<bool>? handedOver = null)
    {
        _host = host;
        _liveTerminals = liveTerminals;
        _liveTerminalPids = liveTerminalPids;
        _instance = BeagleTermPaths.Normalize(instance ?? BeagleTermPaths.InstanceName);
        _time = time ?? TimeProvider.System;
        _duty = new HostDuty("leftover", HostDutyMode.Auto, envMode, settingsPath, _time, handedOver) { AddSettings = AddKept };
        foreach (var k in ReadKept(_duty.Saved)) _kept.Add(k);
    }

    /// <summary>The host notices that show what the watch did (null: log only).</summary>
    public Posts.HostNotices? Notices { get; set; }

    /// <summary>Set when <see cref="EnvVar"/> fixes the mode: <see cref="SetModeAsync"/> then refuses.</summary>
    public bool PinnedByEnvironment => _duty.PinnedByEnvironment;

    public HostDutyMode Mode => _duty.Mode;

    /// <summary>Changes the mode and saves it for this instance. False when the environment pins it.</summary>
    public async Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default)
    {
        if (!await _duty.SetModeAsync(mode, ct).ConfigureAwait(false)) return false;
        if (mode == HostDutyMode.Off) WithdrawNotice();
        return true;
    }

    /// <summary>The roots a person chose to keep, beside the mode in the settings file.</summary>
    private void AddKept(JsonObject settings)
    {
        lock (_gate)
            settings["kept"] = new JsonArray([.. _kept.Select(k => new JsonObject { ["pid"] = k.Pid, ["start"] = k.Start })]);
    }

    private static IEnumerable<(int, ulong)> ReadKept(JsonElement saved)
    {
        if (!saved.TryGetProperty("kept", out var kept) || kept.ValueKind != JsonValueKind.Array) yield break;
        foreach (var e in kept.EnumerateArray().Take(MaxKept))
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var p)
                && e.TryGetProperty("start", out var st) && st.TryGetUInt64(out var s) && p > 1)
                yield return (p, s);
    }

    /// <summary>Starts the periodic sweep. The real daemon only: never an in-process test daemon.</summary>
    public void Start() => _duty.Start(Interval, SweepAsync);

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
        }
        if (!_duty.Started || Mode == HostDutyMode.Off) return;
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
    public Task<IReadOnlyList<ReapedEntry>> SweepAsync(CancellationToken ct) => _duty.AloneAsync(async () =>
    {
        var (found, now) = Evaluate();
        var mode = Mode;
        var due = mode == HostDutyMode.Auto
            ? found.Where(f => f.Clear && (f.Since + Grace <= now || TerminalJustEnded(f.Verdict.Terminal, now)))
                .Take(MaxReapPerSweep).ToList()
            : [];
        var reaped = await ReapAsync(due, ct).ConfigureAwait(false);
        ReportRest(found.Where(f => !due.Contains(f)).ToList(), mode);
        return reaped;
    }, ct);

    /// <summary>
    /// A person's (or an operator's) explicit clean-up: the clear leftovers, or exactly the listed pids among the current
    /// leftovers (uncertain ones included — the person decided). A pid that is not a leftover now is skipped and said.
    /// </summary>
    public Task<(IReadOnlyList<ReapedEntry> Reaped, IReadOnlyList<int> Skipped)> ReapNowAsync(IReadOnlyCollection<int>? pids, CancellationToken ct) =>
        _duty.AloneAsync<(IReadOnlyList<ReapedEntry>, IReadOnlyList<int>)>(async () =>
    {
        var (found, _) = Evaluate();
        List<Found> chosen;
        var skipped = new List<int>();
        if (pids is { Count: > 0 })
        {
            chosen = found.Where(f => pids.Contains(f.Facts.Pid)).ToList();
            skipped.AddRange(pids.Where(p => chosen.All(c => c.Facts.Pid != p)));
        }
        else chosen = found.Where(f => f.Clear).ToList();
        var reaped = await ReapAsync(chosen.Take(MaxReapPerSweep).ToList(), ct).ConfigureAwait(false);
        ReportRest(found.Where(f => !chosen.Contains(f)).ToList(), Mode);
        return (reaped, skipped);
    }, ct);

    /// <summary>
    /// The person chose Keep: the roots the notice showed (none shown: the current uncertain ones) and every process
    /// under them, now or later, are no longer reported or ended by a sweep. Saved, so a restarted server remembers.
    /// </summary>
    public void KeepCurrent()
    {
        if (_duty.HandedOver) return;
        var (found, _) = Evaluate();
        lock (_gate)
        {
            var roots = _shown.Count > 0 ? _shown.ToList() : found.Where(f => !f.Clear).Select(f => f.RootKey).Distinct().ToList();
            foreach (var r in roots)
                if (_kept.Count < MaxKept) _kept.Add(r);
            _shown.Clear();
        }
        ServerLog.Log("leftover: kept by the user; their roots and children are no longer reported", "leftover");
        WithdrawNotice();
        _ = _duty.SaveAsync(CancellationToken.None);
    }

    /// <summary>
    /// The notice's buttons. Clean up ends exactly the subtrees the notice showed — never a process that appeared after
    /// it was raised, which the person did not see (a press used to end whatever was found at that moment).
    /// </summary>
    public async Task ChooseAsync(string action)
    {
        if (action == Posts.HostNotices.ActKeepLeftovers) { KeepCurrent(); return; }
        if (action != Posts.HostNotices.ActReapLeftovers) return;
        HashSet<(int, ulong)> shown;
        lock (_gate) shown = [.. _shown];
        if (shown.Count == 0)
        {
            // A notice of the server before this one: ask again about what is left over now, or withdraw it.
            await SweepAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }
        var (found, _) = Evaluate();
        var pids = found.Where(f => shown.Contains(f.RootKey)).Select(f => f.Facts.Pid).ToList();
        if (pids.Count > 0) await ReapNowAsync(pids, CancellationToken.None).ConfigureAwait(false);
    }

    /// <param name="Clear">The process is a follower and so is every leftover of its subtree: the only kind a sweep ends.</param>
    private sealed record Found(ProcFacts Facts, LeftoverVerdict Verdict, DateTimeOffset Since, LeftoverEntry Entry,
        (int Pid, ulong Start) RootKey, bool Clear);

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
            var leftovers = new List<(ProcFacts Facts, LeftoverVerdict Verdict, (int, ulong) RootKey)>();
            foreach (var facts in _facts.Values)
            {
                if (facts is null || facts.Pid == Environment.ProcessId) continue;
                var verdict = LeftoverRules.Judge(facts, ctx);
                if (!verdict.IsLeftover) continue;
                // One that has exited stays in the table, with the command line remembered for it, until its parent (init,
                // for an orphan) collects it. Listed, it would be ended and told of a second time.
                if (!_host.IsAlive(facts.Pid, facts.StartTicks)) continue;
                var root = verdict.Root is { } r && ctx.Lookup(r) is { } rf ? rf : facts;
                var rootKey = (root.Pid, root.StartTicks);
                if (_kept.Contains(rootKey) || _kept.Contains((facts.Pid, facts.StartTicks))) continue;
                leftovers.Add((facts, verdict, rootKey));
            }
            // A subtree is clear only when all of it is: a follower feeding a live server, or a tool shell waiting on one,
            // is not a follower whose reader is gone.
            var unclearRoots = leftovers.Where(l => l.Verdict.Kind != LeftoverKind.Clear).Select(l => l.RootKey).ToHashSet();
            var found = new List<Found>();
            var seenKeys = new HashSet<(int, ulong)>();
            foreach (var (facts, verdict, rootKey) in leftovers)
            {
                var key = (facts.Pid, facts.StartTicks);
                seenKeys.Add(key);
                if (!_firstSeen.TryGetValue(key, out var since)) _firstSeen[key] = since = now;
                var clear = verdict.Kind == LeftoverKind.Clear && !unclearRoots.Contains(rootKey);
                found.Add(new Found(facts, verdict, since, new LeftoverEntry(facts.Pid, facts.Command, clear ? "clear" : "uncertain",
                    verdict.Reason, verdict.Terminal, verdict.AgentSession, _host.RssBytes(facts.Pid), (now - since).TotalSeconds, rootKey.Item1),
                    rootKey, clear));
            }
            foreach (var key in _firstSeen.Keys.Where(k => !seenKeys.Contains(k)).ToList()) _firstSeen.Remove(key);
            bool Gone((int Pid, ulong Start) k) => !_facts.TryGetValue(k.Pid, out var f) || f is null || f.StartTicks != k.Start;
            _kept.RemoveWhere(Gone);
            _asked.RemoveWhere(Gone);
            // Asked after the terminals were read: a server that has handed them over knows none, so every session looks left over.
            if (_duty.HandedOver) return ([], now);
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
                + $"rss={rss / 1024}KB reason=\"{entry.Reason}\" cmd=\"{CommandLog.Name(entry.Command)}\"", "leftover");
            lock (_gate) _firstSeen.Remove((f.Facts.Pid, f.Facts.StartTicks));
        }
        if (reaped.Count > 0)
        {
            ServerLog.Log($"leftover: ended {reaped.Count} process(es), {reaped.Sum(r => r.RssBytes) / 1024} KB", "leftover");
            Notices?.LeftoversReaped(reaped.Count, reaped.Sum(r => r.RssBytes), reaped.Select(Line).ToList());
        }
        return reaped;
    }

    /// <summary>
    /// The one notice for this host. Each subtree is one line, named by its root. It is raised (re-opened, unread) only
    /// when a root it has never asked about appears; roots that end are taken out of it quietly; none left withdraws it.
    /// A root already asked about is never asked about again, however its helpers come and go.
    /// </summary>
    private void ReportRest(IReadOnlyList<Found> rest, HostDutyMode mode)
    {
        if (_duty.HandedOver) return; // the notice is the next server's now
        // In auto, a clear subtree still in its grace is about to be ended: not a question. In report mode, it is.
        var groups = rest.Where(f => mode == HostDutyMode.Report || !f.Clear)
            .GroupBy(f => f.RootKey)
            .Select(g => (Root: g.Key, Members: g.ToList(), Head: g.FirstOrDefault(f => (f.Facts.Pid, f.Facts.StartTicks) == g.Key) ?? g.First()))
            .ToList();
        if (groups.Count == 0)
        {
            bool wasUp;
            lock (_gate) wasUp = _noticeUp;
            if (wasUp) WithdrawNotice();
            return;
        }
        List<(int, ulong)> fresh;
        lock (_gate)
        {
            fresh = groups.Select(g => g.Root).Where(r => !_asked.Contains(r)).ToList();
            // Nothing new and the same roots: nothing to say (a helper of a root already shown came or went).
            // Roots only went, and the notice is down (Keep, dismissed, withdrawn): it stays down.
            if (fresh.Count == 0 && (_shown.SetEquals(groups.Select(g => g.Root)) || !_noticeUp)) return;
            foreach (var r in fresh) _asked.Add(r);
            _shown.Clear();
            foreach (var g in groups) _shown.Add(g.Root);
            _noticeUp = true;
        }
        foreach (var g in groups.Where(g => fresh.Contains(g.Root)))
            ServerLog.Log($"leftover: found pid={g.Head.Facts.Pid} (+{g.Members.Count - 1} under it) kind={(g.Members.All(m => m.Clear) ? "clear" : "uncertain")} "
                + $"terminal={g.Head.Verdict.Terminal ?? "-"} agentSession={g.Head.Verdict.AgentSession ?? "-"} reason=\"{g.Head.Verdict.Reason}\" "
                + $"cmd=\"{CommandLog.Name(g.Head.Facts.Command)}\"", "leftover");
        var lines = groups.Select(g =>
        {
            var helpers = g.Members.Count - 1;
            var more = helpers > 0 ? $" and {helpers} process{(helpers == 1 ? "" : "es")} under it" : "";
            return $"pid {g.Head.Facts.Pid} `{Short(g.Head.Facts.Command)}`{more} — {g.Head.Verdict.Reason}";
        }).ToList();
        Notices?.LeftoversFound(groups.Count, lines, reopen: fresh.Count > 0);
    }

    private void WithdrawNotice()
    {
        lock (_gate) { _shown.Clear(); _noticeUp = false; }
        Notices?.LeftoversFound(0, []);
    }

    private static string Line(ReapedEntry r) => $"pid {r.Pid} `{Short(r.Command)}` — {r.Reason}";

    private static string Short(string s) => s.Length <= 80 ? s : s[..79] + "…";

    public void Dispose() => _duty.Dispose();
}
