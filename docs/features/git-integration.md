---
id: git-integration
title: Git Integration
sidebar_label: Git Integration
sidebar_position: 3
---

# Git Integration

BeagleTerm's git integration is a set of PowerShell functions that return typed objects instead
of text. Some of those objects open interactive **panels** (status, commit graph, blame, bisect,
conflicts); the rest render as rich tables you can pipe like any other PowerShell objects.

Plain `git` is untouched: `git status`, `git log` and friends run the real git and print its
text. To get the rich view, call the function — `Get-GitStatus`, not `git status`.

The functions run in whichever session you type them into — local, WSL or SSH — against the
repository in the current directory, on the host that owns it.

## Panels

These five open an interactive panel. A panel is bound to the repository it was spawned from:
`Get-GitStatus`, `cd ../other-repo`, `Get-GitStatus` gives two panels, each still reporting on its
own repository. A panel survives a page reload (the status, bisect and conflict panels re-read
their repository when they come back).

| Function | Panel |
|---|---|
| `Get-GitStatus` | Working-tree status |
| `Show-GitDag [-Count <n>] [-All]` | Commit graph |
| `Get-GitBlame -Path <file> [-StartLine <n>] [-EndLine <n>]` | Line-by-line blame |
| `Start-GitBisect` / `Step-GitBisect` / `Get-GitBisectStatus` | Bisect session |
| `Get-GitMergeState` | Merge / rebase / cherry-pick conflicts |

### Status — `Get-GitStatus`

Branch, ahead/behind counts, and staged, unstaged and untracked files. From the panel you can:

- stage and unstage files, or single hunks of a file's diff;
- view a file's diff;
- write and make a commit;
- fetch, pull and push;
- browse branches and recent commits, and open a commit's details.

```powershell
PS> Get-GitStatus
```

### Commit graph — `Show-GitDag`

The last `-Count` commits (default 50) of the current branch, or of every ref with `-All`, drawn
as a graph with branch and tag labels. Click a commit for its details and changed files;
shift-click a second commit to select the range between them and see its totals; collapse a
merge's side branch to shorten the graph.

```powershell
PS> Show-GitDag -Count 200 -All
```

### Blame — `Get-GitBlame`

Who last changed each line of a file, optionally limited to a line range. Click a line's commit
for its details.

```powershell
PS> Get-GitBlame -Path src/App.ts -StartLine 40 -EndLine 80
```

### Bisect — `Start-GitBisect`, `Step-GitBisect`, `Get-GitBisectStatus`, `Stop-GitBisect`

```powershell
PS> Start-GitBisect -Bad HEAD -Good v1.2.0
PS> Step-GitBisect -Good        # or -Bad, or -Skip
PS> Get-GitBisectStatus         # reopen the panel for a bisect in progress
PS> Stop-GitBisect              # git bisect reset
```

The panel shows the commit under test and how many steps remain, and has Good / Bad / Skip /
Reset buttons that do the same as `Step-GitBisect` and `Stop-GitBisect`.

### Conflicts — `Get-GitMergeState`

Whether a merge, rebase or cherry-pick is in progress, and its conflicted files. From the panel you
can view each conflicted file, take ours or theirs, mark a file resolved, and continue, skip or
abort the operation (and edit the todo list of an interactive rebase).

```powershell
PS> Merge-Git -Branch feature/x
PS> Get-GitMergeState
```

## Functions that return tables

Each of these returns typed objects (rendered as a rich table) or performs the operation and
reports its result.

### History and diffs

| Function | Parameters |
|---|---|
| `Get-GitLog` | `-Count` (25), `-Path`, `-Author`, `-Since`, `-Until`, `-Branch` |
| `Get-GitDiff` | `-Staged`, `-Path`, `-From`, `-To` |
| `Get-GitReflog` | `-Count` (50) |

### Branches and remotes

| Function | Parameters |
|---|---|
| `Get-GitBranch` | `-All` (include remote branches) |
| `New-GitBranch` | `-Name`, `-StartPoint` |
| `Switch-GitBranch` | `-Name` |
| `Remove-GitBranch` | `-Name`, `-Force` |
| `Get-GitRemote` | |
| `Fetch-Git` | `-Remote`, `-Prune` |
| `Pull-Git` | `-Remote`, `-Branch`, `-Rebase` |
| `Push-Git` | `-Remote`, `-Branch`, `-SetUpstream` |

### Staging and committing

| Function | Parameters |
|---|---|
| `Add-GitFile` | `-Path` (one or more; accepts pipeline input) |
| `Remove-GitStaged` | `-Path` (one or more; accepts pipeline input) — unstages |
| `New-GitCommit` | `-Message`, `-Amend` |

```powershell
PS> Get-ChildItem *.md | Add-GitFile
PS> New-GitCommit -Message "docs: refresh"
```

### Stash

| Function | Parameters |
|---|---|
| `Get-GitStash` | |
| `Push-GitStash` | `-Message`, `-IncludeUntracked` |
| `Pop-GitStash` | `-Index` (0) |
| `Apply-GitStash` | `-Index` (0) |
| `Remove-GitStash` | `-Index` |

### Tags

| Function | Parameters |
|---|---|
| `Get-GitTag` | |
| `New-GitTag` | `-Name`, `-Message` (annotated when given), `-Hash` |
| `Remove-GitTag` | `-Name` |

### Merge and rebase

| Function | Parameters |
|---|---|
| `Merge-Git` | `-Branch`, `-NoFf`, `-Squash` |
| `Continue-GitMerge` / `Abort-GitMerge` | |
| `Start-GitRebase` | `-Onto`, `-Interactive` |
| `Continue-GitRebase` / `Skip-GitRebase` / `Abort-GitRebase` | |

## How it works

The functions are defined in `src/BeagleTerm.Core/PowerShell/Scripts/GitFunctions.ps1` and call
the .NET git service (`src/BeagleTerm.Services/Git/`), which runs `git` and parses its porcelain
output. Each object carries a `RepoPath` (the worktree root) and, for the five panel kinds, the
widget it opens. A panel's own actions go back to the session server as `git:*` requests
(`GitClient` in `src/BeagleTerm.Frontend/src/lib/stores/git.ts`), addressed to the session and
repository the panel was spawned from — never to whichever session happens to be focused.
