using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the project-work capability.</summary>
public static class ProjectWorkCapabilityMethods
{
    /// <summary>
    /// The work on one project that lives outside its terminals: the open pull requests of its GitHub repository with
    /// their checks and place in the merge queue, its open issues, and merged pull requests with the times a
    /// duration is measured from. Read with the user's own <c>gh</c> login by the daemon the project is on, once for
    /// everyone who asks. Beside it, the open tasks of its worktrack workspace, where worktrack is connected.
    /// Read-only: nothing here writes to GitHub or worktrack.
    /// </summary>
    public const string Work = "project.work";
    /// <summary>
    /// What waits for the user, and what an agent should pick up: on the whole host, or in one project. The daemon decides
    /// which is which, once, for every view. Read-only. GitHub is read for the one project asked about; for the whole
    /// host the answer holds what was read before and says how many projects were not.
    /// </summary>
    public const string Attention = "project.attention";
}

/// <summary>Request for <c>project.work</c>.</summary>
/// <param name="Project">A project's key or name, or a folder in it on this host.</param>
/// <param name="Refresh">Answer from a read that starts after this request, never from one already held or running.</param>
public sealed record ProjectWorkRequest(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("refresh"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Refresh = null);

/// <summary>Response to <c>project.work</c>.</summary>
public sealed record ProjectWorkResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("github")] GitHubWork GitHub,
    [property: JsonPropertyName("tasks")] TrackedTasks Tasks,
    [property: JsonPropertyName("piecesTotal")] int PiecesTotal = 0)
{
    /// <summary>
    /// The work itself: what belongs together out of the above, this host's terminals and its backlog. Those with a
    /// terminal first, then open pull requests (the last changed first), then the backlog in its order. At most 200;
    /// <see cref="PiecesTotal"/> counts them all.
    /// </summary>
    [JsonPropertyName("pieces")] public IReadOnlyList<WorkPiece> Pieces { get; init; } = [];
    /// <summary>Null where too few merged pull requests were read to measure one.</summary>
    [JsonPropertyName("usual"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UsualTime? Usual { get; init; }
    /// <summary>Why the pieces are shown without their goals; null when these could be read.</summary>
    [JsonPropertyName("goalsText"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? GoalsText { get; init; }
    /// <summary>Live terminals of this host whose folder did not answer in time: one of them may be at work here.</summary>
    [JsonPropertyName("terminalsNotPlaced"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int TerminalsNotPlaced { get; init; }
}

/// <summary>How long the repository's last merged pull requests took from first commit (or opening, where that was earlier) to merge, waiting for people included.</summary>
/// <param name="HalfMs">Half of them took at most this.</param>
/// <param name="MostMs">Eight in ten took at most this.</param>
public sealed record UsualTime(
    [property: JsonPropertyName("samples")] int Samples,
    [property: JsonPropertyName("halfMs")] long HalfMs,
    [property: JsonPropertyName("mostMs")] long MostMs);

/// <summary>What the last attempt to read a repository came to (<see cref="GitHubWork.State"/>).</summary>
public static class GitHubWorkStates
{
    public const string Ok = "ok";
    /// <summary>The project has no GitHub repository: no origin, or one on a host <c>gh</c> has no login for.</summary>
    public const string NotGitHub = "not-github";
    /// <summary><c>gh</c> is not on this host.</summary>
    public const string NotInstalled = "not-installed";
    /// <summary><c>gh</c> is here without a login that works.</summary>
    public const string NotSignedIn = "not-signed-in";
    /// <summary>GitHub does not have the repository, or does not show it to this login.</summary>
    public const string NotFound = "not-found";
    /// <summary>Reading paused until <see cref="GitHubWork.ResumesAt"/>, so the login keeps requests for its owner.</summary>
    public const string RateLimited = "rate-limited";
    /// <summary>GitHub was not reached, or its answer could not be used; asked again after a short while.</summary>
    public const string Error = "error";
}

/// <summary>
/// A repository's work. <see cref="State"/> is the last attempt; the lists are the last read that succeeded, from
/// <see cref="ReadAt"/>, so a state other than <c>ok</c> with a <see cref="ReadAt"/> is old work shown as such, and
/// without one there is nothing to show. Lists are the most recently updated first and never null. <see cref="PullRequests"/>
/// holds at most 350, those past the 50 most recently updated in brief (<see cref="GitHubPullRequest.Brief"/>) and up to 10 minutes older, and
/// <see cref="Issues"/> at most 50; the totals say how many there are. <see cref="Merged"/> holds the 50 merged ones changed last, the last merged first.
/// </summary>
/// <param name="Text">What the state means in plain words; null when <c>ok</c>.</param>
/// <param name="Repo"><c>owner/name</c>, on <paramref name="Host"/>; null without a GitHub repository.</param>
/// <param name="ReadAt">When the lists were read (epoch ms): the time to show for checks, except those of a pull request with a <see cref="GitHubPullRequest.ReadAt"/> of its own.</param>
/// <param name="CheckedAt">When GitHub last said no pull request or issue had changed since; never before <paramref name="ReadAt"/>.</param>
/// <param name="Partial">GitHub left out something it would not show this login.</param>
public sealed record GitHubWork(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonPropertyName("host"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Host = null,
    [property: JsonPropertyName("repo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Repo = null,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null,
    [property: JsonPropertyName("readAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReadAt = null,
    [property: JsonPropertyName("checkedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? CheckedAt = null,
    [property: JsonPropertyName("resumesAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ResumesAt = null,
    [property: JsonPropertyName("partial")] bool Partial = false,
    [property: JsonPropertyName("pullRequestsTotal")] int PullRequestsTotal = 0,
    [property: JsonPropertyName("issuesTotal")] int IssuesTotal = 0,
    [property: JsonPropertyName("defaultBranch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DefaultBranch = null)
{
    [JsonPropertyName("pullRequests")] public IReadOnlyList<GitHubPullRequest> PullRequests { get; init; } = [];
    [JsonPropertyName("issues")] public IReadOnlyList<GitHubIssue> Issues { get; init; } = [];
    [JsonPropertyName("merged")] public IReadOnlyList<GitHubMergedPullRequest> Merged { get; init; } = [];
}

/// <summary>An open pull request.</summary>
/// <param name="Branch">Its head branch, which is what links it to a working tree of the project.</param>
/// <param name="FromFork">The branch is in another repository, so a branch of that name here is not this one.</param>
/// <param name="Mergeable"><c>yes</c>, <c>conflicts</c> or <c>unknown</c> (GitHub is still working it out).</param>
/// <param name="Review"><c>approved</c>, <c>changes-requested</c>, <c>required</c>, or null where no review is asked for.</param>
/// <param name="Closes">The issues GitHub closes when it merges, some of them in other repositories; at most 20.</param>
/// <param name="ClosesTotal">How many it closes in all.</param>
/// <param name="FirstCommitAt">When its first commit was made, by its author date, or by its commit date where that is earlier; null where GitHub did not say.</param>
/// <param name="Brief">Its labels and the names of its checks were not read.</param>
public sealed record GitHubPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("author"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Author,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("createdAt")] long CreatedAt,
    [property: JsonPropertyName("updatedAt")] long UpdatedAt,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("headCommit")] string HeadCommit,
    [property: JsonPropertyName("fromFork")] bool FromFork,
    [property: JsonPropertyName("mergeable")] string Mergeable,
    [property: JsonPropertyName("review"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Review,
    [property: JsonPropertyName("labels")] IReadOnlyList<string> Labels,
    [property: JsonPropertyName("checks")] GitHubChecks Checks,
    [property: JsonPropertyName("mergeQueue"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GitHubMergeQueuePlace? MergeQueue,
    [property: JsonPropertyName("closes")] IReadOnlyList<GitHubIssueRef> Closes,
    [property: JsonPropertyName("closesTotal")] int ClosesTotal = 0,
    [property: JsonPropertyName("firstCommitAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? FirstCommitAt = null,
    [property: JsonPropertyName("brief"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Brief = false)
{
    /// <summary>The branch it is to be merged into; null where GitHub did not say.</summary>
    [JsonPropertyName("base"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Base { get; init; }
    /// <summary>When it was read (epoch ms), where that is earlier than <see cref="GitHubWork.ReadAt"/>: those past the first 50 are read less often, and one that could not be read again keeps its age.</summary>
    [JsonPropertyName("readAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ReadAt { get; init; }
    /// <summary>Since when every read found its checks and its place in the merge queue the same, while they were under way; the daemon's own, not in an answer.</summary>
    [JsonIgnore] public long? StillSince { get; init; }
}

/// <summary>
/// The checks of a pull request's last commit. <see cref="State"/>: <c>none</c>, <c>failed</c>, <c>running</c> (none failed,
/// some have not finished), <c>cancelled</c> (none failed or running, one was cancelled or
/// never finished, so no verdict) or <c>passed</c>. The counts cover every check; the names, at most 10 each.
/// </summary>
public sealed record GitHubChecks(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("cancelled")] int Cancelled,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("running")] int Running,
    [property: JsonPropertyName("failedNames")] IReadOnlyList<string> FailedNames,
    [property: JsonPropertyName("runningNames")] IReadOnlyList<string> RunningNames)
{
    /// <summary>How many of <see cref="Running"/> have started, as far as GitHub says; the daemon's own, not in an answer.</summary>
    [JsonIgnore] public int InProgress { get; init; }

    public static GitHubChecks None { get; } = new("none", 0, 0, 0, 0, 0, [], []);
}

/// <summary>A pull request's place in GitHub's own merge queue. <see cref="EstimatedMs"/> is GitHub's estimate, null when it gives none.</summary>
public sealed record GitHubMergeQueuePlace(
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("since")] long Since,
    [property: JsonPropertyName("estimatedMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? EstimatedMs);

/// <summary>An issue a pull request closes. <see cref="Milestone"/> and <see cref="DueAt"/> are its milestone's, null once the issue is closed.</summary>
public sealed record GitHubIssueRef(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("milestone"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Milestone = null,
    [property: JsonPropertyName("dueAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DueAt = null);

/// <summary>An open issue. <see cref="Milestone"/> and <see cref="DueAt"/> are its milestone's.</summary>
public sealed record GitHubIssue(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("author"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Author,
    [property: JsonPropertyName("createdAt")] long CreatedAt,
    [property: JsonPropertyName("updatedAt")] long UpdatedAt,
    [property: JsonPropertyName("labels")] IReadOnlyList<string> Labels,
    [property: JsonPropertyName("assignees")] IReadOnlyList<string> Assignees,
    [property: JsonPropertyName("milestone"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Milestone,
    [property: JsonPropertyName("dueAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DueAt);

/// <summary>A merged pull request: what a project's usual time from first commit to merge is measured on.</summary>
public sealed record GitHubMergedPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("firstCommitAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? FirstCommitAt,
    [property: JsonPropertyName("createdAt")] long CreatedAt,
    [property: JsonPropertyName("mergedAt")] long MergedAt,
    [property: JsonPropertyName("fromFork")] bool FromFork)
{
    /// <summary>The branch it was merged into; null where GitHub did not say.</summary>
    [JsonPropertyName("base"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Base { get; init; }
    /// <summary>The last commit of its branch that was merged.</summary>
    [JsonPropertyName("headCommit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? HeadCommit { get; init; }
}

/// <summary>What the last attempt to read a project's tasks came to (<see cref="TrackedTasks.State"/>).</summary>
public static class TrackedTaskStates
{
    public const string Ok = "ok";
    /// <summary>No workspace this machine's login may read is for the project's repository.</summary>
    public const string NoWorkspace = "no-workspace";
    public const string NotInstalled = "not-installed";
    /// <summary>Worktrack is here without a server or a login.</summary>
    public const string NotConnected = "not-connected";
    /// <summary>The server refused the login.</summary>
    public const string NotSignedIn = "not-signed-in";
    /// <summary>A read takes long and goes on; its answer is there for a later ask.</summary>
    public const string Reading = "reading";
    /// <summary>The server was not reached, or its answer could not be used; asked again after a short while.</summary>
    public const string Error = "error";
}

/// <summary>
/// The open tasks a project has in its task tracker (worktrack). <see cref="State"/> is the last attempt; the tasks are the
/// last read that succeeded, from <see cref="ReadAt"/>, so a state other than <c>ok</c> with a <see cref="ReadAt"/> is old work
/// shown as such. <c>ok</c> without tasks is a workspace that has none open.
/// </summary>
/// <param name="Text">What the state means in plain words; null when <c>ok</c>.</param>
/// <param name="Total">How many open tasks were read; <see cref="Tasks"/> holds at most 200 of them.</param>
/// <param name="More">The workspace has still more, beyond what one read goes through.</param>
public sealed record TrackedTasks(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonPropertyName("readAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReadAt = null,
    [property: JsonPropertyName("total")] int Total = 0,
    [property: JsonPropertyName("more")] bool More = false)
{
    [JsonPropertyName("workspaces")] public IReadOnlyList<string> Workspaces { get; init; } = [];
    /// <summary>How many of <see cref="Total"/> have each status: <c>doing</c>, <c>blocked</c>, <c>todo</c>, <c>backlog</c>.</summary>
    [JsonPropertyName("counts")] public IReadOnlyDictionary<string, int> Counts { get; init; } = new Dictionary<string, int>();
    /// <summary>By status as <see cref="Counts"/> lists them, then the most urgent, then the oldest first.</summary>
    [JsonPropertyName("tasks")] public IReadOnlyList<TrackedTask> Tasks { get; init; } = [];
}

/// <summary>An open task.</summary>
/// <param name="Status"><c>doing</c>, <c>blocked</c>, <c>todo</c> or <c>backlog</c>.</param>
/// <param name="Priority"><c>critical</c>, <c>high</c>, <c>medium</c> or <c>low</c>; null when it has none.</param>
/// <param name="ParentId">The larger task it is a part of.</param>
/// <param name="CreatedAt">0 when worktrack gave no time that could be read.</param>
public sealed record TrackedTask(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("workspace")] string Workspace,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("priority"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Priority,
    [property: JsonPropertyName("size"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Size,
    [property: JsonPropertyName("parentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentId,
    [property: JsonPropertyName("createdAt")] long CreatedAt,
    [property: JsonPropertyName("updatedAt")] long UpdatedAt,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags);
