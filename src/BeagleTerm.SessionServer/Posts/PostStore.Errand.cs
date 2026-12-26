namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Errands (<see cref="PostErrand"/>) in the one rule for what is on the user's lists: one that waits is under "Needs you" whatever was
/// opened, marked read or cleared, and after its poster has ended. Only its end takes it off: the place says it is done, the user says
/// so where the place cannot, or its poster withdraws it. The user may put it off (<see cref="Snooze"/>), like any post. One that
/// failed or ran out stays to say so, and is then dismissed like any other. However it ended, its poster is told
/// (<see cref="ErrandEnded"/>); one that was done is kept closed, for a poster that asks later. Model: <c>tests/Statewalk/models/errand-stands.kdl</c>.
/// </summary>
internal sealed partial class PostStore
{
    internal const string ErrandDoneReason = "done";

    /// <summary>An errand ended, and how: <see cref="ErrandDoneReason"/>, or the state that says why not. Said once, after it was recorded.</summary>
    internal Action<Post, string>? ErrandEnded { get; set; }

    /// <summary>Whether its thing was done.</summary>
    internal static bool ErrandWasDone(Post n) => n.Errand is not null && n.Resolved?.Reason == ErrandDoneReason;

    /// <summary>Whether it is still to be done: nothing but its end takes it off the user's lists.</summary>
    internal static bool ErrandWaits(Post n) => n.Errand is { State: PostErrand.Waiting } && Standing(n);

    /// <summary>
    /// What a look at the place showed: <paramref name="next"/>, or null when it is done. Applied only to the errand that was looked at
    /// (<paramref name="looked"/>): its poster may have put another in its place meanwhile. False when that one no longer waits.
    /// </summary>
    internal bool ErrandSeen(string id, PostErrand looked, PostErrand? next)
    {
        if (next == looked) return true;
        var changed = Update(id, n => _alarmOff || !ErrandWaits(n) || n.Errand != looked ? null
            : next is null ? n with { Resolved = new PostResolved(ErrandDoneReason, Now, ActingOn), ReadAt = n.ReadAt ?? Now }
            // That it failed or ran out is news, unless the user put it off.
            : n with { Errand = next, ReadAt = next.State == PostErrand.Waiting || Snoozed(n) ? n.ReadAt : null });
        if (changed is null) return false;
        if (next is null) Done(changed);
        else if (next.State != PostErrand.Waiting) ErrandEnded?.Invoke(changed, next.State);
        return true;
    }

    /// <summary>
    /// The user says it is done. Taken only where the place does not say so itself, and for the one they saw
    /// (<paramref name="postedAt"/>): another may have been posted under its key.
    /// </summary>
    internal bool ErrandDone(string id, DateTime? postedAt = null)
    {
        if (Update(id, n => !ErrandWaits(n) || n.Errand!.Tells || (postedAt is { } seen && seen != (n.PostedAt ?? n.CreatedAt)) ? null
                : n with { Resolved = new PostResolved(ErrandDoneReason, Now, ActingOn), ReadAt = n.ReadAt ?? Now }) is not { } done) return false;
        Done(done);
        return true;
    }

    /// <summary>Off the queue, but not the one that was posted again under its key a moment ago.</summary>
    private void Done(Post done)
    {
        Dismiss([done.Id], null, ErrandWasDone, ErrandDoneReason);
        ErrandEnded?.Invoke(done, ErrandDoneReason);
    }
}
