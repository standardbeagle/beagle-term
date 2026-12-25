using System.Text.Json;
using BeagleTerm.Formatting;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The runs of a machine that has stopped answering, as its last report had them: <c>lastSeenAt</c> is when that was, and
/// <c>omitted</c> how many more there were than the list holds.
/// </summary>
internal sealed record FleetAwayWire(long LastSeenAt, List<FleetAwayRunWire> Runs, int? Omitted = null);

/// <summary>One of them: <c>state</c> is <c>running</c> or <c>waiting</c>, as last seen.</summary>
internal sealed record FleetAwayRunWire(string Id, string State, string Kind, string? Name = null, string? Repo = null, FleetOriginWire? Origin = null);

/// <summary>
/// What becomes of the runs on a machine that stops answering (docs/features/fleet-allocation.md, "The runs of a machine that does not
/// answer"), on the aggregating daemon. While it is silent they are kept beside the machine, never among the allocations: over-use,
/// budgets, counts and start-now would take them for live. Silence is no loss. Only once the machine answers again and its run list was
/// read is a run that is not listed looked up, and only when tman's own record says that it was lost is the user told, once, in one
/// notice for the machine. One lost answer shows nothing, but a machine can restart within it: what is missing after it is looked up too.
/// Runs nobody here started are left out. Nothing is remembered over a restart of the daemon.
/// Model: tests/Statewalk/models/away-run.kdl.
/// </summary>
internal sealed class FleetAwayRuns : IDisposable
{
    internal static readonly TimeSpan SettleEvery = TimeSpan.FromSeconds(30);
    /// <summary>The most runs shown, and looked up, for one machine.</summary>
    internal const int MaxRuns = 100;
    /// <summary>How many runs one pass looks up on a machine: each is an ssh start.</summary>
    internal const int PerPass = 10;
    /// <summary>How often a run is looked up before it is given up as not known.</summary>
    internal const int Tries = 10;
    /// <summary>How long after an interruption a run that came through it is still looked up when it goes: a machine that is back can list
    /// for a while what the interruption ended (a closed connection, or a process tman has not ended yet).</summary>
    internal static readonly TimeSpan Aftermath = TimeSpan.FromMinutes(10);
    private const int MaxLines = 10;

    internal const string QuestionIdPrefix = "beagle-lost-";

    /// <summary>Whether what a machine runs is known.</summary>
    private enum Contact
    {
        /// <summary>It answers, and its runs are those it listed last.</summary>
        There,
        /// <summary>One answer is missing: its last report is still on show.</summary>
        Quiet,
        /// <summary>It does not answer: its runs are those it had.</summary>
        Away,
        /// <summary>It answers again, but its run list has not been read yet.</summary>
        Back,
    }

    private enum End { Unanswered, NotLost, Lost }

    /// <summary>A run as its machine listed it last. Mutable only under <see cref="_gate"/>.</summary>
    private sealed class Run(string id)
    {
        public string Id { get; } = id;
        public DateTimeOffset SeenAt { get; set; }
        /// <summary>It as the snapshot last showed it, once that said it was started from here.</summary>
        public FleetAllocationWire? Ours { get; set; }
        public int Tried { get; set; }
        /// <summary>The last interruption it was in was a silence, not one lost answer.</summary>
        public bool AfterSilence { get; set; }
        /// <summary>Until when the last interruption may still be what ends it.</summary>
        public DateTimeOffset AftermathUntil { get; set; }
    }

    /// <summary>One machine. Mutable only under <see cref="_gate"/>.</summary>
    private sealed class Machine
    {
        public Contact Contact { get; set; }
        public DateTimeOffset SeenAt { get; set; }
        public Dictionary<string, Run> Runs { get; set; } = new(StringComparer.Ordinal);
        /// <summary>Not listed any more after an interruption, and not looked up yet.</summary>
        public List<Run> Missing { get; } = [];
        /// <summary>Known to be lost, and not said yet.</summary>
        public List<Run> Lost { get; } = [];
        /// <summary>The id of the notice being put up, kept until it is: a second try replaces the first.</summary>
        public string? Asking { get; set; }
    }

    private readonly Func<string, FleetMachinePoller?> _pollerOf;
    private readonly Func<OveruseQuestion, bool> _ask;
    private readonly Action<string, string> _withdraw;
    private readonly TimeProvider _time;
    private readonly Func<ViewerFormats> _formats;
    private readonly Action? _look;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _settling = new(1, 1);
    private readonly ITimer? _timer;
    private readonly Dictionary<string, Machine> _machines = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    /// <summary>A run list was read since a snapshot last said whose runs are ours. Under <see cref="_gate"/>.</summary>
    private bool _unseen;

    /// <param name="look">Builds a snapshot, which comes to <see cref="Annotate"/>: with no window open and the over-use check off nobody else does.</param>
    public FleetAwayRuns(Func<string, FleetMachinePoller?> pollerOf, Func<OveruseQuestion, bool> ask, Action<string, string> withdraw,
        TimeProvider? time = null, bool startTimer = true, Func<ViewerFormats>? formats = null, Action? look = null)
    {
        (_pollerOf, _ask, _withdraw, _time, _formats, _look) = (pollerOf, ask, withdraw, time ?? TimeProvider.System, formats ?? (() => ViewerFormatsBook.Here), look);
        if (startTimer) _timer = _time.CreateTimer(CallbackGuard.ForTimer("away runs", m => ServerLog.Log(m), () => _ = SafeSettleAsync()), null, SettleEvery, SettleEvery);
    }

    /// <summary>
    /// Takes what a machine's poll left. It is read under the lock, not handed in: polls overlap, and the older of two reports taken last
    /// would bring back what the newer one had ended.
    /// </summary>
    public void Take(string machine, Func<MachinePoll> last)
    {
        lock (_gate)
        {
            var poll = last();
            _machines.TryGetValue(machine, out var m);
            if (poll.State is "unreachable" or "asleep") { if (m is not null) m.Contact = Contact.Away; return; }
            // It answers, but no tman does: nothing is known of its runs until one is there again.
            if (poll.State == "no-tman" && m is { Contact: Contact.Away }) { m.Contact = Contact.Back; return; }
            if (poll.State is "stale" or "no-tman") { if (m is { Contact: Contact.There }) m.Contact = Contact.Quiet; return; }
            if (poll is not { State: "ok", Queue: { } queue }) return;
            if (poll.Runs is not { } runs)
            {
                if (m is { Contact: Contact.Away }) m.Contact = Contact.Back;
                return;
            }
            if (m is null) _machines[machine] = m = new Machine();
            // The run list first: it alone says which run is nested in another.
            var listed = new Dictionary<string, TmanEntry>(StringComparer.Ordinal);
            foreach (var e in runs.Concat(queue.Queues.SelectMany(q => q.Entries))) if (e.State != "exited") listed.TryAdd(e.Id, e);
            var now = _time.GetUtcNow();
            if (m.Contact != Contact.There)
                foreach (var r in m.Runs.Values)
                {
                    // One lost answer soon after a silence does not make it less of one.
                    r.AfterSilence = m.Contact != Contact.Quiet || r.AfterSilence && now < r.AftermathUntil;
                    r.AftermathUntil = now + Aftermath;
                }
            var before = m.Runs;
            // Listed again: a list can miss a run that is there.
            foreach (var r in m.Missing.Where(r => listed.ContainsKey(r.Id))) before.TryAdd(r.Id, r);
            m.Missing.RemoveAll(r => listed.ContainsKey(r.Id));
            foreach (var r in before.Values.Where(r => r.Ours is not null && now < r.AftermathUntil && !listed.ContainsKey(r.Id)).Take(MaxRuns - Math.Min(MaxRuns, m.Missing.Count)))
            {
                r.Tried = 0;
                m.Missing.Add(r);
            }
            m.Contact = Contact.There;
            m.SeenAt = poll.PolledAt ?? now;
            // A hold books for something else, and a nested run ends with the one it is in.
            m.Runs = listed.Values.Where(e => !e.Hold && e.ParentId is null)
                .ToDictionary(e => e.Id, e => before.GetValueOrDefault(e.Id) ?? new Run(e.Id), StringComparer.Ordinal);
            foreach (var r in m.Runs.Values) r.SeenAt = m.SeenAt;
            _unseen = true;
        }
    }

    /// <summary>Notes which of the listed runs were started from here, and puts the runs of a silent machine beside it.</summary>
    public FleetSnapshotWire Annotate(FleetSnapshotWire snap)
    {
        lock (_gate)
        {
            _unseen = false;
            foreach (var a in snap.Allocations)
                if (a is { Source: "tman", State: "running" or "waiting" } && _machines.TryGetValue(a.Machine, out var m) && m.Runs.TryGetValue(a.Id, out var run)
                    && (run.Ours is not null || StartedHere(a, snap)))
                    run.Ours = a;
            return _machines.Values.Any(m => m.Contact == Contact.Away)
                ? snap with { Machines = snap.Machines.Select(w => AwayOf(w.Name) is { } away ? w with { Away = away } : w).ToList() }
                : snap;
        }
    }

    // Under _gate.
    private FleetAwayWire? AwayOf(string machine)
    {
        if (!_machines.TryGetValue(machine, out var m) || m.Contact != Contact.Away) return null;
        var ours = m.Runs.Values.Select(r => r.Ours).OfType<FleetAllocationWire>().OrderBy(a => a.State, StringComparer.Ordinal).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
        return ours.Count == 0 ? null : new FleetAwayWire(m.SeenAt.ToUnixTimeMilliseconds(),
            ours.Take(MaxRuns).Select(a => new FleetAwayRunWire(a.Id, a.State, a.Kind, NameOf(a), a.Repo, a.Origin)).ToList(),
            ours.Count > MaxRuns ? ours.Count - MaxRuns : null);
    }

    /// <summary>Whether a run is known to come from a terminal of the user's. A name alone is a guess: anyone can use it.</summary>
    private static bool StartedHere(FleetAllocationWire a, FleetSnapshotWire snap) =>
        a.Origin is { Method: not Provenance.ProvenanceAnswer.Unknown, ProcessId: not null }
        || FleetOveruse.ResolveOwner(a, snap.Agents, FleetOveruse.LocalMachineOf(snap), p => snap.Agents.Any(g => g.ProcessId == p)) is { ProcessId: not null, How: not "name" };

    private static string? NameOf(FleetAllocationWire a) => a.Name ?? a.Program ?? a.AgentLabel;

    // ---- after the silence ---------------------------------------------------------------------------

    private async Task SafeSettleAsync()
    {
        try { await SettleAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.away: looking up runs failed: {ex.GetType().Name}"); }
    }

    /// <summary>Looks up the runs that are missing after a silence, and says which were lost.</summary>
    internal async Task SettleAsync(CancellationToken ct)
    {
        if (!await _settling.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            bool look;
            lock (_gate) look = _unseen;
            if (look) _look?.Invoke();   // outside the lock: a snapshot takes the allocations' lock first, then this one
            List<string> due;
            lock (_gate) due = _machines.Where(m => m.Value.Contact == Contact.There && (m.Value.Missing.Count > 0 || m.Value.Lost.Count > 0)).Select(m => m.Key).ToList();
            await Task.WhenAll(due.Select(m => SettleAsync(m, ct))).ConfigureAwait(false);
        }
        finally { _settling.Release(); }
    }

    private async Task SettleAsync(string machine, CancellationToken ct)
    {
        List<Run> missing;
        lock (_gate) missing = _machines[machine].Missing.Take(PerPass).ToList();
        foreach (var run in missing)
        {
            var end = await EndOfAsync(machine, run, ct).ConfigureAwait(false);
            lock (_gate)
            {
                var m = _machines[machine];
                if (end == End.Unanswered && ++run.Tried < Tries) break;   // the machine may be gone again: the rest waits too
                if (!m.Missing.Remove(run)) continue;   // listed again meanwhile
                if (end == End.Lost) m.Lost.Add(run);
            }
            if (end == End.Unanswered) ServerLog.Log($"fleet.away: what became of {run.Id} on {machine} is not known");
        }
        Tell(machine);
    }

    /// <summary>One notice for all that a machine lost, once every missing run is looked up.</summary>
    private void Tell(string machine)
    {
        OveruseQuestion question;
        List<Run> lost;
        lock (_gate)
        {
            var m = _machines[machine];
            if (m.Missing.Count > 0 || m.Lost.Count == 0) return;
            lost = [.. m.Lost];
            m.Lost.Clear();
            var now = _time.GetUtcNow();
            question = new OveruseQuestion(m.Asking ??= QuestionId(machine, now), FleetOveruse.WindowOwner, Title(machine, lost.Count),
                Text(machine, lost.Select(r => (r.Ours!, r.SeenAt)).ToList(), now, _formats()), [new OveruseChoice(FleetOveruse.OkChoice, "OK", "default")]);
            // Answerable before it is visible.
            _open.Add(question.Id);
        }
        var why = "refused";
        try
        {
            if (_ask(question))
            {
                lock (_gate) _machines[machine].Asking = null;
                ServerLog.Log($"fleet.away: told the user about {lost.Count} lost on {machine}");
                return;
            }
        }
        catch (Exception ex) { why = ex.GetType().Name; }
        ServerLog.Log($"fleet.away: could not tell the user about {machine} ({why}); trying again");
        lock (_gate)
        {
            _open.Remove(question.Id);
            _machines[machine].Lost.InsertRange(0, lost);
        }
    }

    /// <summary>
    /// What tman's record says became of a run. No record is no loss: tman keeps a lost run's for a day and a summary of every run for
    /// a week, so what has none is older than that, or its store was cleared. A run that is live although the list lacks it is asked about again.
    /// </summary>
    private async Task<End> EndOfAsync(string machine, Run run, CancellationToken ct)
    {
        var runId = run.Id;
        if (_pollerOf(machine) is not { } poller || !TmanExec.IsPlainWord(runId)) return End.NotLost;
        TmanResult r;
        try { r = await poller.Run(poller.Transport, ["status", runId, "--json"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return End.Unanswered; }
        // Exit 127, which over ssh is also a machine without tman: only the words tell.
        if (r.ExitCode != 0 && r.Stderr.Contains("tman: no run '", StringComparison.Ordinal)) return End.NotLost;
        if (r.Verdict(poller.Transport.ViaSsh) != "ok" || r.ExitCode != 0) return End.Unanswered;
        try
        {
            using var doc = JsonDocument.Parse(r.Stdout, new JsonDocumentOptions { MaxDepth = 32 });
            return TmanRunRecords.Record(doc.RootElement) is not { } record || record.Id != runId ? End.Unanswered : IsLost(record.Outcome, record.KillReason, run.AfterSilence) ? End.Lost : End.NotLost;
        }
        catch (JsonException) { return End.Unanswered; }
    }

    /// <summary>
    /// Whether a run that is not listed any more was taken away. After a restart tman finds its processes gone and nobody who read their
    /// exit (<c>exit-unknown</c>), or, still waiting, its caller gone; <c>lost</c> is one tman had to end because what ran it was gone. A
    /// shutdown, or the connection it was started over closing, ends it by a signal, which tman counts as its owner's cancel: after a silence
    /// it is a loss, after one lost answer it is more likely somebody's stop. Any other end is the run's own.
    /// </summary>
    internal static bool IsLost(RunOutcome o, string? killReason, bool afterSilence) =>
        o is { Outcome: RunOutcome.InfraFailed, Cause: "lost" } or { Outcome: RunOutcome.Unknown, Cause: RunOutcome.ExitUnknown }
            or { Outcome: RunOutcome.Cancelled, Cause: "caller-gone", CancelledBy: RunOutcome.BySystem }
        || afterSilence && o.Outcome == RunOutcome.Cancelled
            && killReason is "terminated" or "its terminal closed" or "cancelled while queued: terminated" or "cancelled while queued: its terminal closed";

    /// <summary>The user has read or dismissed it. It is never said again.</summary>
    public bool TryAnswer(string ownerProcessId, string questionId, string? choice)
    {
        if (ownerProcessId != FleetOveruse.WindowOwner || choice is not (null or FleetOveruse.OkChoice)) return false;
        lock (_gate) if (!_open.Remove(questionId)) return false;
        _withdraw(ownerProcessId, questionId);
        return true;
    }

    // ---- the words -----------------------------------------------------------------------------------

    private static string QuestionId(string machine, DateTimeOffset now) => QuestionIdPrefix
        + new string(machine.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '-').ToArray()) + "-" + now.ToUnixTimeMilliseconds();

    /// <summary>A name read on another machine, as text: no line breaks, and nothing that would end the code marks it stands in.</summary>
    private static string Plain(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c) && c != '`').Take(120).ToArray());
        return clean.Length > 0 ? clean : "?";
    }

    internal static string Title(string machine, int count) => $"{machine}: {(count == 1 ? "a run was lost" : $"{count} runs were lost")}";

    internal static string Text(string machine, IReadOnlyList<(FleetAllocationWire Run, DateTimeOffset SeenAt)> lost, DateTimeOffset now, ViewerFormats formats)
    {
        var one = lost.Count == 1;
        var lines = lost.Take(MaxLines).Select(l =>
            $"- `{Plain(NameOf(l.Run) ?? l.Run.Id)}`" + (l.Run.Repo is { } repo ? $" in `{Plain(repo)}`" : "")
            + $": {(l.Run.State == "waiting" ? "was waiting to start" : "was running")}, last seen {formats.Clock(l.SeenAt, now)}"
            + (l.Run.Origin?.Name is { } by ? $", started by `{Plain(by)}`" : ""));
        return $"The connection to {machine} was interrupted. It answers again, but {(one ? "this run is" : "these runs are")} gone without having finished:\n\n"
            + string.Join("\n", lines) + (lost.Count > MaxLines ? $"\n- and {lost.Count - MaxLines} more" : "")
            + $"\n\nWhat you can do: start {(one ? "it" : "them")} again if you still need the result.";
    }

    public void Dispose() => _timer?.Dispose();
}
