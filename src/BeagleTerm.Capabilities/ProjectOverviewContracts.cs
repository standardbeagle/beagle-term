using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the overview of every project on a host.</summary>
public static class ProjectOverviewCapabilityMethods
{
    /// <summary>
    /// Every project of this host in one answer: what waits and for whom, what is under way and at which stage, what waits in
    /// the backlog and what is likely to be done next. It answers at once with what was read before, and reads what is old
    /// in the background: <see cref="ProjectOverviewResponse.Reading"/> says that a later ask knows more. Read-only.
    /// </summary>
    public const string Overview = "project.overview";
}

/// <summary>Request for <c>project.overview</c>.</summary>
/// <param name="Refresh">Look at every project again in the background, however new its last read is. One read within the last minute is only asked whether anything changed.</param>
public sealed record ProjectOverviewRequest(
    [property: JsonPropertyName("refresh"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Refresh = null);

/// <summary>Response to <c>project.overview</c>. Everything in it is about one moment, <see cref="At"/>.</summary>
/// <param name="Reading">Of all this host's projects, those being read now or waiting for their turn; 0: a later ask brings nothing new by itself.</param>
/// <param name="ProjectsTotal">All of this host's projects; <see cref="Projects"/> holds at most 200.</param>
public sealed record ProjectOverviewResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("reading")] int Reading,
    [property: JsonPropertyName("projectsTotal")] int ProjectsTotal,
    [property: JsonPropertyName("attention")] ProjectAttentionResponse Attention)
{
    /// <summary>Those with something under way or waiting for the user first, then by name.</summary>
    [JsonPropertyName("projects")] public IReadOnlyList<ProjectOverview> Projects { get; init; } = [];
    /// <summary>Why the pieces are shown without their goals; null when these could be read.</summary>
    [JsonPropertyName("goalsText"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? GoalsText { get; init; }
}

/// <summary>What a source came to for a project, in its own words of state (<see cref="GitHubWorkStates"/>, <see cref="TrackedTaskStates"/>).</summary>
/// <param name="State">Null: not read yet.</param>
/// <param name="ReadAt">When what is shown of it was read; null when nothing was.</param>
/// <param name="ResumesAt">When it is read again (epoch ms); only where <paramref name="State"/> is <c>rate-limited</c>.</param>
public sealed record OverviewSource(
    [property: JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonPropertyName("readAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReadAt = null,
    [property: JsonPropertyName("resumesAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ResumesAt = null);

/// <summary>One project.</summary>
/// <param name="Url">Its repository's page; <c>{url}/pull/{number}</c> is a pull request's.</param>
/// <param name="Next">The piece of it that is likely to merge first; null where neither the merge queue nor anything measured says so.</param>
/// <param name="PiecesTotal">All of its pieces; <see cref="Pieces"/> holds at most 12, <c>project.work</c> up to 200.</param>
public sealed record ProjectOverview(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url,
    [property: JsonPropertyName("github")] OverviewSource GitHub,
    [property: JsonPropertyName("tasks")] OverviewSource Tasks,
    [property: JsonPropertyName("counts")] OverviewCounts Counts,
    [property: JsonPropertyName("piecesTotal")] int PiecesTotal,
    [property: JsonPropertyName("next"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OverviewNext? Next = null)
{
    /// <summary>What waits for the user first, then what is under way, then what is in line, then the rest, the last changed first.</summary>
    [JsonPropertyName("pieces")] public IReadOnlyList<WorkPiece> Pieces { get; init; } = [];
}

/// <summary>How much of what a project has. Null: its source was never read, which is not zero.</summary>
/// <param name="NeedsYou">Entries of <c>attention.needsYou</c> about this project: those that stand in it, and those of a terminal that is on one of its pieces.</param>
/// <param name="Running">Pieces an agent, a check run or the merge queue is at now.</param>
/// <param name="Unattended">Pieces nobody has touched for a day or more, and nobody is on (<see cref="WorkStage.Unattended"/>).</param>
/// <param name="Late">Pieces that are late (<see cref="WorkPiece.Late"/>). Null: none of its pieces could be judged.</param>
public sealed record OverviewCounts(
    [property: JsonPropertyName("needsYou")] int NeedsYou,
    [property: JsonPropertyName("forAgents")] int ForAgents,
    [property: JsonPropertyName("running")] int Running,
    [property: JsonPropertyName("queued")] int Queued,
    [property: JsonPropertyName("unattended")] int Unattended,
    [property: JsonPropertyName("pullRequests")] int? PullRequests,
    [property: JsonPropertyName("drafts")] int? Drafts,
    [property: JsonPropertyName("issues")] int? Issues,
    [property: JsonPropertyName("tasks")] int? Tasks,
    [property: JsonPropertyName("late")] int? Late = null)
{
    /// <summary>The counts above, by their names here, and <c>piecesTotal</c>, that are the least there is: the project has more than one read goes through, or some of its pieces could not be judged late or not.</summary>
    [JsonPropertyName("atLeast"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? AtLeast { get; init; }
}

/// <param name="Finish">One in the merge queue is next whether or not a time can be measured for it (<see cref="WorkFinish.State"/>).</param>
public sealed record OverviewNext(
    [property: JsonPropertyName("pieceId")] string PieceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("finish")] WorkFinish Finish);

/// <summary>The steps a piece of work goes through (<see cref="WorkStage.At"/>), in their order.</summary>
public static class WorkSteps
{
    public const string Task = "task";
    public const string Branch = "branch";
    public const string PullRequest = "pull-request";
    public const string Checks = "checks";
    public const string Merge = "merge";
}

/// <summary>What a piece is doing at its step (<see cref="WorkStage.State"/>).</summary>
public static class WorkStageStates
{
    /// <summary>Only the user can move it on; it is in <c>attention.needsYou</c>.</summary>
    public const string WaitsForUser = "waits-for-user";
    /// <summary>An agent is at work on it.</summary>
    public const string Working = "working";
    /// <summary>Its agent is there and does nothing.</summary>
    public const string Idle = "idle";
    /// <summary>In the backlog, not started.</summary>
    public const string Queued = "queued";
    public const string ChecksRunning = "checks-running";
    public const string ChecksFailed = "checks-failed";
    public const string ChangesRequested = "changes-requested";
    public const string Conflicts = "conflicts";
    public const string InMergeQueue = "in-merge-queue";
    /// <summary>Its checks or the merge queue were under way, and nothing moved there for an hour, or for six where some may run: <see cref="WorkStage.Since"/> says since when.</summary>
    public const string Stalled = "stalled";
    /// <summary>Its checks passed, and nobody has merged or queued it.</summary>
    public const string Passed = "passed";
    public const string Draft = "draft";
    /// <summary>A pull request without checks or a verdict.</summary>
    public const string Open = "open";
    /// <summary>Nothing says that anybody is at it.</summary>
    public const string Resting = "resting";
}

/// <summary>How far a piece of work is, decided by the daemon for every view.</summary>
/// <param name="At">The step it stands at (<see cref="WorkSteps"/>).</param>
/// <param name="Done">The steps that are proven to be behind it. One that is neither here nor <paramref name="At"/> and comes earlier was skipped or is not known.</param>
/// <param name="Since">Since when it is in this state, epoch ms; null where nothing says.</param>
/// <param name="Unattended">No agent is on it, nothing runs for it, and it has not changed for a day.</param>
public sealed record WorkStage(
    [property: JsonPropertyName("at")] string At,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("done")] IReadOnlyList<string> Done,
    [property: JsonPropertyName("since"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Since = null,
    [property: JsonPropertyName("unattended"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unattended = false);
