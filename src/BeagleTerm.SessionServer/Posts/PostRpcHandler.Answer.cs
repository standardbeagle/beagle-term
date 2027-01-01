using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// <c>post.answer {id, actionId?, values?, choices?, text?, files?}</c> (and <c>notice.answer</c>) — the user answers a post
/// in place, from the window. <see cref="PostAsks"/> decides what may be answered and how; the answer travels the one
/// path, <see cref="AnswerDelivery"/>:
///
/// <list type="bullet">
/// <item>A post from a surface (<c>surface_ask</c>, a form, an interview round): one of its event actions, with the
/// values sent — exactly what <c>surface.action</c> delivers.</item>
/// <item>A post with a question: the chosen options and/or text, queued as action <c>answer</c> with
/// <see cref="PostAsks.AnswerWire"/> as its values.</item>
/// <item>A post that asks with no question (<see cref="PostAsks.IsReplyable"/>): the text goes to the poster's mailbox
/// from BeagleTerm on the user's behalf, as <c>message_send</c> would put it there.</item>
/// </list>
/// Then the post is answered and resolved. Only a window may answer (an agent can never answer another's
/// question), only once, and only while the terminal that asked is alive to hear it, or its agent can still be resumed
/// (<see cref="ConversationFollow"/>): then the answer is kept for the process that resumes it.
/// </summary>
internal sealed partial class PostRpcHandler
{
    /// <summary>What is answered to an agent that has ended goes on to the backlog (<see cref="AnswerHandoff"/>).</summary>
    internal void HandOn(ConversationFollow follow, MessageRpcHandler messages, Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, AnswerCarrier>?> carriersOf,
        Func<AnswersToCarry, AnswerCarrier?> carry)
    {
        var handoff = new AnswerHandoff(Delivery, messages.Mailboxes)
        {
            CarriersOf = carriersOf,
            Carry = carry,
            // Into the mailbox, which never waits; signed as the user's words, so they are kept when that agent ends too.
            Tell = (pid, id, text) => messages.SendFromDaemonAsync(pid, ReplySenderName, text, typed: false, CancellationToken.None, id).GetAwaiter().GetResult(),
        };
        Store.HandsOn = handoff.Takes;
        Store.ReplyWaits = messages.Mailboxes.Holds;
        messages.Mailboxes.RepliesRead = ids =>
        {
            Store.RepliesRead(ids);
            if (ids.Any(i => i.StartsWith(AnswerHandoff.TellPrefix, StringComparison.Ordinal))) follow.Schedule();
        };
        follow.Handoff = handoff;
    }

    /// <summary>The name a reply in the poster's mailbox is signed with.</summary>
    internal const string ReplySenderName = "user (notice reply)";

    /// <summary>Mails a terminal on the user's behalf: (process id, sender name, text, the message's id or null for a new one) → whether it was delivered.</summary>
    internal Func<string, string, string, string?, CancellationToken, Task<bool>>? MailReply { get; set; }

    /// <summary>
    /// The terminal or chat begins waiting on the user (needs-input): (process id, the question's answer thread, the question,
    /// the end of the connection that waits) → the call that ends the wait, with whether it was answered. Null when the process is not live. An answer,
    /// press, dismissal or withdrawal settles the thread's waits first (<see cref="AnswerDelivery.QuestionSettled"/>).
    /// </summary>
    internal Func<string, string, string, Task, Action<bool>?>? WaitOnUser { get; set; }

    /// <summary>One answer at a time: two windows answering the same post must deliver it once.</summary>
    private readonly SemaphoreSlim _answering = new(1, 1);

    private async Task HandleAnswer(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || !await WindowOnlyAsync(client, request, ct)) return;
        var choices = new List<string>();
        if (request.GetParam("choices") is { } raw && raw.ValueKind != JsonValueKind.Null)
        {
            if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() > PostAsks.MaxOptions)
            { await BadAsync(client, request, "choices is a list of option ids", ct); return; }
            foreach (var el in raw.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= PostAsks.MaxOptionIdChars } c)
                { await BadAsync(client, request, "choices is a list of option ids", ct); return; }
                choices.Add(c);
            }
        }
        if (request.GetStringParam("id") is not { } id || Store.Get(id) is not { } post)
        {
            await RefuseAsync(client, request, "No such notice", new { reason = "not-found" }, ct);
            return;
        }
        if (AnswerFiles.Parse(request.GetParam("files")) is not { } files) { await BadAsync(client, request, AnswerFiles.BadMessage, ct); return; }
        var given = request.GetStringParam("answerId");
        var answer = new UserAnswer(post.Id, request.GetStringParam("actionId"), request.GetParam("values"), choices, request.GetStringParam("text"), SeenOf(request),
            Partial: request.GetParam("partial") is { ValueKind: JsonValueKind.True }, Round: (p, attached) => AnswerRoundOf(p, request, attached),
            Id: DeliveryStore.IsItemId(given) ? given : null) { Files = files };
        await AnswerAsync(client, request, answer, post, ct);
    }

    /// <summary>What a window sends for a terminal that may still be taken over waits here. The daemon shares it with <c>msg.send</c>.</summary>
    internal TakeOverHold Hold { get; set; } = new();

    /// <param name="read">The post as the request found it.</param>
    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, UserAnswer answer, Post read, CancellationToken ct)
    {
        // Outside the lock on answers: one that is held keeps nobody else's waiting. An answer that comes twice is given once by itself.
        var result = await Hold.TryAsync(client, null,
            held => AnswerAsync(answer with
            {
                Starting = !Store.Settled(),
                Seen = answer.Seen ?? (held && read.Round is null ? read.UpdatedAt : null),
                HeldRound = held && read.Round is not null ? read : null,
            }, ct),
            r => r.Reason is StillStarting, ct);
        if (result.Via is null)
        {
            if (result.Data is null) await BadAsync(client, request, result.Message!, ct);
            else await RefuseAsync(client, request, result.Message!, result.Data, ct);
            return;
        }
        var reply = result.Answered is null ? null : Store.Wire(result.Answered, withHtml: false);
        await client.ReplyAsync(request, new { delivered = true, via = result.Via, notice = reply, post = reply, archiveId = result.Answered?.Id }, ct);
    }

    /// <summary>The user's answer to a post: from a window that is connected to this host, or saved on another while this one was away.</summary>
    /// <param name="Seen">The version of the post they read (<see cref="Closed"/>).</param>
    /// <param name="Round">How a program's round takes it; null: it does not.</param>
    /// <param name="Id">The answer's own id, the same however often and by whichever way it comes: it is given once.</param>
    /// <param name="Origin">The host that saved it; <see cref="Live"/> for one from a window.</param>
    /// <param name="Starting">This daemon may not have every terminal yet: one that is not here is not "ended".</param>
    /// <param name="HeldRound">The round as it was when an answer to it that was held came in: another one asked in its place is not answered.</param>
    internal sealed record UserAnswer(string PostId, string? ActionId, JsonElement? Values, IReadOnlyList<string> Choices, string? Text, DateTime? Seen,
        bool Partial = false, Func<Post, IReadOnlyList<AnswerFile>, (Post? Recorded, string? Error, string? Reason)?>? Round = null, string? Id = null, string Origin = Live, long Seq = 0,
        bool Starting = false, Post? HeldRound = null)
    {
        /// <summary>The uploads that go with it; only from a window, since they are on this host.</summary>
        public IReadOnlyList<AnswerFiles.Reference> Files { get; init; } = [];
    }

    /// <summary>Who keeps the files attached to answers; null: this daemon takes none.</summary>
    internal IAnswerFileSource? FileSource { get; set; }

    /// <param name="Via">How it was given; null when it was not, and then <paramref name="Message"/> says why.</param>
    /// <param name="Data">With a refusal, its reason for the client; null when the answer did not fit the question.</param>
    internal sealed record AnswerResult(string? Via, Post? Answered, string? Message = null, object? Data = null, string? Reason = null);

    internal const string Live = "live";
    internal const string OnlyLive = "only-live";
    internal const string NotSaved = "not-saved";
    internal const string StillStarting = "starting";
    internal const string BadAnswer = "bad-answer";

    /// <summary>What became of answers that came under an id (<see cref="UserAnswer.Id"/>), beside the posts; null in memory.</summary>
    internal DeliveryStore? Given { get; set; }

    private static AnswerResult No(string reason, string message) => new(null, null, message, new { reason }, reason);
    private static AnswerResult Unfit(string? message) => new(null, null, message ?? "That answer does not fit the question", null, BadAnswer);

    /// <summary>
    /// Gives an answer, or says why not, one at a time. One that was given here before under the same id is answered as it was then; the id is saved in the
    /// commit that gives it. A refusal of an answer from another host is saved as well, unless it may be taken later (<see cref="NotSaved"/>,
    /// <see cref="StillStarting"/>).
    /// </summary>
    internal async Task<AnswerResult> AnswerAsync(UserAnswer a, CancellationToken ct)
    {
        await _answering.WaitAsync(ct);
        AnswerResult result;
        try
        {
            var store = a.Id is null ? null : Given;
            MailboxStore.Taken? taken = null;
            if (store is not null)
            {
                var (known, before) = store.OutcomeOf(a.Origin, a.Id!);
                if (known is null) return No(NotSaved, Surfaces.SurfaceRpcHandler.NotSavedMessage);
                if (known == true)
                    return before!.State == DeliveryStore.Delivered ? new("repeat", Store.Get(a.PostId))
                        : No(before.Reason ?? "refused", GivenWords(before.Reason));
                taken = DeliveryStore.TakenAs(a.Origin, a.Id!, a.Seq, new(DeliveryStore.Delivered));
            }
            (result, var saved) = await AnswerLockedAsync(a, taken, ct);
            if (taken is null) { }
            else if (result.Via is not null)
            {
                if (!saved && !store!.Remember(taken)) ServerLog.Log($"post.answer: {a.Id} was given, and its id could not be saved");
                if (a.Origin == Live) store!.Forget(Live, floor: 1);
            }
            else if (a.Origin != Live && result.Reason is not (NotSaved or StillStarting)
                     && !store!.Remember(DeliveryStore.TakenAs(a.Origin, a.Id!, a.Seq, new(DeliveryStore.Refused, result.Reason))))
                return No(NotSaved, Surfaces.SurfaceRpcHandler.NotSavedMessage);
        }
        finally
        {
            _answering.Release();
        }
        if (result.Via is not null) ServerLog.Log($"post.answer: {a.PostId} answered via {result.Via}");
        return result;
    }

    /// <summary>The refusal for an answer that came after the question had its own: the one a post that is closed gives.</summary>
    internal static AnswerResult AlreadyAnswered(Post? post) => (post is null ? null : Closed(post)) is { } closed
        ? new(null, null, closed.Message, closed.Data, closed.Reason)
        : new(null, null, "Already answered", new { reason = InboxRule.Answered, on = (string?)null }, InboxRule.Answered);

    private static string GivenWords(string? reason) => MessageRpcHandler.GivenReasons.GetValueOrDefault(reason ?? "", "It was not given");

    /// <returns>The result, and whether the answer's id was saved with it.</returns>
    private async Task<(AnswerResult Result, bool Saved)> AnswerLockedAsync(UserAnswer a, MailboxStore.Taken? taken, CancellationToken ct)
    {
        // Here, because an answer comes from a window, a button and another host alike.
        if (AnswerFiles.Forged(a.Values)) return (Unfit(AnswerFiles.ReservedMessage), false);
        if (a.Files.Count == 0) return await AnswerWithAsync(a, null, taken, ct);
        if (a.Partial) return (Unfit("A part of an answer carries no files"), false);
        if (Store.Get(a.PostId) is not { } post) return (No("not-found", "No such notice"), false);
        // A page's card may have been the live page when the file was attached.
        var questions = post.Surface is { } page ? AnswerFiles.PageKeys(post.From.ProcessId, page.Id, post, a.Values) : [AnswerFiles.PostKey(post.Id)];
        using var files = FileSource?.TakeForAnswer(a.Files, questions);
        if (files is null) return (No(AnswerFiles.GoneReason, AnswerFiles.GoneMessage), false);
        var result = await AnswerWithAsync(a, files, taken, ct);
        if (result.Result.Via is not null) files.Given();
        return result;
    }

    private async Task<(AnswerResult Result, bool Saved)> AnswerWithAsync(UserAnswer a, AnswerFiles.Taking? taking, MailboxStore.Taken? taken, CancellationToken ct)
    {
        var files = taking?.Files ?? [];
        if (a.Values is { } v && Utf8(v.GetRawText()) > Surfaces.SurfaceStore.MaxValuesBytes)
            return (new(null, null, "Values are too large", new { reason = "too-large", maxBytes = Surfaces.SurfaceStore.MaxValuesBytes }, "too-large"), false);
        if (Store.Get(a.PostId) is not { } post) return (No("not-found", "No such notice"), false);
        if (Closed(post, a.Seen) is { } closed) return (new(null, null, closed.Message, closed.Data, closed.Reason), false);
        if (a.HeldRound is { } heldRound && !post.StillAsks(heldRound)) return (No(Superseded, SupersededMessage), false);
        if (PostStore.IsOfItem(post))
            // Until the backlog is this daemon's, the item the answer is for may be another's to change.
            return (a.Starting || !Store.Settled() ? No(StillStarting, "This host's session server is still taking over its backlog") : AnswerARound(a, post, files, () => { }), false);
        AnswerResult PosterGone() => NobodyHears(post, a.Starting);
        if (!a.Starting) KeepIfEnded(post);
        // Not heard by whoever posted it when this read it: it may be the resumed agent's since.
        if (post.From.ProcessId is not { } poster || (!Store.Hears(post) && Store.Get(post.Id)?.From.ProcessId == poster)) return (PosterGone(), false);
#if STATEWALK_SEAMS
        StatewalkSeams.At("post.answer.addressed");
#endif

        AnswerResult Failed(AnswerDelivery.Result result, Post? standing) => result switch
        {
            AnswerDelivery.Result.Answered => AlreadyAnswered(standing),
            AnswerDelivery.Result.OwnerGone => PosterGone(),
            AnswerDelivery.Result.NotSaved => No(NotSaved, Surfaces.SurfaceRpcHandler.NotSavedMessage),
            AnswerDelivery.Result.Changed => Store.Get(post.Id) is { } now && Closed(now, post.UpdatedAt) is { } why
                ? new(null, null, why.Message, why.Data, why.Reason) : No(Superseded, SupersededMessage),
            _ => No("queue-full", "The terminal that asked is not taking answers right now"),
        };

        if (post.Round is not null) return (AnswerARound(a, post, files, () => Delivery.Answered?.Invoke(poster)), false);
        if (post.Surface is { } surface)
        {
            // A program decides what its own page shows and which actions it takes, so only the one on screen now is answered.
            if (a.Origin != Live && surface.Kind == "frame") return (No(OnlyLive, "A page that a program draws takes an answer only while its computer is connected"), false);
            if (a.ActionId is null || !AnswerDelivery.IsSurfaceEvent(surface, a.ActionId)) return (No("no-action", "No such action"), false);
            var (result, recorded) = Delivery.Deliver(poster, post.AnswerThread, a.ActionId, AnswerFiles.Into(a.Values, files), partial: a.Partial, postId: post.Id, taken: a.Partial ? null : taken, asked: post);
            return result == AnswerDelivery.Result.Delivered ? (new("event", recorded), !a.Partial && Store.Answers.IsDurable) : (Failed(result, recorded), false);
        }

        var (picked, clean, invalid) = PostAsks.Check(post, a.Choices, a.Text, files);
        if (invalid is not null) return (Unfit(invalid), false);
        PostAnswer Answer(string via) => new("answer", post.Ask is null ? [] : picked, clean, AnswerFiles.Into(null, files), via, DateTime.UtcNow);
        (AnswerDelivery.Result, Post?) Deliver(PostAnswer answer) => Delivery.Deliver(poster, post.AnswerThread, "answer",
            JsonSerializer.SerializeToElement(PostAsks.AnswerWire(post, answer), JsonRpcProtocol.SerializerOptions), answer, postId: post.Id, taken: taken, asked: post);
        if (post.Ask is not null)
        {
            var (result, recorded) = Deliver(Answer("event"));
            return result == AnswerDelivery.Result.Delivered ? (new("event", recorded), Store.Answers.IsDurable) : (Failed(result, recorded), false);
        }

        // Nobody is left to read a mailbox: it goes on to the work itself (AnswerHandoff), or to the agent that resumes the conversation first.
        if (Store.HandsOn(post))
        {
            var (result, recorded) = Deliver(Answer("event"));
            return result == AnswerDelivery.Result.Delivered ? (new("event", recorded), Store.Answers.IsDurable) : (Failed(result, recorded), false);
        }

        // A reply to a notice that asked with no question travels the options' path — queued as action
        // `answer` under the post's thread, recorded, and handed to a `notice.waitAction` — and is ALSO put
        // in the poster's mailbox, because a poster that asked in plain words is often not waiting on the
        // notice and reads its mailbox instead. The mailbox must take it: an answer the poster may never
        // hear is refused before anything is recorded. Its message id is the answer's, so that one which is given again after a crash
        // between the two is one message.
        var about = post.Title ?? post.Summary ?? "your notice";
        var delivered = false;
        var said = string.Join("\n\n", new[] { clean, AnswerFiles.Lines(files) }.Where(s => !string.IsNullOrEmpty(s)));
        var mailId = a.Id is null ? "r-" + Guid.NewGuid().ToString("N")[..16] : "a" + a.Id;
        while (MailReply is not null)
        {
            delivered = await MailReply(poster, ReplySenderName, $"Reply to your notice \"{about}\" ({post.Id}):\n{said}", mailId, ct);
            // Not taken because its agent was resumed meanwhile: the notice is the resumed one's now.
            if (delivered || Store.Get(post.Id)?.From.ProcessId is not { } now || now == poster) break;
            poster = now;
        }
        if (!delivered) return (a.Starting || !Store.Hears(Store.Get(post.Id) ?? post) ? PosterGone() : No("undelivered", "The reply could not be delivered to the terminal that asked"), false);
        // The agent has been told their paths, whether or not the answer is recorded below.
        taking?.Given();
        var reply = Answer("mailbox") with { MailId = mailId };
        var (queued, answered) = Deliver(reply);
        if (queued == AnswerDelivery.Result.Delivered) return (new("mailbox", answered), Store.Answers.IsDurable);
        // The mailbox has it already: a full event queue must not lose the record of what the user said. On a notice that
        // changed meanwhile it is not recorded, and the user is told: the new one still waits for them.
        answered = Store.RecordAnswer(post.Id, reply, post);
        if (answered is not null)
        {
            Delivery.Settle(poster, post.AnswerThread);
            Wake(answered);
        }
        else if (Store.Get(post.Id) is { State: Post.Open, Answer: null })
        {
            // Both may have one title: the agent is told which of them was answered.
            if (MailReply is not null)
                await MailReply(poster, ReplySenderName, $"Your notice {post.Id} changed while the reply above was on its way. It answers the earlier one:\n{Asked(post)}",
                    a.Id is null ? null : "c" + a.Id, ct);
            return (No(Superseded, MailedSupersededMessage), false);
        }
        return (new("mailbox", answered), false);
    }

    /// <summary>A round is checked and recorded by who asked it (<see cref="AnswerRound"/>); here it is only told what became of it.</summary>
    /// <param name="answered">Tells those who follow the asker that it was answered.</param>
    private static AnswerResult AnswerARound(UserAnswer a, Post post, IReadOnlyList<AnswerFile> files, Action answered)
    {
        if (a.Round?.Invoke(post, files) is not { } round) return No("not-a-question", "This does not take an answer");
        if (round.Recorded is null) return round.Reason is null ? Unfit(round.Error) : No(round.Reason, round.Error ?? "Not answered");
        try { answered(); }
        catch (Exception ex) { ServerLog.Log($"post.answer: answered observer failed ({ex.GetType().Name})"); }
        return new("protocol", round.Recorded);
    }

    /// <summary>What a notice said, short enough to quote.</summary>
    private static string Asked(Post post)
    {
        var said = string.Join("\n", new[] { post.Title, post.Summary, post.Body }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return said.Length <= 1000 ? said : said[..1000] + "...";
    }

    /// <summary>
    /// The refusal of an answer to <paramref name="post"/>, or of a press on it, that nobody would hear: not yet, while the
    /// terminal may still be taken over (<paramref name="starting"/>), or never.
    /// </summary>
    private AnswerResult NobodyHears(Post post, bool starting = false)
    {
        if (starting || !Store.Settled()) return No(StillStarting, "This host's session server is still taking over its terminals");
        // It is told here as the terminal's end tells it: one that was missed does not go on asking.
        var gone = Store.Get(post.Id)?.From.ProcessId is { } pid && !Store.IsLive(pid) ? pid : null;
        if (gone is not null) Delivery.OwnerGone(gone);
        // Whoever acted has seen it; reading one that took an answer tells the store that its terminal is gone.
        var told = Store.MarkRead([post.Id], null).Any(PostAsks.TakesAnswer);
        if (gone is not null && !told) Store.PosterGone(gone);
        return No(InboxRule.PosterGoneReason, PosterGoneMessage);
    }

    /// <summary>An end that was missed: what the agent of <paramref name="post"/> asked is kept from now on, before it is judged.</summary>
    private void KeepIfEnded(Post post)
    {
        if (post.From.ProcessId is { } ended && Store.Settled() && !Store.Hears(post)) Delivery.Ended?.Invoke(ended);
    }

    private const string PosterGoneMessage = "The terminal that asked has ended, so nobody can hear the answer";

    /// <summary>The <c>updatedAt</c> of the copy the user answered (<c>seen</c>), when the client sent it.</summary>
    private static DateTime? SeenOf(JsonRpcRequest request) =>
        request.GetStringParam("seen") is { Length: > 0 and <= 40 } s
        && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime() : null;

    internal const string Superseded = "superseded";
    internal const string SupersededMessage = "This question changed since you saw it. Read it again before answering";
    internal const string MailedSupersededMessage = "Your reply was delivered, but the notice changed meanwhile. Read it again: it still waits for an answer";

    /// <summary>
    /// Why a post no longer takes this answer, in words a client shows as the post's state rather than as an error —
    /// or null when it does. First answer wins: a second (from another window, the phone, a double tap) is told where
    /// the first was given (<see cref="PostResolved.On"/>). <paramref name="seen"/> is the version the user answered:
    /// a post re-posted in place since (same key, new question) is <c>superseded</c>, never answered blind.
    /// </summary>
    internal static (string Message, object Data, string Reason)? Closed(Post post, DateTime? seen = null)
    {
        static (string, object, string) Because(string reason, string message, string? on = null) => (message, new { reason, on }, reason);
        var on = post.Resolved?.On;
        if (post.Answer is not null)
            return Because("answered", $"Already answered {ClientKinds.Where(on)}", on);
        if (post.State == Post.Withdrawn)
            return Because("withdrawn", PostStore.IsOfItem(post) ? Backlog.BacklogPlanQuestions.StaleMessage : "The agent took this question back");
        if (post.State == Post.Dismissed || (post.Asks && post.DismissedAt is not null))
            return Because("dismissed", $"Already dismissed {ClientKinds.Where(on)}", on);
        if (post.Resolved is { } r && (post.Asks || InboxRule.IsToAnswer(post) || r.Reason == InboxRule.PosterGoneReason))
            return r.Reason switch
            {
                InboxRule.Answered => Because("answered", $"Already answered {(on is null ? "in its terminal" : ClientKinds.Where(on))}", on),
                InboxRule.PosterGoneReason => Because(InboxRule.PosterGoneReason, PosterGoneMessage),
                _ => Because("expired", "This no longer takes an answer"),
            };
        if (!PostAsks.TakesAnswer(post))
            return Because("not-a-question", "This does not take an answer");
        if (seen is { } s && post.UpdatedAt.ToUniversalTime() > s.AddMilliseconds(1))
            return Because(Superseded, SupersededMessage);
        return null;
    }
}
