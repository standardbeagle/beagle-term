using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// <c>post.answer {id, actionId?, values?, choices?, text?}</c> (and <c>notice.answer</c>) — the user answers a post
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
    /// <summary>The name a reply in the poster's mailbox is signed with.</summary>
    internal const string ReplySenderName = "user (notice reply)";

    /// <summary>Mails a terminal on the user's behalf: (process id, sender name, text) → whether it was delivered.</summary>
    internal Func<string, string, string, CancellationToken, Task<bool>>? MailReply { get; set; }

    /// <summary>
    /// The terminal begins waiting on the user (needs-input): (process id, the question's answer thread, what it waits
    /// for) → the call that ends the wait, with whether it was answered. Null when the process is not live. An answer,
    /// press, dismissal or withdrawal settles the thread's waits first (<see cref="AnswerDelivery.QuestionSettled"/>).
    /// </summary>
    internal Func<string, string, string, Action<bool>?>? WaitOnUser { get; set; }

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
        await AnswerAsync(client, request, post, request.GetStringParam("actionId"), request.GetParam("values"), choices,
            request.GetStringParam("text"), ct);
    }

    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, Post asked, string? actionId, JsonElement? values,
        IReadOnlyList<string> choices, string? text, CancellationToken ct)
    {
        if (values is { } v && Utf8(v.GetRawText()) > Surfaces.SurfaceStore.MaxValuesBytes)
        {
            await RefuseAsync(client, request, "Values are too large", new { reason = "too-large", maxBytes = Surfaces.SurfaceStore.MaxValuesBytes }, ct);
            return;
        }
        await _answering.WaitAsync(ct);
        Post? answered = null;
        string via;
        try
        {
            var post = Store.Get(asked.Id);
            if (post is null)
            {
                await RefuseAsync(client, request, "No such notice", new { reason = "not-found" }, ct);
                return;
            }
            if (Closed(post, SeenOf(request)) is { } closed)
            {
                await RefuseAsync(client, request, closed.Message, closed.Data, ct);
                return;
            }
            if (post.From.ProcessId is not { } poster || (post.Surface is null && !Reaches(post.Id, poster)))
            {
                await RefuseAsync(client, request, "The terminal that asked has ended, so nobody can hear the answer",
                    new { reason = "poster-gone" }, ct);
                return;
            }
#if STATEWALK_SEAMS
            StatewalkSeams.At("post.answer.addressed");
#endif

            if (post.Round is not null)
            {
                via = "protocol";
                if (AnswerRound is null)
                {
                    await RefuseAsync(client, request, "This does not take an answer", new { reason = "not-a-question" }, ct);
                    return;
                }
                var (recorded, error, reason) = AnswerRound(post, request);
                if (recorded is null)
                {
                    if (reason is null) await BadAsync(client, request, error ?? "That answer does not fit the question", ct);
                    else await RefuseAsync(client, request, error ?? "Not answered", new { reason }, ct);
                    return;
                }
                answered = recorded;
                try { Delivery.Answered?.Invoke(poster); }
                catch (Exception ex) { ServerLog.Log($"post.answer: answered observer failed ({ex.GetType().Name})"); }
            }
            else if (post.Surface is { } surface)
            {
                via = "event";
                if (actionId is null || !AnswerDelivery.IsSurfaceEvent(surface, actionId))
                {
                    await RefuseAsync(client, request, "No such action", new { reason = "no-action" }, ct);
                    return;
                }
                var (result, recorded) = Delivery.Deliver(poster, post.AnswerThread, actionId, values,
                    partial: request.GetParam("partial") is { ValueKind: JsonValueKind.True }, postId: post.Id);
                if (!await DeliveredAsync(client, request, result, ct)) return;
                answered = recorded;
            }
            else if (post.Ask is not null)
            {
                via = "event";
                var (picked, clean, invalid) = PostAsks.Check(post, choices, text);
                if (invalid is not null) { await BadAsync(client, request, invalid, ct); return; }
                var answer = new PostAnswer("answer", picked, clean, null, via, DateTime.UtcNow);
                var wire = JsonSerializer.SerializeToElement(PostAsks.AnswerWire(post, answer), JsonRpcProtocol.SerializerOptions);
                var (result, recorded) = Delivery.Deliver(poster, post.AnswerThread, "answer", wire, answer, postId: post.Id);
                if (!await DeliveredAsync(client, request, result, ct)) return;
                answered = recorded;
            }
            else
            {
                // A reply to a notice that asked with no question travels the options' path — queued as action
                // `answer` under the post's thread, recorded, and handed to a `notice.waitAction` — and is ALSO put
                // in the poster's mailbox, because a poster that asked in plain words is often not waiting on the
                // notice and reads its mailbox instead. The mailbox must take it: an answer the poster may never
                // hear is refused before anything is recorded.
                via = "mailbox";
                var (_, clean, invalid) = PostAsks.Check(post, choices, text);
                if (invalid is not null) { await BadAsync(client, request, invalid, ct); return; }
                var about = post.Title ?? post.Summary ?? "your notice";
                var delivered = false;
                while (MailReply is not null)
                {
                    delivered = await MailReply(poster, ReplySenderName, $"Reply to your notice \"{about}\" ({post.Id}):\n{clean}", ct);
                    // Not taken because its agent was resumed meanwhile: the notice is the resumed one's now.
                    if (delivered || Store.Get(post.Id)?.From.ProcessId is not { } now || now == poster) break;
                    poster = now;
                }
                if (!delivered)
                {
                    await RefuseAsync(client, request, "The reply could not be delivered to the terminal that asked",
                        new { reason = "undelivered" }, ct);
                    return;
                }
                var answer = new PostAnswer("answer", [], clean, null, via, DateTime.UtcNow);
                var wire = JsonSerializer.SerializeToElement(PostAsks.AnswerWire(post, answer), JsonRpcProtocol.SerializerOptions);
                var (result, recorded) = Delivery.Deliver(poster, post.AnswerThread, "answer", wire, answer, postId: post.Id);
                // The mailbox has it already: a full event queue must not lose the record of what the user said.
                answered = result == AnswerDelivery.Result.Delivered ? recorded : Store.RecordAnswer(post.Id, answer);
                if (result != AnswerDelivery.Result.Delivered && answered is not null)
                {
                    Delivery.Settle(poster, post.AnswerThread);
                    Wake(answered);
                }
            }
        }
        finally
        {
            _answering.Release();
        }
        ServerLog.Log($"post.answer: {asked.Id} answered via {via}");
        var reply = answered is null ? null : Store.Wire(answered, withHtml: false);
        await client.ReplyAsync(request, new { delivered = true, via, notice = reply, post = reply, archiveId = answered?.Id }, ct);
    }

    /// <summary>
    /// Whether an answer reaches the agent that asked: it runs, or it ended and can be resumed (the answer waits), or the
    /// post became the resumed one's since <paramref name="poster"/> was read.
    /// </summary>
    private bool Reaches(string postId, string poster) =>
        DescribeProcess(poster) is not null || Store.AwaitsResume(poster) || Store.Get(postId)?.From.ProcessId != poster;

    /// <summary>The <c>updatedAt</c> of the copy the user answered (<c>seen</c>), when the client sent it.</summary>
    private static DateTime? SeenOf(JsonRpcRequest request) =>
        request.GetStringParam("seen") is { Length: > 0 and <= 40 } s
        && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime() : null;

    /// <summary>
    /// Why a post no longer takes this answer, in words a client shows as the post's state rather than as an error —
    /// or null when it does. First answer wins: a second (from another window, the phone, a double tap) is told where
    /// the first was given (<see cref="PostResolved.On"/>). <paramref name="seen"/> is the version the user answered:
    /// a post re-posted in place since (same key, new question) is <c>superseded</c>, never answered blind.
    /// </summary>
    internal static (string Message, object Data)? Closed(Post post, DateTime? seen = null)
    {
        var on = post.Resolved?.On;
        if (post.Answer is not null)
            return ($"Already answered {ClientKinds.Where(on)}", new { reason = "answered", on });
        if (post.State == Post.Withdrawn)
            return ("The agent took this question back", new { reason = "withdrawn", on = (string?)null });
        if (post.State == Post.Dismissed || (post.Asks && post.DismissedAt is not null))
            return ($"Already dismissed {ClientKinds.Where(on)}", new { reason = "dismissed", on });
        if (post.Resolved is { } r && post.Asks)
            return r.Reason switch
            {
                InboxRule.Answered => ($"Already answered {(on is null ? "in its terminal" : ClientKinds.Where(on))}", new { reason = "answered", on }),
                InboxRule.PosterGoneReason => ("The terminal that asked has ended, so nobody can hear the answer", new { reason = "poster-gone", on = (string?)null }),
                _ => ("This no longer takes an answer", new { reason = "expired", on = (string?)null }),
            };
        if (!PostAsks.TakesAnswer(post))
            return ("This does not take an answer", new { reason = "not-a-question", on = (string?)null });
        if (seen is { } s && post.UpdatedAt.ToUniversalTime() > s.AddMilliseconds(1))
            return ("This question changed since you saw it. Read it again before answering", new { reason = "superseded", on = (string?)null });
        return null;
    }

    private static async Task<bool> DeliveredAsync(ServerClient client, JsonRpcRequest request, AnswerDelivery.Result result, CancellationToken ct)
    {
        switch (result)
        {
            case AnswerDelivery.Result.Delivered: return true;
            case AnswerDelivery.Result.OwnerGone:
                await RefuseAsync(client, request, "The terminal that asked has ended, so nobody can hear the answer", new { reason = "poster-gone" }, ct);
                return false;
            case AnswerDelivery.Result.NotSaved:
                await RefuseAsync(client, request, Surfaces.SurfaceRpcHandler.NotSavedMessage, new { reason = "not-saved" }, ct);
                return false;
            default:
                await RefuseAsync(client, request, "The terminal that asked is not taking answers right now", new { reason = "queue-full" }, ct);
                return false;
        }
    }
}
