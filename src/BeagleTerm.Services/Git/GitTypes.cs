namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Exit code, stdout, and stderr from a raw git command execution
/// </summary>
public record GitCommandResult
{
    public required int ExitCode { get; init; }
    public required string Stdout { get; init; }
    public required string Stderr { get; init; }
    /// <summary>Captured stdout hit the output cap; the tail was dropped.</summary>
    public bool StdoutTruncated { get; init; }
}

/// <summary>
/// State of a file in git status or diff output
/// </summary>
public enum GitFileState
{
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    Unmerged,
    Untracked
}

/// <summary>
/// Type of a line within a diff hunk
/// </summary>
public enum GitDiffLineType
{
    Context,
    Addition,
    Deletion
}

/// <summary>
/// A single line within a diff hunk
/// </summary>
public record GitDiffLine
{
    public required GitDiffLineType Type { get; init; }
    public required string Content { get; init; }
    public int? OldLineNumber { get; init; }
    public int? NewLineNumber { get; init; }
}

/// <summary>
/// A contiguous range of changed lines in a diff
/// </summary>
public record GitHunk
{
    public required string Header { get; init; }
    public required int OldStart { get; init; }
    public required int OldCount { get; init; }
    public required int NewStart { get; init; }
    public required int NewCount { get; init; }
    public List<GitDiffLine> Lines { get; init; } = new();
}

/// <summary>
/// Diff information for a single file
/// </summary>
public record GitFileDiff
{
    public required string Path { get; init; }
    public string? OldPath { get; init; }
    public List<GitHunk> Hunks { get; init; } = new();
    public int Insertions { get; init; }
    public int Deletions { get; init; }
    public bool IsBinary { get; init; }
}

/// <summary>
/// Aggregate diff result with per-file diffs and summary statistics
/// </summary>
public record GitDiffResult
{
    public List<GitFileDiff> Files { get; init; } = new();
    public required GitDiffStats Stats { get; init; }
    /// <summary>Captured diff output hit the output cap; the tail was dropped.</summary>
    public bool Truncated { get; init; }
}

/// <summary>
/// Summary statistics for a diff
/// </summary>
public record GitDiffStats
{
    public required int FilesChanged { get; init; }
    public required int Insertions { get; init; }
    public required int Deletions { get; init; }
}

/// <summary>
/// Status of a single file in the working tree
/// </summary>
public record GitFileStatus
{
    public required string Path { get; init; }
    public required GitFileState State { get; init; }
    public string? OldPath { get; init; }
}

/// <summary>
/// Result of git status showing branch state and file changes
/// </summary>
public record GitStatusResult
{
    public required string Branch { get; init; }
    public string? TrackingBranch { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public List<GitFileStatus> Staged { get; init; } = new();
    public List<GitFileStatus> Unstaged { get; init; } = new();
    public List<GitFileStatus> Untracked { get; init; } = new();
    public bool HasConflicts { get; init; }
}

/// <summary>
/// Information about a git remote
/// </summary>
public record GitRemoteInfo
{
    public required string Name { get; init; }
    public required string FetchUrl { get; init; }
    public required string PushUrl { get; init; }
}

/// <summary>
/// Information about a git branch
/// </summary>
public record GitBranchInfo
{
    public required string Name { get; init; }
    public bool IsCurrent { get; init; }
    public bool IsRemote { get; init; }
    public string? TrackingBranch { get; init; }
    public string? LastCommitHash { get; init; }
    public string? LastCommitSubject { get; init; }
    public DateTime? LastCommitDate { get; init; }
    public int AheadCount { get; init; }
    public int BehindCount { get; init; }
}

/// <summary>
/// Detailed information about a git commit
/// </summary>
public record GitCommitInfo
{
    public required string Hash { get; init; }
    public required string ShortHash { get; init; }
    public required string Author { get; init; }
    public required string AuthorEmail { get; init; }
    public required DateTime AuthorDate { get; init; }
    public required string Subject { get; init; }
    public string? Body { get; init; }
    public List<string> Parents { get; init; } = new();
    public List<string> Refs { get; init; } = new();
    public List<string> Tags { get; init; } = new();
    public List<string> Branches { get; init; } = new();
    public List<GitFileStatus> Files { get; init; } = new();
    public string? DiffStat { get; init; }
    public List<string> IssueIds { get; init; } = new();
}

/// <summary>
/// A single file change entry from --numstat output
/// </summary>
public record GitCommitFileStat
{
    public required string Path { get; init; }
    public int Insertions { get; init; }
    public int Deletions { get; init; }
    public bool IsBinary { get; init; }
}

/// <summary>
/// Edge connecting two nodes in the commit DAG
/// </summary>
public record GitDagEdge
{
    public required string From { get; init; }
    public required string To { get; init; }
}

/// <summary>
/// A node in the commit DAG visualization
/// </summary>
public record GitDagNode
{
    public required string Hash { get; init; }
    public required string ShortHash { get; init; }
    public required string Subject { get; init; }
    public required string Author { get; init; }
    public required DateTime AuthorDate { get; init; }
    public List<string> Parents { get; init; } = new();
    public List<string> Refs { get; init; } = new();
    public int Column { get; init; }
}

/// <summary>
/// Result of building a commit DAG for visualization
/// </summary>
public record GitDagResult
{
    public List<GitDagNode> Nodes { get; init; } = new();
    public List<GitDagEdge> Edges { get; init; } = new();
    public int MaxColumns { get; init; }
}

/// <summary>
/// A single line of git blame output with authorship and content
/// </summary>
public record GitBlameLine
{
    public required string Hash { get; init; }
    public required string ShortHash { get; init; }
    public required string Author { get; init; }
    public required string AuthorEmail { get; init; }
    public required DateTime AuthorDate { get; init; }
    public required int LineNumber { get; init; }
    public required string Content { get; init; }
    public string? OriginalPath { get; init; }
    public int? OriginalLineNumber { get; init; }
    public bool IsRepeated { get; init; }
}

/// <summary>
/// Result of blaming a file with per-line attribution and author statistics
/// </summary>
public record GitBlameResult
{
    public required string Path { get; init; }
    public List<GitBlameLine> Lines { get; init; } = new();
    public Dictionary<string, int> Authors { get; init; } = new();
}

/// <summary>
/// A single entry in the git stash list
/// </summary>
public record GitStashEntry
{
    public required int Index { get; init; }
    public required string Message { get; init; }
    public required string Branch { get; init; }
    public required DateTime Date { get; init; }
    public required string Hash { get; init; }
}

/// <summary>
/// A single entry from the git reflog
/// </summary>
public record GitReflogEntry
{
    public required string Hash { get; init; }
    public required string ShortHash { get; init; }
    public required string Action { get; init; }
    public required string Message { get; init; }
    public required DateTime Date { get; init; }
    public string? Ref { get; init; }
}

/// <summary>
/// Information about a git tag including annotation details
/// </summary>
public record GitTagInfo
{
    public required string Name { get; init; }
    public required string Hash { get; init; }
    public string? Tagger { get; init; }
    public string? TaggerEmail { get; init; }
    public DateTime? Date { get; init; }
    public string? Message { get; init; }
    public bool IsAnnotated { get; init; }
    public string? TaggedObjectHash { get; init; }
}

/// <summary>
/// Current state of an active git bisect session
/// </summary>
public record GitBisectState
{
    public required bool IsActive { get; init; }
    public string? Current { get; init; }
    public List<string> Good { get; init; } = new();
    public string? Bad { get; init; }
    public int? StepsRemaining { get; init; }
    public required string Status { get; init; }
    public string? FirstBad { get; init; }
}

/// <summary>
/// A single entry in the git bisect log
/// </summary>
public record GitBisectLogEntry
{
    public string? Hash { get; init; }
    public required string Action { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// A single conflict region within a file, parsed from conflict markers
/// </summary>
public record GitConflictRegion
{
    public required int StartLine { get; init; }
    public required int EndLine { get; init; }
    public required string OursContent { get; init; }
    public required string TheirsContent { get; init; }
    public string? BaseContent { get; init; }
    public string? OursLabel { get; init; }
    public string? TheirsLabel { get; init; }
}

/// <summary>
/// A conflicted file with parsed conflict regions
/// </summary>
public record GitConflictFile
{
    public required string Path { get; init; }
    public required string FullContent { get; init; }
    public List<GitConflictRegion> Regions { get; init; } = new();
    public int ConflictCount => Regions.Count;
}

/// <summary>
/// Overall merge/rebase state of the repository
/// </summary>
public record GitMergeState
{
    public required bool IsMerging { get; init; }
    public required bool IsRebasing { get; init; }
    public required bool IsCherryPicking { get; init; }
    public required bool IsReverting { get; init; }
    public string? MergeHead { get; init; }
    public string? RebaseHead { get; init; }
    public string? OrigHead { get; init; }
    public string? Message { get; init; }
    public List<GitFileStatus> ConflictedFiles { get; init; } = new();
}

/// <summary>
/// A single step/commit in a rebase todo list
/// </summary>
public record GitRebaseTodoEntry
{
    public required string Action { get; init; }
    public required string Hash { get; init; }
    public required string Subject { get; init; }
}

/// <summary>
/// State of an interactive rebase in progress
/// </summary>
public record GitRebaseState
{
    public required bool IsInteractive { get; init; }
    public int CurrentStep { get; init; }
    public int TotalSteps { get; init; }
    public string? CurrentCommit { get; init; }
    public string? OntoCommit { get; init; }
    public string? HeadName { get; init; }
    public List<GitRebaseTodoEntry> Done { get; init; } = new();
    public List<GitRebaseTodoEntry> Todo { get; init; } = new();
}
