using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer;

/// <summary>The user's acts on what a terminal or a chat asked, as messages in its mailbox (<see cref="AnswerMail"/>).</summary>
internal sealed partial class MessageRpcHandler
{
    /// <summary>The plugin hook events that say where an agent's turn is (<c>bctl msg hook</c>, <c>msg.recv {hook}</c>).</summary>
    private static readonly HashSet<string> TurnHooks = new(StringComparer.Ordinal) { "session-start", "user-prompt-submit", "post-tool-use", "stop" };

    private Func<string, bool> _answerOwnerLive = _ => true;
    private Func<string, string, SurfaceRecord?> _answerSurface = (_, _) => null;

    /// <summary>
    /// The asker hears every answer (<see cref="AnswerMail"/>): each act <paramref name="delivery"/> queues is also a message in
    /// its owner's mailbox, reading that message is hearing the act, and a wait that takes the act takes the message back.
    /// </summary>
    /// <param name="isLive">Whether a process runs here now (an ended one's acts are mailed only to the agent that resumes it).</param>
    internal void WireAnswers(AnswerDelivery delivery, Func<string, bool> isLive)
    {
        var surfaces = delivery.Surfaces;
        _answerOwnerLive = isLive;
        _answerSurface = surfaces.Get;
        delivery.Mail = (owner, e, post) => MailAnswer(owner, e, post, () => isLive(owner) ? surfaces.Holds(owner, e.EventId) : delivery.Posts.Answers.Holds(e.EventId));
        surfaces.HeardActs = (_, ids) => Mailboxes.Withdraw(ids);
        surfaces.HoldMail = Mailboxes.HoldAnswers;
        surfaces.ReleasedActs = (owner, acts) =>
        {
            foreach (var e in acts) delivery.Mailed(owner, e, null);
        };
        Mailboxes.AnswersHeard = surfaces.ReadInMailbox;
    }

    /// <summary>
    /// Once this daemon has its terminals: acts saved and never heard (by an older build, which did not mail them, or one that
    /// went down first) are mailed now, said with the time they were given. Mailing one twice is one message.
    /// </summary>
    internal void MailUnheardAnswers(AnswerDelivery delivery)
    {
        var store = delivery.Posts;
        if (store.Answers.Owners() is not { } owners) return;
        foreach (var owner in owners)
        {
            if (store.Answers.Read(owner) is not { } acts) continue;
            foreach (var e in acts)
            {
                var post = delivery.PostOf(owner, e);
                if (!AnswerMail.Mails(post)) continue;
                try { MailAnswer(owner, e, post, () => _answerOwnerLive(owner) ? delivery.Surfaces.Holds(owner, e.EventId) : store.Answers.Holds(e.EventId)); }
                catch (Exception ex) { ServerLog.Log($"answer mail: {e.EventId} for {owner} not mailed ({ex.GetType().Name})"); }
            }
        }
    }

    /// <summary>
    /// Puts act <paramref name="e"/> in <paramref name="processId"/>'s mailbox, once: its id is the act's. A process that ended and
    /// whose agent can be resumed has it kept for that agent. A wait that took the act meanwhile takes the message back.
    /// </summary>
    /// <param name="stillOwed">Whether the act is still unheard, asked after the message landed.</param>
    internal void MailAnswer(string processId, SurfaceEvent e, Post? post, Func<bool> stillOwed)
    {
        var sender = new ProcessMailboxes.Sender("beagleterm", null, null, AnswerMail.SenderName, DaemonClientId, Verified: true);
        var id = AnswerMail.IdOf(e.EventId);
        var text = AnswerMail.Text(post, e, Mailboxes.Time.GetUtcNow().UtcDateTime, _answerSurface(processId, e.SurfaceId));
        text = AnswerMail.Cut(text, post, e, ProcessMailboxes.MaxTextChars);
        var answer = new ProcessMailboxes.AnswerRef(e.EventId, post?.Id);
        var now = Mailboxes.Time.GetUtcNow().UtcDateTime;
        Mailboxes.Remember(id, id, sender);
        var peer = Resolve(processId) is { } p && p.Id == processId ? p : null;
        if (peer is not null || AgentChatCallers.IsLive(processId))
        {
            var address = peer?.Address ?? processId;
            var message = new ProcessMailboxes.Message(id, id, null, sender, address, processId, text, "mailbox", now, Answer: answer);
            var delivery = DeliverMailbox(address, processId, message);
            if (!delivery.Delivered)
            {
                ServerLog.Log($"answer mail: {e.EventId} -> {address} not mailed ({delivery.Reason}); a wait still has it");
                return;
            }
            if (delivery.Duplicate == true) return;
            if (!stillOwed())
            {
                Mailboxes.Withdraw([e.EventId]);
                return;
            }
            // A chat has no prompt to be told at: its agent reads its mailbox.
            if (peer is not null)
            {
                Notify(peer, message, sender: null);
                Arrived(peer, ping: true);
            }
            ServerLog.Log($"answer mail: {e.EventId} ({e.Type}) -> {address} as {id}");
            return;
        }
        var kept = Mailboxes.EnqueueKept(new(id, id, null, sender, processId, processId, text, "mailbox", now, Answer: answer));
        if (kept is ProcessMailboxes.EnqueueResult.Ok && !stillOwed())
        {
            // It went on to a backlog item meanwhile (AnswerHandoff).
            Mailboxes.Withdraw([e.EventId]);
            return;
        }
        if (kept is ProcessMailboxes.EnqueueResult.Ok) ServerLog.Log($"answer mail: {e.EventId} kept for the agent that resumes {processId}");
    }

    /// <summary>
    /// A hook of an agent that says when its turns end, before it reads its mail. An answer is shown once in a conversation: a
    /// prompt does not show it again, since Claude Code sends that hook for every prompt queued in a running turn, and an interrupted
    /// turn keeps what it was shown. A session start does (a crash, a resume, a compaction): what was shown may be gone. Heard when a turn ends.
    /// </summary>
    private void TurnHook(string address, string? hook)
    {
        if (hook is null || !TurnHooks.Contains(hook)) return;
        Mailboxes.SaysTurnEnds(address);
        if (hook is "session-start") Mailboxes.ShowAgain(address);
        else if (hook == "stop") Mailboxes.TurnEnded(address);
    }
}
