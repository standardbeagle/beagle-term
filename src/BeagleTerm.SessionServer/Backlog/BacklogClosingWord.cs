using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>How far the daemon has come with an item whose agent gave no closing word (statewalk model <c>backlog-close</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogSilenceStep>))]
internal enum BacklogSilenceStep
{
    /// <summary>Its agent was reminded, and may still answer.</summary>
    Reminded,
    /// <summary>It ended without closing: nobody is reminded any more, and its task counts neither as solved nor as given up.</summary>
    Unclosed,
}

/// <summary>
/// The silence of an item's agent; null while nothing is missing. On the item, so that a daemon that takes over goes on from here and repeats
/// no reminder. <see cref="Next"/> and <see cref="BacklogClosingWord"/> alone move it. A turn the agent has by itself does not end it, only a
/// closing word or a turn that the user begins: a reminder starts a turn too, and would otherwise be followed by reminders for ever.
/// </summary>
/// <param name="Reminders">How many were sent.</param>
/// <param name="At">When it came to this step, or was reminded last.</param>
/// <param name="Asks">Its terminal ended on an open question to the user: work of its on main does not answer that.</param>
internal sealed record BacklogSilence(BacklogSilenceStep Step, int Reminders, DateTime At, bool Asks = false)
{
    internal const int MostReminders = 2;
    /// <summary>How long a reminder that started no turn waits for one.</summary>
    internal static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(5);
    /// <summary>How long an agent that can't say whether it asked something (agy) rests before it is reminded.</summary>
    internal static readonly TimeSpan UntoldGrace = TimeSpan.FromMinutes(5);

    internal static BacklogSilence Next(BacklogSilence? was, DateTime now) =>
        was is null ? new(BacklogSilenceStep.Reminded, 1, now)
        : was.Reminders < MostReminders ? was with { Reminders = was.Reminders + 1, At = now }
        : was with { Step = BacklogSilenceStep.Unclosed, At = now };

    /// <summary>Whether the next step is due for an agent that rests since <paramref name="restsSince"/>.</summary>
    internal static bool IsDue(BacklogSilence? was, DateTime restsSince, DateTime now) =>
        was is null || was.Step == BacklogSilenceStep.Reminded && (restsSince > was.At || now - was.At >= AnswerWithin);
}

/// <summary>
/// A step of an item's agent that its permission check refused: it may still be to do, and work on main does not say that it is not. Kept once
/// <paramref name="Settled"/>, because the terminal goes on telling of it.
/// </summary>
/// <param name="At">When it was refused, the last one.</param>
/// <param name="Settled">A closing word was given since, or the user gave its agent more to do.</param>
internal sealed record BacklogRefusedStep(DateTime At, bool Settled = false);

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
    internal static BacklogItem Carry(BacklogItem i, string word) => i with { Landing = word, LandingSaid = word, WentOnAfterWord = false, Tip = null, BranchTips = null };

    /// <summary>Its agent went on, or something new is in its folder: nothing that was said of its work holds any more.</summary>
    internal static BacklogItem TakeBack(BacklogItem i) => i with { Landing = null, LandingSaid = null, WentOnAfterWord = false };

    /// <summary>
    /// Its agent goes on in a turn that the user did not begin (mail, a run that ended): it holds its files, and what it said is kept. Once that
    /// turn is over the word counts again if a look at its folder finds nothing new; where nobody had looked there since the word, as any word
    /// said within a turn.
    /// </summary>
    internal static BacklogItem Suspend(BacklogItem i) => i with { Landing = null, WentOnAfterWord = i.LandingSaid is not null };

    /// <summary>The word that was suspended counts again: a look begun after the turn found nothing new.</summary>
    internal static BacklogItem Resume(BacklogItem i) => i with { Landing = i.LandingSaid, WentOnAfterWord = false };

    /// <summary>Whether its agent or the user has given a closing word that still holds. What only its plan says is none.</summary>
    internal static bool IsGiven(BacklogItem i) => i.Unsolved || i.LandingSaid is not null;

    /// <summary>
    /// Whether work of the item's own that is on main says that its task is solved, so that no word is needed. One that changed nothing has
    /// nothing to show, and needs the word; one that settles old branches shows it by their being settled. Nor does it after a refused step.
    /// </summary>
    /// <param name="nothingLeft">Somebody has just seen that nothing of its work is missing from main.</param>
    internal static bool IsShownByWork(BacklogItem i, bool nothingLeft = false) =>
        !IsStepLeft(i) && (i.Worked && i.Landing == BacklogLanding.Landed || nothingLeft && (i.Worked || i.SettlesBranches));

    /// <summary>A step of its agent's was refused, and nobody has said since how it ended or given it more to do.</summary>
    internal static bool IsStepLeft(BacklogItem i) => i.RefusedStep is { Settled: false } && !IsGiven(i);

    /// <summary>The item with what its terminal tells of a refused step, and of the user's last prompt; the same one when that is nothing new.</summary>
    internal static BacklogItem WithRefusedStep(BacklogItem i, DateTime? refusedAt, DateTime? userPromptAt)
    {
        var step = refusedAt is { } at && !(at <= i.RefusedStep?.At) ? new BacklogRefusedStep(at) : i.RefusedStep;
        if (step is { Settled: false } && userPromptAt > step.At) step = step with { Settled = true };
        return step == i.RefusedStep ? i : i with { RefusedStep = step };
    }

    /// <summary>Why its agent's silence keeps it open.</summary>
    internal static string MissingText(BacklogItem i) =>
        IsStepLeft(i) ? "a step of its was refused and may still be to do, and its agent has not said how it ended" : "its agent has not said how it ended";

    /// <summary>
    /// The item as its terminal has ended. One that ended well by its exit code, or was closed by the daemon, and neither has a word nor work on
    /// main to show for itself has ended without closing.
    /// </summary>
    /// <param name="was">As it was before its end.</param>
    /// <param name="asks">Its agent waited for an answer of the user's.</param>
    internal static BacklogItem AtEnd(BacklogItem was, BacklogItem ended, bool asks, DateTime now) =>
        !EndedWell(ended) || IsGiven(was) || !asks && IsShownByWork(was, nothingLeft: ended.Close is { Step: BacklogCloseStep.Closed }) ? ended with { Silence = null }
        : ended with { Silence = new(BacklogSilenceStep.Unclosed, was.Silence?.Reminders ?? 0, now, asks) };

    /// <summary>Its work has got to main since it ended: that says how it ended, unless a question of its was open.</summary>
    internal static BacklogItem AfterLanding(BacklogItem i) =>
        i.IsUnclosed && i.Silence is { Asks: false } && IsShownByWork(i) ? i with { Silence = null } : i;

    private static bool EndedWell(BacklogItem i) =>
        i.State == BacklogStates.Finished && (i.ExitCode == 0 || i.Close is { Step: BacklogCloseStep.Closed });

    /// <summary>
    /// Whether a word given while its agent is at work is kept until the turn is over: its own agent's, which nobody else will give later; and
    /// from anybody that the work was given up, or what became of one that nobody waits for any more.
    /// </summary>
    internal static bool MayBeKept(BacklogItem i, string word, bool byItsAgent) =>
        i is { State: BacklogStates.Running, Landing: null } && (word == BacklogLanding.GivenUp || byItsAgent || i.Silence is { Step: BacklogSilenceStep.Unclosed });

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
            : (kept || i.IsUnclosed) && i.LandingSaid != word ? i with { LandingSaid = word, WentOnAfterWord = false } : i;
        if (word == BacklogLanding.GivenUp) said = said.Unsolved || !maySayUnsolved ? said : said with { Unsolved = true };
        // It was solved after all.
        else if (said.Unsolved && (said.Landing == word || said.LandingSaid == word)) said = said with { Unsolved = false };
        if (!IsGiven(said) && said.Landing != word) return said;
        if (said.RefusedStep is { Settled: false } step) said = said with { RefusedStep = step with { Settled = true } };
        return said.Silence is not null ? said with { Silence = null } : said;
    }

    /// <summary>Whether <paramref name="word"/> counts for the item as it is after <see cref="Say"/>, now or once its agent's turn is over.</summary>
    internal static bool Counts(BacklogItem i, string word, bool kept) =>
        i.Landing == word || kept || i.State == BacklogStates.Finished && i.LandingSaid == word || word == BacklogLanding.GivenUp && i.Unsolved;

    /// <summary>What was said within a turn is carried out once that is over; null: nothing waits for that. A suspended word waits for a look at its folder.</summary>
    internal static BacklogItem? AtTurnEnd(BacklogItem? i) =>
        i is { State: BacklogStates.Running, Landing: null, LandingSaid: { } word } && !(i.WentOnAfterWord && i.Tip is not null) ? Carry(i, word) : null;

    /// <summary>
    /// What becomes of a planned item's work as its terminal ends. What was said of it holds only for what the speaker saw: its agent may have gone
    /// on and its terminal ended before anybody looked. So it holds its files until its folder was looked at once more
    /// (<c>BacklogService.LookAtWorkAsync</c>). The same goes for a plan that says that it changes nothing: there is nothing to land, once that
    /// look has found nothing either.
    /// </summary>
    /// <param name="looked">Somebody looks at its folder after this.</param>
    internal static string? LandingAtEnd(BacklogItem i, bool looked) => i.Plan is not { } plan ? i.Landing
        : On(i) is { } word ? i.IsActive && (i.WentOnAfterWord || looked && i.Worktree is not null) ? BacklogLanding.Waiting : i.Landing ?? word
        : plan.CheckedCommit == BacklogMain.NoGit ? BacklogLanding.Landed : BacklogLanding.Waiting;

    /// <summary>
    /// Whether an item that is over solved its task: it ended well, nobody said otherwise, and its silence was no question (<see cref="AtEnd"/>).
    /// What a build from before the closing word was needed has ended has no silence on record, and counts as it did.
    /// </summary>
    internal static bool Solved(BacklogItem i) => EndedWell(i) && i is { Unsolved: false, IsUnclosed: false };
}
