using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The ONE rule for answering a post in place (<c>post.answer</c>, and the <c>notice.answer</c> /
/// <c>surface.action</c> wrappers over it): which posts take an answer, what a valid answer is, and where it goes. The window renders what the wire says (<c>question</c>,
/// <c>replyable</c>, <c>answer</c>) and sends the user's choice; it decides none of this.
///
/// <list type="bullet">
/// <item>A notice with a <see cref="PostAsk"/> is answered with choices and/or text that fit it.
/// The answer is queued for the poster as a surface event (<c>surface.waitEvent</c> with
/// the post's thread (<see cref="Post.AnswerThread"/>), or <c>notice.waitAction</c>), then recorded and the notice resolved
/// <c>answered</c>.</item>
/// <item>A notice with no question that is plainly asking (<see cref="IsReplyable"/>) takes a free-text
/// reply, which goes to the poster's mailbox, as any message to an agent does.</item>
/// </list>
/// Both reach only the terminal that posted the notice, and only while it lives; a notice is answered once.
/// </summary>
internal static partial class PostAsks
{
    internal const int MaxOptions = 8;
    internal const int MaxOptionIdChars = 64;
    internal const int MaxLabelChars = 80;
    internal const int MaxDetailChars = 300;
    /// <summary>One option's preview (HTML or markdown): room for a mockup, eight of them per question at most.</summary>
    internal const int MaxPreviewChars = 16 * 1024;
    internal const int MaxTextChars = 4000;

    /// <summary>The thread of a post that did not come from a surface: the surface id its answer is queued under.</summary>
    internal static string ThreadOf(string postId) => ThreadPrefix + postId;
    private const string ThreadPrefix = "notice:";

    /// <summary>The post a thread of <see cref="ThreadOf"/> belongs to; null for a surface's or an ask's own.</summary>
    internal static string? IdOfThread(string thread) =>
        thread.StartsWith(ThreadPrefix, StringComparison.Ordinal) ? thread[ThreadPrefix.Length..] : null;

    [GeneratedRegex("^[A-Za-z0-9_.-]+$")]
    private static partial Regex OptionIdPattern();

    private static bool IsLine(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl);

    /// <summary>
    /// A question from <c>notice.post</c>'s <c>question</c>: null when absent (<paramref name="error"/> null) or
    /// invalid (<paramref name="error"/> says why).
    /// </summary>
    internal static PostAsk? Parse(JsonElement? raw, out string? error)
    {
        error = null;
        if (raw is null || raw.Value.ValueKind == JsonValueKind.Null) return null;
        var q = raw.Value;
        if (q.ValueKind != JsonValueKind.Object) { error = "question is {options, recommended, multiple, freeText, files}"; return null; }
        var options = new List<PostOption>();
        if (q.TryGetProperty("options", out var opts) && opts.ValueKind != JsonValueKind.Null)
        {
            if (opts.ValueKind != JsonValueKind.Array || opts.GetArrayLength() > MaxOptions)
            { error = $"question.options: up to {MaxOptions} of {{id, label, detail, preview, previewMarkdown}}"; return null; }
            foreach (var o in opts.EnumerateArray())
            {
                if (o.ValueKind != JsonValueKind.Object) { error = "question.options: each is {id, label, detail, preview, previewMarkdown}"; return null; }
                string? S(string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var id = S("id");
                var label = S("label");
                var detail = S("detail");
                var preview = S("preview");
                var previewMarkdown = S("previewMarkdown");
                if (id is not { Length: > 0 and <= MaxOptionIdChars } || !OptionIdPattern().IsMatch(id))
                { error = $"question option id: 1-{MaxOptionIdChars} of A-Z a-z 0-9 _ . -"; return null; }
                if (!IsLine(label, MaxLabelChars)) { error = $"question option {id}: label is 1-{MaxLabelChars} characters, one line"; return null; }
                if (detail is not null && (detail.Length > MaxDetailChars || detail.Contains('\0')))
                { error = $"question option {id}: detail is at most {MaxDetailChars} characters"; return null; }
                if (preview is not null && (preview.Length > MaxPreviewChars || preview.Contains('\0')))
                { error = $"question option {id}: preview is at most {MaxPreviewChars} characters of HTML"; return null; }
                if (previewMarkdown is not null && (previewMarkdown.Length > MaxPreviewChars || previewMarkdown.Contains('\0')))
                { error = $"question option {id}: previewMarkdown is at most {MaxPreviewChars} characters"; return null; }
                if (options.Any(x => x.Id == id)) { error = $"question option id {id} is used twice"; return null; }
                options.Add(new PostOption(id, label!.Trim(), string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                    string.IsNullOrWhiteSpace(preview) ? null : preview,
                    string.IsNullOrWhiteSpace(previewMarkdown) ? null : previewMarkdown));
            }
        }
        var multiple = q.TryGetProperty("multiple", out var m) && m.ValueKind == JsonValueKind.True;
        // Every question takes the user's own words, with or without an option: only an asker that says it has no use for
        // them (freeText: false) gets options alone.
        var freeText = !q.TryGetProperty("freeText", out var f) || f.ValueKind != JsonValueKind.False;
        var files = FileKinds.Parse(q, out error);
        if (error is not null) return null;
        if (options.Count == 0 && !freeText && files is null) { error = "A question needs options, freeText or files"; return null; }
        if (multiple && options.Count < 2) { error = "question.multiple needs two options or more"; return null; }
        var recommended = new List<string>();
        if (q.TryGetProperty("recommended", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            IEnumerable<JsonElement> ids = r.ValueKind == JsonValueKind.Array ? r.EnumerateArray() : [r];
            foreach (var el in ids)
            {
                if (el.ValueKind != JsonValueKind.String || el.GetString() is not { } id || options.All(o => o.Id != id))
                { error = "question.recommended names an option id (a list of them when multiple)"; return null; }
                if (!recommended.Contains(id)) recommended.Add(id);
            }
            if (!multiple && recommended.Count > 1) { error = "question.recommended: one option unless multiple"; return null; }
        }
        return new PostAsk(options, recommended, multiple, freeText, files);
    }

    /// <summary>
    /// Whether a notice with no question still takes a free-text reply in place: it is plainly asking the user
    /// something (kind <c>action</c>, or its title, summary or body ends on a question mark), it is still open,
    /// and a terminal posted it — the daemon's own notices (<see cref="PostRpcHandler.ReservedPrefix"/>) are
    /// answered only by their buttons.
    /// </summary>
    internal static bool IsReplyable(Post n)
    {
        if (n.Answer is not null || n.Resolved is not null || n.State != Post.Open) return false;
        return TookReply(n);
    }

    /// <summary><see cref="IsReplyable"/> of what the notice is, whatever became of it since.</summary>
    internal static bool TookReply(Post n)
    {
        if (n.Asks || n.Errand is not null) return false;
        if (n.From.ProcessId is null) return false;
        if (n.Key?.StartsWith(PostRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true) return false;
        if (n.Category?.StartsWith(PostRpcHandler.ReservedPrefix, StringComparison.Ordinal) == true) return false;
        return n.Kind == "action" || AsksPlainly(n);
    }

    /// <summary>Whether a notice asks in plain words: its title, its summary or the last line of its body ends on a question mark.</summary>
    internal static bool AsksPlainly(Post n) => EndsAsking(n.Title) || EndsAsking(n.Summary) || EndsAsking(LastLine(n.Body));

    /// <summary>Whether a notice can be answered now: an unanswered question, or a replyable notice.</summary>
    internal static bool TakesAnswer(Post n) =>
        n.Asks ? n.State == Post.Open && n.Answer is null && n.Resolved is null : IsReplyable(n);

    private static bool EndsAsking(string? s) => s?.TrimEnd() is { Length: > 0 } t && (t.EndsWith('?') || t.EndsWith('？'));

    private static string? LastLine(string? body)
    {
        if (body is null) return null;
        var lines = body.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(lines[i])) return lines[i];
        return null;
    }

    /// <summary>
    /// Checks an answer against the notice: the choices it may name and how many, the text it may carry.
    /// A file is an answer by itself (<paramref name="files"/>), also to a question that takes no text.
    /// Returns the cleaned answer's parts, or an error saying what is wrong.
    /// </summary>
    internal static (IReadOnlyList<string> Choices, string? Text, string? Error) Check(Post n, IReadOnlyList<string> choices, string? text, IReadOnlyList<AnswerFile> files)
    {
        var clean = text?.Trim();
        if (clean is { Length: 0 }) clean = null;
        if (clean is not null && (clean.Length > MaxTextChars || clean.Contains('\0')))
            return ([], null, $"The answer is at most {MaxTextChars} characters");
        if (n.Ask is not { } q)
        {
            if (choices.Count > 0) return ([], null, "This notice has no options to choose");
            return clean is null && files.Count == 0 ? ([], null, "Write a reply") : ([], clean, null);
        }
        var distinct = choices.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Any(c => q.Options.All(o => o.Id != c))) return ([], null, "That is not one of the question's options");
        if (!q.Multiple && distinct.Count > 1) return ([], null, "Choose one option");
        if (clean is not null && !q.FreeText)
            return ([], null, q.Options.Count == 0 ? "This question takes a file, not text" : "This question takes one of its options, not text");
        if (q.Files is { } kinds && files.FirstOrDefault(f => !FileKinds.Fit(kinds, f.Name, f.Type)) is { } other)
            return ([], null, $"This question takes {string.Join(", ", kinds)}, not {other.Name}. Remove that file");
        if (distinct.Count == 0 && clean is null && files.Count == 0)
            return ([], null, q.Options.Count > 0 ? "Choose an option" : q.FreeText ? "Write an answer" : "Attach a file");
        return (distinct, clean, null);
    }

    /// <summary>What the poster receives as the event's values (and <c>notice.waitAction</c> returns as <c>answer</c>).</summary>
    internal static object AnswerWire(Post n, PostAnswer a) => new
    {
        noticeId = n.Id,
        postId = n.Id,
        actionId = a.ActionId,
        values = a.Values,
        choice = a.Choices.Count == 1 && n.Ask is { Multiple: false } ? a.Choices[0] : null,
        choices = a.Choices,
        labels = a.Choices.Select(c => n.Ask?.Options.FirstOrDefault(o => o.Id == c)?.Label ?? c).ToArray(),
        text = a.Text,
        // Where the files the user attached are, on this host.
        files = AnswerFiles.In(a.Values) is { Count: > 0 } files
            ? files.Select(f => new { path = f.Path, name = f.Name, size = f.Size, type = f.Type, question = f.Question }).ToArray() : null,
        via = a.Via,
        at = a.At,
        // The surface action's label when it was one ("Request changes").
        label = a.Label,
        // The terminal that asked ended before it heard it.
        neverHeard = a.NeverHeard,
    };

    internal static object QuestionWire(PostAsk q) => new
    {
        options = q.Options.Select(o => new { id = o.Id, label = o.Label, detail = o.Detail, preview = o.Preview, previewMarkdown = o.PreviewMarkdown }).ToArray(),
        recommended = q.Recommended,
        multiple = q.Multiple,
        freeText = q.FreeText,
        files = q.Files,
    };
}
