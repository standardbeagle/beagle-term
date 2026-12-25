using System.Collections.Concurrent;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Parent/child lifetimes for report-to links (<c>op start --report-to</c>, <c>process.spawn {env:
/// {BEAGLE_REPORT_TO}}</c>): the opt-in "end with parent" (<c>process.spawn {endWithParent}</c>) and
/// the needs-input note a linked child sends its parent.
///
/// <para>
/// The default is unchanged: a child outlives its parent, because <c>op start</c> exists to run
/// commands that outlive whoever started them. Only a child spawned with <c>endWithParent</c> is
/// ended, and only through a PROVEN link (<see cref="_provenParent"/>): a <c>reportTo</c> is otherwise
/// text any client can write, and a kill keyed on text would let one client end another's work by
/// naming it as the parent of something that then dies.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>child processId -> the parent's label (<c>%3</c>, else its process id), for children spawned with <c>endWithParent</c>.</summary>
    private readonly ConcurrentDictionary<string, string> _endWithParent = new(StringComparer.Ordinal);

    /// <summary>child processId -> the parent label it is being ended for; read once when its exit is retired.</summary>
    private readonly ConcurrentDictionary<string, string> _endedWithParent = new(StringComparer.Ordinal);

    /// <summary>
    /// What <c>process.spawn</c> decided about a child's link before spawning it. <see cref="Refusal"/>
    /// set means the spawn is refused and nothing runs.
    /// </summary>
    internal sealed record LinkDecision(
        string? ReportTo, string? ParentPid, bool Proven, bool EndWithParent, string? ParentLabel,
        string? Refusal = null, string? RefusalMessage = null)
    {
        public static readonly LinkDecision None = new(null, null, false, false, null);
    }

    /// <summary>
    /// The one rule for a spawn's parent link. <paramref name="reportTo"/> is the <c>BEAGLE_REPORT_TO</c>
    /// the spawner named (a process id or a <c>%N</c> pane). A link is proven when the spawner's token is
    /// the parent's, or a window spawned it.
    ///
    /// <para>
    /// <paramref name="endWithParent"/> with no <paramref name="reportTo"/> links the child to the
    /// spawner itself — the spawner is the only parent that needs no naming. It is refused, never
    /// silently weakened, when the link would not count: unproven (<c>unproven-parent</c>), no parent
    /// at all (<c>no-parent</c>), or a parent that has already left the index (<c>parent-gone</c>).
    /// Refused rather than started-then-ended: the parent's departure has already happened, so the
    /// child would otherwise outlive it unbounded, and a command that runs for a moment before it is
    /// killed can already have done half its work.
    /// </para>
    /// </summary>
    internal LinkDecision DecideLink(string? reportTo, Caller spawner, bool endWithParent)
    {
        if (string.IsNullOrEmpty(reportTo))
        {
            if (!endWithParent) return LinkDecision.None;
            if (spawner.ProcessId is not { } self)
                return new(null, null, false, true, null, "no-parent",
                    "endWithParent needs a parent: spawn it from a terminal (its token is the parent), or name one in BEAGLE_REPORT_TO");
            reportTo = self;
        }

        var parentPid = reportTo[0] == '%' ? _panes.ResolveProcess(reportTo) : reportTo;
        var proven = parentPid is not null && (spawner.ProcessId == parentPid || spawner.IsLocalWindow);
        var label = reportTo[0] == '%'
            ? reportTo
            : parentPid is not null && _panes.TryGet(parentPid, out var pane) ? PaneRegistry.PaneId(pane.Number) : reportTo;
        if (!endWithParent) return new(reportTo, parentPid, proven, false, label);

        if (!proven)
            return new(reportTo, parentPid, false, true, label, "unproven-parent",
                "endWithParent needs a parent you can prove: only the parent itself (its token) or the window may bind a child to it");
        if (!_processIndex.ContainsKey(parentPid!))
            return new(reportTo, parentPid, true, true, label, "parent-gone",
                $"endWithParent: the parent {label} has already exited");
        return new(reportTo, parentPid, true, true, label);
    }

    /// <summary>
    /// Records a spawned child's link (<see cref="DecideLink"/> said yes). If the parent left the index
    /// between the decision and now, its departure has already been processed, so the child is ended
    /// here — the same end it would have had a moment later.
    /// </summary>
    internal void RecordLink(string childId, string commandLine, LinkDecision link)
    {
        if (link.ReportTo is null) return;
        _reportTo[childId] = (link.ReportTo, Bounded(commandLine));
        if (!link.Proven || link.ParentPid is null) return;
        _provenParent[childId] = link.ParentPid;
        if (!link.EndWithParent) return;
        _endWithParent[childId] = link.ParentLabel ?? link.ParentPid;
        if (!_processIndex.ContainsKey(link.ParentPid) && _processIndex.TryGetValue(childId, out var child))
            _ = EndWithParentAsync(child, link.ParentLabel ?? link.ParentPid);
    }

    /// <summary>
    /// <paramref name="parentId"/> has left the index (exit, kill or sweep — <see cref="RaiseProcessGone"/>
    /// is the one place every way out passes): end each child bound to it. A chain ends link by link,
    /// because each ended child leaves the index through the same place.
    /// </summary>
    private void EndChildrenOf(string parentId)
    {
        foreach (var (childId, parent) in _provenParent)
        {
            if (parent != parentId || !_endWithParent.TryGetValue(childId, out var label)) continue;
            if (!_processIndex.TryGetValue(childId, out var child)) continue;
            _ = EndWithParentAsync(child, label);
        }
    }

    /// <summary>
    /// Ends a child through the termination <c>process.kill</c> uses (<see cref="ManagedProcess.TerminateAsync"/>).
    /// Its persisted transcript is KEPT: deleting it is the user's act (<c>process.kill</c>), and nobody
    /// asked for this one's conversation to go.
    /// </summary>
    private async Task EndWithParentAsync(ManagedProcess child, string parentLabel)
    {
        if (!_endedWithParent.TryAdd(child.Id, parentLabel)) return;
        ServerLog.Log($"process.endWithParent: ending {child.Id} ({LogNameOf(child)}): its parent {parentLabel} is gone");
        try
        {
            var outcome = await child.TerminateAsync(closed: false).ConfigureAwait(false);
            ServerLog.Log($"process.endWithParent: {child.Id} ended ({outcome})");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"process.endWithParent: ending {child.Id} failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Takes why a process was ended, when it was ended with its parent; null otherwise.</summary>
    private string? TakeEndedWithParent(string processId) =>
        _endedWithParent.TryRemove(processId, out var parent) ? parent : null;

    /// <summary>Forgets the lineage a process that left the index held as a child.</summary>
    private void ForgetLineage(string processId)
    {
        _endWithParent.TryRemove(processId, out _);
        _attention.TryRemove(processId, out _);
    }

    private static string Bounded(string commandLine) => commandLine.Length > 300 ? commandLine[..300] + "…" : commandLine;

    // ---- across a stop of the server ---------------------------------------------------------------

    /// <summary>A terminal the server before this one had -> the one that took its place here (<c>process.spawn {continueOf}</c>).</summary>
    private readonly ConcurrentDictionary<string, string> _successors = new(StringComparer.Ordinal);

    internal string? SuccessorOf(string processId) => _successors.GetValueOrDefault(processId);

    /// <summary>Set by <see cref="MessageRpcHandler"/>: what was kept for a terminal of the server before this one goes to the one that took its place.</summary>
    internal Action<string, string>? CameBack { get; set; }

    /// <summary><paramref name="processId"/> goes on as <paramref name="successor"/> (itself, for one that ran all along).</summary>
    private void CameBackAs(string processId, string successor)
    {
        // One per ledger record taken, and the ledger is bounded; this only stops a caller that never ends.
        if (_successors.Count >= OperationStore.MaxRecords) _successors.Clear();
        if (processId != successor) _successors[processId] = successor;
        try { CameBack?.Invoke(processId, successor); }
        catch (Exception ex) { ServerLog.Log($"process.cameBack: mail kept for {processId} not delivered: {ex.GetType().Name}"); }
    }

    /// <summary>Whether a terminal of the server before this one may still come back: its record waits, or it runs and has not answered yet.</summary>
    internal bool MayComeBack(string processId) =>
        Ledger?.Peek(processId) is not null || LeftRunning?.Invoke().StillRunning.Contains(processId) == true;

    /// <summary>Who hears how a process ends, by its process id: a pane number means another terminal on the next server.</summary>
    internal string? ReportsTo(string childId) =>
        _provenParent.TryGetValue(childId, out var proven) ? proven
        : !_reportTo.TryGetValue(childId, out var link) ? null
        : link.Parent is ['%', ..] ? _panes.ResolveProcess(link.Parent) : SuccessorOf(link.Parent) ?? link.Parent;

    /// <summary>An operation the server before this one was running was cut off: its parent is told, as it would be of its exit.</summary>
    internal void ReportCutOff(OperationStore.Operation op, string parent)
    {
        var command = Bounded(op.Command ?? op.ResourceId);
        try { ExitReported?.Invoke(new ExitReport(op.ResourceId, null, command, parent, command, null, null) { CutOff = op.Cut?.Note ?? "" }); }
        catch (Exception ex) { ServerLog.Log($"process.cutOff: report to {parent} failed: {ex.GetType().Name}"); }
    }

    // ---- needs-input notes ----------------------------------------------------------------------

    /// <summary>What a linked child's attention note says, and to whom.</summary>
    internal sealed record AttentionNote(string ProcessId, string? PaneId, string Name, string ParentId, string Text);

    /// <summary>Set by <see cref="MessageRpcHandler"/>: mails an attention note to the parent.</summary>
    internal Action<AttentionNote>? AttentionNoted { get; set; }

    /// <summary>
    /// The least time between two notes from one child. A transition inside it is not dropped: the note
    /// goes when the spacing has passed, if the child is still waiting then.
    /// </summary>
    internal static readonly TimeSpan MinAttentionNoteSpacing = TimeSpan.FromSeconds(15);

    internal const int MaxAttentionDetailChars = 200;

    /// <summary>child processId -> whether it is waiting now, whether this wait was noted, and when the last note went.</summary>
    private readonly ConcurrentDictionary<string, (bool Waiting, bool Noted, DateTime? LastNoteAt)> _attention = new(StringComparer.Ordinal);

    /// <summary>
    /// Called by the activity tick (<see cref="ActivityPublisher.Poll"/>) with each live process's verdict.
    /// A child with a PROVEN parent that has just entered needs-input mails it once per wait, at most once
    /// per <see cref="MinAttentionNoteSpacing"/>.
    ///
    /// <para>
    /// Proven links only, unlike the exit report. An exit is reported once; a wait can recur for as long
    /// as the child runs, so an unproven <c>reportTo</c> — text any client can write — would let one
    /// client point a stream of daemon-signed notes at a mailbox whose owner never asked for them.
    /// </para>
    /// </summary>
    internal void ObserveLinkedActivity(ManagedProcess process, ActivityClassifier.Verdict verdict,
        ManagedProcess.Surface surface, DateTime now)
    {
        var id = process.Model.Id;
        if (!_provenParent.TryGetValue(id, out var parentId)) return;
        var waiting = verdict.State == ActivityClassifier.NeedsInput;
        var had = _attention.TryGetValue(id, out var prev);
        if (!waiting)
        {
            if (had && prev.Waiting) _attention[id] = (false, false, prev.LastNoteAt);
            return;
        }
        if (had && prev.Noted) return;
        if (prev.LastNoteAt is { } at && now - at < MinAttentionNoteSpacing)
        {
            _attention[id] = (true, false, at);
            return;
        }
        _attention[id] = (true, true, now);

        var detail = Clean(verdict.Evidence) ?? Clean(surface.Status) ?? LastScreenLine(process);
        var name = NameOf(id) ?? process.Model.Name;
        var head = $"[op {id} needs input] {name}";
        var text = detail is null ? head : head + ": " + detail;
        var paneId = _panes.TryGet(id, out var pane) ? PaneRegistry.PaneId(pane.Number) : null;
        try { AttentionNoted?.Invoke(new AttentionNote(id, paneId, name, parentId, text)); }
        catch (Exception ex) { ServerLog.Log($"process.attention: note to {parentId} failed: {ex.GetType().Name}"); }
    }

    private static string? LastScreenLine(ManagedProcess process)
    {
        var tail = process.Pump.TryScreenTail(OperationStore.MaxTailLines, OperationStore.MaxTailChars);
        if (tail is null) return null;
        foreach (var line in tail.Split('\n').Reverse())
            if (Clean(line) is { } clean) return clean;
        return null;
    }

    /// <summary>One line: control characters become spaces, runs of space collapse, capped.</summary>
    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var chars = s.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray();
        var line = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return null;
        return line.Length > MaxAttentionDetailChars ? line[..MaxAttentionDetailChars] + "…" : line;
    }
}
