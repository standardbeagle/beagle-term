using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The asker hears every answer (docs/features/process-messaging.md, "Answers reach the asker"). An answer, press or
/// dismissal is queued for a wait (<c>notice_wait</c>, <c>surface_wait_event</c>) and kept on disk until one takes it
/// (<see cref="UnheardAnswers"/>); a question posted without a wait was answered into that queue and nobody ever looked.
/// So each act is ALSO a message in the asker's mailbox, which the plugin's hooks, <c>message_read</c> and the idle ping
/// already bring to an agent, busy or not. There is one record: the message names the act
/// (<see cref="ProcessMailboxes.AnswerRef"/>), reading it is hearing the act, and a wait that takes the act takes the
/// message back. What it says is the daemon's; masked values are never in it, so an act with one also stays for a wait
/// once its message was read (<see cref="SurfaceStore.ReadInMailbox"/>).
/// </summary>
internal static class AnswerMail
{
    /// <summary>What a poster that asked is told about where the answer goes (<c>notice.post</c>'s <c>answerComes</c>).</summary>
    internal const string ComesHint = "If you do not wait for it (notice_wait), the answer comes to your mailbox, from \"user (answer)\".";

    /// <summary>The name a message about the user's own act is signed with.</summary>
    internal const string SenderName = "user (answer)";

    /// <summary>The message's id: one per act, so an act told twice (a restart, a live upgrade) is one message.</summary>
    internal static string IdOf(string eventId) => IdPrefix + eventId;

    internal const string IdPrefix = "a-";

    /// <summary>Whether this act gets a message: a reply to a notice that asked without options is mailed already, as itself.</summary>
    internal static bool Mails(Post? post) => post?.Answer?.Via != "mailbox";

    /// <summary>The message: what was asked, what the user did, when, and whether the question still stands as it was.</summary>
    /// <param name="shown">The surface the act was on: while it keeps this press, the words of its button and the one it replaced.</param>
    internal static string Text(Post? post, SurfaceEvent e, DateTime now, SurfaceRecord? shown = null)
    {
        var b = new StringBuilder("[beagleterm] ");
        var asked = post is null ? $"your panel \"{Short(e.SurfaceId, 120)}\"" : $"\"{Short(post.Title ?? post.Summary ?? "your notice", 120)}\" ({post.Id})";
        var masked = e.Masked ?? e.Withheld;
        // A post keeps no masked value, so notice_wait has none: only the act's own wait returns it.
        var wait = post is null || masked is { Count: > 0 } ? $"`bctl surface wait {e.SurfaceId}`" : $"notice_wait {{id: \"{post.Round?.RoundId ?? post.Id}\"}}";
        if (post?.Round is not null) asked = $"\"{Short(post.Title ?? "your question", 120)}\" ({post.Round.RoundId})";
        switch (e.Type)
        {
            // No question stood in that thread: a plain panel was closed. Said as a question dismissed without an answer, and
            // without its name, it read as the answer to whatever the agent had really asked.
            case "dismissed" when post is null:
                b.Append($"The user closed {asked}{Ago(e.At, now)}. Only that panel: a question of yours that waits still does.");
                break;
            // Its card stayed up after the answer, and is put away now.
            case "dismissed" when post?.State == Post.Answered:
                b.Append($"The user closed {asked}{Ago(e.At, now)}, which they had answered. Nothing about that answer changed.");
                break;
            case "dismissed":
                b.Append($"The user dismissed {asked} without answering it{Ago(e.At, now)}. Do not wait for an answer.");
                break;
            case "action" when post?.Round is { Questions: { Count: > 0 } questions } && e.Values is { ValueKind: JsonValueKind.Object } round:
                b.Append($"The user answered {asked}{Ago(e.At, now)}:");
                foreach (var q in questions)
                {
                    if (!round.TryGetProperty(q.Id, out var g) || g.ValueKind != JsonValueKind.Object) continue;
                    var picked = g.TryGetProperty("choices", out var chosen) && chosen.ValueKind == JsonValueKind.Array
                        ? chosen.EnumerateArray().Select(x => x.GetString() ?? "").Select(id => q.Options.FirstOrDefault(o => o.Id == id)?.Label ?? id).ToList() : [];
                    var wrote = g.TryGetProperty("text", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                    b.Append($"\n- {Short(q.Prompt ?? q.Id, 120)} ({q.Id}): ");
                    b.Append(picked.Count > 0 ? string.Join(", ", picked.Select(l => $"\"{Short(l, 80)}\"")) : "no choice");
                    if (wrote is { Length: > 0 }) b.Append(" — ").Append(Short(wrote, ProgramQuestion.QuestionRound.MaxAnswerTextChars));   // whole: the paths of its files are at the end
                }
                break;
            // A notice's answer: the act carries it as the wait returns it (PostAsks.AnswerWire), so it is told the same
            // after the card was asked again and lost its answer.
            case "action" when e.ActionId == "answer" && e.Values is { ValueKind: JsonValueKind.Object } given
                               && given.TryGetProperty("choices", out var ids) && ids.ValueKind == JsonValueKind.Array:
                b.Append($"The user answered {asked}{Ago(e.At, now)}:");
                var choices = ids.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                var labels = given.TryGetProperty("labels", out var ls) && ls.ValueKind == JsonValueKind.Array
                    ? ls.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : choices;
                if (choices.Count > 0) b.Append($" chose {string.Join(", ", labels.Select(l => $"\"{Short(l, 80)}\""))} ({string.Join(", ", choices)})");
                var text = given.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
                if (text is { Length: > 0 }) b.Append(choices.Count > 0 ? " and wrote:\n" : " they wrote:\n").Append(Short(text, 4000));
                else if (choices.Count == 0 && FilesOf(post, e).Count == 0) b.Append(" without choosing or writing anything");
                break;
            case "action":
                var press = shown?.Chosen is { } kept && kept.EventId == e.EventId ? kept : null;
                var label = post?.Answer?.Label ?? (post is null ? press?.Label : AnswerDelivery.LabelOf(post, e.ActionId));
                var before = press?.Before is { } was && was != e.ActionId ? was : null;
                b.Append($"The user {(before is null ? "answered" : "changed their answer on")} {asked}{Ago(e.At, now)}: {(label is null ? $"action {e.ActionId}" : $"\"{Short(label, 80)}\" ({e.ActionId})")}{(before is null ? "" : $", not {(press?.BeforeLabel is { } words ? $"\"{Short(words, 80)}\" ({before})" : before)} any more")}.");
                if (e.Values is { ValueKind: JsonValueKind.Object } v && v.EnumerateObject().Any(p => p.Name != AnswerFiles.ValuesKey))
                    b.Append($" It carries values: read them with {wait}.");
                break;
            // Errands (PostStore.ErrandEnded).
            case PostStore.ErrandDoneReason:
                b.Append($"Done: {asked}{Ago(e.At, now)}. The user did what you waited for.");
                break;
            case PostErrand.Failed:
                b.Append($"{asked} failed{Ago(e.At, now)}{(post?.Errand is { State: PostErrand.Failed, Said: { } said } ? $": {Short(said, 200)}" : "")}. It was not done.");
                break;
            case PostErrand.RanOut:
                b.Append($"The time for {asked} ran out{Ago(e.At, now)}. It was not done.");
                break;
            default:
                b.Append($"The user acted on {asked}{Ago(e.At, now)} ({e.Type}): read it with {wait}.");
                break;
        }
        if (e.Type == "action" && FilesOf(post, e) is { Count: > 0 } files) b.Append('\n').Append(AnswerFiles.Lines(files));
        if (masked is { Count: > 0 })
            b.Append($"\nMasked fields ({string.Join(", ", masked.Select(m => Short(m, 40)))}) are not in this message: read them with {wait} within an hour, while this terminal runs.");
        if (post is null) return b.ToString();
        if (post.State == Post.Withdrawn) b.Append("\nYou took that card back since: do not act on it without checking it still applies.");
        else if (post.Errand is not null)
        {
            if (PostStore.ErrandWaits(post)) b.Append("\nAnother was posted under the same key since, and still waits.");
        }
        else if (e.Type != "dismissed" && post.Round is null && post.Answer is null && post.Pressed is null)
            b.Append("\nThat card was asked again since (same key) and is open: this answers the earlier one.");
        return b.ToString();
    }

    /// <summary>A message too long for a mailbox says that it was cut, and what has the whole answer.</summary>
    internal static string Cut(string text, Post? post, SurfaceEvent e, int max)
    {
        if (text.Length <= max) return text;
        var rest = $"\n[Cut here. The whole answer: {(post is null ? $"`bctl surface wait {e.SurfaceId}`" : $"notice_wait {{id: \"{post.Round?.RoundId ?? post.Id}\"}}")}]";
        return text[..(max - rest.Length)] + rest;
    }

    /// <summary>
    /// The files on an act: a surface's values hold them, a notice's answer has them inside its own (<see cref="PostAsks.AnswerWire"/>).
    /// Inside only there, where the daemon wrote it: what a page sends can hold anything at that place.
    /// </summary>
    private static IReadOnlyList<AnswerFile> FilesOf(Post? post, SurfaceEvent e) =>
        AnswerFiles.In(e.Values) is { Count: > 0 } files ? files
        : post is not null && e.SurfaceId == PostAsks.ThreadOf(post.Id) && e.Values is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty("values", out var inner) ? AnswerFiles.In(inner) : [];

    private static string Ago(DateTime at, DateTime now)
    {
        var d = now - at;
        if (d < TimeSpan.FromMinutes(2)) return "";
        var said = d.TotalDays >= 2 ? $"{(int)d.TotalDays} days" : d.TotalHours >= 2 ? $"{(int)d.TotalHours} h" : $"{(int)d.TotalMinutes} min";
        return $" {said} ago ({at:yyyy-MM-dd HH:mm} UTC)";
    }

    private static string Short(string s, int max)
    {
        var one = s.ReplaceLineEndings(" ");
        return one.Length <= max ? one : one[..(max - 1)] + "…";
    }
}
