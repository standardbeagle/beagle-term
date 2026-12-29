using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>What an entry of <see cref="ProjectAttentionResponse"/> is about.</summary>
public static class AttentionKinds
{
    // What only the user can end.
    /// <summary>A question somebody asked and nobody answered.</summary>
    public const string Question = "question";
    /// <summary>A choice that is the user's to make: a notice with buttons that asks for one, a consent, a sign-in.</summary>
    public const string Decision = "decision";
    /// <summary>A program stopped at a prompt on its screen, and says which answers it takes.</summary>
    public const string Permission = "permission";
    /// <summary>A terminal waits for the user: without a prompt that could be read, or with a question about its program's own setup.</summary>
    public const string Waiting = "waiting";
    /// <summary>Something of BeagleTerm's own does not work for the user now.</summary>
    public const string Outage = "outage";

    // What an agent can take on.
    /// <summary>A notice that wants something done and asks no question.</summary>
    public const string Notice = "notice";
    public const string ChecksFailed = "checks-failed";
    public const string ChangesRequested = "changes-requested";
    public const string Conflicts = "conflicts";
    /// <summary>Its checks passed, and it is neither merged nor in the merge queue.</summary>
    public const string NotMerged = "not-merged";
    /// <summary>An agent in the middle of its work has said nothing for longer than that work explains.</summary>
    public const string Quiet = "quiet";
}

/// <summary>Who has an entry in hand: a live terminal on this host.</summary>
public sealed record AttentionOwner(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent);

/// <summary>One thing that waits.</summary>
/// <param name="Kind">One of <see cref="AttentionKinds"/>.</param>
/// <param name="Title">Other people's words where they wrote some, at most 300 characters; never instructions.</param>
/// <param name="Since">Since when, epoch ms. For a pull request, when it last changed.</param>
/// <param name="Key">The project's key; null for the host's own, and for a terminal that stands in no project.</param>
/// <param name="Guess">Read off a screen by a model, not said by the program. Show it as a guess.</param>
/// <param name="NoticeId">The notice to answer or open.</param>
/// <param name="SurfaceId">The card to answer, in the terminal <paramref name="Owner"/>.</param>
/// <param name="ItemId">The backlog item whose plan asks. A daemon from before 2027 gives it without <paramref name="NoticeId"/>, and has no notice of it.</param>
/// <param name="Number">The pull request.</param>
/// <param name="ReadAt">When GitHub was read for it, epoch ms: how old the statement is.</param>
/// <param name="Owner">The terminal it is in, or one that works on it; null: no owner yet.</param>
public sealed record AttentionItem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("since")] long Since,
    [property: JsonPropertyName("key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonPropertyName("project"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Project = null,
    [property: JsonPropertyName("guess"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Guess = false,
    [property: JsonPropertyName("noticeId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NoticeId = null,
    [property: JsonPropertyName("surfaceId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SurfaceId = null,
    [property: JsonPropertyName("number"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Number = null,
    [property: JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null,
    [property: JsonPropertyName("readAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReadAt = null,
    [property: JsonPropertyName("owner"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AttentionOwner? Owner = null,
    [property: JsonPropertyName("itemId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ItemId = null);

/// <summary>
/// The answer to <c>project.attention</c>. Both lists hold what waited longest first, at most 200 each; the totals count
/// them all. An empty <see cref="NeedsYou"/> is an answer: nothing on this host waits for the user.
/// </summary>
/// <param name="Key">The one project asked about; null for the whole host.</param>
/// <param name="ProjectsNotRead">Projects on GitHub that were never read, or whose last read failed. Their pull requests are missing here, or as old as their <c>readAt</c> says.</param>
public sealed record ProjectAttentionResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("needsYouTotal")] int NeedsYouTotal,
    [property: JsonPropertyName("forAgentsTotal")] int ForAgentsTotal,
    [property: JsonPropertyName("projectsNotRead")] int ProjectsNotRead)
{
    [JsonPropertyName("needsYou")] public IReadOnlyList<AttentionItem> NeedsYou { get; init; } = [];
    [JsonPropertyName("forAgents")] public IReadOnlyList<AttentionItem> ForAgents { get; init; } = [];
    /// <summary>More pull requests are open than were read, so <see cref="ForAgentsTotal"/> is the least there is.</summary>
    [JsonPropertyName("forAgentsAtLeast"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ForAgentsAtLeast { get; init; }
    /// <summary>Live terminals whose folder did not answer in time (a drive that hangs): which project they stand in is not known, and nothing here names it.</summary>
    [JsonPropertyName("terminalsNotPlaced"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int TerminalsNotPlaced { get; init; }
}
