using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Puts a plan's questions to the user as one round like any other (<see cref="PostRound"/>, bound to its item), and brings the answer to
/// the item (docs/design/backlog/READY.md; statewalk model <c>plan-round</c>).
///
/// <para>The item is right about whether it asks and what was answered; the round shows it. Each plan has a round of its own
/// (<see cref="KeyOf"/>), and <see cref="Sync"/> brings the two in line whenever either may have moved: at a change of the item, at the
/// start, after a hand-over and with every look at the backlog. So a crash between the two files is made good by the next look, in either order.</para>
///
/// <para>Locks: this one first, then the backlog's or the posts'. Neither tells of a change under its own.</para>
/// </summary>
internal sealed class BacklogPlanQuestions
{
    private const string KeyPrefix = PostRpcHandler.ReservedPrefix + "plan:";
    internal const string StaleMessage = "The plan has changed since, so this question no longer applies";

    private const int MaxAboutChars = 1000;

    private readonly BacklogService _service;
    private readonly PostStore _posts;
    private readonly object _lock = new();
    /// <summary>The round whose answer is on its way to its item: that writes it down itself, with the options chosen. Under the lock.</summary>
    private string? _taking;

    public BacklogPlanQuestions(BacklogService service, PostStore posts)
    {
        (_service, _posts) = (service, posts);
    }

    /// <summary>One plan's round. A plan written anew asks under another, so what was answered to this one stays on record.</summary>
    internal static string KeyOf(string itemId, int plan) => $"{KeyPrefix}{itemId}:{plan}";

    /// <summary>Not while the queue is another daemon's, or its file could not be read: an item that is not known then is not gone.</summary>
    private bool IsServing => !_service.IsFrozen && !_service.IsUnread && (_service.Store.IsPersistent || _service.Store.SaveError is null);

    /// <summary>Brings every item's round in line, and withdraws those of items that are gone.</summary>
    internal void SyncAll()
    {
        if (!IsServing) return;
        var asked = _posts.List(filter: IsOpenRound).Select(p => p.Work!.ItemId);
        foreach (var id in _service.Store.List().Where(_service.AsksUser).Select(i => i.Id).Concat(asked).Distinct(StringComparer.Ordinal).ToList()) Sync(id);
    }

    /// <summary>Brings one item's round in line with what the item says now. Says so in the log when it can't: the next look tries again.</summary>
    internal void Sync(string itemId)
    {
        try
        {
            lock (_lock) if (IsServing) SyncLocked(itemId);
        }
        catch (Exception ex) { ServerLog.Log($"backlog: the round of {itemId} could not be brought in line ({ex.GetType().Name}: {ex.Message})"); }
    }

    private void SyncLocked(string itemId)
    {
        var item = _service.Store.Get(itemId);
        var key = item?.Plan is { } plan ? KeyOf(itemId, plan.Revision) : null;
        var asks = item is not null && _service.AsksUser(item);
        var isOpen = false;
        foreach (var round in _posts.List(filter: p => IsRound(p) && p.Work!.ItemId == itemId))
        {
            if (round.Id == _taking) return;
            if (round.Key == key && asks)
            {
                if (IsOpenRound(round)) isOpen = true;
                // The user's word outlived the item's record of it: the item takes it now, and nobody is asked twice.
                else if (round.Answer?.Values is { } given)
                {
                    Take(item!, round, Read(given));
                    return;
                }
            }
            else if (!IsOpenRound(round)) { }
            else if (item is not null && FromItem(item, round) is { } said) _posts.RecordAnswer(round.Id, Answered(said), round);
            else _posts.Dismiss([round.Id], null, IsOpenRound, Post.Withdrawn);
        }
        if (asks && !isOpen) _posts.Add(RoundOf(item!));
    }

    private static bool IsRound(Post p) => p.Round?.Bind == PostRound.BindItem && p.Work is not null;
    private static bool IsOpenRound(Post p) => IsRound(p) && p.InQueue && !RoundState.IsClosed(p);

    /// <summary>
    /// The user's answer to a plan's round, from whichever window or phone it came (<see cref="PostRpcHandler.AnswerItemRound"/>). It is on disk with its item
    /// before anybody is told, and the item is planned again at once.
    /// </summary>
    internal (Post? Recorded, string? Error, string? Reason) Answer(Post post, JsonElement? answers, IReadOnlyList<AnswerFile> files)
    {
        lock (_lock)
        {
            if (!IsServing) return (null, _service.NotSavedText, PostRpcHandler.NotSaved);
            if (_posts.Get(post.Id) is not { } round || !IsOpenRound(round) || _service.Store.Get(round.Work!.ItemId) is not { } item || !_service.AsksUser(item)
                || KeyOf(item.Id, item.Plan!.Revision) != round.Key)
            {
                if (post.Work is { } work) Sync(work.ItemId);
                return (null, StaleMessage, PostRpcHandler.Superseded);
            }
            if (QuestionRound.ReadAnswer(round.Round!.Questions ?? [], answers, files, out var error) is not { } clean) return (null, error, null);
            return Take(item, round, clean) ? (_posts.RecordAnswer(round.Id, Answered(clean)) ?? round, null, null) : (null, _service.NotSavedText, PostRpcHandler.NotSaved);
        }
    }

    /// <summary>The item takes what was answered to its round. False: it could not be saved, and nothing was changed.</summary>
    private bool Take(BacklogItem item, Post round, IReadOnlyDictionary<string, QuestionAnswer> given)
    {
        List<PlanReply> replies = [.. (round.Round!.Questions ?? []).Where(q => given.ContainsKey(q.Id)).Select(q => new PlanReply(QuestionOf(round, q), InWords(q, given[q.Id])))];
        _taking = round.Id;
        try { return replies.Count > 0 && _service.AnswerPlan(item.Id, item.PlanRevision, replies).Outcome == BacklogService.Outcome.Done; }
        finally { _taking = null; }
    }

    private PostAnswer Answered(IReadOnlyDictionary<string, QuestionAnswer> given) =>
        new("answer", [], null, QuestionRound.AnswerWire(given), "protocol", _posts.UtcNow);

    /// <summary>The option chosen, and what the user wrote beside it.</summary>
    private static string InWords(RoundQuestion asked, QuestionAnswer given) =>
        string.Join("\n", asked.Options.Where(o => given.Choices.Contains(o.Id)).Select(o => o.Label).Append(given.Text).OfType<string>());

    /// <summary>
    /// What the item says was answered to this round, which did not hear it itself; null when something in it was not. In words: which
    /// option it was is not kept there. The item may have its next plan already.
    /// </summary>
    private static Dictionary<string, QuestionAnswer>? FromItem(BacklogItem item, Post round)
    {
        var given = new Dictionary<string, QuestionAnswer>(StringComparer.Ordinal);
        foreach (var q in round.Round!.Questions ?? [])
        {
            if (item.PlanAnswers?.LastOrDefault(a => a.Question == QuestionOf(round, q) && a.ToPlan is { } plan && KeyOf(item.Id, plan) == round.Key) is not { } said) return null;
            given[q.Id] = new QuestionAnswer([], said.Answer);
        }
        return given;
    }

    private static Dictionary<string, QuestionAnswer> Read(JsonElement given) => given.EnumerateObject().ToDictionary(q => q.Name, q => new QuestionAnswer(
        [.. q.Value.GetProperty("choices").EnumerateArray().Select(c => c.GetString()!)], q.Value.GetProperty("text").GetString()));

    /// <summary>A round of one question is titled with it, and does not say it twice.</summary>
    private static string QuestionOf(Post round, RoundQuestion asked) => asked.Prompt ?? round.Title!;

    /// <summary>The round that asks what is still open in an item's plan. A plan of an older build may have been answered in part.</summary>
    private static Post RoundOf(BacklogItem item)
    {
        var plan = item.Plan!;
        List<(string Text, int At)> open = [.. plan.Questions.Select((q, at) => (q, at))
            .Where(q => item.PlanAnswers?.Any(a => a.Question == q.q && a.ToPlan == plan.Revision) != true)];
        var isTitle = open is [var (only, _)] && only.Length <= QuestionRound.MaxTitleChars && !only.Contains('\n');
        var title = isTitle ? open[0].Text : open.Count == 1 ? "A question about planned work" : $"{open.Count} questions about planned work";
        var round = new PostRound(PostRound.QuestionKind, $"plan:{item.Id}:{plan.Revision}", PostRound.BindItem,
            Questions: [.. open.Select(q => QuestionFor(q.Text, q.At, plan.Choices?.FirstOrDefault(c => c.Question == q.Text), isTitle))]);
        return new Post("", item.Project, item.ProjectName, "action", "info", PostRpcHandler.ReservedPrefix + "plan", KeyOf(item.Id, plan.Revision), title, AboutPlan(item, plan), null, [],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null, Summary: $"For the plan of “{item.Title}”", Round: round, Demand: "decide")
        { Work = new PostWork(item.Id, item.Source?.Ref) };
    }

    /// <summary>What the question is about, for a user who has not seen the plan.</summary>
    private static string AboutPlan(BacklogItem item, WorkPlan plan) =>
        $"For the plan of “{item.Title}”.\n\n{(plan.Summary.Length > MaxAboutChars ? plan.Summary[..MaxAboutChars].TrimEnd() + "…" : plan.Summary)}";

    private static RoundQuestion QuestionFor(string text, int at, PlanChoices? help, bool isTitle)
    {
        IReadOnlyList<RoundOption> options = [.. (help?.Options ?? []).Select((o, n) => new RoundOption($"o{n + 1}", o.Label, o.Detail))];
        return new RoundQuestion($"q{at + 1}", options.Count > 0 ? QuestionRound.Choice : QuestionRound.Text, isTitle ? null : text, options,
            [.. options.Where(o => o.Label == help?.Recommended).Select(o => o.Id)], FreeText: true, Multiline: true, Min: 0, Max: 1, Required: true, null, null, Why: help?.Why);
    }
}
