namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The files of an agent whose terminal is still open (docs/design/backlog/READY.md; statewalk model <c>backlog-ready</c>): free once it
/// rests and all it did is on main, and taken again in the step that sees it go on (<see cref="ReadSlots"/>). One that never said how
/// its turn ended gives its slot up with them. Its session and its source's lease are not touched by any of this.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>Whether to ask git about it: it has ended, or its agent is open and nobody has said what became of its work.</summary>
    private static bool MayHaveLanded(BacklogItem i) =>
        i.Landing == BacklogLanding.Waiting || i is { State: BacklogStates.Running, Landing: null, Plan: not null };

    private BacklogSlot? RestOf(BacklogItem item)
    {
        lock (_gate) return item.State == BacklogStates.Running ? _slots.GetValueOrDefault(item.Id) : null;
    }

    /// <summary>
    /// It is finished by its own word; or it has been idle for a good while with nothing running, scheduled or asked that anybody
    /// knows of. That is enough beside work that is all on main: should it go on after all, it holds its files again.
    /// </summary>
    private bool RestsLongEnough(BacklogSlot? slot) =>
        slot is { Finished: true } || slot is { Kind: BacklogSlotKind.Unsure } && Now - slot.SeenAt >= BacklogSlot.AnswerGrace;

    /// <summary>
    /// The user may free its files: its turn is over and it does nothing by itself. One that ended its turn on a question goes on only when it
    /// gets an answer. Not one that stands at a prompt within a turn.
    /// </summary>
    private static bool MayBeFreed(BacklogSlot? slot) => slot is { MidTurn: false } && (slot.Kind != BacklogSlotKind.Waiting || slot.Asks);

    /// <summary>Whether the user may say what became of its work: its agent has ended, or stopped, and nobody has said so yet.</summary>
    public bool MaySettle(BacklogItem item)
    {
        if (item.Landing == BacklogLanding.Waiting) return true;
        if (!PlansFirst || item is not { State: BacklogStates.Running, Landing: null }) return false;
        lock (_gate) return !_displaced && MayBeFreed(_slots.GetValueOrDefault(item.Id));
    }

    /// <summary>
    /// It works, or something of its own does; or it did since the last look, and rests again. A turn that was cut short says nothing of when
    /// it ended, only that what the agent said of its last turn no longer holds.
    /// </summary>
    private static bool GoesOn(BacklogSlot? was, BacklogSlot? now) => !MayBeFreed(now)
        || was is not null && (was.Since != now!.Since || now.Kind == BacklogSlotKind.Unsure && was.Kind != BacklogSlotKind.Unsure);

    private static BacklogItem HoldAgain(BacklogItem item) => item with { Landing = null, LandingSaid = null };

    /// <summary>
    /// Whether an open agent has done anything here. One that has not begun, or that works in another repository, rests on a commit
    /// of main too; what became of that, only the user can say.
    /// </summary>
    private async Task<bool> HasOwnWorkAsync(string folder, BacklogItem item, IEnumerable<string> tips, CancellationToken ct)
    {
        foreach (var tip in tips.Where(t => t != item.Plan!.CheckedCommit).Distinct(StringComparer.Ordinal))
            if (item.Worked || await Main!.WasOffMainAsync(folder, tip, ct).ConfigureAwait(false)) return true;
        return false;
    }
}
