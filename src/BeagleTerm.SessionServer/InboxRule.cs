using BeagleTerm.SessionServer.Projects;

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
/// </list>
/// <para>The facts, and what each does:</para>
/// <list type="table">
/// <item><term>Acted</term><description>The user typed into the terminal (a real key — <see cref="UserDraft.UserInputSeq"/>,
/// never a terminal's reply to a query), or answered one of its surfaces. Every item of that terminal
/// from BEFORE the act: a to-read one is read; a to-act-on one is resolved (<c>answered</c>) — the user
/// went to the agent and answered it there. A notice posted after the key is untouched.</description></item>
/// <item><term>Looked</term><description>A window has shown the terminal, focused, as the foreground pane of the
/// active desktop (the attention rule's "the user LOOKS"), for <see cref="InboxFollow.LookDwell"/>. A
/// to-read item is read; a to-act-on item is NOT touched — a glance is not an answer. A finished turn is
/// on the screen being looked at, so the look reads it as soon as the look counts; a notice is about the
/// terminal, not on it, so it must have been up for a whole dwell of the look.</description></item>
/// <item><term>PosterGone</term><description>The terminal that posted an <c>action</c> notice ended, and every
/// action the notice offers is reported to that terminal (none opens a file in the window): nobody is
/// left to hear the press, so it is resolved (<c>poster-gone</c>). A notice with no actions ("sign in to
/// gh") or one that opens a file still asks the user, and is kept. A turn outcome goes with its process
/// (<see cref="ActivityPublisher"/>).</description></item>
/// </list>
/// <para>
/// Not here, because the owner already does it: a re-post with the same key replaces the notice in place,
/// unread and unresolved again (<see cref="NoticeStore.Post"/>); a withdrawn notice is removed
/// (<c>notice.removed {reason: withdrawn}</c>); a new turn or a question supersedes an ended turn, and
/// needs-input is the live activity state, which ends when the prompt is answered from anywhere.
/// Pressing a notice's action resolves it (<c>pressed</c>, <see cref="NoticeStore.Press"/>).
/// </para>
/// </summary>
internal static class InboxRule
{
    internal enum Fact { Acted, Looked, PosterGone }

    internal enum Verdict { None, Read, Resolved }

    /// <summary>Why a notice was resolved by a fact (<see cref="NoticeResolved.Reason"/>).</summary>
    internal const string Answered = "answered";
    internal const string PosterGoneReason = "poster-gone";

    /// <summary>Whether a notice asks for something (an action) rather than only to be read.</summary>
    internal static bool AsksToAct(Notice n) => n.Kind == "action";

    /// <summary>Whether a notice still asks something of the user: an action one until resolved, any other until read.</summary>
    internal static bool IsOpen(Notice n) => AsksToAct(n) ? n.Resolved is null : n.ReadAt is null;

    /// <summary>What <paramref name="fact"/> does to a notice. Timing (before the act, a whole dwell) is the caller's.</summary>
    internal static Verdict ForNotice(Notice n, Fact fact)
    {
        // The daemon's own questions (a project config's trust) are answered only by their buttons.
        if (n.Key?.StartsWith(NoticeRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true) return Verdict.None;
        if (!IsOpen(n)) return Verdict.None;
        return fact switch
        {
            Fact.Acted => AsksToAct(n) ? Verdict.Resolved : Verdict.Read,
            Fact.Looked => AsksToAct(n) ? Verdict.None : Verdict.Read,
            Fact.PosterGone => AsksToAct(n) && n.Actions.Count > 0 && n.Actions.All(ReportsToPoster) ? Verdict.Resolved : Verdict.None,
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
            Fact.Acted => asked ? Verdict.Resolved : Verdict.Read,
            Fact.Looked => asked ? Verdict.None : Verdict.Read,
            _ => Verdict.None,
        };
    }

    /// <summary>An action whose press only the poster hears (<c>event</c>, <c>command:</c>, <c>open-panel:</c>); the window performs <c>open-file:</c> itself.</summary>
    private static bool ReportsToPoster(NoticeAction a) => !a.Effect.StartsWith("open-file:", StringComparison.Ordinal);
}
