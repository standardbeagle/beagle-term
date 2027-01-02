using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// What the daemon knows about a running item's terminal, as facts (<c>ProcessRpcHandler.BacklogFactsOf</c>). Every
/// "not told" is a null, never a no: <see cref="BacklogSlotRule"/> keeps the slot of an agent it cannot vouch for.
/// </summary>
/// <param name="Activity"><c>working</c>, <c>needs-input</c>, <c>ready</c>, or null when it cannot be read.</param>
/// <param name="InBackground">Working only because of what still runs behind a turn that is over.</param>
/// <param name="OwnWord">The state is the agent's own statement, not a reading of its screen.</param>
/// <param name="TurnEnded">The agent's own account of how its last turn ended is in force (its Stop hook's).</param>
/// <param name="WakeUps">How many wake-ups it scheduled for itself, by that account; null: it did not say.</param>
/// <param name="Asked">Whether its closing message ends on a question to the user; null: it did not say.</param>
/// <param name="Subtasks">Tool calls and subagents its hooks say still run.</param>
/// <param name="Children">Terminals and operations it started here that still run.</param>
/// <param name="OpenQuestion">A question or review it posted waits for the user.</param>
/// <param name="AutoContinue">The daemon is about to continue it: a restart cut its turn.</param>
/// <param name="IdleSince">When it went idle by its own word, or null.</param>
/// <param name="Behind">A background job or a terminal it started still runs, whatever the agent itself is doing.</param>
/// <param name="Helpers">Some of that are agents of their own (subagents, teammates, an agent in a terminal it started): they
/// work on next to no CPU, so a quiet host says nothing about them.</param>
/// <param name="QuietSince">Since when all it has running uses next to nothing of this host (<see cref="HostUse"/>); null: it
/// uses the host, or that cannot be told.</param>
/// <param name="WaitsFor">What its background job is, in the agent's words, or null.</param>
/// <param name="Unmeasured">This host never says what processes use (macOS).</param>
/// <param name="OnlyWaitsFor">All that is alive behind it is known to only wait for something that is not its work here, and this names it
/// (<see cref="BacklogWaitWatch"/>); null: that is not known. In a turn still open it sits in that wait.</param>
/// <param name="UserPromptAt">When the user last began a turn of its at its prompt, or null.</param>
/// <param name="StepRefusedAt">When a step of its own was last refused by its permission check, or null.</param>
/// <param name="NeverSaysAsked">Its account can't say whether it asked something (agy's), as opposed to one that left it out.</param>
internal sealed record BacklogAgentFacts(string? Activity, bool InBackground = false, bool OwnWord = false,
    bool TurnEnded = false, int? WakeUps = null, bool? Asked = null, int Subtasks = 0, int Children = 0,
    bool OpenQuestion = false, bool AutoContinue = false, DateTime? IdleSince = null,
    bool Behind = false, bool Helpers = false, DateTime? QuietSince = null, string? WaitsFor = null,
    bool Unmeasured = false, bool NeverSaysAsked = false, string? OnlyWaitsFor = null, DateTime? UserPromptAt = null,
    DateTime? StepRefusedAt = null);

/// <summary>What a running item's agent is doing, as far as its slot goes. Stored by name (<see cref="RestingAgent"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogSlotKind>))]
internal enum BacklogSlotKind
{
    /// <summary>It works, or nothing is known against it.</summary>
    Working,
    /// <summary>Its turn is over but the work is not: a question, a background job, something it started.</summary>
    Waiting,
    /// <summary>It is idle, and the daemon cannot tell whether it is finished.</summary>
    Unsure,
    /// <summary>It is idle at its prompt with nothing left to run or answer.</summary>
    Done,
}

/// <summary>
/// Whether a running item still needs its slot (DESIGN.md §5.2). Only an agent that says itself that its turn is over,
/// with nothing running behind it, nothing scheduled and nothing asked, is done; whatever is missing from that account
/// keeps the slot and says so. An agent that leaves only open whether it asked something is treated as if it had.
/// </summary>
internal static class BacklogSlotRule
{
    internal static (BacklogSlotKind Kind, string? Why) Decide(BacklogAgentFacts? f)
    {
        switch (f?.Activity)
        {
            case "needs-input": return (BacklogSlotKind.Waiting, "it is waiting for your answer");
            case "working" when f.InBackground:
                return (BacklogSlotKind.Waiting, f.WaitsFor is { } job ? $"it waits for {job}" : "a background job of its still runs");
            case "working" when f.OnlyWaitsFor is { } wait: return (BacklogSlotKind.Waiting, $"it waits for {wait}");
            case "ready": break;
            default: return (BacklogSlotKind.Working, null);
        }
        if (f.OpenQuestion) return (BacklogSlotKind.Waiting, "a question it posted is open");
        if (f.Asked == true) return (BacklogSlotKind.Waiting, "it ended its turn on a question");
        if (f.Subtasks > 0) return (BacklogSlotKind.Waiting, "a tool call or subagent of its still runs");
        if (f.Children > 0) return (BacklogSlotKind.Waiting, "a terminal it started still runs");
        if (f.WakeUps > 0) return (BacklogSlotKind.Waiting, "it scheduled itself to go on");
        if (f.AutoContinue) return (BacklogSlotKind.Waiting, "it is about to be continued after a restart");
        if (!f.OwnWord) return (BacklogSlotKind.Unsure, "only its screen says that its turn is over");
        if (EndedUntold(f)) return (BacklogSlotKind.Unsure, "its turn is over, and it may have asked you something");
        if (!f.TurnEnded || f.WakeUps is null || f.Asked is null) return (BacklogSlotKind.Unsure, "it did not say whether it goes on by itself or asked something");
        return (BacklogSlotKind.Done, null);
    }

    /// <summary>
    /// It says that its turn is over and that nothing goes on, and not whether it asked something: all that agy ever says. It
    /// gets the time a question gets.
    /// </summary>
    internal static bool EndedUntold(BacklogAgentFacts f) => f is { OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: null, NeverSaysAsked: true };

    /// <summary>
    /// How long an agent that waits like this keeps its slot, or null for one that keeps it: a slot counts work that uses this
    /// host. Work of its own frees the slot only when it is seen to be quiet here, and never while other agents do it. A question
    /// may stand over a turn that is still under way (<see cref="ActivityClassifier.OverUserWait"/>), so there too the host is
    /// asked; one that can never say does not make the question last for ever. Where all behind it is known to only wait, there is nothing
    /// to measure: the slot is free at once, and what the awaited run prints or uses is not the agent's.
    /// </summary>
    internal static TimeSpan? WaitGrace(BacklogAgentFacts f, DateTime now)
    {
        if (f.Helpers || f.AutoContinue) return null;
        var quiet = f.OnlyWaitsFor is not null || f.QuietSince is { } since && now - since >= BacklogSlot.QuietGrace;
        if (!quiet && (f.Behind || f.Activity == "needs-input" && !f.Unmeasured)) return null;
        // Its turn is over and a card holds the question: nothing goes on until the user answers, however soon that is.
        if (f is { Activity: "ready", OpenQuestion: true, OwnWord: true, TurnEnded: true, Subtasks: 0 }) return TimeSpan.Zero;
        if (AsksUser(f)) return BacklogSlot.AnswerGrace;
        if (f.OnlyWaitsFor is not null) return TimeSpan.Zero;
        return f.Subtasks > 0 ? null : BacklogSlot.QuietGrace;
    }

    /// <summary>Whether it is the user the agent waits for, as opposed to work of its own.</summary>
    internal static bool AsksUser(BacklogAgentFacts? f) =>
        f?.Activity == "needs-input" || (f?.Activity == "ready" && (f.OpenQuestion || f.Asked == true));
}

/// <summary>
/// A running item whose agent is not working. <paramref name="SeenAt"/> is when it was first seen to rest like this
/// (<paramref name="Asks"/>: for the user), which the grace counts from, whichever daemon saw it (<see cref="RestingAgent"/>);
/// <paramref name="Since"/> is when it went idle, for people. <paramref name="Free"/>: it does not count towards the
/// running cap, because it is <paramref name="Finished"/> or has long been waiting for something that is not work here.
/// <paramref name="MidTurn"/>: it stopped at a prompt, or sits in a wait, within a turn, which may have changed files already.
/// <paramref name="Untold"/>: its turn is over and nothing goes on, but it never says whether it asked something (<see cref="BacklogSlotRule.EndedUntold"/>).
/// </summary>
internal sealed record BacklogSlot(BacklogSlotKind Kind, string? Why, DateTime Since, DateTime SeenAt, bool Finished,
    bool Free = false, bool Asks = false, bool MidTurn = false, bool Untold = false)
{
    /// <summary>How long an agent that only waits for work elsewhere keeps its slot, and how long this host must be quiet: two looks (<see cref="HostUse"/>).</summary>
    internal static readonly TimeSpan QuietGrace = TimeSpan.FromMinutes(1);
    /// <summary>How long an agent that waits for the user keeps its slot, unless its turn is over and it posted the question.</summary>
    internal static readonly TimeSpan AnswerGrace = TimeSpan.FromMinutes(15);

    internal const string FinishedText = "finished, waiting for you";

    /// <summary>What every client shows beside the item.</summary>
    internal string? Text => Kind switch
    {
        BacklogSlotKind.Done => Finished ? FinishedText : Free ? "its turn is over; its slot is free" : null,
        BacklogSlotKind.Working => null,
        _ when Free => $"{Why}; its slot is free",
        _ => $"idle, keeps its slot: {Why}",
    };

    /// <summary>The slot after <paramref name="facts"/> were read, or null while the agent works.</summary>
    internal static BacklogSlot? Next(BacklogSlot? was, BacklogAgentFacts? facts, DateTime now, TimeSpan grace)
    {
        var (kind, why) = BacklogSlotRule.Decide(facts);
        if (kind == BacklogSlotKind.Working) return null;
        var since = was?.Since ?? facts!.IdleSince ?? now;
        // Work it did between two reads ended in a newer rest: that one is measured from its own beginning.
        var newRest = facts!.IdleSince is { } idle && idle > since;
        if (newRest) since = facts.IdleSince!.Value;
        var asks = BacklogSlotRule.AsksUser(facts);
        var seen = !newRest && was is not null && was.Kind == kind && was.Asks == asks ? was.SeenAt : now;
        var finished = kind == BacklogSlotKind.Done && now - seen >= grace;
        var wait = kind switch
        {
            BacklogSlotKind.Done => grace,
            BacklogSlotKind.Waiting => BacklogSlotRule.WaitGrace(facts, now),
            _ => BacklogSlotRule.EndedUntold(facts) ? AnswerGrace : (TimeSpan?)null,
        };
        // A free slot is not taken back because the same rest goes on for another reason: a question dismissed (its agent then
        // says nothing of how the turn ended), a job that ended.
        var free = was is { Free: true } && !newRest ? wait is not null || kind == BacklogSlotKind.Unsure : now - seen >= wait;
        return new BacklogSlot(kind, why, since, seen, finished, free, asks, MidTurn: facts is { Activity: "needs-input" } or { Activity: "working", InBackground: false }, Untold: kind == BacklogSlotKind.Unsure && BacklogSlotRule.EndedUntold(facts));
    }
}

/// <summary>
/// The slot of a running item whose agent rests, as <see cref="BacklogStore"/> keeps it across a restart and a live upgrade. It is
/// about the agent in <paramref name="ProcessId"/> only: an item started again begins without one. <paramref name="Daemon"/> is the
/// item's when this was seen: an older build that ran since took the item over and did not look after its slot, so the two differ then.
/// </summary>
internal sealed record RestingAgent(string ItemId, string ProcessId, string? Daemon, BacklogSlot Slot);

/// <summary>The same of a chat's thread, which has no item: it is known by the process its agent runs as.</summary>
internal sealed record RestingThread(string ProcessId, BacklogSlot Slot);
