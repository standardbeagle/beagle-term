namespace BeagleTerm.Capabilities;

/// <summary>
/// Stable capability identifiers. A capability id is the wire-level name a handler
/// self-registers under and the GUI negotiates against. These are reserved here so the
/// contract is fixed before the feature handlers land in later phases (file tree, git, db).
/// No handlers exist yet — Phase 1 is scaffold only.
/// </summary>
public static class CapabilityIds
{
    /// <summary>Directory enumeration / tree listing / watch (Phase 2 pilot).</summary>
    public const string FileTree = "filetree";

    /// <summary>Server-side git status/log/diff/blame (Phase 3 migration).</summary>
    public const string Git = "git";

    /// <summary>Database connect/query/schema (Phase 4 greenfield).</summary>
    public const string Database = "db";

    /// <summary>Live process metrics, read on the host that runs the processes.</summary>
    public const string ProcessInfo = "procinfo";

    /// <summary>Clipboard content too big or too binary to type: stored on the host, handed over by path.</summary>
    public const string Paste = "paste";

    /// <summary>
    /// Code intelligence (search, symbols, outline, definitions, references, summary, module graph)
    /// over a project root, answered by a pluggable provider on the host (lci first).
    /// </summary>
    public const string CodeIntel = "codeintel";

    /// <summary>The HTTP client panel: requests sent, and collections/environments kept, on the host.</summary>
    public const string Http = "http";

    /// <summary>What each project on the host is doing: terminals, agents, time, resources, checks, features, prompts.</summary>
    public const string ProjectSummary = "projectsummary";

    /// <summary>A project's pull requests, checks and issues on GitHub, read with the host's own <c>gh</c> login.</summary>
    public const string ProjectWork = "projectwork";

    /// <summary>Every project of the host in one answer: what waits, what is under way, what is likely to be done next.</summary>
    public const string ProjectOverview = "projectoverview";

    /// <summary>What the user works towards, and which pieces of work are under it.</summary>
    public const string ProjectGoals = "projectgoals";

    /// <summary>A talk with an AI about planning a project: what can hold one, and what it is told.</summary>
    public const string ProjectTalk = "projecttalk";

    /// <summary>The machines work can run on: what is free, what runs and waits there, and maintenance.</summary>
    public const string MachineOutlook = "machineoutlook";

    /// <summary>What each AI account has left of its limits, and when it runs out or fills up.</summary>
    public const string AccountOutlook = "accountoutlook";

    /// <summary>The slash commands an agent CLI running in a terminal offers: its built-ins, and the commands and skills on the host.</summary>
    public const string AgentCommands = "agentcmd";

    /// <summary>A project's Claude Code conversations on the host, for the resume list of a <c>/claude</c> chat.</summary>
    public const string ClaudeConversations = "claudeconv";

    /// <summary>What a file or folder on the host can be served with: a static server, or its web-app config's commands.</summary>
    public const string Serve = "serve";

    /// <summary>Which Claude account each config folder on the host is signed in to, and Claude Code's own sign-in run there.</summary>
    public const string ClaudeAccounts = "claudeacct";

    /// <summary>What is on the computer to start with: PowerShell versions, WSL distros, SSH hosts, agent CLIs.</summary>
    public const string Start = "start";
}

/// <summary>
/// JSON-RPC method names for the capability plane itself (not the feature capabilities).
/// </summary>
public static class CapabilityMethods
{
    /// <summary>Negotiation entry point: returns the host's advertised capability set.</summary>
    public const string List = "capabilities.list";
}

public static class DbCapabilityMethods
{
    public const string Connect = "db.connect";
    public const string Query = "db.query";
    public const string Schema = "db.schema";
    public const string Close = "db.close";
}

/// <summary>JSON-RPC methods exposed by the Git capability.</summary>
public static class GitCapabilityMethods
{
    public const string Version = "git.version";
    public const string Stage = "git.stage";
    public const string Unstage = "git.unstage";
    public const string StageHunk = "git.stageHunk";
    public const string Commit = "git.commit";
    public const string Status = "git.statusRefresh";
    public const string Diff = "git.diff";
    public const string Blame = "git.blame";
    public const string StashList = "git.stash.list";
    public const string StashShow = "git.stash.show";
    public const string StashPush = "git.stash.push";
    public const string StashPop = "git.stash.pop";
    public const string StashDrop = "git.stash.drop";
    public const string StashApply = "git.stash.apply";
    public const string Reflog = "git.reflog";
    public const string TagList = "git.tag.list";
    public const string TagCreate = "git.tag.create";
    public const string TagDelete = "git.tag.delete";
    public const string CommitDetail = "git.commitDetail";
    public const string BisectStart = "git.bisect.start";
    public const string BisectGood = "git.bisect.good";
    public const string BisectBad = "git.bisect.bad";
    public const string BisectSkip = "git.bisect.skip";
    public const string BisectReset = "git.bisect.reset";
    public const string BisectStatus = "git.bisect.status";
    public const string Push = "git.push";
    public const string Pull = "git.pull";
    public const string Fetch = "git.fetch";
    public const string Branches = "git.branches";
    public const string Log = "git.log";
    public const string Dag = "git.dag";
    public const string MergeState = "git.mergeState";
    public const string RebaseState = "git.rebaseState";
    /// <summary>What a rebase would do, worked out without changing the repository.</summary>
    public const string HistoryPreview = "git.history.preview";
    /// <summary>What a plan given with the request would do. For an agent: keeps nothing, and leaves the user's draft out of it.</summary>
    public const string HistoryTry = "git.history.try";
    /// <summary>Keeps such a plan as a proposal, beside the user's draft and never in it.</summary>
    public const string HistoryPropose = "git.history.propose";
    /// <summary>The user takes a proposal over into their draft, or dismisses it.</summary>
    public const string HistorySettle = "git.history.settle";
    /// <summary>An agent asks the user, on its terminal, to apply a proposal. Allow applies that one result, once.</summary>
    public const string HistoryRequestApply = "git.history.requestapply";
    /// <summary>The notification to every window that the proposals of some repository changed.</summary>
    public const string HistoryProposed = "git.history.proposed";
    /// <summary>Saves an edit to the draft the preview shows. Changes nothing in the repository.</summary>
    public const string HistoryEdit = "git.history.edit";
    /// <summary>The changes of one commit, to choose from when it is split.</summary>
    public const string HistoryChanges = "git.history.changes";
    /// <summary>Goes back or forward to a version of the draft.</summary>
    public const string HistoryGoTo = "git.history.goto";
    public const string HistoryApply = "git.history.apply";
    public const string HistoryGoBack = "git.history.goback";
    /// <summary>Puts the branch on the remote, if the remote branch is still where the user saw it.</summary>
    public const string HistoryPush = "git.history.push";
    /// <summary>Runs a command on every commit of the result on screen, in a folder apart from the repository.</summary>
    public const string HistoryTest = "git.history.test";
    public const string HistoryTestStop = "git.history.teststop";
    /// <summary>An agent asks the user, on its terminal, for such a run on the commits of its proposal.</summary>
    public const string HistoryRequestTest = "git.history.requesttest";
    /// <summary>What such a run found, and where it is now.</summary>
    public const string HistoryTestResults = "git.history.testresults";
    public const string HistoryRestorePoints = "git.history.restorepoints";
    public const string HistoryForget = "git.history.forget";

    /// <summary>
    /// What only the user does, in a window: change the draft, make it real, go back, push it, delete a restore
    /// point, settle a proposal. The session server refuses these to every other caller; looking (preview, restore points),
    /// trying a plan out, proposing one and asking the user to apply it are anyone's.
    /// </summary>
    public static bool IsTheUsers(string method) =>
        method is HistoryEdit or HistoryGoTo or HistoryApply or HistoryGoBack or HistoryForget or HistorySettle or HistoryPush
            or HistoryTest or HistoryTestStop;
    public const string ConflictFile = "git.conflictFile";
    public const string Merge = "git.merge";
    public const string MergeAbort = "git.merge.abort";
    public const string MergeContinue = "git.merge.continue";
    public const string Rebase = "git.rebase";
    public const string RebaseContinue = "git.rebase.continue";
    public const string RebaseAbort = "git.rebase.abort";
    public const string RebaseSkip = "git.rebase.skip";
    public const string RebaseEditTodo = "git.rebase.editTodo";
    public const string CherryPick = "git.cherryPick";
    public const string CherryPickAbort = "git.cherryPick.abort";
    public const string CherryPickContinue = "git.cherryPick.continue";
    public const string ResolveFile = "git.resolveFile";
    public const string CheckoutConflict = "git.checkoutConflict";
    public const string DiffSinceBase = "git.diffSinceBase";
    public const string ChangesSinceBase = "git.changesSinceBase";
    public const string WorktreeList = "git.worktree.list";
    public const string WorktreeStatus = "git.worktree.status";
    public const string WorktreeAdd = "git.worktree.add";
    public const string WorktreeRemove = "git.worktree.remove";
    public const string BranchCreate = "git.branch.create";
    public const string BranchDelete = "git.branch.delete";
}
