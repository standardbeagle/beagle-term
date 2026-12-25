using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>What proves that something belongs to a piece of work. Nothing is ever attached without one of these.</summary>
public static class WorkLinkProofs
{
    /// <summary>The piece is about this very thing.</summary>
    public const string Itself = "itself";
    /// <summary>Its branch is the piece's branch: a pull request's head, or the branch checked out where a terminal stands.</summary>
    public const string Branch = "branch";
    /// <summary>The backlog started this terminal for this item.</summary>
    public const string Terminal = "terminal";
    /// <summary>GitHub closes it when one of the piece's pull requests merges.</summary>
    public const string PullRequest = "pull-request";
    /// <summary>One of the piece's backlog items was imported from it.</summary>
    public const string Backlog = "backlog";
    /// <summary>This host saw the agent at work with the piece's branch checked out.</summary>
    public const string Seen = "seen";
    /// <summary>The user said so (<see cref="WorkCorrection"/>); nothing else proves it.</summary>
    public const string User = "user";
}

/// <summary>
/// One piece of a project's work on this host: what belongs together because a branch, a terminal, a pull request or a
/// backlog item proves it. Every part names its proof in <c>by</c> (<see cref="WorkLinkProofs"/>).
/// </summary>
/// <param name="Id">
/// <c>branch:&lt;name&gt;</c>, <c>pr:&lt;number&gt;</c> (a fork's, or one from the default branch), <c>terminal:&lt;id&gt;</c> (an agent
/// on the default branch, or on none) or <c>item:&lt;id&gt;</c>. The same work keeps its id while that fact holds.
/// </param>
/// <param name="TitleFrom">Whose title it is: <c>pull-request</c>, <c>task</c>, <c>backlog</c>, <c>branch</c> or <c>terminal</c>.</param>
/// <param name="Branch">Null where the work is on the default branch, on none, or on a fork's.</param>
/// <param name="MergedBefore">
/// The last merged pull request from a branch of this name, where none is open. The name may have been used again since.
/// Null too where not every open pull request was read, since one may be open.
/// </param>
public sealed record WorkPiece(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("titleFrom")] string TitleFrom,
    [property: JsonPropertyName("branch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Branch = null,
    [property: JsonPropertyName("mergedBefore"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkMerged? MergedBefore = null)
{
    /// <summary>The working trees on this host its terminals and running backlog items are in, of another project too where a terminal went there.</summary>
    [JsonPropertyName("folders")] public IReadOnlyList<string> Folders { get; init; } = [];
    /// <summary>Its open pull requests, by number; <c>github.pullRequests</c> holds each one.</summary>
    [JsonPropertyName("pullRequests")] public IReadOnlyList<WorkPullRequest> PullRequests { get; init; } = [];
    [JsonPropertyName("terminals")] public IReadOnlyList<WorkTerminal> Terminals { get; init; } = [];
    /// <summary>The agents that worked on its branch on this host and are not on it now, the last seen first; at most 10 of <see cref="EarlierTotal"/>.</summary>
    [JsonPropertyName("earlier")] public IReadOnlyList<WorkEarlierAgent> Earlier { get; init; } = [];
    [JsonPropertyName("earlierTotal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int EarlierTotal { get; init; }
    [JsonPropertyName("backlog")] public IReadOnlyList<WorkBacklogItem> Backlog { get; init; } = [];
    [JsonPropertyName("issues")] public IReadOnlyList<WorkIssue> Issues { get; init; } = [];
    /// <summary>One of its pull requests closes more issues than were read.</summary>
    [JsonPropertyName("issuesMore"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool IssuesMore { get; init; }
    [JsonPropertyName("tasks")] public IReadOnlyList<WorkTask> Tasks { get; init; } = [];
    /// <summary>When it is likely to merge; null without an open pull request, since nothing measured applies then.</summary>
    [JsonPropertyName("finish"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkFinish? Finish { get; init; }
    /// <summary>How far it is, and what it is doing there.</summary>
    [JsonPropertyName("stage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkStage? Stage { get; init; }
    /// <summary>Whether it is late; null for work that has not begun, and for work that is merged.</summary>
    [JsonPropertyName("late"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkLate? Late { get; init; }
    /// <summary>The goal the user put it under.</summary>
    [JsonPropertyName("goal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkGoal? Goal { get; init; }
    /// <summary>
    /// The last choice of a goal for it, by its version, which <c>goal.link</c> and <c>goal.unlink</c> take back as <c>seen</c>. There
    /// too where the choice was to have none, or where its goal is deleted or not here yet; null where nobody chose.
    /// </summary>
    [JsonPropertyName("goalChoice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? GoalChoice { get; init; }
    /// <summary>What the user corrected about its parts: what they put here, what they took away, and, on what was taken away, that too.</summary>
    [JsonPropertyName("corrections")] public IReadOnlyList<WorkCorrection> Corrections { get; init; } = [];
    /// <summary>The goals agents suggested for it, which the user has not answered.</summary>
    [JsonPropertyName("suggestions")] public IReadOnlyList<GoalSuggestion> Suggestions { get; init; } = [];
}

public static class WorkLateStates
{
    public const string Late = "late";
    public const string InTime = "in-time";
    /// <summary>It has no date, and <see cref="WorkLate.Missing"/> is not there to measure it by.</summary>
    public const string NoBasis = "no-basis";
}

/// <summary>What a piece without a basis lacks. Where it lacks both, the merged ones are named.</summary>
public static class WorkLateGaps
{
    /// <summary>Fewer than 3 merged pull requests can say what is usual here.</summary>
    public const string TooFewMerged = "too-few-merged";
    /// <summary>What was merged here was never read, or the project has no GitHub repository.</summary>
    public const string MergedNotRead = "merged-not-read";
    /// <summary>Its first commit is not known: it has none yet, it is on no branch of its own, or it could not be read.</summary>
    public const string StartUnknown = "start-unknown";
    /// <summary>Its first commit is read behind the answer, so a later ask knows more.</summary>
    public const string StartNotRead = "start-not-read";
}

/// <summary>What a piece is measured by.</summary>
public static class WorkLateBases
{
    /// <summary>The day of its open goal, else the earliest date of the milestones of the open issues it closes.</summary>
    public const string Date = "date";
    /// <summary>The time in which 8 in 10 of the repository's merged pull requests were done.</summary>
    public const string Usual = "usual";
}

/// <summary>Whether a piece is late, decided by the daemon for every view. It alone never makes a piece the user's.</summary>
/// <param name="By">Null without a basis.</param>
/// <param name="LimitAt">It is late from here on, epoch ms: the end of its date's day for the reader, or its start plus the usual time.</param>
/// <param name="Samples">By <c>usual</c>: how many merged pull requests it rests on.</param>
/// <param name="Milestone">By <c>date</c>: whose date it is, where that is not its goal's.</param>
/// <param name="Missing">Without a basis: what is missing (<see cref="WorkLateGaps"/>).</param>
/// <param name="WaitedMs">
/// How long, at least, an agent on it has waited for the user while it was on this branch. It is part of the time it has been open and is not taken off,
/// since the merged ones waited too. Null where that is not known: no agent of this host is on it, or it waited before anybody saw which branch it was on.
/// </param>
/// <param name="Goal">By <c>date</c>: the goal whose day it is.</param>
public sealed record WorkLate(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("by"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? By = null,
    [property: JsonPropertyName("limitAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? LimitAt = null,
    [property: JsonPropertyName("samples"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Samples = null,
    [property: JsonPropertyName("milestone"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Milestone = null,
    [property: JsonPropertyName("missing"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Missing = null,
    [property: JsonPropertyName("waitedMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? WaitedMs = null,
    [property: JsonPropertyName("goal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Goal = null)
{
    /// <summary>It closes more issues than were read (<see cref="WorkPiece.IssuesMore"/>): one of the others may have an earlier date.</summary>
    [JsonPropertyName("ofThoseRead"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool OfThoseRead { get; init; }
}

public static class WorkFinishStates
{
    public const string Estimated = "estimated";
    /// <summary>It is open longer than nearly all the repository's merged pull requests were, so they say nothing about when it ends.</summary>
    public const string LongerThanUsual = "longer-than-usual";
    /// <summary>Its start or the repository's usual time is not known.</summary>
    public const string NoBasis = "no-basis";
}

/// <summary>
/// When a piece's pull request is likely to merge, by the repository's merged ones that took longer than this one has been
/// open. An estimate and no promise: it assumes that this one merges, and goes on as they did, waiting for people included.
/// </summary>
/// <param name="StartedAt">The first commit.</param>
/// <param name="Longer">How many merged pull requests took longer than this one has so far: what the estimate rests on.</param>
/// <param name="HalfBy">Half of those had merged by then.</param>
/// <param name="MostBy">Eight in ten of those had merged by then.</param>
public sealed record WorkFinish(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("startedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? StartedAt = null,
    [property: JsonPropertyName("longer")] int Longer = 0,
    [property: JsonPropertyName("halfBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? HalfBy = null,
    [property: JsonPropertyName("mostBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MostBy = null);

public sealed record WorkPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("by")] string By);

public sealed record WorkMerged(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("mergedAt")] long MergedAt,
    [property: JsonPropertyName("by")] string By);

/// <summary>A live terminal of this host. <see cref="State"/> is its activity state; <see cref="Agent"/> is null for a plain shell.</summary>
public sealed record WorkTerminal(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("startedAt")] long StartedAt,
    [property: JsonPropertyName("by")] string By);

/// <summary>An agent that was seen on the piece's branch. The name may have been used for other work since or before; <see cref="LastSeenAt"/> says when this was.</summary>
/// <param name="Now">What became of it (<see cref="WorkEarlierStates"/>).</param>
public sealed record WorkEarlierAgent(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("now")] string Now,
    [property: JsonPropertyName("firstSeenAt")] long FirstSeenAt,
    [property: JsonPropertyName("lastSeenAt")] long LastSeenAt,
    [property: JsonPropertyName("by")] string By);

public static class WorkEarlierStates
{
    /// <summary>Its terminal is gone.</summary>
    public const string Ended = "ended";
    /// <summary>Its terminal is open without it.</summary>
    public const string Quit = "quit";
    /// <summary>It runs, and the branch is not checked out where it stands.</summary>
    public const string Left = "left";
}

/// <summary>A backlog item. <see cref="State"/>: <c>queued</c>, <c>starting</c>, <c>running</c>, <c>finished</c> or <c>failed</c>.</summary>
public sealed record WorkBacklogItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("priority")] string Priority,
    [property: JsonPropertyName("by")] string By)
{
    /// <summary>The terminal it runs in, which is one part with it (<see cref="WorkCorrection"/>); null while it does not run.</summary>
    [JsonPropertyName("processId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ProcessId { get; init; }
}

public sealed record WorkIssue(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("by")] string By);

/// <summary>A tracker's task. Title and status are null where the task is not among the open ones that were read.</summary>
public sealed record WorkTask(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Status,
    [property: JsonPropertyName("by")] string By);
