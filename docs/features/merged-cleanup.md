# Merged work is cleaned up after

When the work of a backlog item, a chat's thread or an agent is merged and whoever it was made for is over, three things are left: the worktree, its
branch, and the branch's copy on the remote. The session server of that host removes all three within minutes. There is no script, timer
or installer for it, and it is the same on Linux, WSL and Windows.

It is a host duty with a mode of its own, and it ships in **auto**.

| Mode | What it does |
|---|---|
| `off` | It does not look. A removal that was begun is still finished. |
| `report` | It says what it would remove, and changes nothing. |
| `auto` | It removes what is due, at most *limit* branches in one run (20 unless you change it). The rest goes with the next run. |

Change it in the Fleet panel under **Worktrees and branches of merged work**, for each connected host, or with
`bctl branches setting report --limit 5`. The variable `BEAGLE_MERGED_CLEANUP` in the server's environment fixes the mode, and the setting can then
not be changed.

The projects it looks at are those the backlog follows, every five minutes and when an item ends. What counts as merged is the same as for
[a project's unmerged branches](../design/backlog/DESIGN.md#11-no-work-is-left-on-an-unmerged-branch): on the branch the work is for, or part of a merged pull request, squashed and rebased ones included.

## Whose a branch is

| The branch | Goes when it is merged and |
|---|---|
| was made for a backlog item or a thread, or has the name of an item here | that is over. A reopened item keeps everything. |
| was made by an item's agent, under a name of its own | the item is over, and git's record of the item's folder says that the branch was made there. One the agent only worked on, or took from the remote, is not the item's, and neither is one made there after the item ended and before it was reopened. |
| was asked for by an agent in a terminal (the window's git functions, `bctl agent-here new`) | something was committed on it, or that terminal has ended |
| was asked for by a person, or was there before anything was put down | never: whoever asked removes it |
| is nobody's that is known | never. It is *unproven*. |

The [lifetime record](lifetimes.md) that is written before a worktree or branch is made says which one it is. It counts for the branch it was written for, and not for a
later one of the same name. A branch whose name only looks like an item's (`bl/…`) is nobody's: another BeagleTerm can work in the same repository.

The worktree has to be the item's too, by its record or because it was made together with the branch. A second folder somebody made for the branch keeps both.

## What keeps all three

- Work that is not merged, files that are not committed, a commit made in the folder on no branch, and changes put away with `git stash`.
- An item that is not over, an agent or a program in the folder, and a thing that by its record still needs it.
- An open pull request from the branch or into it, as far as GitHub answered. It is not asked again for this.
- A rebase or merge that is half done, a worktree that is locked, and another repository or a submodule inside the folder.
- An ignored file that may hold keys, passwords or data, since no commit has it: `.env*`, `*.pem`, `*.key`, `*.sqlite`, `*.db`, `*secret*.json` and more. A copy of a
  committed file, as a build makes them, does not count, nor does what is in `node_modules` and the like. `bctl branches setting` shows the names, and `--keep-file` sets others.
- A file git was told to overlook (`assume-unchanged`, `skip-worktree`), since git says nothing of changes in it.
- A branch that is checked out in another folder.
- One that somebody had brought back, also after more work on it was merged.

Everything else git ignores goes with the folder, such as build output.

What can't be proven to be finished stays and is *unproven*. That is a fault of BeagleTerm's and no question for you, so it goes on the list for the state review,
once for each folder.

## How it goes

1. A record is written: the branch, its commit, its folder and its remote. Commits that main doesn't have as they are (after a squash or a rebase) are
   copied to a bundle beside it first. If that fails, nothing is removed.
2. The folder gets another name (`….beagleterm-going`) and is looked at once more there, for the same things. On Windows this fails while a program has a file in it open, and then nothing has happened.
3. Git forgets the worktree, the branch goes if it is still at that commit, its copy on the remote goes if nobody pushed to it since, and the files are deleted.

A remote that answers and keeps the copy, because somebody pushed to it or the branch is protected, is not asked again. One that does not answer is
asked again after ten minutes, and nothing more is removed from that repository for it meanwhile.

While this lasts its item can't be reopened. A run that is cut off is ended by the next one: before the second step is decided the folder is put back, after it the rest goes.

## Bringing one back

`bctl branches undo <id>`, or **Bring back** in the Fleet panel, makes the branch, the worktree and the copy on the remote again, for 90 days. What git ignored
in the folder is not in it. From then on it stays. It never overwrites: if there is another branch of that name or something in the folder's place, it says so. When only the copy on the remote could not be
put back, the list says that, and asking once more tries it again.

```bash
bctl branches cleanup          # what goes next, what can't be told, what was removed
bctl branches cleanup --all    # also why the others stay
bctl branches undo merged_…
```

An agent can look (`merged_cleanup_list`). Bringing one back and the setting are the user's and the operator's; a terminal is refused.

## Not covered

- Commits that only git's own history of a branch still has, such as those an amend replaced, are not kept.
- A worktree on no branch stays.
- A branch an item's agent made under a name of its own is known to be the item's only when it was made in the item's folder. One made with
  `git worktree add -b`, or by an item that ran in the project's own checkout, is *unproven* and stays, unless it was asked for with `bctl agent-here new`.
- When a branch is renamed after it was pushed, the copy under its old name stays, unless that is an item's name.
- A project the backlog doesn't follow is not looked at.
- "Remove worktree" in the window is its own way, and asks.

## In the code

`Branches/MergedCleanup.cs` (the switch, the limit, and what in a folder keeps it), `Branches/BranchLedger.Merged.cs` (which go, the record, and the way back),
`Branches/WorktreeRemoval.cs` (the removal itself, the one for all of the session server), `BacklogService.ClaimsOn` (whose a branch is). The state model is
[merged-cleanup](../states/merged-cleanup.md).
