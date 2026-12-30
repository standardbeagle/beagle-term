namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Which item a branch is named for: <c>bl/&lt;id&gt;</c>, as its worktree's branch is (<see cref="GitBacklogWorktrees"/>), and those its agent
/// names after it, <c>bl/&lt;id&gt;-…</c> and <c>bl/&lt;id&gt;/…</c>. Pure.
/// </summary>
internal static class BacklogBranchName
{
    private const string Prefix = GitBacklogWorktrees.ItemPrefix + "/";
    /// <summary>Of an id without its <c>bl_</c> (<see cref="BacklogService.NewId"/>).</summary>
    private const int IdLength = 10;

    internal static string ShortId(string itemId) => itemId.StartsWith("bl_", StringComparison.Ordinal) ? itemId[3..] : itemId;

    internal static bool IsFor(string branch, string itemId) => IsNamed(branch, ShortId(itemId));

    /// <summary>It has an item's id in its name, and not this one's; that item may be gone from the backlog.</summary>
    internal static bool IsForAnother(string branch, string itemId) =>
        branch.Length >= Prefix.Length + IdLength && branch[Prefix.Length..(Prefix.Length + IdLength)] is var id && id.All(char.IsAsciiHexDigitLower)
        && IsNamed(branch, id) && !IsFor(branch, itemId);

    internal const int MaxBaseChars = 200;

    /// <summary>
    /// Whether a text can be the base branch of an item or a project: the plain name of a branch, as git allows it. It becomes part of a ref
    /// and of a sentence, never an option or a pattern.
    /// </summary>
    internal static bool IsBase(string name) =>
        name.Length <= MaxBaseChars && !name.StartsWith('-') && name != "HEAD" && Capabilities.GitRpcHandler.IsValidBranchName(name)
        && name.Split('/').All(part => !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));

    internal const string BaseText = "A branch is the plain name of one in the repository, without a remote in front, of at most 200 characters";

    private static bool IsNamed(string branch, string shortId) =>
        branch.StartsWith(Prefix + shortId, StringComparison.Ordinal) && (branch.Length == Prefix.Length + shortId.Length || branch[Prefix.Length + shortId.Length] is '-' or '/');
}
