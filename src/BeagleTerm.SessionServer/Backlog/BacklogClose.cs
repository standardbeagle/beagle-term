using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>How far the end of a finished item's session has come (docs/design/backlog/DESIGN.md §5.4; statewalk models <c>backlog-close</c>, <c>backlog-close-race</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogCloseStep>))]
internal enum BacklogCloseStep
{
    /// <summary>Its agent is finished and something still needs its terminal: <see cref="BacklogClose.Keeps"/>.</summary>
    KeptOpen,
    /// <summary>Nothing needs it, and the daemon ends it. On disk before the program is told, so that its end is never taken for a cut.</summary>
    Closing,
    /// <summary>The daemon ended it: the item is done.</summary>
    Closed,
}

/// <summary>What keeps a finished agent's terminal open.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogKeepsOpen>))]
internal enum BacklogKeepsOpen
{
    /// <summary>It was said that its task is not solved.</summary>
    Unsolved,
    /// <summary>Somebody asked for it, until a time (<see cref="BacklogStayOpen"/>).</summary>
    Stay,
    /// <summary>Its agent said that it needs words the user types at its own prompt (<see cref="PromptHold"/>).</summary>
    NeedsInput,
    Mail,
    /// <summary>The user has begun a line in it, or somebody has just turned to it.</summary>
    Typing,
    /// <summary>A window holds it.</summary>
    Window,
    /// <summary>Its conversation is not known, so it could not be opened again.</summary>
    Conversation,
    Request,
    /// <summary>Its agent gave no closing word, and is being reminded (<see cref="BacklogSilence"/>).</summary>
    Word,
    /// <summary>Commits that are not on main, or files nobody committed.</summary>
    Work,
    /// <summary>Whether work is left can't be told now.</summary>
    Untold,
}

/// <summary>A reason, and the words for it.</summary>
internal sealed record BacklogKept(BacklogKeepsOpen By, string Why);

/// <summary>Somebody asked that an item's terminal stays open: until then, or until its agent goes on.</summary>
/// <param name="UntilTyped">It was reopened: only a turn the user begins ends this before its time.</param>
internal sealed record BacklogStayOpen(DateTime Until, DateTime At, bool UntilTyped = false)
{
    internal static readonly TimeSpan Most = TimeSpan.FromHours(24);
}

/// <summary>What the daemon knows of a finished agent's terminal without asking git (<c>ProcessRpcHandler.CloseFactsOf</c>).</summary>
/// <param name="Unread">Messages in its mailbox that it has not read.</param>
/// <param name="Typing">The user has begun a line in it.</param>
/// <param name="Window">A window holds it.</param>
/// <param name="Mark">Changes with every key, every write and every turn: with the same one, nobody has turned to it since.</param>
/// <param name="Said">Its closing message, or the end of it.</param>
/// <param name="Needs">It said that it needs the user at its prompt, who has not typed there since.</param>
internal sealed record BacklogTerminalFacts(int Unread, bool Typing, bool Window, string Mark, string? Said, BacklogNeed? Needs = null);

/// <summary>What a finished agent needs the user to do at its prompt, in its words; null words: it did not say.</summary>
internal sealed record BacklogNeed(string? Words);

/// <summary>What keeps a finished agent's terminal open, as far as that is known without asking git. Pure.</summary>
internal static class BacklogCloseRule
{
    /// <param name="until">The time of day somebody asked it to stay open until, in the user's format.</param>
    internal static BacklogKept? Decide(BacklogItem item, BacklogTerminalFacts facts, DateTime now, Func<DateTime, string> until) =>
        Said(item, now, until) is { } said ? said
        : facts.Needs is { } need ? new(BacklogKeepsOpen.NeedsInput, "it needs you to type at its prompt" + (need.Words is { Length: > 0 } words ? $": {words}" : ""))
        : facts.Unread > 0 ? new(BacklogKeepsOpen.Mail, facts.Unread == 1 ? "it has not read a message" : $"it has not read {facts.Unread} messages")
        : facts.Typing ? new(BacklogKeepsOpen.Typing, "you have begun a line in its terminal")
        : facts.Window ? new(BacklogKeepsOpen.Window, "a window holds its terminal")
        : item.Conversation is null ? new(BacklogKeepsOpen.Conversation, "its conversation is not known, so it could not be opened again")
        : null;

    /// <summary>What somebody has said of the item that keeps it open. It can be said at any moment, also while git is asked.</summary>
    internal static BacklogKept? Said(BacklogItem item, DateTime now, Func<DateTime, string> until) =>
        item.Unsolved ? new(BacklogKeepsOpen.Unsolved, "its task is not solved, as was said")
        : item.StayOpen is { } stay && now < stay.Until ? new(BacklogKeepsOpen.Stay, $"asked to, until {until(stay.Until)}")
        : null;
}

/// <summary>What happened to a running item, as far as its close goes.</summary>
internal enum BacklogCloseEvent
{
    /// <summary>Its agent works, or is not known to be finished.</summary>
    Works,
    /// <summary>The daemon looked at everything that could keep it open.</summary>
    Looked,
    /// <summary>Its terminal is gone.</summary>
    Ended,
}

/// <summary>
/// The close of an item's session: null while its agent works, and while nothing was looked at. <see cref="Next"/> is the only way it moves.
/// </summary>
/// <param name="At">Since when it is at this step for this reason.</param>
internal sealed record BacklogClose(BacklogCloseStep Step, DateTime At, BacklogKept? Keeps = null)
{
    internal static BacklogClose? Next(BacklogClose? was, BacklogCloseEvent what, DateTime now, BacklogKept? keeps = null) => what switch
    {
        BacklogCloseEvent.Ended => was is { Step: BacklogCloseStep.Closing } ? new(BacklogCloseStep.Closed, now)
            : was is { Step: BacklogCloseStep.Closed } ? was : null,
        BacklogCloseEvent.Works => null,
        _ when keeps is not null => was is { Step: BacklogCloseStep.KeptOpen } && was.Keeps == keeps ? was : new(BacklogCloseStep.KeptOpen, now, keeps),
        _ => was is { Step: BacklogCloseStep.Closing } ? was : new(BacklogCloseStep.Closing, now),
    };

    /// <summary>What every client shows.</summary>
    [JsonIgnore]
    internal string Text => Step switch
    {
        BacklogCloseStep.KeptOpen => $"finished, stays open: {Keeps?.Why}",
        BacklogCloseStep.Closing => "finished, its terminal is being closed",
        _ => "closed by itself: its work was finished and nothing was open",
    };
}
