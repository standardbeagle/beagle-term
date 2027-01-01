using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What the planned work needs from a machine. <paramref name="Kind"/> is a machine kind (<c>linux</c>, <c>windows</c>), null for any.</summary>
internal sealed record WorkNeeds(double? Cores, long? MemMb, string? Kind);

/// <summary>A change of structure that comes before the work, as a pull request of its own, and changes no behaviour.</summary>
/// <param name="What">What is done. Where it serves nobody: why none is worth it.</param>
/// <param name="Serves">The items it makes simpler or lets run side by side, the one it is planned with among them.</param>
internal sealed record RefactorFirst(string What, IReadOnlyList<string> Serves);

/// <summary>One way to answer a plan's question.</summary>
internal sealed record PlanOption(string Label, string? Detail = null);

/// <summary>What helps the user answer one of a plan's questions.</summary>
/// <param name="Question">The question as <see cref="WorkPlan.Questions"/> has it.</param>
/// <param name="Options">The answers to choose from; the user may always say something else.</param>
/// <param name="Recommended">The label of the one the planner would take.</param>
/// <param name="Why">Why it asks, or why it would take that one, in a line.</param>
internal sealed record PlanChoices(string Question, IReadOnlyList<PlanOption> Options, string? Recommended = null, string? Why = null);

/// <summary>
/// What an item is going to change, written by an agent (or a client) before the item may start, and the commit it was
/// compared with (docs/design/backlog/READY.md). Paths are relative to the repository's root; one that names a folder
/// covers everything in it, and an empty one the whole repository (<see cref="WorkArea.Normalize"/>).
/// </summary>
internal sealed record WorkPlan
{
    /// <summary>Counts up with every rewrite, so a start names the plan it saw.</summary>
    public required int Revision { get; init; }
    public required string Summary { get; init; }
    public required IReadOnlyList<string> Touches { get; init; }
    /// <summary>
    /// The work leaves every file of the repository as it is, such as a report kept elsewhere: <see cref="Touches"/> is empty, and the item waits
    /// for nobody's files. Said, never guessed from the empty list. What its agent changes all the same counts like any other's.
    /// </summary>
    public bool ChangesNothing { get; init; }
    /// <summary>What the plan assumes but does not change: a change on main there can make it wrong all the same. It keeps no other item waiting.</summary>
    public IReadOnlyList<string> ReliesOn { get; init; } = [];
    public required string CheckedCommit { get; init; }
    public required DateTime CheckedAt { get; init; }
    /// <summary>The base branch that commit was read from; null: the repository's default. A plan for another branch than the item's is out of date.</summary>
    public string? BaseBranch { get; init; }
    public string? TestedBy { get; init; }
    public WorkNeeds? Needs { get; init; }
    /// <summary>One of <see cref="Sizes"/>; null where nobody said.</summary>
    public string? Size { get; init; }
    /// <summary>What comes before the work itself. A plan of size l or xl always says something here.</summary>
    public RefactorFirst? RefactorFirst { get; init; }
    /// <summary>Items whose work must be on main first.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    /// <summary>What only the user can answer. While there is one, the item is not ready.</summary>
    public IReadOnlyList<string> Questions { get; init; } = [];
    /// <summary>What was said beside some of the <see cref="Questions"/>. Apart from them, so that an older build still reads what is asked.</summary>
    public IReadOnlyList<PlanChoices>? Choices { get; init; }
    /// <summary>
    /// What changed in the plan's area since somebody compared the two. Until somebody looks, the item is not ready; when nobody may for now
    /// (<see cref="PlanChecks"/>), it starts on <see cref="CheckedCommit"/>, which then has these changes, and its agent is told of them.
    /// Read it through <see cref="BacklogReadiness.ChangedSince"/>: a file in it may have been named as shared since.
    /// </summary>
    public IReadOnlyList<string> ChangedSince { get; init; } = [];
    public required string WrittenBy { get; init; }
    public required DateTime WrittenAt { get; init; }
    /// <summary><see cref="WrittenBy"/> of a plan that was sent (<c>backlog.setPlan</c>); a planner gives its model.</summary>
    internal const string Client = "client";
    [JsonIgnore]
    public bool IsFromPlanner => WrittenBy != Client;

    internal static readonly IReadOnlyList<string> Sizes = ["s", "m", "l", "xl"];
    /// <summary>Major work, which begins with the refactoring that it and the waiting items need.</summary>
    [JsonIgnore]
    public bool IsMajor => Size is "l" or "xl";
}

/// <summary>Paths in a repository, and whether two sets of them meet.</summary>
internal static class WorkArea
{
    /// <summary>
    /// The path as it is compared: forward slashes, no <c>./</c> in front and no slash at the end. The whole repository is
    /// the empty text. Null for one that is absolute, leaves the repository or holds a wildcard: it says nothing that can
    /// be compared, and a plan with one is refused.
    /// </summary>
    public static string? Normalize(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        if (p.Length == 0 || p[0] == '/' || p.Contains(':') || p.IndexOfAny(['*', '?', '\0', '\n', '\r']) >= 0) return null;
        var parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToList();
        return parts.Contains("..") ? null : string.Join('/', parts);
    }

    /// <summary>
    /// One is the other, or a folder it is in. Letter case does not tell two paths apart: on some machines it does not, and
    /// taking two for the same only makes an item wait.
    /// </summary>
    public static bool Meets(string a, string b)
    {
        if (a.Length > b.Length) (a, b) = (b, a);
        return a.Length == 0 || (b.StartsWith(a, StringComparison.OrdinalIgnoreCase) && (b.Length == a.Length || b[a.Length] == '/'));
    }

    /// <summary><paramref name="path"/> is <paramref name="area"/>, or in that folder.</summary>
    public static bool Covers(string area, string path) => area.Length <= path.Length && Meets(area, path);

    /// <summary>What is in both: of every two that meet, the narrower. A folder that both name is one path, or, where paths in it are common too, those.</summary>
    /// <param name="counts">Which of them count; null: all.</param>
    public static IReadOnlyList<string> Common(IEnumerable<string> paths, IReadOnlyCollection<string> others, Func<string, bool>? counts = null)
    {
        var common = paths.SelectMany(p => others.Where(o => Meets(p, o)).Select(o => o.Length > p.Length ? o : p)).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => counts?.Invoke(p) != false).ToList();
        return [.. common.Where(p => !common.Exists(inside => inside.Length > p.Length && Meets(p, inside)))];
    }
}
