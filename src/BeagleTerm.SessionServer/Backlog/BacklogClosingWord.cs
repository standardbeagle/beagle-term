namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The closing word of an item: what its agent or the user said of how it ends (<see cref="BacklogItem.LandingSaid"/>,
/// <see cref="BacklogItem.Unsolved"/>), what that makes of its work (<see cref="BacklogItem.Landing"/>), and whether its task was solved.
/// The one place where an ending is judged. Pure: <see cref="BacklogService"/> brings what it knows of the agent's turn and saves the outcome.
/// </summary>
internal static class BacklogClosingWord
{
    /// <summary>What was said of an item's work: by the user or its agent, else by a plan that it has kept to. Null: only git can tell.</summary>
    internal static string? On(BacklogItem i) => i.LandingSaid ?? (i is { ChangesNoFile: true, Worked: false } ? BacklogLanding.Landed : null);

    /// <summary>The word counts from now on. What the agent did until now is what was spoken of: the next look at its folder takes that as it finds it.</summary>
    internal static BacklogItem Carry(BacklogItem i, string word) => i with { Landing = word, LandingSaid = word, Tip = null, BranchTips = null };

    /// <summary>Its agent went on, or something new is in its folder: nothing that was said of its work holds any more.</summary>
    internal static BacklogItem TakeBack(BacklogItem i) => i with { Landing = null, LandingSaid = null };

    /// <summary>
    /// Whether a word given while its agent is at work is kept until the turn is over: its own agent's, which nobody else will give later; and
    /// from anybody that the work was given up.
    /// </summary>
    internal static bool MayBeKept(BacklogItem i, string word, bool byItsAgent) =>
        i is { State: BacklogStates.Running, Landing: null } && (word == BacklogLanding.GivenUp || byItsAgent);

    /// <summary>The item after <paramref name="word"/> was said of it; the same one when the word changes nothing.</summary>
    /// <param name="maySettle">Its work can be settled now: its agent has ended, or rests.</param>
    /// <param name="kept"><see cref="MayBeKept"/>, where words are kept at all.</param>
    /// <param name="maySayUnsolved">Its tracker was not told yet that its task is solved.</param>
    internal static BacklogItem Say(BacklogItem i, string word, bool maySettle, bool kept, bool maySayUnsolved)
    {
        var said = i.Landing == BacklogLanding.Waiting ? i with { Landing = word }
            : maySettle ? Carry(i, word)
            : word == BacklogLanding.Landed && i.Unsolved && (i.Landing == BacklogLanding.GivenUp || !i.IsActive) ? Carry(i, word)
            // Git had said so already, which counts for less (BacklogService.WorkIsOnMain).
            : i is { IsFreed: true, LandingSaid: null } && i.Landing == word ? i with { LandingSaid = word }
            : kept && i.LandingSaid != word ? i with { LandingSaid = word } : i;
        if (word == BacklogLanding.GivenUp) return said.Unsolved || !maySayUnsolved ? said : said with { Unsolved = true };
        // It was solved after all.
        return said.Unsolved && (said.Landing == word || said.LandingSaid == word) ? said with { Unsolved = false } : said;
    }

    /// <summary>Whether <paramref name="word"/> counts for the item as it is after <see cref="Say"/>, now or once its agent's turn is over.</summary>
    internal static bool Counts(BacklogItem i, string word, bool kept) =>
        i.Landing == word || kept || word == BacklogLanding.GivenUp && i.Unsolved;

    /// <summary>What was said within a turn is carried out once that is over; null: nothing waits for that.</summary>
    internal static BacklogItem? AtTurnEnd(BacklogItem? i) =>
        i is { State: BacklogStates.Running, Landing: null, LandingSaid: { } word } ? Carry(i, word) : null;

    /// <summary>
    /// What becomes of a planned item's work as its terminal ends. What was said of it holds only for what the speaker saw: its agent may have gone
    /// on and its terminal ended before anybody looked. So it holds its files until its folder was looked at once more
    /// (<c>BacklogService.LookAtWorkAsync</c>). The same goes for a plan that says that it changes nothing: there is nothing to land, once that
    /// look has found nothing either.
    /// </summary>
    /// <param name="looked">Somebody looks at its folder after this.</param>
    internal static string? LandingAtEnd(BacklogItem i, bool looked) => i.Plan is not { } plan ? i.Landing
        : On(i) is { } word ? i.IsActive && looked && i.Worktree is not null ? BacklogLanding.Waiting : i.Landing ?? word
        : plan.CheckedCommit == BacklogMain.NoGit ? BacklogLanding.Landed : BacklogLanding.Waiting;

    /// <summary>Whether an item that is over solved its task: its agent exited with 0, or the daemon closed its session, and nobody said otherwise.</summary>
    internal static bool Solved(BacklogItem i) =>
        i is { State: BacklogStates.Finished, Unsolved: false } && (i.ExitCode == 0 || i.Close is { Step: BacklogCloseStep.Closed });
}
