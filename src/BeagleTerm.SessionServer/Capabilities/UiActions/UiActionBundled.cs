using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>
/// The actions BeagleTerm ships (docs/features/ui-actions.md "Bundled actions"), registered by every daemon at start. They
/// are built only on the public API: each is a <c>bctl</c> verb the action runs, so a user's own script could do the same.
/// </summary>
internal static class UiActionBundled
{
    internal const string StartAgent = "start-agent";
    internal const string NewAgentHere = "new-agent-here";
    internal const string RemoveWorktree = "remove-worktree";

    /// <param name="bctl">The tool directory's bctl, or its bare name when this install has none beside the daemon.</param>
    internal static IReadOnlyList<UiAction> For(string bctl) =>
    [
        new(StartAgent, "Start an agent…",
            "Start a coding agent in a folder on this computer",
            [UiActionRules.TargetHost, UiActionRules.TargetPalette],
            UiActionRules.WhenAny, [bctl, "agent-here", "start"], UiActionRules.SourceBundled),
        new(NewAgentHere, "New agent here…",
            "Start an agent in a new git worktree of this folder",
            [UiActionRules.TargetFolder, UiActionRules.TargetProject, UiActionRules.TargetPalette],
            UiActionRules.WhenAny, [bctl, "agent-here", "new"], UiActionRules.SourceBundled),
        new(RemoveWorktree, "Remove this worktree",
            "Remove this linked worktree and its branch. Asks first when uncommitted or unpushed work would be lost",
            [UiActionRules.TargetWorktree, UiActionRules.TargetPalette],
            UiActionRules.WhenWorktree, [bctl, "agent-here", "remove"], UiActionRules.SourceBundled),
    ];
}
