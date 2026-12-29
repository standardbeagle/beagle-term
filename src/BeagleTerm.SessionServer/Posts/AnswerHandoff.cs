using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>The work a question was asked for: the backlog item its terminal ran, and that item's task in the tracker it came from.</summary>
internal sealed record PostWork(string ItemId, string? Task = null);

/// <summary>The backlog item that carries the answer on, since nobody was left in the terminal that asked. Its title is as it was then.</summary>
internal sealed record PostHanded(string ItemId, string Title, DateTime At);

/// <summary>One answer as a backlog item carries it (<see cref="Backlog.BacklogItem.UserAnswers"/>).</summary>
/// <param name="EventId">The user's act: it is carried once, by one item.</param>
/// <param name="Asker">The process that asked.</param>
/// <param name="Text">The question and the answer, word for word.</param>
/// <param name="At">When the item took it. An agent that began before then has to be told.</param>
internal sealed record CarriedAnswer(string EventId, string PostId, string Asker, string Text, DateTime At = default);

/// <summary>What <paramref name="Asker"/> was answered and never heard, for one piece of work.</summary>
/// <param name="ItemId">The item the asker ran; null: none is known.</param>
/// <param name="Prompt">The task of a new item, when there is none to go on with; the answers follow it.</param>
internal sealed record AnswersToCarry(string Asker, string? ItemId, string Project, string ProjectName, string Title, string Prompt,
    IReadOnlyList<CarriedAnswer> Answers);

/// <param name="Process">The item's agent, when it began without the answer: it is told, and has it once it has read that.</param>
internal sealed record AnswerCarrier(PostHanded To, string? Process);

/// <summary>
/// An answer belongs to the work it was asked for, not to the terminal. When the agent that asked has ended and nobody resumed its
/// conversation, the answer goes on to its backlog item, which is started again with it, or to a new one in the question's project
/// (docs/features/process-messaging.md, "An answer nobody is left to hear"; tests/Statewalk/models/answer-handoff.kdl).
/// <para>
/// Once: the item has the answer first, by the id of the user's act; then the post says so and the copy kept for the asker
/// goes, in one transaction. A daemon that ends between the two finds the act on the item and only does the rest, whoever holds the
/// conversation by then. Called from one pass at a time (<see cref="ConversationFollow"/>), which also does not run while another
/// daemon may have the terminals.
/// </para>
/// </summary>
internal sealed class AnswerHandoff(AnswerDelivery delivery, ProcessMailboxes mail)
{
    /// <summary>
    /// How long what was answered before the asker ended waits for somebody to resume the conversation: a computer that starts again
    /// brings its terminals back one by one. What is answered after the end is handed on at once.
    /// </summary>
    internal static readonly TimeSpan ResumeWithin = TimeSpan.FromMinutes(10);

    /// <summary>The most of one question that is quoted; the answer is never cut.</summary>
    internal const int MaxQuestionChars = 4000;

    /// <summary>The most of all answers together that is said in a message or a command: Windows takes 32 K characters of one.</summary>
    internal const int MaxNoteChars = 12_000;

    internal enum Result { Done, Waits, NotNow }

    /// <summary>Puts the answers on an item, on disk; null: not now.</summary>
    internal required Func<AnswersToCarry, AnswerCarrier?> Carry { get; init; }

    /// <summary>The items that have some of these acts already, by act; null: it cannot be said now.</summary>
    internal required Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, AnswerCarrier>?> CarriersOf { get; init; }

    /// <summary>Tells a running agent, in its mailbox: (process, the message's id, its text). Again with the same id changes nothing.</summary>
    internal required Action<string, string, string> Tell { get; init; }

    /// <summary>Whether an answer to this post will be handed on: its agent has ended, and it is known where its work belongs.</summary>
    internal bool Takes(Post post) =>
        post is { OfAgent: true, From.ProcessId: { } asker } && !delivery.IsLive(asker) && delivery.AwaitsResume(asker) && ProjectOf(post, post.Cwd) is not null;

    /// <summary>What the user answered or pressed for <paramref name="asker"/> and it has not heard; null when that cannot be read now.</summary>
    internal IReadOnlyList<SurfaceEvent>? Unheard(string asker)
    {
        if (!delivery.Posts.Answers.IsDurable) return [];
        if (delivery.Posts.Answers.Read(asker) is not { } acts) return null;
        // Pieces of an answer (a sketch, a recording) are for the program that asked to put together, and an item can't carry them: that answer waits for a resume.
        var inPieces = acts.Where(e => e.Partial).Select(e => e.SurfaceId).ToHashSet(StringComparer.Ordinal);
        return [.. acts.Where(e => e.Type == "action" && e.HandsOn && !inPieces.Contains(e.SurfaceId) && delivery.Surfaces.Owes(asker, e.EventId) && !WasRead(asker, e))];
    }

    /// <summary>A reply to a notice in plain words is a message of its own: read there, it was heard.</summary>
    private bool WasRead(string asker, SurfaceEvent e) =>
        delivery.PostOf(asker, e)?.Answer is { Via: "mailbox" } reply && (reply.MailId is null || !mail.Holds(reply.MailId));

    /// <summary>
    /// Hands on what <paramref name="asker"/>, which has ended, was answered.
    /// </summary>
    /// <param name="cwd">Where it ran.</param>
    /// <param name="resumed">Somebody runs its conversation and gets what waits: only what an item has already is brought to its end.</param>
    /// <param name="due">Whether an act has waited long enough for somebody to resume the conversation.</param>
    internal Result Pass(string asker, string? cwd, bool resumed, Func<SurfaceEvent, bool> due)
    {
        if (Unheard(asker) is not { } acts) return Result.NotNow;
        if (acts.Count == 0) return Result.Done;
        if (CarriersOf([.. acts.Select(e => e.EventId)]) is not { } carried) return Result.NotNow;
        var result = Result.Done;
        void Worse(Result r) => result = r > result ? r : result;
        // What an item's agent was told and ended without reading: the item takes it once more.
        var unread = new List<SurfaceEvent>();
        foreach (var by in acts.Where(e => carried.ContainsKey(e.EventId)).GroupBy(e => carried[e.EventId].To.ItemId))
            Worse(Finish(asker, [.. by], carried[by.First().EventId], unread));

        var given = resumed ? [] : acts.Where(e => !carried.ContainsKey(e.EventId)).ToList();
        if (given.Any(e => !due(e))) Worse(Result.Waits);
        var asked = new List<(SurfaceEvent Act, Post Post)>();
        foreach (var act in given.Where(due).Concat(unread))
        {
            if (delivery.PostOf(asker, act) is not { } post) ServerLog.Log($"answer handoff: {act.EventId} for {asker}, which has ended, stays there: its question is not kept any more");
            else if (ProjectOf(post, cwd) is not null) asked.Add((act, post));
        }
        foreach (var work in asked.GroupBy(a => (a.Post.Work?.ItemId, ProjectOf(a.Post, cwd)!.Value.Key)))
        {
            var (first, answers) = (work.First().Post, work.ToList());
            var (project, name) = ProjectOf(first, cwd)!.Value;
            var carrier = Carry(new(asker, first.Work?.ItemId, project, name, "Answered: " + TitleOf(first), PromptOf(first, cwd),
                [.. answers.Select(a => Carried(asker, a.Post, a.Act))]));
            var late = new List<SurfaceEvent>();
            Worse(carrier is null ? Result.NotNow : Finish(asker, answers.ConvertAll(a => a.Act), carrier, late));
            if (late.Count > 0) Worse(Result.NotNow);
        }
        return result;
    }

    /// <summary>What an agent at work is told goes under this and the id of the act: it is told once.</summary>
    internal const string TellPrefix = "handed-";

    /// <summary>
    /// The item has these acts. An agent of it that began without them has to have read them first; one that ended without puts them in
    /// <paramref name="unread"/>, and nobody else finds them in its mailbox.
    /// </summary>
    private Result Finish(string asker, IReadOnlyList<SurfaceEvent> acts, AnswerCarrier carrier, List<SurfaceEvent> unread)
    {
        var result = Result.Done;
        var over = new List<(SurfaceEvent Act, Post? Post)>();
        foreach (var act in acts)
        {
            var (post, message) = (delivery.PostOf(asker, act), TellPrefix + act.EventId);
            if (post is null || carrier.Process is not { } agent || HasRead(message, agent))
            {
                if (carrier.Process is null) mail.Withdraw(message);
                over.Add((act, post));
            }
            else if (delivery.IsLive(agent))
            {
                Tell(agent, message, NoteOf([Carried(asker, post, act)], carrier.To.ItemId));
                result = Result.NotNow;
            }
            else
            {
                mail.Withdraw(message);
                unread.Add(act);
            }
        }
        if (over.Count == 0) return result;
        // One that was asked again since is another question, which still waits.
        var answered = over.Where(p => p.Post is not null && (p.Post.Answer is not null || p.Post.Pressed is not null)).Select(p => p.Post!).DistinctBy(p => p.Id).ToList();
        if (!delivery.Surfaces.HandOn(asker, [.. over.Select(o => o.Act.EventId)], delivery.Posts, [.. answered.Select(p => p.Id)], carrier.To)) return Result.NotNow;
        foreach (var reply in answered.Select(p => p.Answer?.MailId).OfType<string>()) mail.Withdraw(reply);
        ServerLog.Log($"answer handoff: {over.Count} answer(s) for {asker}, which has ended, went on to backlog item {carrier.To.ItemId}");
        return result;
    }

    /// <summary>By the agent, or by whoever resumed its conversation.</summary>
    private bool HasRead(string message, string agent) =>
        mail.StateOf(message, agent) == ProcessMailboxes.Read || mail.Receipts(message)?.Any(r => r.State == ProcessMailboxes.Read) == true;

    private static CarriedAnswer Carried(string asker, Post post, SurfaceEvent act) => new(act.EventId, post.Id, asker, Quote(post, act));

    private (string Key, string Name)? ProjectOf(Post post, string? cwd)
    {
        if (IsProject(post.ProjectKey)) return (post.ProjectKey, post.ProjectName);
        var here = delivery.ProjectOf(post.Cwd ?? cwd, cwd);
        return IsProject(here.Key) ? here : null;
    }

    private static bool IsProject(string key) => key is not (AnswerDelivery.UnfiledKey or Post.HostProjectKey);

    private static string TitleOf(Post p) => p.Title ?? p.Summary ?? "a question";

    // ---- what the next agent reads -------------------------------------------------------------------

    private const string OnlyThat = "An answer approves only what its question asked. For anything beyond that, ask again.";

    /// <summary>What an agent is told that goes on with a task whose questions were answered, after the task itself.</summary>
    /// <remarks>None is cut: one there is no room for in a command is named, with how to read it.</remarks>
    internal static string NoteOf(IReadOnlyList<CarriedAnswer> answers, string itemId)
    {
        var b = new StringBuilder("An earlier agent on this task asked the user, and ended before it heard the answer. The question and the answer, word for word:");
        var room = MaxNoteChars;
        foreach (var a in answers)
        {
            var fits = a.Text.Length <= room;
            if (fits) room -= a.Text.Length;
            b.Append("\n\n").Append(fits ? a.Text : $"The answer to {a.PostId} is too long to stand here. Read it before you begin, under \"answers\" in: bctl backlog show {itemId} --json");
        }
        return b.Append("\n\n").Append(OnlyThat).Append(" First look at what is done already, then go on from the answer.").ToString();
    }

    private static string PromptOf(Post first, string? cwd)
    {
        var b = new StringBuilder($"An agent asked the user \"{TitleOf(first)}\", and ended before it heard the answer. Go on with its work from there. The question and the answer follow.");
        if (first.Work?.Task is { } task) b.Append($"\n\nIt worked on the task {task}, which is no longer in the backlog here.");
        if ((first.Cwd ?? cwd) is { } folder) b.Append($"\n\nIt worked in {folder}. Look there first at what is done already; that folder may be gone, or hold work that is not on main.");
        return Clean(b.ToString());
    }

    /// <summary>The question as it was put, and what the user said to it.</summary>
    internal static string Quote(Post post, SurfaceEvent act)
    {
        // Asked again under its key since: the words of the question that was answered are gone.
        var again = post.Answer is null && post.Pressed is null;
        var b = new StringBuilder($"QUESTION ({post.Id}{(post.From.Name is { } by ? $", asked by {by}" : "")}, {Utc(post.PostedAt ?? post.CreatedAt)}):\n");
        b.Append(Cut(again ? $"{TitleOf(post)}\n(It was asked again since, maybe in other words, and that one still waits. This answers the earlier one.)" : QuestionOf(post)));
        b.Append($"\nANSWER ({Utc(act.At)}):").Append(AnswerOf(post, act));
        return Clean(b.ToString());
    }

    private static string QuestionOf(Post p)
    {
        var parts = new List<string>(new[] { p.Title, p.Summary, p.Body }.OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        foreach (var o in p.Ask?.Options ?? [])
            parts.Add($"- \"{o.Label}\" ({o.Id}){(o.Detail is { } d ? $": {d}" : "")}{(o.PreviewMarkdown is { } shown ? $"\n{shown}" : "")}");
        foreach (var q in p.Round?.Questions ?? [])
        {
            parts.Add($"{q.Prompt ?? q.Id} ({q.Id})");
            parts.AddRange(q.Options.Select(o => $"- \"{o.Label}\" ({o.Id}){(o.Detail is { } d ? $": {d}" : "")}"));
        }
        foreach (var a in p.Actions.Where(a => a.Effect == "event")) parts.Add($"- button \"{a.Label}\" ({a.Id})");
        // A markdown surface's words are the body.
        if (p.Surface is { } s && p.Body is null) parts.Add("It showed: " + s.Data.GetRawText());
        return string.Join("\n", parts);
    }

    private static string AnswerOf(Post post, SurfaceEvent act)
    {
        var b = new StringBuilder();
        var values = act.Values is { ValueKind: JsonValueKind.Object } v ? v : (JsonElement?)null;
        if (post.Round?.Questions is { } questions && values is { } round)
        {
            foreach (var q in questions)
                if (round.TryGetProperty(q.Id, out var given) && given.ValueKind == JsonValueKind.Object)
                    b.Append($"\n{q.Prompt ?? q.Id}:").Append(Said(given, id => q.Options.FirstOrDefault(o => o.Id == id)?.Label));
            return b.ToString();
        }
        // A notice's answer, as the wait returns it (PostAsks.AnswerWire).
        if (act.ActionId == "answer" && post.Surface is null && values is { } wire && wire.TryGetProperty("choices", out _))
        {
            b.Append(Said(wire, id => post.Ask?.Options.FirstOrDefault(o => o.Id == id)?.Label));
            if (wire.TryGetProperty("values", out var inner) && AnswerFiles.In(inner) is { Count: > 0 } files) b.Append('\n').Append(AnswerFiles.Lines(files));
            return b.ToString();
        }
        b.Append(AnswerDelivery.LabelOf(post, act.ActionId) is { } label ? $" \"{label}\" ({act.ActionId})" : $" {act.ActionId}");
        if (values is { } sent && sent.EnumerateObject().Any()) b.Append("\nWith: ").Append(sent.GetRawText());
        if (act.Withheld is { Count: > 0 } masked) b.Append($"\nThe user also filled in {string.Join(", ", masked)}. Such a value is never saved, so it is lost: ask for it again if you need it.");
        return b.ToString();
    }

    private static string Said(JsonElement given, Func<string, string?> labelOf)
    {
        var b = new StringBuilder();
        if (given.TryGetProperty("choices", out var ids) && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0)
            b.Append(" chose ").AppendJoin(", ", ids.EnumerateArray().Select(i => i.GetString() ?? "").Select(id => labelOf(id) is { } l ? $"\"{l}\" ({id})" : id));
        if (given.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } text)
            b.Append(b.Length > 0 ? ", and wrote:\n" : " wrote:\n").Append(text);
        return b.Length > 0 ? b.ToString() : " nothing chosen or written";
    }

    private static string Cut(string s) => s.Length <= MaxQuestionChars ? s : s[..MaxQuestionChars] + "\n[The question is longer; cut here.]";
    /// <summary>It becomes an argument of a command, which ends at a NUL.</summary>
    private static string Clean(string s) => s.Replace("\0", "");
    private static string Utc(DateTime at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
}
