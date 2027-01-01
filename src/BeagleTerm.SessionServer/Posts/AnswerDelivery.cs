using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The ONE way the user's answer reaches the terminal that asked, whatever it asked with: a notice's question or
/// button (<c>notice.answer</c>, <c>notice.action</c>), a surface's action or form (<c>surface.action</c>), an
/// interview round, or the window's <c>post.answer</c>. Each is queued as a surface event under the post's thread
/// (<see cref="SurfaceStore.Raise"/>) — what <c>surface.waitEvent</c> returns and <c>surface_ask</c> reads — and,
/// when a post is open in that thread, recorded on it (answered, resolved) and handed to whoever waits on it. The
/// same goes for the user's dismissal. Nothing else delivers an answer.
///
/// <para>It also opens the post for a surface its emitter waits on — the daemon's own evidence that the surface
/// asks (<see cref="SurfaceReview"/>) — and keeps that post's content in step while it is open.</para>
/// </summary>
internal sealed class AnswerDelivery(SurfaceStore surfaces, PostStore posts)
{
    /// <summary>
    /// <c>NotSaved</c>: the answer could not be written to disk, so nothing was delivered or recorded. <c>Answered</c>: the
    /// question has an answer (the post returned with it), and the terminal that asked hears nothing of this one. <c>Changed</c>:
    /// the question is no longer the one this answer was checked against; nothing was delivered or recorded.
    /// </summary>
    internal enum Result { Delivered, OwnerGone, QueueFull, NotSaved, Answered, Changed }

    internal SurfaceStore Surfaces { get; } = Keeping(surfaces, posts);

    /// <summary>
    /// The surfaces' queue reads what was not acknowledged from the store the answers are recorded in, and their large pages are where
    /// the posts' are.
    /// </summary>
    private static SurfaceStore Keeping(SurfaceStore surfaces, PostStore posts)
    {
        surfaces.Unheard = posts.Answers;
        surfaces.Shelf = posts.Pages;
        return surfaces;
    }

    internal PostStore Posts { get; } = posts;

    /// <summary>Whether a terminal is alive (a terminal that never posted a surface has no event queue yet).</summary>
    internal Func<string, bool> IsLive { get; set; } = _ => false;

    /// <summary>Whether what an ended terminal asked is kept for the agent that resumes it: see <see cref="PostStore.AwaitsResume"/>.</summary>
    internal Func<string, bool> AwaitsResume
    {
        get => Posts.AwaitsResume;
        set { Posts.AwaitsResume = value; Surfaces.Awaits = value; }
    }

    /// <summary>The agent running in a terminal, for a post's <see cref="PostFrom.Agent"/>.</summary>
    internal Func<string, string?> AgentOf { get; set; } = _ => null;

    /// <summary>The project a question is filed under: (cwd, launch cwd) → key and name. Never fails.</summary>
    internal Func<string?, string?, (string Key, string Name)> ProjectOf { get; set; } = (_, _) => (UnfiledKey, UnfiledName);

    /// <summary>
    /// The act is queued for its owner and saved: the owner's mailbox gets it too (<see cref="AnswerMail"/>). (owner now, the act,
    /// the post it answers or null.)
    /// </summary>
    internal Action<string, SurfaceEvent, Post?>? Mail { get; set; }

    /// <summary>Whether a <c>notice.waitAction</c> is open on a post now: it will take the answer, so it is not mailed.</summary>
    internal Func<string, bool>? PostWaited { get; set; }

    /// <summary>
    /// The post act <paramref name="e"/> of <paramref name="ownerId"/> answers, or null: the last one asked in its thread. A
    /// thread is used again (a plan sent for approval twice), and the first one's words told the asker of an answer long given.
    /// A button pressed after that post had its answer is one on a page put there since, which is no post.
    /// </summary>
    internal Post? PostOf(string ownerId, SurfaceEvent e) =>
        Posts.LastIn(ownerId, e.SurfaceId) is { } post && !(e.Type == "action" && post.Answer is { } given && e.At > given.At) ? post : null;

    /// <summary>
    /// The act goes to the owner's mailbox too, unless a wait open now will take it, or is giving it (no message to take back in the normal case);
    /// one whose reply is then lost is mailed then (<see cref="SurfaceStore.ReleasedActs"/>).
    /// </summary>
    internal void Mailed(string ownerId, SurfaceEvent? e, string? postId)
    {
        if (e is null || Mail is null || Surfaces.IsWaitedOn(ownerId, e.SurfaceId) || Surfaces.IsBeingGiven(ownerId, e.EventId)) return;
        var post = postId is null ? PostOf(ownerId, e) : Posts.Get(postId);
        if (!AnswerMail.Mails(post) || (post is not null && PostWaited?.Invoke(post.Id) == true)) return;
        try { Mail(ownerId, e, post); }
        catch (Exception ex) { ServerLog.Log($"answer delivery: the act for {ownerId} was not mailed ({ex.GetType().Name}); a wait still has it"); }
    }

    /// <summary>The user answered something a terminal asked: its id (<see cref="InboxFollow.Answered"/>).</summary>
    internal Action<string>? Answered { get; set; }

    /// <summary>A terminal has ended, said before what it asked is closed: what is to be kept is taken note of here.</summary>
    internal Action<string>? Ended { get; set; }

    /// <summary>A post was answered, pressed or closed: whoever waits on it hears (<c>notice.waitAction</c>).</summary>
    internal Action<Post>? Settled { get; set; }

    /// <summary>
    /// The question in (owner, thread) is no longer the user's to answer — answered or submitted, pressed, dismissed,
    /// withdrawn or closed. Said when that is recorded, so the terminal stops waiting on the user at once
    /// (<c>ManagedProcess.SettleUserWait</c>), not when a long-poll on it happens to return.
    /// </summary>
    internal Action<string, string>? QuestionSettled { get; set; }

    /// <summary>A post that came from a surface closed: an older window's review archive hears it (<c>surface.archived</c>).</summary>
    internal Action<Post>? SurfacePostClosed { get; set; }

    /// <summary>The project a question goes under when its terminal is in no folder the registry can name.</summary>
    internal const string UnfiledKey = "unfiled:";
    internal const string UnfiledName = "Other";

    /// <summary>
    /// Delivers the user's act to <paramref name="ownerId"/> under <paramref name="thread"/>. <paramref name="answer"/>
    /// is what is recorded on the open post (default: the action and values). <paramref name="partial"/>: a piece of
    /// an answer still being sent (an interview sketch's upload) — queued in memory, completes nothing.
    /// <para>
    /// The order is the guarantee: the answer is on disk, with its post, before anyone is woken
    /// (<see cref="PostStore.SaveAnswer"/>); the asker hears it last, when the question is already settled, and hears
    /// it again until it acknowledges it.
    /// </para>
    /// <para>
    /// First answer wins, whichever way each comes (<see cref="HasAnswer"/>): asked, and recorded, under the lock that queues the
    /// answer, so of two at once exactly one is delivered.
    /// </para>
    /// <para>
    /// <paramref name="postId"/>: the post being answered. Its poster may have been closed and resumed since the caller
    /// looked; the answer goes to whoever has the question when it is saved. A terminal that ended and may be resumed
    /// (<see cref="AwaitsResume"/>) gets its answer saved for then, unless a masked value would be lost on the way.
    /// <paramref name="taken"/>: the id the answer came under, saved in the same commit.
    /// <paramref name="asked"/>: as in <see cref="PostStore.SaveAnswer"/>. <paramref name="shown"/>: the surface the act was checked
    /// against, when it was made on the surface itself: one that was redrawn to ask something else since is not answered.
    /// One whose button was pressed already (<see cref="SurfaceRecord.Chosen"/>) takes another press only as a <paramref name="change"/>
    /// of mind, and a change needs an answer to change. The same button again is one only once the terminal heard the first press.
    /// </para>
    /// </summary>
    internal (Result Result, Post? Post) Deliver(string ownerId, string thread, string actionId, JsonElement? values,
        PostAnswer? answer = null, bool partial = false, string? postId = null, MailboxStore.Taken? taken = null, Post? asked = null,
        SurfaceRecord? shown = null, bool change = false)
    {
        var live = IsLive(ownerId);
        Post? post = null;
        SurfaceEvent? saved = null;
        SurfaceRecord? submitted = null;
        string OwnerNow() => ownerId = OwnerOf(postId) ?? ownerId;
        // Whether the surface up now is the one answered: its terminal may be drawing another, which then still waits.
        bool Answers(SurfaceRecord r) => shown is not null
            || asked?.Surface is not { } s || (asked.Title == r.Title && s.Shows(SurfaceOf(r)));
        var raised = Surfaces.Raise(ownerId, thread, "action", actionId, values, live, partial && !AwaitsResume(ownerId) ? null : e =>
        {
            if (partial) return Posts.Answers.Add(ownerId, e with { Partial = true }, IsLive);
            // The post that is answered, when it is named: another one may stand in the same thread. Read before the
            // surface is compared: its post follows a redraw, so one that is redrawn from here on is no longer this post when it is saved.
            var open = postId is null ? Posts.OpenIn(ownerId, thread) : Posts.Get(postId);
            var up = Surfaces.Get(ownerId, thread);
            // Dismissed, or taken back, since it was checked: its terminal has heard that, and is not told an answer after it.
            if (shown is not null && up?.StillAsks(shown) != true) return UnheardAnswers.AddResult.Changed;
            var answersIt = up is not null && Answers(up);
            if (change && up?.Chosen is null) return UnheardAnswers.AddResult.Changed;
            // What was asked says which values are masked, not what the terminal may have drawn in its place.
            var (kept, withheld) = MaskedValues.Withhold(shown?.Data ?? asked?.Surface?.Data ?? up?.Data ?? open?.Surface?.Data, values);
            if (withheld is { Count: > 0 } && AwaitsResume(ownerId))
            {
                ServerLog.Log($"answer delivery: {ownerId}/{thread} not answered: its terminal has ended and a masked value is never saved");
                return UnheardAnswers.AddResult.Failed;
            }
            // What is mailed is what is saved: never a masked value (AnswerMail names them only).
            saved = e with { Values = kept?.Clone(), Withheld = withheld };
            var added = Posts.SaveAnswer(ownerId, saved, open?.Id,
                answer ?? new PostAnswer(actionId, [], null, kept?.Clone(), "event", default, open is null ? null : LabelOf(open, actionId)),
                IsLive, out post, taken, asked ?? (shown is null ? null : open));
            if (added == UnheardAnswers.AddResult.Added)
                submitted = Surfaces.Change(ownerId, thread, r => !answersIt || !r.StillAsks(up!) ? r : r with
                {
                    Review = r.Review is { State: SurfaceReview.Pending } rv ? rv with { State = SurfaceReview.Submitted } : r.Review,
                    Chosen = r.Actions.FirstOrDefault(a => a.Id == actionId && a.Effect.Type == "event") is { } button
                        ? new SurfaceChoice(actionId, e.At, e.EventId, button.Label, r.Chosen?.ActionId, r.Chosen?.Label, kept?.Clone(), post is not null) : r.Chosen,
                }, announce: false)?.After;
            return added;
        }, wake: partial, ownerNow: OwnerNow, answered: owner => HasAnswer(owner, thread, postId)
            || (shown is not null && !partial && Surfaces.Get(owner, thread) is { Chosen: { } chosen } given && given.StillAsks(shown)
                && (!change || (chosen.ActionId == actionId && values is null && Surfaces.IsUnheard(owner, chosen.EventId)))
                && given.Actions.Any(a => a.Id == actionId)),
            masked: () => saved?.Withheld);
        switch (raised)
        {
            case SurfaceStore.RaiseResult.Queued: break;
            case SurfaceStore.RaiseResult.NotSaved: return (Result.NotSaved, null);
            case SurfaceStore.RaiseResult.Changed: return (Result.Changed, null);
            case SurfaceStore.RaiseResult.Answered:
                return (Result.Answered, postId is null ? Posts.LastIn(ownerId, thread) : Posts.Get(postId));
            default:
                return (Surfaces.IsOwnerGone(ownerId) || (!live && Surfaces.Get(ownerId, thread) is null) ? Result.OwnerGone : Result.QueueFull, null);
        }
        if (partial) return (Result.Delivered, null);
        try
        {
            Settle(ownerId, thread);
            if (submitted is not null) Surfaces.Announce(submitted);
            if (post is not null)
            {
                Posts.Announce(post);
                Closed(post);
            }
        }
        finally { Surfaces.Wake(ownerId); }
        try { Answered?.Invoke(ownerId); }
        catch (Exception ex) { ServerLog.Log($"answer delivery: answered observer failed ({ex.GetType().Name})"); }
        Mailed(ownerId, saved, post?.Id ?? postId);
        return (Result.Delivered, post);
    }

    /// <summary>
    /// Whether what <paramref name="ownerId"/> asked has its answer: the post being answered no longer stands, or, when the
    /// surface itself is answered, the user submitted it and its terminal has not posted it again nor waited on it again.
    /// </summary>
    private bool HasAnswer(string ownerId, string thread, string? postId) => postId is null
        ? Surfaces.Get(ownerId, thread)?.Review?.State == SurfaceReview.Submitted
        : Posts.Get(postId) is { } post && (post.Answer is not null || post.State != Post.Open);

    private string? OwnerOf(string? postId) => postId is null ? null : Posts.Get(postId)?.From.ProcessId;

    /// <summary>
    /// A button press on a post that is not an answer (a notice's event action): queued for the poster as an event
    /// under its thread, beside the press the store records.
    /// </summary>
    internal void Pressed(Post pressed, string actionId)
    {
        if (pressed.From.ProcessId is { } owner)
        {
            Tell(owner, pressed.AnswerThread, "action", actionId, pressed.Id);
            Settle(owner, pressed.AnswerThread);
        }
        Settled?.Invoke(pressed);
    }

    /// <summary>
    /// The user dismissed what <paramref name="ownerId"/> asks in <paramref name="thread"/>: the surface (if it is up)
    /// leaves, the terminal hears <c>dismissed</c>, and the open post closes as dismissed. False when there was
    /// neither a surface nor an open post to dismiss. The post closes before the terminal is told: an answer from then on is refused,
    /// and one that came first is not followed by a dismissal, and a wait that runs out just now finds it closed.
    /// </summary>
    /// <param name="postedAt">The version of the post the user dismissed (<see cref="PostStore.IsVersion"/>). For another one it is
    /// false and nothing happens: neither its surface nor its terminal hears of it.</param>
    internal bool Dismiss(string ownerId, string thread, DateTime? postedAt = null)
    {
        var open = Posts.OpenIn(ownerId, thread);
        if (open is not null && !PostStore.IsVersion(open, postedAt)) return false;
        // An interview's waiter is told which round was dismissed: it may have started on an earlier one.
        JsonElement? values = Surfaces.Get(ownerId, thread)?.InterviewRound is { } round ? JsonSerializer.SerializeToElement(new { round }) : null;
        var removed = Surfaces.Remove(ownerId, thread, "dismissed");
        var closed = open is not null && Posts.Dismiss([open.Id], null, allow: p => p.State == Post.Open && PostStore.IsVersion(p, postedAt), reason: "dismissed").Count > 0
            ? Posts.Get(open.Id) : null;
        // Asked anew since it was read: that one still waits.
        if (closed is null && open is not null && Posts.Get(open.Id) is { } now && !PostStore.IsVersion(now, postedAt)) return false;
        // Answered since it was read: the answer stands, and the terminal has it. The surface still leaves, as asked.
        if (closed is null && (open is not null || !removed)) return removed;
        Settle(ownerId, thread);
        Tell(ownerId, thread, "dismissed", null, open?.Id, values);
        if (closed is not null) Closed(closed);
        return true;
    }

    /// <summary>
    /// The user dismissed a question written into a notice's text: it closes, and then the terminal that asked hears it. False when it
    /// no longer waits, or nobody is known to have asked it. By its id: <see cref="PostStore.OpenIn"/> knows only what <see cref="Post.Asks"/>.
    /// </summary>
    /// <param name="postedAt">As in <see cref="Dismiss"/>.</param>
    internal bool DismissText(Post question, DateTime? postedAt = null)
    {
        if (question.From.ProcessId is not { } owner || Posts.Dismiss([question.Id], null, allow: p => PostStore.StillWaits(p) && PostStore.IsVersion(p, postedAt)).Count == 0) return false;
        Settle(owner, question.AnswerThread);
        Tell(owner, question.AnswerThread, "dismissed", null, question.Id);
        if (Posts.Get(question.Id) is { } closed) Closed(closed);
        return true;
    }

    /// <summary>What a terminal wanted done elsewhere has ended (<see cref="PostStore.ErrandEnded"/>): it hears how, by its wait or by mail.</summary>
    internal void ErrandEnded(Post errand, string how)
    {
        if (errand.From.ProcessId is { } owner) Tell(owner, errand.AnswerThread, how, null, errand.Id);
        Settled?.Invoke(errand);
    }

    /// <summary>
    /// Queues an act that carries no answer (a button on a notice, a dismissal), on disk first. One that cannot be
    /// saved is still told, from memory: the user's act already stands, and there is nothing to ask them again.
    /// </summary>
    private void Tell(string ownerId, string thread, string type, string? actionId, string? postId, JsonElement? values = null)
    {
        SurfaceEvent? queued = null;
        var raised = Surfaces.Raise(ownerId, thread, type, actionId, values, IsLive(ownerId), e =>
        {
            queued = e;
            return Posts.Answers.IsDurable ? Posts.Answers.Add(ownerId, e, IsLive) : UnheardAnswers.AddResult.Added;
        }, mustSave: false, ownerNow: () => ownerId = OwnerOf(postId) ?? ownerId);
        if (raised == SurfaceStore.RaiseResult.Queued) Mailed(ownerId, queued, postId);
        if (raised == SurfaceStore.RaiseResult.Full)
            ServerLog.Log($"answer delivery: {type} on {ownerId}/{thread} not queued: the terminal has {SurfaceStore.MaxEventsPerOwner} unread acts");
    }

    /// <summary>The terminal took back what it asked in <paramref name="thread"/> (closed the surface): its open post closes as withdrawn.</summary>
    internal void Withdrawn(string ownerId, string thread)
    {
        Settle(ownerId, thread);
        if (Posts.OpenIn(ownerId, thread) is not { } open) return;
        if (Posts.Dismiss([open.Id], null, reason: "withdrawn").Count > 0 && Posts.Get(open.Id) is { } closed) Closed(closed);
    }

    /// <summary>
    /// The terminal ended: nobody is left to hear an answer to what it asked, so its open questions are resolved
    /// <c>poster-gone</c> — kept, as the record of the question (<see cref="InboxRule"/>'s PosterGone, said at once).
    /// One whose agent can be resumed leaves them open (<see cref="AwaitsResume"/>); only what a program of its own asked ends with it (<see cref="Post.OfAgent"/>).
    /// Nothing in those posts changed, but what is true of them did, so the windows that show them are told.
    /// </summary>
    internal void OwnerGone(string ownerId)
    {
        Ended?.Invoke(ownerId);
        LetGo(ownerId);
    }

    /// <summary>
    /// <see cref="OwnerGone"/> for one that ended before and that nobody took up in time: what it asked is not kept a second time.
    /// </summary>
    internal void LetGo(string ownerId)
    {
        var kept = AwaitsResume(ownerId);
        var asked = Posts.OpenFrom(ownerId).Where(p => p.Asks && p.Answer is null).ToLookup(p => kept && p.OfAgent);
        foreach (var p in Posts.Resolve([.. asked[false].Select(p => p.Id)], InboxRule.PosterGoneReason))
        {
            ServerLog.Log($"answer delivery: question {p.Id} closed unanswered: {ownerId}, which asked it, has ended, and it was no agent's or nobody took it up in time");
            Closed(p);
        }
        foreach (var p in asked[true]) Posts.Announce(p);
        if (!kept) NeverHeard(ownerId);
    }

    /// <summary>
    /// What <paramref name="ownerId"/> was answered and never heard stays on its posts, marked: nobody is left to hear it, and
    /// the user must not think it was.
    /// </summary>
    internal void NeverHeard(string ownerId)
    {
        if (Posts.Answers.Read(ownerId) is not { Count: > 0 } unheard) return;
        var threads = unheard.Select(e => e.SurfaceId).ToHashSet(StringComparer.Ordinal);
        foreach (var p in Posts.List(filter: p => p.From.ProcessId == ownerId && p.Answer is { NeverHeard: null } && threads.Contains(p.AnswerThread)))
        {
            Posts.Update(p.Id, x => x.Answer is { NeverHeard: null } a ? x with { Answer = a with { NeverHeard = true } } : null);
            ServerLog.Log($"answer delivery: {p.Id} was answered and {ownerId} ended before it heard it; the post says so");
        }
    }

    /// <summary>The question in (owner, thread) is settled: see <see cref="QuestionSettled"/>.</summary>
    internal void Settle(string ownerId, string thread)
    {
        try { QuestionSettled?.Invoke(ownerId, thread); }
        catch (Exception ex) { ServerLog.Log($"answer delivery: settled observer failed ({ex.GetType().Name})"); }
    }

    private void Closed(Post post)
    {
        Settled?.Invoke(post);
        if (post.Surface is not null)
        {
            try { SurfacePostClosed?.Invoke(post); }
            catch (Exception ex) { ServerLog.Log($"answer delivery: archive observer failed ({ex.GetType().Name})"); }
        }
    }

    // ---- surfaces that ask ------------------------------------------------------------------------

    /// <summary>
    /// The emitter waits on <paramref name="r"/>: it asks. Opens its post in the surface's thread (or returns the one
    /// already open — a wait retried after a timeout), filed under the project its terminal is in now.
    /// </summary>
    internal Post? Opened(SurfaceRecord r, string? cwd, RepoIdentity? repo, string? launchCwd)
    {
        if (UserConsent.IsConsent(r)) return null;
        if (Posts.OpenIn(r.OwnerProcessId, r.Id) is { } open) return Refreshed(r) ?? open;
        var (key, name) = ProjectOf(cwd, launchCwd);
        Post post;
        // The surface itself stands, and its answer still reaches the terminal: only the record beside it finds no room.
        try { post = KeepingPage(r, now => Posts.Add(DraftOf(now, key, name) with { Cwd = cwd, Repo = repo }).Post); }
        catch (PostStore.PostStoreFull) { return null; }
        // Answered or gone while the post was made: the answer found no post to close, and this one would ask it again.
        if (Surfaces.WithAnswersSaved(() => Surfaces.Get(r.OwnerProcessId, r.Id)) is { Review: not { State: SurfaceReview.Submitted } }) return post;
        Withdrawn(r.OwnerProcessId, r.Id);
        return null;
    }

    /// <summary>What a post shows of a surface. A page on the shelf is only named: the post's row shows it there from then on.</summary>
    private PostSurface SurfaceOf(SurfaceRecord r) => r.PageOnShelf
        ? new PostSurface(r.Id, r.Kind, r.Placement, r.Data, ActionsJson(r.Actions), r.PageHash) { PageBytes = r.PageBytes }
        : Posts.InternSurface(r.Id, r.Kind, r.Placement, r.Data, ActionsJson(r.Actions));

    /// <summary>
    /// Holds a surface's page while a post of it is written: the surface may close meanwhile. One that was given another page since
    /// <paramref name="r"/> was read is posted as it stands now, for the page of then may be gone.
    /// </summary>
    private T KeepingPage<T>(SurfaceRecord r, Func<SurfaceRecord, T> post)
    {
        while (r.PageOnShelf)
        {
            var hash = r.PageHash!;
            Posts.Pages.Hold(hash);
            try
            {
                if (Surfaces.Get(r.OwnerProcessId, r.Id) is not { } now || now.PageHash == hash) return post(r);
                r = now;
            }
            finally { Posts.Pages.LetGo(hash); }
        }
        return post(r);
    }

    private Post DraftOf(SurfaceRecord r, string projectKey, string projectName)
    {
        var body = r.Kind == "markdown" && r.Data.TryGetProperty("markdown", out var md) && md.ValueKind == JsonValueKind.String
            ? md.GetString() : null;
        return new Post("", projectKey, projectName, "action", "info", null, null, r.Title, body, null, [],
            new PostFrom(r.OwnerProcessId, r.Emitter.Name, AgentOf(r.OwnerProcessId), r.Emitter.PaneId), default, default, null, null,
            Surface: SurfaceOf(r), Thread: r.Id) { Terminal = r.Terminal };
    }

    /// <summary>
    /// Closes every answered surface whose time is over (<see cref="SurfaceRecord.ClosesAt"/>). What was asked and answered stays as
    /// its post; a button pressed on a page nobody waited on, or a changed answer, has none yet and gets one here.
    /// </summary>
    internal int CloseAnswered()
    {
        var closed = 0;
        foreach (var r in Surfaces.AnsweredDue())
        {
            if (!Surfaces.CloseAnswered(r, () => File(r))) continue;
            closed++;
            ServerLog.Log($"surface: {r.OwnerProcessId}/{r.Id} closed itself: answered at {r.AnsweredAt:O}");
        }
        return closed;
    }

    /// <summary>
    /// The surfaces of <paramref name="ownerId"/> (or only <paramref name="id"/>) are about to go: a press on one that no post has is filed first.
    /// </summary>
    internal void FileAnswers(string ownerId, string? id = null)
    {
        foreach (var r in Surfaces.TakeUnfiled(ownerId, id)) File(r);
    }

    private void File(SurfaceRecord r)
    {
        if (r.Chosen is not { Filed: false } c) return;
        try { Filed(r, c); }
        catch (Exception ex) { ServerLog.Log($"answer delivery: the answer on {r.OwnerProcessId}/{r.Id} was not filed ({ex.GetType().Name}); its terminal has it"); }
    }

    private void Filed(SurfaceRecord r, SurfaceChoice c)
    {
        var where = Posts.LastIn(r.OwnerProcessId, r.Id);
        var (key, name) = where is not null ? (where.ProjectKey, where.ProjectName) : ProjectOf(CwdOf(r.OwnerProcessId), null);
        // What was answered, whatever its terminal shows by now; its page is held here too, for another may close it meanwhile.
        if (r.PageOnShelf) Posts.Pages.Hold(r.PageHash!);
        try
        {
            Posts.Add(DraftOf(r, key, name) with { Cwd = where?.Cwd, Repo = where?.Repo }, out _,
                new PostAnswer(c.ActionId, [], null, c.Values, "event", c.At, c.Label));
        }
        finally { if (r.PageOnShelf) Posts.Pages.LetGo(r.PageHash!); }
    }

    /// <summary>Where a terminal is now, or null when it is not known (it has ended).</summary>
    internal Func<string, string?> CwdOf { get; set; } = _ => null;

    /// <summary>
    /// The emitter finished a surface that asked (an interview's closing redraw) while its post was still open — a round
    /// nobody answered. The post shows the finished surface, then closes as withdrawn: the terminal took the question back.
    /// </summary>
    internal void Finished(SurfaceRecord r)
    {
        if (UserConsent.IsConsent(r) || Posts.OpenIn(r.OwnerProcessId, r.Id) is null) return;
        Refreshed(r);
        Withdrawn(r.OwnerProcessId, r.Id);
    }

    /// <summary>The emitter redrew a surface whose post is open: the post shows what the surface shows now.</summary>
    internal Post? Refreshed(SurfaceRecord r)
    {
        if (UserConsent.IsConsent(r) || Posts.OpenIn(r.OwnerProcessId, r.Id) is not { } open) return null;
        return KeepingPage(r, now => Posts.Refresh(open.Id, now.Title, SurfaceOf(now), now.Terminal));
    }

    internal static JsonElement ActionsJson(IReadOnlyList<SurfaceAction> actions) =>
        JsonSerializer.SerializeToElement(actions.Select(a => new
        {
            id = a.Id, label = a.Label, key = a.Key, style = a.Style,
            effect = new { type = a.Effect.Type, target = a.Effect.Target, command = a.Effect.Command },
        }).ToArray(), PostStore.Json);

    /// <summary>The label of a post's action by id: a notice button, or one of its surface's actions.</summary>
    internal static string? LabelOf(Post p, string? actionId)
    {
        if (actionId is null) return null;
        if (p.Actions.FirstOrDefault(a => a.Id == actionId) is { } a) return a.Label;
        if (p.Surface?.Actions is { ValueKind: JsonValueKind.Array } list)
            foreach (var el in list.EnumerateArray())
                if (el.TryGetProperty("id", out var id) && id.GetString() == actionId
                    && el.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String)
                    return label.GetString();
        return null;
    }

    /// <summary>Whether <paramref name="actionId"/> is an event action of a surface post (or a frame's own event).</summary>
    internal static bool IsSurfaceEvent(PostSurface s, string actionId)
    {
        if (s.Actions.ValueKind == JsonValueKind.Array)
            foreach (var el in s.Actions.EnumerateArray())
                if (el.TryGetProperty("id", out var id) && id.GetString() == actionId)
                    return el.TryGetProperty("effect", out var e) && e.TryGetProperty("type", out var t) && t.GetString() == "event";
        return s.Kind == "frame" && SurfaceRpcHandler.IsCleanId(actionId);
    }
}
