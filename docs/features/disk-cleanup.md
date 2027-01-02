# Old transcripts and temporary folders are cleaned up

Agents and test runs leave things on the disk: temporary folders of runs that were cut off, and Claude transcripts that are mostly the output of
tools. The session server of each Linux host (WSL and SSH hosts included) can clean both up. There is no script, timer or installer for it.

It is a host duty with a mode of its own, and it ships in **report**: it writes down what it would do, and changes nothing.

| Mode | What it does |
|---|---|
| `off` | It does not look. Nothing else happens either: the kept originals of trimmed transcripts stay until it is switched on again, and can be put back. |
| `report` | It looks every ten minutes and writes down each thing it would clean up. What `auto` had begun it finishes, and an original still goes when its time is over. |
| `auto` | It cleans up what is due, at most *limit* files and folders in one pass (20 unless you change it). |

Change it in the Fleet panel under **Old transcripts and temporary folders**, for each connected host, or with `bctl cleanup setting auto --limit 50`.
The variable `BEAGLE_DISK_CLEANUP` in the server's environment fixes the mode, and the setting can then not be changed. Only the main server of a host
does it: one with an instance name of its own, or one a test started, says that it does not.

## Temporary folders

Each file and folder at the top of a temporary folder is one thing, and goes whole or not at all. In Claude Code's own temporary folder each
session's folder is one thing.

| It goes when | |
|---|---|
| its [lifetime record](lifetimes.md) says that it ends with a server that has ended | at once |
| it names a process in an owner file (`owner.json` or `owner`), and that process has ended | 10 minutes after the last change in it |
| nothing says whose it is | 12 hours after the last change in it, or 3 when the disk is 75 % full |

It stays when a process has it or something in it open, runs in it or has a file in it locked; when its owner runs; when its record, or another
record that needs it, says so; when a Claude session that runs uses it; when it is another user's; when the system or a display keeps it there
(`systemd-private-*`, `.X99-lock`, `.X11-unix` and the like); and when it is on the keep list. A cache in use
(`node-compile-cache`, `playwright-transform-cache-*`) stays, and the files in it that nobody wrote to for 20 hours go.

Going by age alone is the net for what has no owner, not the normal way. Whatever makes such things should give them a record or an owner file, or
remove them itself. So the clean-up puts each temporary folder in which it finds some on the list for the state review (see below), and the statistics
say how much of the freed space was of this kind.

A folder that was removed can't be put back.

## Claude transcripts

A transcript is trimmed, never deleted. Tool output and pictures of more than 4 KB are replaced by a marker that says how much was there. What you
and Claude wrote, every call, every error, the reports of helpers and your answers stay, so the conversation can still be read and resumed.

Accounts that share their transcripts, by links or by mounts ([claude-accounts](claude-accounts.md#accounts-that-share-their-conversations)), share
them here too. Folders are told apart by device and inode, since a mounted one has a real path of its own. So each transcript is judged once, by its
path in the first of them (`~/.claude`), and it stays when a process has it open, or the keep list names it, by the path of any account.

It is trimmed when nobody wrote to it for 20 hours and at least 16 KB would go. It stays when its thread runs, has a chat or a terminal in any
window or one that can be brought back, when it goes on from a thread that has one, when a process has it open, and when it is on the keep list.
When it can't be told which threads are in use, no transcript is trimmed.

The original is kept, compressed, for 12 hours, and is then deleted. Until then it can be put back:

```
bctl cleanup undo <id, path or thread id>
```

or **Put back** in the Fleet panel. What was written to the transcript since comes along. One that was put back is not trimmed again. This is the
only thing that can be undone.

## Settings

`cleanup.kdl` in the server's data folder (`BeagleTerm.SessionServer --paths`) adds to what is built in. A change counts at the next look:

```kdl
folder "/var/tmp"                                // another temporary folder
folder "/srv/builds only=run-*"                  // only what has such a name
keep "/tmp/notes my notes"                       // a path, with what is in it, and why; * and ? stand for any characters
keep "0b0f6c1e-0000-4000-8000-000000000000 why"  // a Claude thread
cache "my-cache-*"                               // a cache in a temporary folder: goes by file
owner-file "lock.json"                           // another file that says which process a folder belongs to
transcripts "off"
transcript-idle-hours "20"
original-hours "12"
folder-idle-hours "12"
cache-idle-hours "20"
full-percent "75"                                // when the disk is this full,
full-idle-hours "3"                              // this stands for the two ages of temporary folders
```

In a `keep`, the first space ends the path. Write `?` for a space in it; without that, everything stays that the line may mean.

A name it does not know is a mistake, since it may be a misspelt `keep`. A file with a mistake keeps what counted before; at a start nothing is
cleaned up until it is mended. A home folder or the top of the disk is refused.

An owner file holds JSON with `pid`, `startTicks` (the start of that process, in .NET's UTC ticks) and `machine`, or the lines `pid=` and `start=`
(in the kernel's clock ticks since the start of the computer).

## What it did, and why something stays

`bctl cleanup` shows what a pass would do and what was done; `bctl cleanup list <path>` says what is made of one thing and why. Agents have the MCP tool
`cleanup_list`. Which conversations open panels still have, for a clean-up of your own, says [`bctl conversations`](conversations.md). A pass now (`bctl cleanup run`), putting back and the setting are the user's and the operator's; a terminal is refused.

Each thing is written to `cleanups.json` before it is touched. One that was cut off, by a restart of the server or an error, is finished by the next
pass, or taken back when somebody uses it by then. Right before each step it is judged once more.

The Fleet panel's **Efficiency** shows the space that the connected hosts freed in the days it covers, without what the kept originals take up, and how
many things went by their age alone. Each of those is one whose maker has no handler for its end ([job-endings](job-endings.md)).

What can't be proven (`unproven`: files of another user, a folder that can't be read) stays. That is a gap in this duty and not a question for
you: it is put on the list for whatever reviews the state of your machines ([fleet-allocation](fleet-allocation.md), `unproven-leftover`).

**What it can't see:** files that another user's processes have open (a container's, often), or that a program of yours keeps secret
(one that may not be traced, such as `ssh-agent`). A folder that only such a process uses counts as unused when nothing in it changes. Put it on the
keep list.

## Where

`src/BeagleTerm.SessionServer/Cleanup/`: `DiskCleanup` (the passes), `TemporaryFolders` and `TranscriptCleanup` (what may go), `TranscriptTrim` (what is cut
from a transcript), `OpenThreads` (which threads are in use; what BeagleTerm keeps of its panels it reads through `Conversations/PanelRecords`), `CleanupLog` (the record), `CleanupRpcHandler` (`cleanup.*`). The mode and the passes
are `HostDuties/HostDuty`'s. The states: [disk-cleanup](../states/disk-cleanup.md).
