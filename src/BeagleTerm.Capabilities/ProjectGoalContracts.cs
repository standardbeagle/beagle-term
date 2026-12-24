using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// JSON-RPC methods of the user's goals. Only a window, which is the user, changes one; an agent's terminal may suggest
/// what a piece of work serves and no more. A host keeps its own copy and never speaks to another: the window carries what
/// changed with <see cref="Merge"/>, and what a host missed with <see cref="Records"/>.
/// </summary>
public static class ProjectGoalCapabilityMethods
{
    /// <summary>The goals with their pieces, and the open suggestions. Read-only.</summary>
    public const string Goals = "project.goals";
    /// <summary>Everything a host holds of goals and links, deleted and removed ones too, a page at a time. Read-only.</summary>
    public const string Records = "goal.records";
    /// <summary>The versions of a goal that lost against another host's. Read-only.</summary>
    public const string History = "goal.history";
    public const string Create = "goal.create";
    public const string Edit = "goal.edit";
    public const string Delete = "goal.delete";
    public const string Restore = "goal.restore";
    /// <summary>Puts a piece under a goal; it leaves the one it was under.</summary>
    public const string Link = "goal.link";
    public const string Unlink = "goal.unlink";
    public const string Merge = "goal.merge";
    /// <summary>A terminal's program suggests a goal for a piece.</summary>
    public const string Suggest = "goal.suggest";
    public const string Take = "goal.take";
    public const string Refuse = "goal.refuse";
}

public static class GoalStates
{
    public const string Open = "open";
    public const string Done = "done";
}

/// <summary>Why a goal's method refused (<c>reason</c> of the error's data).</summary>
public static class GoalRefusals
{
    public const string BadRequest = "bad-request";
    public const string WindowOnly = "window-only";
    public const string NoIdentity = "no-identity";
    public const string NotFound = "not-found";
    public const string Deleted = "deleted";
    /// <summary>It was changed since the caller read it; <c>goal</c> is what it is now.</summary>
    public const string Changed = "changed";
    public const string RefusedBefore = "refused-before";
    public const string AlreadyLinked = "already-linked";
    /// <summary>A limit is reached. Nothing is dropped to make room.</summary>
    public const string Full = "full";
    /// <summary>The disk did not take it; nothing changed.</summary>
    public const string NotSaved = "not-saved";
    /// <summary>The file is a newer BeagleTerm's, and is left as it is.</summary>
    public const string Newer = "newer";
}

/// <summary>Whether this host can read its goals (<see cref="ProjectGoalsResponse.Store"/>).</summary>
public static class GoalStoreStates
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string Newer = "newer";
}

/// <summary>What the user works towards, in their words. Of two copies the higher revision holds, then the later change, then a fixed order of the content.</summary>
/// <param name="ChangedAt">Epoch ms.</param>
/// <param name="DueOn">A day, <c>2027-01-15</c>: over when it is over for the user, wherever they are.</param>
/// <param name="Deleted">Kept so that a host that was away cannot bring it back; <c>goal.restore</c> does.</param>
public sealed record Goal(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("changedAt")] long ChangedAt,
    [property: JsonPropertyName("createdAt")] long CreatedAt,
    [property: JsonPropertyName("dueOn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DueOn = null,
    [property: JsonPropertyName("deleted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deleted = false);

/// <summary>Which goal the user put a piece of work under. One record a piece, compared as a goal is and apart from it.</summary>
/// <param name="Piece">What the piece was named by (<see cref="WorkPiece.Id"/>).</param>
/// <param name="GoalId">Null: the user took it off.</param>
/// <param name="Now">For a backlog item or a terminal: the branch it was seen to work on. The host adds it, which is no change of the user's.</param>
public sealed record GoalLink(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("goalId")] string? GoalId,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("changedAt")] long ChangedAt,
    [property: JsonPropertyName("now"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Now = null,
    [property: JsonPropertyName("nowAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NowAt = null);

/// <summary>The terminal a suggestion came from, as its token proved it.</summary>
public sealed record GoalSuggester(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent = null);

/// <summary>An agent's idea of what a piece serves. It changes nothing until the user takes it, and it stays on its host.</summary>
/// <param name="GoalId">Null: a goal that does not exist yet, to be called <paramref name="Title"/>.</param>
public sealed record GoalSuggestion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("goalId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GoalId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("from")] GoalSuggester From,
    [property: JsonPropertyName("at")] long At);

/// <summary>A goal and what is under it on this host.</summary>
/// <param name="Pieces">At most 200 of <paramref name="PiecesTotal"/>.</param>
/// <param name="DueBy">When its day is over for the user, epoch ms.</param>
/// <param name="Overdue">It is open and its day is over.</param>
public sealed record GoalWithPieces(
    [property: JsonPropertyName("goal")] Goal Goal,
    [property: JsonPropertyName("pieces")] IReadOnlyList<GoalPiece> Pieces,
    [property: JsonPropertyName("piecesTotal")] int PiecesTotal,
    [property: JsonPropertyName("dueBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DueBy = null,
    [property: JsonPropertyName("overdue"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Overdue = false);

/// <param name="Piece">Where the work is now: its branch, once a backlog item has one.</param>
public sealed record GoalPiece(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece);

/// <param name="Text">What to say when <paramref name="Store"/> is not <c>ok</c>.</param>
public sealed record ProjectGoalsResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("store")] string Store,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null)
{
    [JsonPropertyName("goals")] public IReadOnlyList<GoalWithPieces> Goals { get; init; } = [];
    [JsonPropertyName("suggestions")] public IReadOnlyList<GoalSuggestion> Suggestions { get; init; } = [];
}

/// <param name="Next">Ask again with it as <c>after</c>: there is more. Null at the end.</param>
public sealed record GoalRecordsResponse(
    [property: JsonPropertyName("goals")] IReadOnlyList<Goal> Goals,
    [property: JsonPropertyName("links")] IReadOnlyList<GoalLink> Links,
    [property: JsonPropertyName("next"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next = null);

/// <param name="Kept">How many versions a goal keeps; the oldest goes when there is one more.</param>
/// <param name="Versions">The last to lose first.</param>
public sealed record GoalHistoryResponse(
    [property: JsonPropertyName("kept")] int Kept,
    [property: JsonPropertyName("versions")] IReadOnlyList<Goal> Versions);

/// <summary>What a change wrote, as this host has it now: what the window carries to the other hosts.</summary>
public sealed record GoalChange(
    [property: JsonPropertyName("goals")] IReadOnlyList<Goal> Goals,
    [property: JsonPropertyName("links")] IReadOnlyList<GoalLink> Links);

/// <summary>
/// The outcome of <c>goal.merge</c>: every record that was sent, as this host has it now. One that differs from what was
/// sent won here, and goes back to the host it came from.
/// </summary>
/// <param name="Refused">Those a limit kept out, by goal id or <c>project piece</c>; the others were saved.</param>
public sealed record GoalMergeResponse(
    [property: JsonPropertyName("goals")] IReadOnlyList<Goal> Goals,
    [property: JsonPropertyName("links")] IReadOnlyList<GoalLink> Links,
    [property: JsonPropertyName("refused")] IReadOnlyList<GoalNotMerged> Refused);

public sealed record GoalNotMerged(
    [property: JsonPropertyName("record")] string Record,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("text")] string Text);

/// <summary>The goal a piece is under.</summary>
public sealed record WorkGoal(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("dueOn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DueOn = null);
