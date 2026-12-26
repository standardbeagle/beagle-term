using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>The one rule for which projects' links can go from host to host.</summary>
public static class GoalProjects
{
    /// <summary>
    /// Whether a project's key means the same repository on every host. A repository without an origin and a folder are keyed by their
    /// path, and so is one whose origin is a path or this very computer: two hosts can have different ones there.
    /// </summary>
    public static bool IsEverywhere(string project)
    {
        const string origin = "origin:";
        if (!project.StartsWith(origin, StringComparison.Ordinal)) return false;
        var address = project[origin.Length..];
        var host = address.Split('/')[0];
        if (host.Length == 0 || host[0] is '.' or '~' || host[^1] == ':' || address.Contains('\\')) return false;
        var name = host.StartsWith('[') ? host[..(host.IndexOf(']') + 1)] : host.Split(':')[0];
        return !(name is "localhost" or "[::1]" || name.StartsWith("127.", StringComparison.Ordinal));
    }
}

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
    /// <summary>What the user chose and a merge replaced: a goal's by <c>id</c>, a piece's links by <c>project</c> (its key) and <c>piece</c>. Read-only.</summary>
    public const string History = "goal.history";
    public const string Create = "goal.create";
    /// <summary>
    /// Changes the goal the caller saw at <c>revision</c>. A <c>title</c> or <c>state</c> that is left out stays. <c>dueOn</c> is always given, null for
    /// no day: many writers leave out what is null, and a day that was to go would stay unsaid.
    /// </summary>
    public const string Edit = "goal.edit";
    public const string Delete = "goal.delete";
    public const string Restore = "goal.restore";
    /// <summary>
    /// Puts a piece under a goal; it leaves the one it was under. <c>seen</c> is the choice the window shows for the piece
    /// (<see cref="WorkPiece.GoalChoice"/>, <see cref="GoalPiece.Choice"/>), null where it shows none. <see cref="Unlink"/> takes it too.
    /// </summary>
    public const string Link = "goal.link";
    public const string Unlink = "goal.unlink";
    public const string Merge = "goal.merge";
    /// <summary>A terminal's program suggests a goal for a piece.</summary>
    public const string Suggest = "goal.suggest";
    /// <summary>Does what <c>suggestion</c> says. It puts a piece under a goal, so it takes <c>seen</c> as <see cref="Link"/> does.</summary>
    public const string Take = "goal.take";
    public const string Refuse = "goal.refuse";
    /// <summary>
    /// The user's word that <c>part</c> belongs to <c>piece</c> of <c>project</c> (<c>belongs</c> true) or does not (false); null takes their word
    /// back, and what is proven holds again. <c>seen</c> is the version of the correction the window shows for the part, null for none.
    /// To undo a change, <c>belongs</c> null goes with <c>again</c>, what that change <c>removed</c>, also when that is empty: all of it is put back as it was, or nothing.
    /// </summary>
    public const string Correct = "piece.correct";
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
    /// <summary>It was changed since the caller read it; <c>goal</c>, or <c>link</c> for a piece's goal, is what it is now.</summary>
    public const string Changed = "changed";
    public const string RefusedBefore = "refused-before";
    public const string AlreadyLinked = "already-linked";
    /// <summary>A limit is reached. No goal, link or suggestion that waits for the user is dropped to make room.</summary>
    public const string Full = "full";
    /// <summary>The disk did not take it; nothing changed.</summary>
    public const string NotSaved = "not-saved";
    /// <summary>The goals could not be read; nothing was asked to change.</summary>
    public const string NotRead = "not-read";
    /// <summary>A link of a project whose key means another repository on another host, so it stays where it was made.</summary>
    public const string OneHost = "one-host";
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

/// <summary>
/// What a newer BeagleTerm wrote in a record and this one does not know. It is kept and sent on as it came: a host that dropped it
/// would spread the poorer copy with the user's next change.
/// </summary>
public sealed class UnknownFields : Dictionary<string, JsonElement>, IEquatable<UnknownFields>
{
    public bool Equals(UnknownFields? other) => other is not null && other.Count == Count
        && this.All(f => other.TryGetValue(f.Key, out var value) && JsonElement.DeepEquals(f.Value, value));

    public override bool Equals(object? obj) => Equals(obj as UnknownFields);
    public override int GetHashCode() => Count;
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
    [property: JsonPropertyName("deleted"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deleted = false)
{
    /// <summary>Names this version: every change gets a new one.</summary>
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    /// <summary>The versions it was made from, the last first, at most 20, with a space between them: what tells a copy that is only older from one that says something else.</summary>
    [JsonPropertyName("past"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Past { get; init; }
    [JsonExtensionData] public UnknownFields? More { get; init; }
}

/// <summary>Which goal the user put a piece of work under. One record a piece, compared as a goal is and apart from it.</summary>
/// <param name="Piece">What the piece was named by (<see cref="WorkPiece.Id"/>).</param>
/// <param name="GoalId">Null, and always written: the user took it off.</param>
/// <param name="ChangedAt">Epoch ms. On the first day of 1970: when is not known, only which came first; never to be shown as a date.</param>
/// <param name="Now">For a backlog item or a terminal: the branch it was seen to work on. The host adds it, which is no change of the user's.</param>
public sealed record GoalLink(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("goalId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? GoalId,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("changedAt")] long ChangedAt,
    [property: JsonPropertyName("now"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Now = null,
    [property: JsonPropertyName("nowAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NowAt = null)
{
    /// <summary>As <see cref="Goal.Version"/>.</summary>
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    /// <summary>As <see cref="Goal.Past"/>.</summary>
    [JsonPropertyName("past"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Past { get; init; }
    [JsonExtensionData] public UnknownFields? More { get; init; }
}

/// <summary>The terminal a suggestion came from, as its token proved it.</summary>
public sealed record GoalSuggester(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent = null)
{
    [JsonExtensionData] public UnknownFields? More { get; init; }
}

/// <summary>An agent's idea of what a piece serves. It changes nothing until the user takes it, and it stays on its host.</summary>
/// <param name="GoalId">Null: a goal that does not exist yet, to be called <paramref name="Title"/>.</param>
/// <param name="Title">The goal's title as it is now, where there is one.</param>
public sealed record GoalSuggestion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("goalId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GoalId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("from")] GoalSuggester From,
    [property: JsonPropertyName("at")] long At)
{
    [JsonExtensionData] public UnknownFields? More { get; init; }
}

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
/// <param name="Choice">What the user chose for it, by the version of that choice: <c>seen</c> of <c>goal.link</c> and <c>goal.unlink</c>.</param>
public sealed record GoalPiece(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("piece")] string Piece,
    [property: JsonPropertyName("choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Choice = null);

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

/// <param name="Kept">How many versions are kept of a goal, and of the link of a piece; the oldest goes when there is one more.</param>
/// <param name="Versions">Of the goal that was asked for, the last to lose first.</param>
/// <param name="Links">Of the piece that was asked for, likewise.</param>
public sealed record GoalHistoryResponse(
    [property: JsonPropertyName("kept")] int Kept,
    [property: JsonPropertyName("versions")] IReadOnlyList<Goal> Versions,
    [property: JsonPropertyName("links")] IReadOnlyList<GoalLink> Links);

/// <summary>What a change wrote, as this host has it now: what the window carries to the other hosts. Of the links the user's choice is the first; others are earlier ones whose time was wrong, of that piece or of work that shared a record's place with it.</summary>
public sealed record GoalChange(
    [property: JsonPropertyName("goals")] IReadOnlyList<Goal> Goals,
    [property: JsonPropertyName("links")] IReadOnlyList<GoalLink> Links);

/// <summary>
/// The outcome of <c>goal.merge</c>: the records that were sent, as this host has them now. One that differs from what was
/// sent won here, and goes back to the host it came from. Those in <paramref name="Refused"/> are not among them.
/// </summary>
/// <param name="Refused">Those that were not taken, by goal id or <c>project piece</c>, each with its reason (<c>full</c>, <c>bad-request</c>, <c>one-host</c>); the others were saved. One that this build cannot read has the name it gives itself, empty where it gives none.</param>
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
