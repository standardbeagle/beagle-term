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
    /// Its turn is over: by its own word, on a question, or waiting for something that is not work here (<see cref="BacklogSlot.Free"/>); or it
    /// has been idle for a good while with nothing known of it. That is enough beside work that is all on main: should it go on after all, it
    /// holds its files again.
    /// </summary>
    private bool RestsLongEnough(BacklogSlot? slot) =>
        RestsFor(slot, slot is { Kind: BacklogSlotKind.Unsure } ? BacklogSlot.AnswerGrace : IdleGrace);

    private bool RestsFor(BacklogSlot? slot, TimeSpan time) =>
        slot is { Finished: true } or { Free: true } && !IsInTurn(slot) || MayBeFreed(slot) && Now - slot!.SeenAt >= time;

    /// <summary>It sits in a wait within its turn: its slot may be free, its work goes on.</summary>
    private static bool IsInTurn(BacklogSlot? slot) => slot is { MidTurn: true, Asks: false };

    /// <summary>What its agent said within its turn (<see cref="SetLanding"/>), once that is over; null: nothing to carry out now. Under <c>_gate</c>.</summary>
    private BacklogItem? CarryOutWord(BacklogItem? item, BacklogSlot? slot) =>
        item is { State: BacklogStates.Running, Landing: null, LandingSaid: { } said } && RestsFor(slot, IdleGrace) ? AsSaid(item, said) : null;

    /// <summary>What it did until now is what was spoken of: the next look at its folder takes that as it finds it.</summary>
    private static BacklogItem AsSaid(BacklogItem item, string landing) => item with { Landing = landing, LandingSaid = landing, Tip = null, BranchTips = null };

    /// <summary>
    /// Whether the items that need its work may go by it. One freed with nothing to show, while it waits for an answer or for something it
    /// started, only gives its files up: the work they need is still to come.
    /// </summary>
    private bool WorkIsOnMain(BacklogItem item) => item.Landing == BacklogLanding.Landed
        && !(item is { IsFreed: true, Worked: false, LandingSaid: null } && RestOf(item) is { Kind: BacklogSlotKind.Waiting });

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
    private static bool GoesOn(BacklogSlot? was, BacklogSlot? now) => IsInTurn(now) || !(MayBeFreed(now) || now is { Free: true })
        || was is { MidTurn: false } && now!.MidTurn
        || was is not null && (was.Since != now!.Since || now.Kind == BacklogSlotKind.Unsure && was.Kind != BacklogSlotKind.Unsure);

    /// <summary>What was said of an item before its agent went on, and what its folder was at then. In memory, under <c>_gate</c>.</summary>
    private readonly Dictionary<string, BacklogItem> _saidBefore = new(StringComparer.Ordinal);

    /// <summary>
    /// The item as its terminal ends. An agent that is told to exit looks as if it went on for a moment, which took its word away: with nothing
    /// new seen since, the word is back, and the last look at the folder says whether it stands.
    /// </summary>
    private BacklogItem AtEnd(BacklogItem item) =>
        Main is not null && item is { Landing: null, LandingSaid: null, Worktree: not null } && _saidBefore.GetValueOrDefault(item.Id) is { } before
        && before.ProcessId == item.ProcessId && before.Tip == item.Tip && ReferenceEquals(before.BranchTips, item.BranchTips)
            ? item with { LandingSaid = before.LandingSaid } : item;

    private static BacklogItem HoldAgain(BacklogItem item) => item with { Landing = null, LandingSaid = null };

    /// <summary>
    /// Whether an open agent has done anything here. One that has not begun rests on a commit of main too, so it must have, where only its
    /// screen says that its turn is over.
    /// </summary>
    private async Task<bool> HasOwnWorkAsync(string folder, BacklogItem item, IEnumerable<string> tips, CancellationToken ct)
    {
        foreach (var tip in tips.Where(t => t != item.Plan!.CheckedCommit).Distinct(StringComparer.Ordinal))
            if (item.Worked || await Main!.WasOffMainAsync(folder, tip, ct).ConfigureAwait(false)) return true;
        return false;
    }
}
