namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Reminds an agent that ended its turn and gave no closing word (docs/design/backlog/DESIGN.md §5.4; statewalk model <c>backlog-close</c>).
/// Whether a word is missing is <see cref="BacklogClosingWord"/>'s to say, how often and when <see cref="BacklogSilence"/>'s, and that nothing
/// of the agent's goes on the slot's (<see cref="BacklogSlot"/>).
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>Whether a terminal shows that its account's usage limit is used up: a reminder there would only be refused.</summary>
    public Func<string, bool> AtLimit { get; set; } = _ => false;

    /// <summary>The ways to say how an item ended, for its agent.</summary>
    internal static string HandInWays(string id) =>
        $"`bctl backlog done {id}` if the task is solved, and what you changed is on main; `bctl backlog done {id} --given-up` if it is not (or the backlog_done tool). "
        + "If you need the user first, ask them on a question card.";

    internal static string ReminderText(BacklogItem item) =>
        $"You ended your turn and did not say how “{item.Title}” ({item.Id}) ended. If there is work left, go on with it. Otherwise: {HandInWays(item.Id)}";

    /// <summary>Its agent gave no word, and the daemon has not given up on one. Where nobody can reach agents, none is waited for.</summary>
    private bool OwesWord(BacklogItem item) =>
        AskAgent is not null && !BacklogClosingWord.IsGiven(item) && item.Silence is not { Step: BacklogSilenceStep.Unclosed };

    /// <summary>
    /// The same for an agent that never is known to be finished, because it can't say whether it asked something (agy): after a longer rest.
    /// False: it is no such agent, or nothing is missing.
    /// </summary>
    private async Task<bool> RemindUntoldAsync(string id, string pid, CancellationToken ct)
    {
        if (_store.Get(id) is not { State: BacklogStates.Running, NotBegun: null } item || item.ProcessId != pid || !OwesWord(item) || BacklogClosingWord.IsShownByWork(item)
            || SlotOf(item) is not { Untold: true } slot || Now - slot.SeenAt < BacklogSilence.UntoldGrace || CloseFactsOf!(pid) is not { } facts
            || BacklogCloseRule.Decide(item, facts, Now, UntilText) is { By: not (BacklogKeepsOpen.Window or BacklogKeepsOpen.Conversation) }) return false;
        if (!_workLooks.TryGetValue(id, out var last) || !IsWithin(last.At, CloseLookEvery) || MayRemind(item, pid))
            _workLooks[id] = last = (Now, await WorkKeepsAsync(item, ct).ConfigureAwait(false));
        if (last.Keeps is not { By: BacklogKeepsOpen.Request } && !BacklogClosingWord.IsShownByWork(item, nothingLeft: last.Keeps is null))
            await RemindAsync(id, pid, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The next step for a silent agent is due, and its host lets it work.</summary>
    private bool MayRemind(BacklogItem item, string pid) => OwesWord(item) && SlotOf(item) is { } slot && BacklogSilence.IsDue(item.Silence, slot.Since, Now)
        && !HeldNow.Blocks(item.Project) && !ServerEnds() && !AtLimit(pid);

    /// <summary>
    /// The next step for a silent agent, when it is due: a reminder, typed as BeagleTerm's notes are, only at an idle prompt and after what the user
    /// is writing; after the last one, that it ended without closing. On record first: a reminder sent twice is worse than one that a crash lost.
    /// </summary>
    private async Task RemindAsync(string id, string pid, CancellationToken ct)
    {
        if (_store.Get(id) is not { } item || !MayRemind(item, pid)) return;
        var next = BacklogSilence.Next(item.Silence, Now);
        var saved = true;
        var marked = Touch(id, i => i.State == BacklogStates.Running && i.ProcessId == pid && i.Silence == item.Silence && !BacklogClosingWord.IsGiven(i) ? i with { Silence = next } : i,
            put: i => saved = _store.Commit(put: [i]));
        if (!saved || marked?.Silence != next) return;
        if (next.Step == BacklogSilenceStep.Unclosed)
        {
            ServerLog.Log($"backlog: {id}'s agent ended without closing, after {next.Reminders} reminders");
            return;
        }
        if (await AskAgent!(pid, ReminderText(item), ct).ConfigureAwait(false))
        {
            ServerLog.Log($"backlog: {id}'s agent was reminded to say how it ended ({next.Reminders} of {BacklogSilence.MostReminders})");
            return;
        }
        // Not typed: it went on, or the user is writing there. None was sent.
        Touch(id, i => i.Silence == next ? i with { Silence = item.Silence } : i);
    }

    /// <summary>The user began the turn that ended this rest.</summary>
    private static bool BegunByUser(BacklogSlot? was, BacklogAgentFacts? facts) => was is not null && facts?.UserPromptAt >= was.Since;

    /// <summary>
    /// The item without what was said, or missed, before the user gave its agent more to do, and with a step of its that was refused since; null:
    /// it stands as it is. That it is not solved stands until
    /// somebody says the opposite.
    /// </summary>
    private static BacklogItem? WithTurnsSince(BacklogItem item, BacklogSlot? was, BacklogAgentFacts? facts)
    {
        var next = item.Silence is { } silence && facts?.UserPromptAt > silence.At ? item with { Silence = null } : item;
        next = BacklogClosingWord.WithRefusedStep(next, facts?.StepRefusedAt, facts?.UserPromptAt);
        if (next is { Landing: null, LandingSaid: not null } && BegunByUser(was, facts)) next = BacklogClosingWord.TakeBack(next);
        return ReferenceEquals(next, item) ? null : next;
    }

    /// <summary>What to show of an item whose agent ended without closing; null: nothing is missing, or its agent is at work again.</summary>
    internal string? UnclosedText(BacklogItem i) =>
        i.IsUnclosed ? $"ended without closing: {(i.Silence!.Asks ? "a question of its agent's was open" : BacklogClosingWord.MissingText(i))}. Say whether it is solved, or reopen it"
        : i is { State: BacklogStates.Running, Silence.Step: BacklogSilenceStep.Unclosed } && SlotOf(i) is not null
            ? $"ended without closing: {(BacklogClosingWord.IsStepLeft(i) ? "a step of its was refused and may still be to do, and " : "")}its agent did not answer {BacklogSilence.MostReminders} reminders. Say whether it is solved, or go on with it in its terminal"
        : null;

    /// <summary>Whether its agent waited for the user when it was last looked at. Under <c>_gate</c>.</summary>
    private bool AskedAtEnd(BacklogItem item) => _store.RestOf(item)?.Slot is { Asks: true };

    /// <summary>
    /// Its source is told how it ended. One that ended without closing keeps its lease: its task is not done, and nobody else is to start on it
    /// while it can be settled or reopened.
    /// </summary>
    private void EndLeaseUnlessUnclosed(BacklogItem ended, string why)
    {
        if (ended.IsUnclosed) ServerLog.Log($"backlog: {ended.Id} ended without closing: {why}");
        else EndLease(ended, ended.Succeeded, why);
    }
}
