---
id: git-integration
title: Git Integration
sidebar_label: Git Integration
sidebar_position: 3
---

# Git Integration

BeagleTerm provides rich git integration with interactive widgets for common git operations.

## Rich Git Status

The `git status` command displays a rich widget with:

- Current branch name
- Staged/unstaged/untracked file counts
- Ahead/behind status relative to remote
- Commit preview

```powershell
PS> git status

┌────────────────────────────────────────────────────┐
│  Branch: main  ↑3 ↓1  ○  ●◐  [Sync]                │
├────────────────────────────────────────────────────┤
│  Staged (1)                                         │
│  + M src/App.ts    Modified                         │
├────────────────────────────────────────────────────┤
│  Unstaged (3)                                       │
│  M src/config.kdl  Modified                          │
│  D  docs/old.md    Deleted                           │
│  ?? src/new/       Untracked                        │
└────────────────────────────────────────────────────┘
```

## Git Commands

### Branch Management

```powershell
# List branches with rich output
git branch

# Create and switch to new branch
git checkout -b feature/new-widget

# Delete branch
git branch -d feature/old
```

### Interactive Branch Widget

```powershell
# Opens interactive branch manager
git branch --interactive

# Features:
# - Visual branch tree
# - Branch comparison
# - Quick actions (checkout, delete, merge)
```

### Git Blame

```powershell
# Show blame for a file
git blame src/App.ts

# Opens rich blame widget with:
# - Line-by-line commit info
# - Author avatars
# - Commit message preview
# - Click to view full commit
```

### Git DAG (Commit Graph)

```powershell
# Show interactive commit graph
git dag

# Features:
# - Visual branch/merge visualization
# - Interactive commit details
# - Search/filter commits
# - Cherry-pick support
```

### Git Bisect

```powershell
# Start interactive bisect
git bisect start

# Mark good/bad commits
git bisect good HEAD~10
git bisect bad HEAD

# BeagleTerm widget shows:
# - Current commit being tested
# - Progress indicator
# - Quick actions (good/bad/skip)
```

### Git Stash

```powershell
# List stashes
git stash list

# Opens rich stash widget with:
# - Stash content preview
# - Apply/Drop/Show actions
# - Branch comparison
```

### Git Tags

```powershell
# List tags
git tag

# Tag management widget with:
# - Tag annotations
# - Tag comparison
# - Delete/Create actions
```

### Git Reflog

```powershell
# View reflog
git reflog

# Interactive reflog with:
# - Action visualization
# - Recovery options
# - SHA copying
```

## Configuration

```kdl
git {
    widgets {
        status "GitStatusWidget"
        blame "GitBlameWidget"
        dag "GitDagWidget"
        bisect "GitBisectWidget"
    }
    display {
        show-avatars true
        show-timestamps true
        compact-status false
    }
    commands {
        status "Invoke-BeagleGitStatus"
        blame "Invoke-BeagleGitBlame"
        dag "Invoke-BeagleGitDag"
    }
}
```

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| `g s` | Show git status |
| `g b` | Show branch manager |
| `g l` | Show git log |
| `g d` | Show git diff |
| `g B` | Start git bisect |

## Aliases

BeagleTerm provides convenient aliases:

```powershell
# Add to your PowerShell profile
Set-Alias gs Invoke-BeagleGitStatus
Set-Alias gb Invoke-BeagleGitBranch
Set-Alias gl Invoke-BeagleGitLog
Set-Alias gd Invoke-BeagleGitDiff
```

## Technical Implementation

```
┌─────────────────────────────────────────────────────┐
│            Git Service (.NET Backend)                │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ GitExecutor │  │ GitParser   │  │ GitTypes    │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├─────────────────────────────────────────────────────┤
│              Widget System                          │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ GitStatus   │  │ GitDag      │  │ GitBlame    │  │
│  │ Widget      │  │ Widget      │  │ Widget      │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├─────────────────────────────────────────────────────┤
│            Frontend Components                      │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ CommitGraph │  │ FileDiff    │  │ BranchTree  │  │
│  │ Visualizer  │  │ Viewer      │  │ Navigator   │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
└─────────────────────────────────────────────────────┘
```
