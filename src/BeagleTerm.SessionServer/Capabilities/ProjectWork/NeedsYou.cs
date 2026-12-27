using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The ONE rule for what waits for the user and what an agent should pick up, for every project view, <c>bctl</c> and
/// agent that asks (<c>project.attention</c>). It reads what the owners of these things say now (the notices, the
/// surfaces, the terminals, the backlog, GitHub's last answer) and keeps nothing.
///
/// <para>The user is needed for four things only: a question or decision somebody put to them, a prompt a program stopped
/// at, a sign-in only they can give, and something of BeagleTerm's own that does not work for them now. Everything else
/// that is stuck is work for an agent, with the one that has it in hand or no owner yet: a pull request that passed and is
/// not merged, one that failed its checks or was sent back, a notice that wants something done but asks nothing, an agent
/// gone quiet.</para>
///
/// <para>One wait is one entry. A card and the notice that announces it, or an agent's card and the terminal that waits
/// for its answer, are the same wait.</para>
/// </summary>
internal static class NeedsYou
{
    internal const int MaxItems = 200;
    internal const int MaxTitleChars = 300;

    /// <summary>A live terminal and what is known of it asking.</summary>
    /// <param name="Project">Where it stands; null outside any project.</param>
    /// <param name="Outcome">How its last turn ended, unread.</param>
    /// <param name="Inferred">What a model read off its screen, when the program's own word is no newer.</param>
    /// <param name="PutAway">The user has seen this wait and set it aside, or ignores the terminal.</param>
    internal sealed record Terminal(LiveTerminal Live, ProjectRef? Project, ActivityPublisher.TurnOutcome? Outcome = null,
        StateSummary.InferredStatus? Inferred = null, bool PutAway = false);

    /// <summary>A project's pull requests as last read, with what they belong to (<see cref="WorkPieces"/>).</summary>
    internal sealed record Work(string Key, string Name, GitHubWork GitHub, IReadOnlyList<WorkPiece> Pieces);

    /// <param name="Planned">The backlog items whose plan asks the user something (<see cref="BacklogService.AskingUser"/>).</param>
    internal sealed record Facts(IReadOnlyList<Post> Posts, IReadOnlyList<SurfaceRecord> Surfaces, IReadOnlyList<Terminal> Terminals,
        IReadOnlyList<BacklogItem>? Planned = null);

    /// <summary>
    /// Whether a surface waits for the user: one asked to be reviewed, or a consent the daemon asks for. The daemon posts
    /// notes under its own name too, and those ask nothing.
    /// </summary>
    internal static bool Asks(SurfaceRecord s) => !s.Finished
        && (s.Review?.State == SurfaceReview.Pending
            || (s.Carrier == UserConsent.Carrier && s.Id.StartsWith(UserConsent.IdPrefix, StringComparison.Ordinal)));

    internal static (IReadOnlyList<AttentionItem> NeedsYou, IReadOnlyList<AttentionItem> ForAgents) Decide(Facts facts, IReadOnlyList<Work> works)
    {
        var user = new List<AttentionItem>();
        var agents = new List<AttentionItem>();
        var terminals = facts.Terminals.ToDictionary(t => t.Live.ProcessId, StringComparer.Ordinal);
        // Terminals whose own card is up, or put off for now: their waiting is that card's.
        var asking = new HashSet<string>(StringComparer.Ordinal);
        // Terminals whose question the user put away, and when: what they waited for by then is that question's.
        var quieted = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        foreach (var n in facts.Posts)
        {
            if (Of(n) is not { } kind) continue;
            // Put away with its X: off every list. Its terminal's waiting is still this question's, and does not take its place,
            // but what the terminal comes to wait for later is a new wait.
            if (n.ClearedAt is { } clearedAt)
            {
                if (kind != AttentionKinds.Notice && n.Errand is null && n.From.ProcessId is { } quiet && (!quieted.TryGetValue(quiet, out var at) || at < clearedAt))
                    quieted[quiet] = clearedAt;
                continue;
            }
            // Put off (PostStore.Snoozed): neither it nor its terminal's wait for the answer is raised until it is back. The user
            // putting off a notice that asks them nothing does not take it from the agents.
            if (n.SnoozedUntil is not null && kind != AttentionKinds.Notice)
            {
                if (n.Errand is null && n.From.ProcessId is { } putOff) asking.Add(putOff);
                continue;
            }
            var poster = n.From.ProcessId is { } id ? terminals.GetValueOrDefault(id) : null;
            var ours = n.ProjectKey == Post.HostProjectKey;
            var item = new AttentionItem(kind, Short(n.Title ?? n.Summary) ?? "A notice", Ms(n.CreatedAt), ours ? null : n.ProjectKey,
                ours ? null : n.ProjectName, NoticeId: n.Id, Url: n.Errand?.Url, Owner: poster is null ? null : OwnerOf(poster.Live));
            if (kind == AttentionKinds.Notice) { agents.Add(item); continue; }
            user.Add(item);
            // An errand is no question of its terminal's: what that waits for is a wait of its own.
            if (n.Errand is null && n.From.ProcessId is { } p) asking.Add(p);
        }

        // A surface that a notice announced is that notice's, open, answered or put away.
        var announced = facts.Posts.Select(p => p.AnswerThread).ToHashSet(StringComparer.Ordinal);
        foreach (var s in facts.Surfaces.Where(s => Asks(s) && !announced.Contains(s.Id)))
        {
            var owner = terminals.GetValueOrDefault(s.OwnerProcessId);
            user.Add(new AttentionItem(AttentionKinds.Decision, Short(s.Title) ?? "A card waits for your answer", Ms(s.UpdatedAt),
                owner?.Project?.Key, owner?.Project?.Name, SurfaceId: s.Id, Owner: owner is null ? null : OwnerOf(owner.Live)));
            // The daemon's own card is about the terminal, not the terminal's question.
            if (s.Carrier != UserConsent.Carrier) asking.Add(s.OwnerProcessId);
        }

        foreach (var t in facts.Terminals)
        {
            DateTime? quietedAt = quieted.TryGetValue(t.Live.ProcessId, out var when) ? when : null;
            if (WaitOf(t, asking.Contains(t.Live.ProcessId), quietedAt) is { } wait) user.Add(wait);
            else if (quietedAt is null && !t.PutAway && t.Live.Agent is not null && t.Live.Why?.Level == ActivityWhy.Stuck && !asking.Contains(t.Live.ProcessId))
                agents.Add(In(t, AttentionKinds.Quiet, t.Live.Why.Headline, t.Live.Why.AgeFrom ?? t.Live.StartedAt));
        }

        // One item is one wait, however many questions its plan has: they are answered together.
        foreach (var i in facts.Planned ?? [])
            if (i.Plan is { Questions.Count: > 0 } plan)
                user.Add(new AttentionItem(AttentionKinds.Question, Short(plan.Questions[0]) ?? i.Title, Ms(plan.WrittenAt), i.Project, i.ProjectName, ItemId: i.Id));

        foreach (var work in works)
            foreach (var pr in work.GitHub.PullRequests)
                if (Of(pr) is { } kind)
                    agents.Add(new AttentionItem(kind, Short(pr.Title) ?? $"Pull request {pr.Number}", pr.UpdatedAt, work.Key, work.Name,
                        Number: pr.Number, Url: pr.Url, ReadAt: pr.ReadAt ?? work.GitHub.ReadAt, Owner: OwnerOf(work.Pieces, pr.Number)));

        return ([.. user.OrderBy(i => i.Since)], [.. agents.OrderBy(i => i.Since)]);
    }

    /// <summary>The answer about the whole host, or the part of it that is <paramref name="only"/>'s.</summary>
    internal static ProjectAttentionResponse Response(HostWork.Moment moment, Projects.ProjectEntry? only)
    {
        var user = only is null ? moment.NeedsYou : moment.NeedsYouIn(moment.Projects.Single(p => p.Entry.Key == only.Key));
        var agents = moment.ForAgents.Where(i => only is null || i.Key == only.Key).ToList();
        return new ProjectAttentionResponse(moment.At, SessionServer.InstanceId, only?.Key, only?.Name, user.Count, agents.Count, moment.NotRead)
        {
            NeedsYou = [.. user.Take(MaxItems)],
            ForAgents = [.. agents.Take(MaxItems)],
            ForAgentsAtLeast = moment.Projects.Any(p => p.PullRequestsCut),
            TerminalsNotPlaced = moment.NotPlaced,
        };
    }

    /// <summary>What an open notice is; null when it asks for nothing any more, or never did.</summary>
    internal static string? Of(Post n)
    {
        if (!n.InQueue || n.Resolved is not null || n.State != Post.Open) return null;
        // An unanswered question stays one however often it was read.
        if (n.Asks) return PostAsks.TakesAnswer(n) ? AttentionKinds.Question : null;
        if (InboxRule.IsOurs(n)) return OfOurs(n);
        // Only the user can do it, whoever posted it.
        if (n.Errand is not null) return InboxRule.IsOpen(n) ? AttentionKinds.Decision : null;
        if (n.Demand is "ambient" or "outcome" || n.Answer is not null || !InboxRule.IsOpen(n)) return null;
        // Wanting something done is not asking the user: only a question, or a poster that says the choice is theirs, is. It stays
        // until it is answered or put away, read or not (InboxRule.IsOpen).
        if (InboxRule.AsksInWords(n))
            return n.Actions.Count > 0 ? AttentionKinds.Decision : AttentionKinds.Question;
        return InboxRule.AsksToAct(n) || n.Demand == "blocked" ? AttentionKinds.Notice : null;
    }

    /// <summary>A notice only the daemon can write. It takes back the ones about a state when that state ends, so those hold whether read or not.</summary>
    private static string? OfOurs(Post n)
    {
        if (HostNotices.PromptIdOf(n) is not null) return AttentionKinds.Permission;
        if (HostNotices.IsAddonFault(n)) return AttentionKinds.Outage;
        // Something was dropped once, long over when this is read.
        if (n.Key?.StartsWith(HostNotices.BusyKeyPrefix, StringComparison.Ordinal) == true || !InboxRule.IsOpen(n)) return null;
        return n.Demand switch
        {
            "blocked" => AttentionKinds.Outage,
            "decide" => AttentionKinds.Decision,
            null when InboxRule.AsksToAct(n) => AttentionKinds.Decision,
            _ => null,
        };
    }

    /// <summary>
    /// What a terminal waits on the user for. A prompt on its screen counts beside its card: answering the card does not
    /// answer the prompt. Any other sign of waiting is the card's, or that of the card put away at <paramref name="quietedAt"/>
    /// when it was there by then.
    /// </summary>
    private static AttentionItem? WaitOf(Terminal t, bool hasCard, DateTime? quietedAt)
    {
        var live = t.Live;
        var needsInput = live.State == ActivityClassifier.NeedsInput;
        if (needsInput && live.Prompt is { } prompt)
            return In(t, prompt.IsSetup ? AttentionKinds.Waiting : AttentionKinds.Permission, prompt.Question, live.Why?.AgeFrom ?? live.StartedAt);
        if (hasCard || t.PutAway) return null;
        bool Quieted(DateTime since) => quietedAt is { } at && since <= at;
        if (needsInput)
        {
            var since = live.Why?.AgeFrom ?? live.StartedAt;
            return Quieted(since) ? null : In(t, AttentionKinds.Waiting, live.Why?.Detail ?? live.Why?.Headline, since);
        }
        if (t.Outcome is { Kind: ActivityPublisher.AskedKind } outcome && !Quieted(outcome.At))
            return In(t, AttentionKinds.Question, outcome.Said, outcome.At);
        // A guess is as old as the screen it was read off, not as what is asked there: the question put away may still stand on it.
        if (quietedAt is null && t.Inferred is { State: StateSummary.InferredStatus.NeedsInput } guess)
            return In(t, AttentionKinds.Waiting, guess.Title, guess.At) with { Guess = true };
        return null;
    }

    private static AttentionItem In(Terminal t, string kind, string? title, DateTime since) => new(kind, Short(title) ?? t.Live.Name,
        Ms(since), t.Project?.Key, t.Project?.Name, Owner: OwnerOf(t.Live));

    /// <summary>What keeps a pull request from landing that somebody can do something about now; null while it is a draft, its checks run or it is in the queue.</summary>
    internal static string? Of(GitHubPullRequest pr) =>
        pr.Draft || pr.MergeQueue is not null ? null
        : pr.Checks.State == "failed" ? AttentionKinds.ChecksFailed
        : pr.Review == "changes-requested" ? AttentionKinds.ChangesRequested
        : pr.Mergeable == "conflicts" ? AttentionKinds.Conflicts
        : pr.Checks.State == "passed" ? AttentionKinds.NotMerged
        : null;

    private static AttentionOwner OwnerOf(LiveTerminal t) => new(t.ProcessId, t.Name, t.Agent);

    /// <summary>The agent on the piece of work a pull request belongs to, the one longest on it; a plain shell owns nothing.</summary>
    private static AttentionOwner? OwnerOf(IReadOnlyList<WorkPiece> pieces, int number) =>
        pieces.Where(p => p.PullRequests.Any(r => r.Number == number)).SelectMany(p => p.Terminals)
            .Where(t => t.Agent is not null).OrderBy(t => t.StartedAt).ThenBy(t => t.ProcessId, StringComparer.Ordinal)
            .Select(t => new AttentionOwner(t.ProcessId, t.Name, t.Agent)).FirstOrDefault();

    private static long Ms(DateTime t) => t == default ? 0
        : new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string? Short(string? s)
    {
        if (s?.Trim() is not { Length: > 0 } text) return null;
        if (text.Length <= MaxTitleChars) return text;
        var end = char.IsHighSurrogate(text[MaxTitleChars - 2]) ? MaxTitleChars - 2 : MaxTitleChars - 1;
        return text[..end] + "…";
    }
}
