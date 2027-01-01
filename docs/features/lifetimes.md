# Whose a thing is, and when it ends

BeagleTerm makes worktrees, branches, terminals, helper processes and temporary folders. Each gets a **lifetime record** before it is
made, so that clearing up can read what it is for instead of guessing from its name, its age or what runs in it.

## The record

| Part | Says |
| --- | --- |
| Owner | The backlog item, terminal or session it was made for, the session server itself, or the user. |
| End | When its work is merged, with its owner, at a time, or that it outlives its owner on purpose, and why. |
| Needs | What it can't do without. None of these goes before it. |
| With | What goes with it, as the branch goes with its worktree. |

The record is written first. When the disk does not take it, nothing is made, and whoever asked is told so. That holds for terminals too:
on a full disk no new one starts. A session server that is killed halfway leaves a record without its thing, which a later sweep
removes, and never a thing without its record.

| Made | Owner | End |
| --- | --- | --- |
| Worktree of a backlog item, and its branch | the item | when its work is merged |
| Copy that a plan is written in | the item | with the item |
| Worktree of a chat's thread | the chat's terminal | when its work is merged |
| Worktree made again for a resumed conversation | the conversation | when its work is merged |
| Worktree or branch an agent asks for, with the window's git functions or `bctl agent-here new` | its terminal | when its work is merged |
| The same, asked for by a person | the terminal that asked, else the user | outlives its owner: whoever asked removes it |
| Terminal or chat | the backlog item, else its session; for the older `session.create`, the user | with its owner, or at the time in `BEAGLE_UNTIL`; the older ones when the user closes them |
| Terminal host and PowerShell host processes | the session server | outlive it: terminals and sessions go on in them through an update |
| Temporary folder of the session server | the session server | with it; one a killed server leaves is removed by the next |

A terminal needs the worktree it starts in.

The temporary folder of a job is its terminal's, and its handler removes it ([job-endings](job-endings.md)).

## Who reads it

Removing a worktree or a branch, by the backlog, by the branch clean-up or from the window, is refused while a record that is still true
says that something needs it. So is ending the processes a terminal left behind. `bctl agent-here remove` names what still needs the
worktree, and asks. When the records can't be read, nothing is ended.

A worktree or branch that ends when its work is merged is then removed by the [clean-up after a merge](merged-cleanup.md).

What has no record, because it was made by hand or by an older version, is handled as before.

A sweep every six hours removes the records of things that are gone. It ends nothing but temporary folders of a session server that no
longer runs. What it can't tell about it leaves: a
terminal another running server may hold, or a folder on a disk that is not mounted. After thirty days the record of such a folder goes,
never the folder, and so does a record written by a newer version that this one does not understand. Until then, a record that is not
understood stops every clean-up that asks.

## Looking at it

```bash
bctl worktree show            # the worktree you are in
bctl worktree show PATH --json
```

Records are one small file each in `lifetimes` in the data directory of the instance, readable by the user only.

## Not recorded

- Short helper processes that end within the call that started them.
- Temporary files of the window and of remote hosts.
- Agents started by `/acp`, which have a start of their own.

## In the code

`BeagleTerm.Lifetimes` (`LifetimeStore`, `LifetimeRecord`, `TempFolder`) in `BeagleTerm.Core`; `LifetimeKeeper` and `LifetimeRpcHandler`
in the session server. Worktrees and branches are made in one place, `WorktreeCreation`. The state model is
[lifetime-record](../states/lifetime-record.md).
