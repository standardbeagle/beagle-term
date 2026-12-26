using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE rule for when something the Inbox holds about a terminal is <b>read</b> (the user has seen it)
/// or <b>resolved</b> (what it asked for no longer applies) by what happened at that terminal, wherever it
/// happened — not only by a click on the Inbox row. <see cref="InboxFollow"/> feeds it facts and applies
/// its verdicts to the stores that own the items; every window hears the result through those stores'
/// own broadcasts (<c>notice.changed</c>, <c>process.activity</c>), so a read in one window is a read in
/// all of them and no window decides anything.
///
/// <para>The items, by what they ask of the user:</para>
/// <list type="bullet">
/// <item><b>To read</b> — an <c>update</c> or <c>answer</c> notice, an agent's turn that <c>finished</c>.
/// Seeing it is all it asks.</item>
/// <item><b>To act on</b> — an <c>action</c> notice, a turn that ended <c>asked</c> (on a question). It
/// asks for something; seeing it is not doing it.</item>
/// <item><b>To answer</b> — an <c>update</c> or <c>answer</c> notice that asks in words (<see cref="AsksInWords"/>).
/// It stays until it is answered or put away, however often it was seen.</item>
/// </list>
/// <para>The facts, and what each does:</para>
/// <list type="table">
/// <item><term>Acted</term><description>The user typed into the terminal (a real key — <see cref="UserDraft.UserInputSeq"/>,
/// never a terminal's reply to a query). Every item of that terminal
/// from BEFORE the act: a to-read one is read; a to-act-on one with buttons, and a
/// to-answer one, read before or not, is resolved (<c>answered</c>) — the user went to the agent and dealt with it there; an
/// <c>action</c> notice that is a question is only read (below). A notice posted after the key is untouched.</description></item>
/// <item><term>AnsweredAnother</term><description>The user answered something else the terminal asked, in place. The same as
/// Acted, but a to-answer item, or an <c>action</c> one that asks in words over its buttons, is NOT touched: the answer was to
/// another question, and this one may not have been seen.</description></item>
/// <item><term>Looked</term><description>A window has shown the terminal, focused, as the foreground pane of the
/// active desktop (the attention rule's "the user LOOKS"), for <see cref="InboxFollow.LookDwell"/>. A
/// to-read item is read; a to-act-on or to-answer item is NOT touched — a glance is not an answer. A finished turn is
/// on the screen being looked at, so the look reads it as soon as the look counts; a notice is about the
/// terminal, not on it, so it must have been up for a whole dwell of the look.</description></item>
/// <item><term>Acted on a question</term><description>A question (<see cref="IsQuestion"/>: a notice with a
/// question, or an <c>action</c> notice that asked with neither options nor buttons, so its only answer is the
/// reply it takes in place) is only read by the act: it is resolved by its answer, which the poster may be waiting for.
/// Typing into the poster's terminal is not answering it — an agent that posted three decisions and then
/// heard the user type something else must not see them closed as "answered" (it did, and the user was never
/// asked).</description></item>
/// <item><term>PosterGone</term><description>The terminal that posted an <c>action</c> notice ended, and
/// nothing the notice offers can reach anyone else: every action is reported to that terminal (none opens a
/// file in the window), or it has no actions and its only answer was a reply to the poster. Nobody is left to
/// hear it, so it is resolved (<c>poster-gone</c>), kept as the record. A notice with an action that opens a
/// file still offers the user something until they have read it: it takes no reply (<see cref="PostStore.TakesAnswer"/>),
/// and is resolved once read, its button still working on the record. So is a to-answer one: unread, it is still news. A turn outcome goes with its process
/// (<see cref="ActivityPublisher"/>).</description></item>
/// </list>
/// <para>A to-read notice with a page is read by neither act nor look: the page is in the panel, not on the terminal. Typing
/// answers a to-answer one with a page only once the page was opened.</para>
/// <para>
/// Not here, because the owner already does it: a re-post with the same key replaces the notice in place,
/// unread and unresolved again (<see cref="PostStore.Add"/>); a withdrawn notice is removed
/// (<c>notice.removed {reason: withdrawn}</c>); a new turn or a question supersedes an ended turn, and
/// needs-input is the live activity state, which ends when the prompt is answered from anywhere.
/// Pressing a notice's action resolves it (<c>pressed</c>, <see cref="PostStore.Press"/>).
/// </para>
/// </summary>
internal static class InboxRule
{
    internal enum Fact { Acted, AnsweredAnother, Looked, PosterGone }

    internal enum Verdict { None, Read, Resolved }

    /// <summary>Why a notice was resolved by a fact (<see cref="PostResolved.Reason"/>).</summary>
    internal const string Answered = "answered";
    internal const string PosterGoneReason = "poster-gone";

    /// <summary>Whether a notice asks for something (an action) rather than only to be read.</summary>
    internal static bool AsksToAct(Post n) => n.Kind == "action";

    /// <summary>Whether there is a page to read, which the terminal does not show.</summary>
    private static bool HasPage(Post n) => n.Html is not null || n.Surface?.HasPageToRead == true;

    /// <summary>
    /// Whether a notice is a question the user must answer in place: it has a question (or is a surface or round
    /// that asks), or it is an <c>action</c> notice with no buttons that takes a reply (<see cref="PostAsks.IsReplyable"/>)
    /// — an agent that wrote its decisions into the body and gave the user nothing to press. Only its answer
    /// resolves it.
    /// </summary>
    internal static bool IsQuestion(Post n) => n.Asks || (WasQuestion(n) && PostAsks.IsReplyable(n));

    /// <summary>Whether a notice is, or was before it was closed, such a question: what is kept as its record, and told to whoever waits.</summary>
    internal static bool WasQuestion(Post n) => n.Asks || (AsksToAct(n) && n.Actions.Count == 0 && PostAsks.TookReply(n));

    /// <summary>
    /// Whether an agent's notice leaves something to the user in words, with no question to answer in it: its poster says the choice
    /// is theirs, or it ends on a question mark. One that says it only informs (<c>ambient</c>, <c>outcome</c>) does not. With
    /// <see cref="Post.Asks"/> this is what puts an agent's notice under Needs you.
    /// </summary>
    internal static bool AsksInWords(Post n) => !n.Asks && !IsOurs(n) && n.Demand is not ("ambient" or "outcome")
        && (n.Demand == "decide" || PostAsks.AsksPlainly(n));

    /// <summary>Whether it is news that asks in words beside: a notice of kind <c>action</c> goes by its kind, whatever it says.</summary>
    internal static bool IsToAnswer(Post n) => !AsksToAct(n) && AsksInWords(n);

    /// <summary>Whether BeagleTerm itself posted it: no agent can write one.</summary>
    internal static bool IsOurs(Post n) =>
        n.Category?.StartsWith(PostRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true
        || n.Key?.StartsWith(PostRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether a notice still asks something of the user: one that wants an act or an answer until resolved, any other until read.</summary>
    internal static bool IsOpen(Post n) =>
        n.InQueue && n.State == Post.Open && (AsksToAct(n) || AsksInWords(n) ? n.Resolved is null : n.ReadAt is null);

    /// <summary>Whether the user is still to look at it: nobody has read it, or they put it off, which marks it read until it is back.</summary>
    private static bool Unseen(Post n) => n.ReadAt is null || n.SnoozedUntil is not null;

    /// <summary>What <paramref name="fact"/> does to a notice. Timing (before the act, a whole dwell) is the caller's.</summary>
    internal static Verdict ForPost(Post n, Fact fact)
    {
        // The daemon's own questions (a project config's trust) are answered only by their buttons.
        if (n.Key?.StartsWith(PostRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true) return Verdict.None;
        if (!IsOpen(n)) return Verdict.None;
        // It is done at a place of its own, and stands without its terminal.
        if (n.Errand is not null) return Verdict.None;
        var toAnswer = IsToAnswer(n);
        // Its page is not on that terminal: only opening it in the panel has read it, and nobody answers what they have not read.
        if (fact is not Fact.PosterGone && HasPage(n) && !AsksToAct(n) && !(toAnswer && !Unseen(n))) return Verdict.None;
        return fact switch
        {
            // A notice that takes an answer is resolved by its answer (PostAsks): typing into the terminal is
            // neither a choice among its options nor a reply to it, and the poster may be waiting on the answer.
            // One that asked in words beside its news is answered where the user talks to its agent.
            Fact.Acted when toAnswer => Verdict.Resolved,
            Fact.AnsweredAnother when AsksInWords(n) && !IsQuestion(n) => Verdict.None,
            Fact.Acted or Fact.AnsweredAnother => !AsksToAct(n) ? Verdict.Read
                : !IsQuestion(n) ? Verdict.Resolved
                : n.ReadAt is null ? Verdict.Read : Verdict.None,
            Fact.Looked => AsksToAct(n) || toAnswer ? Verdict.None : Verdict.Read,
            Fact.PosterGone when toAnswer => Unseen(n) ? Verdict.None : Verdict.Resolved,
            // A question's answer goes only to its poster, as an event-action's press does.
            Fact.PosterGone => AsksToAct(n) && (n.Asks || !Unseen(n) || n.Actions.All(ReportsToPoster))
                ? Verdict.Resolved : Verdict.None,
            _ => Verdict.None,
        };
    }

    /// <summary>
    /// What <paramref name="fact"/> does to an agent's unread ended turn. Read and resolved both settle it
    /// (<see cref="ActivityPublisher.Settle"/>); the difference is which facts may.
    /// </summary>
    internal static Verdict ForTurn(ActivityPublisher.TurnOutcome outcome, Fact fact)
    {
        var asked = outcome.Kind == ActivityPublisher.AskedKind;
        return fact switch
        {
            Fact.Acted or Fact.AnsweredAnother => asked ? Verdict.Resolved : Verdict.Read,
            Fact.Looked => asked ? Verdict.None : Verdict.Read,
            _ => Verdict.None,
        };
    }

    /// <summary>An action whose press only the poster hears (<c>event</c>, <c>command:</c>, <c>open-panel:</c>); the window performs <c>open-file:</c> and <c>open-terminal:</c> itself.</summary>
    private static bool ReportsToPoster(PostAction a) => !a.Effect.StartsWith("open-file:", StringComparison.Ordinal)
        && !a.Effect.StartsWith(TerminalReference.Effect, StringComparison.Ordinal);
}
